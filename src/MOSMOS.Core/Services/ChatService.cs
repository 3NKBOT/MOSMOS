using System.Runtime.CompilerServices;
using MOSMOS.Core.Abstractions;
using MOSMOS.Core.Catalog;
using MOSMOS.Core.Exceptions;
using MOSMOS.Models;
using Microsoft.Extensions.Logging;

namespace MOSMOS.Core.Services;

/// <summary>
/// Validates a chat request against current settings, applies bounded retries for transient failures before any
/// streamed event, optionally falls back to a configured provider/model, and streams the selected provider's response.
/// </summary>
public sealed class ChatService : IChatService
{
    private static readonly TimeSpan BaseRetryDelay = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan MaximumServerRetryDelay = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan MinimumPerMinute429Delay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan UnresponsiveModelCooldown = TimeSpan.FromMinutes(10);

    private readonly ISettingsService _settingsService;
    private readonly IChatProviderRegistry _providerRegistry;
    private readonly ILogger<ChatService> _logger;
    private readonly IModelMetadataCache? _metadataCache;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly IModelCooldownTracker _cooldownTracker;

    public ChatService(
        ISettingsService settingsService,
        IChatProviderRegistry providerRegistry,
        ILogger<ChatService> logger,
        IModelMetadataCache? metadataCache = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        IModelCooldownTracker? cooldownTracker = null)
    {
        _settingsService = settingsService;
        _providerRegistry = providerRegistry;
        _logger = logger;
        _metadataCache = metadataCache;
        _delayAsync = delayAsync ?? Task.Delay;
        _cooldownTracker = cooldownTracker ?? new ModelCooldownTracker();
    }

    public bool SupportsImages(string providerId, string modelId)
    {
        if (string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(modelId))
        {
            return false;
        }

        var configuration = _settingsService.Current.Providers.FirstOrDefault(
            provider => string.Equals(provider.Id, providerId, StringComparison.OrdinalIgnoreCase));
        if (configuration is null)
        {
            return false;
        }

        try
        {
            var adapter = _providerRegistry.Resolve(configuration.Kind);
            var descriptor = _metadataCache?.Find(configuration.Id, modelId);
            return adapter.SupportsImages(modelId, descriptor);
        }
        catch (ProviderException)
        {
            return false;
        }
    }

    public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
        string providerId,
        ChatRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(providerId))
        {
            throw new ArgumentException("A provider id is required.", nameof(providerId));
        }

        if (string.IsNullOrWhiteSpace(request.ModelId))
        {
            throw new ArgumentException("A model id is required.", nameof(request.ModelId));
        }

        if (request.Messages is null || request.Messages.Count == 0)
        {
            throw new ArgumentException("At least one message is required.", nameof(request));
        }

        var imageError = ImageAttachmentRules.ValidateMessages(request.Messages);
        if (imageError is not null)
        {
            throw new ArgumentException(imageError, nameof(request));
        }

        var settings = _settingsService.Current;
        var maxAttempts = 1 + Math.Clamp(
            settings.RequestRetries,
            AppSettingsDefaults.MinimumRequestRetries,
            AppSettingsDefaults.MaximumRequestRetries);

        var providerConfiguration = settings.Providers.FirstOrDefault(
            provider => string.Equals(provider.Id, providerId, StringComparison.OrdinalIgnoreCase));
        ProviderException? primaryFailure = null;
        if (providerConfiguration is null)
        {
            primaryFailure = new ProviderException($"Provider '{providerId}' is not configured. Open Settings to add or restore it.");
        }
        else if (!providerConfiguration.IsEnabled)
        {
            primaryFailure = new ProviderException($"Provider '{providerConfiguration.DisplayName}' is disabled. Enable it in Settings before sending a message.");
        }

        if (primaryFailure is null && providerConfiguration is not null)
        {
            var cooldown = _cooldownTracker.GetCooldown(providerConfiguration.Id, request.ModelId);
            if (cooldown is { Remaining.TotalSeconds: > 1 })
            {
                primaryFailure = CreateCooldownFailure(
                    $"{providerConfiguration.DisplayName}/{request.ModelId}",
                    "is rate-limited",
                    cooldown);
            }
        }

        if (primaryFailure is null)
        {
            _logger.LogInformation(
                "Streaming chat via provider {ProviderId} ({Kind}) with model {ModelId} and {MessageCount} message(s).",
                providerConfiguration!.Id,
                providerConfiguration.Kind,
                request.ModelId,
                request.Messages.Count);

            var primaryRequest = request.FallbackModels is null
                ? request
                : request with { FallbackModels = null };
            await using (var enumerator = StreamProviderWithRetriesAsync(
                    providerConfiguration,
                    primaryRequest,
                    maxAttempts,
                    cancellationToken)
                .GetAsyncEnumerator(cancellationToken))
            {
                var anySubstantive = false;
                while (true)
                {
                    var moved = false;
                    ChatStreamEvent current = default!;
                    Exception? failure = null;
                    try
                    {
                        moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
                        if (moved)
                        {
                            current = enumerator.Current;
                        }
                    }
                    catch (ProviderException ex)
                    {
                        failure = ex;
                    }

                    if (failure is not null)
                    {
                        if (!anySubstantive)
                        {
                            primaryFailure = (ProviderException)failure;
                            break;
                        }

                        throw failure;
                    }

                    if (!moved)
                    {
                        break;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    if (current.Kind == ChatStreamEventKind.Completed)
                    {
                        _cooldownTracker.ClearCooldown(providerConfiguration!.Id, request.ModelId);
                        yield return current;
                        yield break;
                    }

                    if (IsSubstantive(current))
                    {
                        anySubstantive = true;
                    }

                    yield return current;
                }
            }

            if (primaryFailure is null)
            {
                // Defensive guarantee: a successful stream always terminates with Completed.
                _cooldownTracker.ClearCooldown(providerConfiguration!.Id, request.ModelId);
                yield return ChatStreamEvent.Completed();
                yield break;
            }

            RecordFailureCooldown(providerConfiguration!.Id, request.ModelId, primaryFailure);
        }

        var candidates = BuildFallbackCandidates(settings, providerId, request);
        var failures = new List<FallbackFailure>();
        var lastFailure = primaryFailure;
        foreach (var candidate in candidates)
        {
            if (candidate.SkipFailure is not null)
            {
                failures.Add(new FallbackFailure(candidate, candidate.SkipFailure, WasAttempted: false));
                continue;
            }

            var candidateCooldown = _cooldownTracker.GetCooldown(candidate.ProviderId, candidate.ModelId);
            if (candidateCooldown is { Remaining.TotalSeconds: > 1 })
            {
                failures.Add(new FallbackFailure(
                    candidate,
                    CreateCooldownFailure(
                        $"Model '{candidate.ModelId}'",
                        "is rate-limited",
                        candidateCooldown),
                    WasAttempted: false));
                continue;
            }

            var descriptor = candidate.Descriptor ?? _metadataCache?.Find(candidate.ProviderId, candidate.ModelId);
            var displayName = descriptor?.DisplayName;
            if (string.IsNullOrWhiteSpace(displayName))
            {
                displayName = $"{candidate.ModelId} · {candidate.Provider!.DisplayName}";
            }

            var switchReason = lastFailure?.Message;
            yield return ChatStreamEvent.ForModelSwitch(
                candidate.ProviderId,
                candidate.ModelId,
                displayName,
                switchReason,
                ResolveContextWindow(candidate.Provider!, descriptor));

            _logger.LogWarning(
                lastFailure,
                "Provider/model failed before streaming; trying fallback {FallbackProviderId}/{FallbackModelId}.",
                candidate.ProviderId,
                candidate.ModelId);

            var fallbackRequest = request with { ModelId = candidate.ModelId, FallbackModels = null };
            ProviderException? candidateFailure = null;
            await using (var enumerator = StreamProviderWithRetriesAsync(
                    candidate.Provider!,
                    fallbackRequest,
                    maxAttempts,
                    cancellationToken)
                .GetAsyncEnumerator(cancellationToken))
            {
                var anySubstantive = false;
                while (true)
                {
                    var moved = false;
                    ChatStreamEvent current = default!;
                    Exception? failure = null;
                    try
                    {
                        moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
                        if (moved)
                        {
                            current = enumerator.Current;
                        }
                    }
                    catch (ProviderException ex)
                    {
                        failure = ex;
                    }

                    if (failure is not null)
                    {
                        if (!anySubstantive)
                        {
                            candidateFailure = (ProviderException)failure;
                            break;
                        }

                        // Text or tool output already reached the caller; switching models now would mix responses.
                        throw failure;
                    }

                    if (!moved)
                    {
                        break;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    if (current.Kind == ChatStreamEventKind.Completed)
                    {
                        _cooldownTracker.ClearCooldown(candidate.ProviderId, candidate.ModelId);
                        yield return current;
                        yield break;
                    }

                    if (IsSubstantive(current))
                    {
                        anySubstantive = true;
                    }

                    yield return current;
                }
            }

            if (candidateFailure is not null)
            {
                RecordFailureCooldown(candidate.ProviderId, candidate.ModelId, candidateFailure);
                failures.Add(new FallbackFailure(candidate, candidateFailure, WasAttempted: true));
                lastFailure = candidateFailure;
                continue;
            }

            _cooldownTracker.ClearCooldown(candidate.ProviderId, candidate.ModelId);
            yield return ChatStreamEvent.Completed();
            yield break;
        }

        if (failures.Count == 0)
        {
            throw primaryFailure!;
        }

        var message = primaryFailure!.Message;
        var status = primaryFailure.StatusCode;
        var transient = primaryFailure.IsTransient;
        Exception? inner = primaryFailure.InnerException;
        TimeSpan? earliestRetryAfter = primaryFailure.RetryAfter;
        var skippedCooldowns = 0;
        var skippedUnresponsive = 0;
        foreach (var failure in failures)
        {
            if (failure.Failure.RetryAfter is { } candidateRetryAfter)
            {
                earliestRetryAfter = earliestRetryAfter is { } current ? TimeSpan.FromTicks(Math.Min(current.Ticks, candidateRetryAfter.Ticks)) : candidateRetryAfter;
            }

            transient |= failure.Failure.IsTransient;
            if (failure.WasAttempted)
            {
                var providerName = failure.Candidate.Provider?.DisplayName ?? failure.Candidate.ProviderId;
                message += $" Fallback provider '{providerName}' ({failure.Candidate.ModelId}) also failed: {failure.Failure.Message}";
                status = failure.Failure.StatusCode ?? status;
                inner = failure.Failure;
            }
            else if (failure.Failure.StatusCode == 429)
            {
                skippedCooldowns++;
            }
            else if (failure.Failure.IsTimeout)
            {
                skippedUnresponsive++;
            }
            else
            {
                message += " " + failure.Failure.Message;
            }
        }

        if (skippedCooldowns > 0)
        {
            message += $" ({skippedCooldowns} more model(s) skipped while rate-limit cooldown is active.)";
        }

        if (skippedUnresponsive > 0)
        {
            message += $" ({skippedUnresponsive} more model(s) skipped while unresponsive cooldown is active.)";
        }

        throw new ProviderException(message, status, inner ?? primaryFailure, transient)
        {
            RetryAfter = earliestRetryAfter,
            IsDailyQuota = primaryFailure.IsDailyQuota && failures.All(f => f.Failure.IsDailyQuota || !f.WasAttempted),
            IsZeroQuota = primaryFailure.IsZeroQuota && failures.All(f => f.Failure.IsZeroQuota || !f.WasAttempted),
        };
    }

    private static List<FallbackCandidate> BuildFallbackCandidates(
        AppSettings settings,
        string primaryProviderId,
        ChatRequest request)
    {
        var candidates = new List<FallbackCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            CandidateKey(primaryProviderId, request.ModelId),
        };

        void Add(string? providerId, string? modelId, ModelDescriptor? descriptor)
        {
            var trimmedProviderId = providerId?.Trim();
            var trimmedModelId = modelId?.Trim();
            if (string.IsNullOrEmpty(trimmedProviderId) || string.IsNullOrEmpty(trimmedModelId))
            {
                return;
            }

            if (!seen.Add(CandidateKey(trimmedProviderId, trimmedModelId)))
            {
                return;
            }

            var provider = settings.Providers.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, trimmedProviderId, StringComparison.OrdinalIgnoreCase));
            ProviderException? skipFailure = null;
            if (provider is null)
            {
                skipFailure = new ProviderException($"Fallback provider '{trimmedProviderId}' is not configured.");
            }
            else if (!provider.IsEnabled)
            {
                skipFailure = new ProviderException($"Fallback provider '{provider.DisplayName}' is disabled.");
            }
            else if (request.Tools is { Count: > 0 }
                && !ModelCapabilityRules.IsToolCapableChatModel(trimmedModelId, descriptor?.SupportsTools))
            {
                skipFailure = new ProviderException($"Model '{trimmedModelId}' is not a tool-capable chat model and was skipped.");
            }

            candidates.Add(new FallbackCandidate(
                provider?.Id ?? trimmedProviderId,
                trimmedModelId,
                provider,
                descriptor,
                skipFailure));
        }

        Add(settings.FallbackProviderId, settings.FallbackModelId, null);
        if (request.FallbackModels is { Count: > 0 } fallbackModels)
        {
            foreach (var model in fallbackModels)
            {
                Add(model.ProviderId, model.ModelId, model);
            }
        }

        return candidates;
    }

    private static string CandidateKey(string providerId, string modelId) => $"{providerId.Trim()}\0{modelId.Trim()}";

    private static int? ResolveContextWindow(ProviderConfiguration provider, ModelDescriptor? descriptor)
    {
        if (provider.ContextWindowTokens is > 0)
        {
            return provider.ContextWindowTokens;
        }

        if (provider.Kind == ProviderKind.Ollama)
        {
            return AppSettingsDefaults.DefaultContextWindowTokens;
        }

        return descriptor?.ContextWindowTokens;
    }

    private sealed record FallbackCandidate(
        string ProviderId,
        string ModelId,
        ProviderConfiguration? Provider,
        ModelDescriptor? Descriptor,
        ProviderException? SkipFailure);

    private sealed record FallbackFailure(
        FallbackCandidate Candidate,
        ProviderException Failure,
        bool WasAttempted);

    private async IAsyncEnumerable<ChatStreamEvent> StreamProviderWithRetriesAsync(
        ProviderConfiguration configuration,
        ChatRequest request,
        int maxAttempts,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var adapter = _providerRegistry.Resolve(configuration.Kind);
        if (request.MaxOutputTokens is null && configuration.MaxOutputTokens is > 0)
        {
            request = request with { MaxOutputTokens = configuration.MaxOutputTokens };
        }

        var descriptor = _metadataCache?.Find(configuration.Id, request.ModelId);
        if (ImageAttachmentRules.HasImages(request.Messages))
        {
            var supportsImages = adapter.SupportsImages(request.ModelId, descriptor);
            if (!supportsImages)
            {
                throw new ProviderException(
                    $"Provider '{configuration.DisplayName}' model '{request.ModelId}' does not support image input. Select a vision-capable model or remove the images.");
            }

            request = request with { SupportsVision = supportsImages };
        }

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            TimeSpan? PlanRetry(ProviderException failure)
            {
                if (attempt >= maxAttempts || !ShouldRetry(failure))
                {
                    return null;
                }

                var delay = ComputeRetryDelay(attempt, failure);
                if (delay is null)
                {
                    return null;
                }

                _logger.LogWarning(
                    failure,
                    "Provider {ProviderId}/{ModelId} failed transiently on attempt {Attempt}/{MaxAttempts}; retrying in {DelayMs} ms.",
                    configuration.Id,
                    request.ModelId,
                    attempt,
                    maxAttempts,
                    (int)delay.Value.TotalMilliseconds);
                return delay;
            }

            var retry = false;
            var retryDelay = RetryDelay(attempt);
            var deltaCount = 0;
            var toolCallCount = 0;
            IAsyncEnumerator<ChatStreamEvent>? enumerator = null;

            // Enforce a first-substantive-output deadline independent of the adapters' idle deadline:
            // a model that keeps emitting reasoning/prompt progress without producing text or a tool call
            // must still be treated as slow/unresponsive and excluded.
            using var firstOutputTimeout = new CancellationTokenSource();
            if (configuration.TimeoutSeconds > 0)
            {
                firstOutputTimeout.CancelAfter(TimeSpan.FromSeconds(configuration.TimeoutSeconds));
            }

            using var attemptCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                firstOutputTimeout.Token);
            var attemptToken = attemptCancellation.Token;

            try
            {
                try
                {
                    enumerator = adapter
                        .StreamChatAsync(configuration, request, attemptToken)
                        .GetAsyncEnumerator(attemptToken);
                }
                catch (ProviderException providerFailure)
                {
                    if (PlanRetry(providerFailure) is { } delay)
                    {
                        retryDelay = delay;
                        retry = true;
                    }
                    else
                    {
                        throw;
                    }
                }
                catch (OperationCanceledException) when (IsFirstOutputTimeout(cancellationToken, firstOutputTimeout))
                {
                    throw FirstOutputTimeout(configuration);
                }

                if (!retry)
                {
                    var anyEvent = false;
                    while (true)
                    {
                        var moved = false;
                        ChatStreamEvent current = default!;
                        Exception? failure = null;
                        try
                        {
                            moved = await enumerator!.MoveNextAsync().ConfigureAwait(false);
                            if (moved)
                            {
                                current = enumerator.Current;
                            }
                        }
                        catch (ProviderException ex)
                        {
                            failure = ex;
                        }
                        catch (OperationCanceledException) when (IsFirstOutputTimeout(cancellationToken, firstOutputTimeout))
                        {
                            failure = FirstOutputTimeout(configuration);
                        }

                        if (failure is not null)
                        {
                            var providerFailure = (ProviderException)failure;
                            if (!anyEvent && PlanRetry(providerFailure) is { } delay)
                            {
                                retryDelay = delay;
                                retry = true;
                                break;
                            }

                            throw providerFailure;
                        }

                        if (!moved)
                        {
                            break;
                        }

                        cancellationToken.ThrowIfCancellationRequested();
                        // Reasoning, unfinished tool-call progress and prompt-processing progress are not substantive
                        // output: the stream may still fail and be retried/fallen back. Text, complete tool calls and
                        // completion block retry.
                        if (IsSubstantive(current))
                        {
                            anyEvent = true;
                            if (!firstOutputTimeout.IsCancellationRequested)
                            {
                                firstOutputTimeout.CancelAfter(Timeout.InfiniteTimeSpan);
                            }
                        }
                        if (current.Kind == ChatStreamEventKind.Completed)
                        {
                            _logger.LogInformation(
                                "Chat stream completed for {ProviderId}/{ModelId} after {DeltaCount} delta(s) and {ToolCallCount} tool call(s). Finish reason: {FinishReason}.",
                                configuration.Id,
                                request.ModelId,
                                deltaCount,
                                toolCallCount,
                                current.FinishReason ?? "(none)");
                            yield return current;
                            yield break;
                        }

                        if (current.Kind == ChatStreamEventKind.ToolCall)
                        {
                            toolCallCount++;
                        }
                        else if (current.Kind is not ChatStreamEventKind.ToolCallDelta and not ChatStreamEventKind.PromptProgress)
                        {
                            deltaCount++;
                        }

                        yield return current;
                    }
                }
            }
            finally
            {
                if (enumerator is not null)
                {
                    await enumerator.DisposeAsync().ConfigureAwait(false);
                }
            }

            if (retry)
            {
                await _delayAsync(retryDelay, cancellationToken).ConfigureAwait(false);
                continue;
            }

            // Defensive guarantee for the UI and agent loop: a successful stream always terminates with Completed.
            _logger.LogWarning(
                "Provider {ProviderId}/{ModelId} ended its stream without a Completed event; synthesizing one.",
                configuration.Id,
                request.ModelId);
            yield return ChatStreamEvent.Completed();
            yield break;
        }
    }

    /// <summary>
    /// True for stream events that mean real model output has begun and therefore rule out a retry or fallback.
    /// Reasoning, partial tool calls and prompt-processing progress may still be followed by a transient failure on
    /// the same request, so they do not count.
    /// </summary>
    private static bool IsSubstantive(ChatStreamEvent streamEvent) =>
        streamEvent.Kind is not ChatStreamEventKind.ReasoningDelta
            and not ChatStreamEventKind.ToolCallDelta
            and not ChatStreamEventKind.PromptProgress;

    private static bool ShouldRetry(ProviderException exception) =>
        !exception.IsZeroQuota
        && !exception.IsDailyQuota
        && !exception.IsTimeout
        && (exception.IsTransient || ProviderException.IsRetryableStatus(exception.StatusCode));

    private static ProviderException CreateCooldownFailure(
        string subject,
        string rateLimitDescription,
        ModelCooldown cooldown)
    {
        if (cooldown.Reason == ModelCooldownReason.Unresponsive)
        {
            return new ProviderException(
                $"{subject} is not responding (timed out before emitting output; temporarily skipped for {cooldown.Remaining.TotalSeconds:0}s).",
                isTransient: true)
            {
                IsTimeout = true,
            };
        }

        return new ProviderException(
            $"{subject} {rateLimitDescription} ({cooldown.Remaining.TotalSeconds:0}s cooldown remaining).",
            429,
            isTransient: true)
        {
            RetryAfter = cooldown.Remaining,
        };
    }

    private static bool IsFirstOutputTimeout(CancellationToken cancellationToken, CancellationTokenSource timeout) =>
        !cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested;

    private static ProviderException FirstOutputTimeout(ProviderConfiguration configuration) =>
        new($"{configuration.DisplayName} did not emit output within {configuration.TimeoutSeconds} seconds.",
            isTransient: true)
        {
            IsTimeout = true,
        };

    private void RecordFailureCooldown(string? providerId, string? modelId, ProviderException failure)
    {
        if (string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(modelId))
        {
            return;
        }

        TimeSpan? cooldown = null;
        var reason = ModelCooldownReason.RateLimit;
        if (failure.IsTimeout)
        {
            // Timed out before any substantive output: temporarily exclude this model so the next request
            // does not wait on the same slow/unresponsive endpoint again.
            cooldown = UnresponsiveModelCooldown;
            reason = ModelCooldownReason.Unresponsive;
        }
        else if (failure.IsZeroQuota)
        {
            cooldown = CapDuration(failure.RetryAfter ?? TimeSpan.FromHours(24), TimeSpan.FromHours(24));
        }
        else if (failure.IsDailyQuota)
        {
            cooldown = CapDuration(failure.RetryAfter ?? TimeSpan.FromHours(8), TimeSpan.FromHours(24));
        }
        else if (failure.StatusCode == 429)
        {
            cooldown = CapDuration(failure.RetryAfter ?? TimeSpan.FromSeconds(60), TimeSpan.FromHours(2));
        }
        else if (ModelCapabilityRules.IsPermanentModelFailure(failure.Message))
        {
            cooldown = TimeSpan.FromHours(24);
        }

        if (cooldown is { } duration)
        {
            _cooldownTracker.ReportCooldown(providerId, modelId, duration, reason);
        }
    }

    private static TimeSpan CapDuration(TimeSpan value, TimeSpan maximum) => value < maximum ? value : maximum;

    private static TimeSpan? ComputeRetryDelay(int failedAttempt, ProviderException failure)
    {
        if (failure.RetryAfter is { } serverDelay)
        {
            if (serverDelay > MaximumServerRetryDelay)
            {
                return null;
            }

            return (serverDelay > TimeSpan.Zero ? serverDelay : TimeSpan.Zero) + TimeSpan.FromMilliseconds(500);
        }

        if (failure.StatusCode == 429)
        {
            var exponential = RetryDelay(failedAttempt);
            return exponential > MinimumPerMinute429Delay ? exponential : MinimumPerMinute429Delay;
        }

        return RetryDelay(failedAttempt);
    }

    private static TimeSpan RetryDelay(int failedAttempt)
    {
        var milliseconds = Math.Min(
            MaximumRetryDelay.TotalMilliseconds,
            BaseRetryDelay.TotalMilliseconds * Math.Pow(2, Math.Max(0, failedAttempt - 1)));
        return TimeSpan.FromMilliseconds(milliseconds);
    }
}
