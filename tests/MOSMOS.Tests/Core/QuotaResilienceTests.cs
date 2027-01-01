using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using MOSMOS.Core.Abstractions;
using MOSMOS.Core.Agents;
using MOSMOS.Core.Exceptions;
using MOSMOS.Core.Services;
using MOSMOS.Core.Validation;
using MOSMOS.Models;
using MOSMOS.Tests.Tools;

namespace MOSMOS.Tests.Core;

public sealed class QuotaResilienceTests
{
    [Fact]
    public void RateLimitParser_ExtractsDailyQuotaAndRetryWindow_FromGemini429Body()
    {
        const string body = """
            {
              "error": {
                "code": 429,
                "message": "You exceeded your current quota, please check your plan and billing details. For more information on this error, head to: https://ai.google.dev/gemini-api/docs/rate-limits. To monitor your current usage, head to: https://ai.dev/rate-limit. \n* Quota exceeded for aiplatform.googleapis.com/generate_content_requests_per_model_per_day.\nPlease retry in 8h30m14.000490765s.",
                "status": "RESOURCE_EXHAUSTED",
                "details": [
                  {
                    "@type": "type.googleapis.com/google.rpc.QuotaFailure",
                    "violations": [
                      {
                        "quotaMetric": "generativelanguage.googleapis.com/generate_content_requests",
                        "quotaId": "GenerateContentRequestsPerDayPerProjectPerModel-FreeTier",
                        "quotaDimensions": { "location": "global", "model": "gemini-3-flash" },
                        "quotaValue": 20,
                        "quotaUnit": "1",
                        "description": "Generate content requests per day limit exceeded on Free Tier. Limit: 20. Model: gemini-3-flash"
                      }
                    ]
                  }
                ]
              }
            }
            """;

        var enriched = ProviderRateLimitParser.Enrich(new ProviderException("Gemini error", 429), body);

        Assert.True(enriched.IsDailyQuota);
        Assert.False(enriched.IsZeroQuota);
        Assert.NotNull(enriched.RetryAfter);
        Assert.Equal(8 * 3600 + 30 * 60 + 14, (int)enriched.RetryAfter!.Value.TotalSeconds);
    }

    [Fact]
    public void RateLimitParser_DetectsZeroLimitQuota_AndJsonRetryDelay()
    {
        const string body = """
            {"error":{"code":429,"message":"Quota exceeded for aiplatform.googleapis.com/generate_content_requests_per_model. limit: 0","status":"RESOURCE_EXHAUSTED","details":[{"@type":"type.googleapis.com/google.rpc.QuotaFailure","violations":[{"quotaId":"GenerateContentRequestsPerModelPerDay-FreeTier","quotaValue":0}]},{"@type":"type.googleapis.com/google.rpc.RetryInfo","retryDelay":"47.123s"}]}}
            """;

        var enriched = ProviderRateLimitParser.Enrich(new ProviderException("Gemini error", 429), body);

        Assert.True(enriched.IsZeroQuota);
        Assert.Equal(47.123, enriched.RetryAfter!.Value.TotalSeconds, precision: 3);
    }

    [Fact]
    public void RateLimitParser_PrefersPositiveRetryAfterHeader_OverBody()
    {
        var enriched = ProviderRateLimitParser.Enrich(
            new ProviderException("rate limited", 429),
            "Please retry in 50s.",
            headerRetryAfter: TimeSpan.FromSeconds(7));

        Assert.Equal(TimeSpan.FromSeconds(7), enriched.RetryAfter);
    }

    [Theory]
    [InlineData("gemini-2.5-flash-image-preview", false)]
    [InlineData("imagen-4.0-generate-001", false)]
    [InlineData("gemini-2.5-flash-preview-tts", false)]
    [InlineData("whisper-large-v3", false)]
    [InlineData("prompt-guard-2-86m", false)]
    [InlineData("deep-research-pro-preview-12-2025", false)]
    [InlineData("veo-3.1-generate-preview", false)]
    [InlineData("lyria-3-pro-preview", false)]
    [InlineData("gemini-3.5-flash-lite", true)]
    [InlineData("gemini-3.1-flash-lite", true)]
    [InlineData("gemini-flash-lite-latest", true)]
    public void CapabilityRules_ClassifyToolCapableChatModels(string modelId, bool expected)
    {
        Assert.Equal(expected, ModelCapabilityRules.IsToolCapableChatModel(modelId));
        Assert.Equal(expected, ModelCapabilityRules.IsToolCapableChatModel(modelId, declaredSupportsTools: null));
    }

    [Fact]
    public void CapabilityRules_RespectExplicitUnsupportedTools_AndPermanentFailureMessages()
    {
        Assert.False(ModelCapabilityRules.IsToolCapableChatModel("gemini-3.5-flash-lite", declaredSupportsTools: false));
        Assert.True(ModelCapabilityRules.IsPermanentModelFailure("Function calling (tool calling) is not supported for this model."));
        Assert.False(ModelCapabilityRules.IsPermanentModelFailure("RESOURCE_EXHAUSTED: rate limit exceeded"));
    }

    [Fact]
    public void ModelCooldownTracker_KeepsLongestCooldown_AndExpiresByClock()
    {
        var now = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        var tracker = new ModelCooldownTracker(() => now);

        tracker.ReportCooldown("google-gemini", "gemini-3-flash", TimeSpan.FromMinutes(10));
        tracker.ReportCooldown("google-gemini", "gemini-3-flash", TimeSpan.FromSeconds(5));

        Assert.Equal(TimeSpan.FromMinutes(10), tracker.GetRemaining("google-gemini", "gemini-3-flash"));
        Assert.Null(tracker.GetRemaining("google-gemini", "gemini-3.5-flash-lite"));

        now = now.AddMinutes(11);
        Assert.Null(tracker.GetRemaining("google-gemini", "gemini-3-flash"));
    }

    [Fact]
    public async Task DailyQuota429_IsNotRetriedOnSameModel_SwitchesToFallback_AndCoolsDownAcrossRequests()
    {
        var primaryAttempts = 0;
        var fallbackAttempts = 0;
        var cooldowns = new ModelCooldownTracker();
        var delays = new List<TimeSpan>();
        var provider = new FakeChatProvider
        {
            Kind = ProviderKind.Gemini,
            StreamHandler = (_, request, _) =>
            {
                if (request.ModelId == "gemini-3-flash-preview")
                {
                    primaryAttempts++;
                    return ThrowStream(new ProviderException(
                        "Gemini error: Generate content requests per day limit exceeded on Free Tier. Limit: 20.",
                        429,
                        isTransient: true)
                    {
                        IsDailyQuota = true,
                        RetryAfter = TimeSpan.FromHours(8),
                    });
                }

                fallbackAttempts++;
                return TestStreams.From(ChatStreamEvent.Delta("lite-ok"), ChatStreamEvent.Completed("stop"));
            },
        };
        var settings = WithProviderEnabled(AppSettingsDefaults.Create(), "google-gemini") with
        {
            RequestRetries = 5,
            FallbackProviderId = "google-gemini",
            FallbackModelId = "gemini-3.1-flash-lite",
        };
        var service = CreateService(settings, [provider], delays, cooldowns);

        var first = await StreamAssertions.CollectAsync(service.StreamAsync("google-gemini", GeminiRequest("gemini-3-flash-preview")));

        Assert.Equal(1, primaryAttempts);
        Assert.Equal(1, fallbackAttempts);
        Assert.Empty(delays);
        Assert.Contains(first, e => e.Kind == ChatStreamEventKind.ModelSwitched && e.ModelId == "gemini-3.1-flash-lite");
        Assert.Contains(first, e => e.TextDelta == "lite-ok");

        var second = await StreamAssertions.CollectAsync(service.StreamAsync("google-gemini", GeminiRequest("gemini-3-flash-preview")));

        Assert.Equal(1, primaryAttempts);
        Assert.Equal(2, fallbackAttempts);
        Assert.Contains(second, e => e.TextDelta == "lite-ok");
    }

    [Fact]
    public void ModelCooldownTracker_PreservesReasonAndLongerCooldown()
    {
        var now = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        var tracker = new ModelCooldownTracker(() => now);

        tracker.ReportCooldown("ollama-local", "slow-model", TimeSpan.FromMinutes(10), ModelCooldownReason.Unresponsive);
        var unresponsive = tracker.GetCooldown("ollama-local", "slow-model");
        Assert.NotNull(unresponsive);
        Assert.Equal(ModelCooldownReason.Unresponsive, unresponsive!.Reason);
        Assert.Equal(TimeSpan.FromMinutes(10), unresponsive.Remaining);

        tracker.ReportCooldown("ollama-local", "slow-model", TimeSpan.FromMinutes(2), ModelCooldownReason.RateLimit);
        Assert.Equal(ModelCooldownReason.Unresponsive, tracker.GetCooldown("ollama-local", "slow-model")!.Reason);
        Assert.Equal(TimeSpan.FromMinutes(10), tracker.GetRemaining("ollama-local", "slow-model"));

        tracker.ReportCooldown("ollama-local", "slow-model", TimeSpan.FromMinutes(15), ModelCooldownReason.RateLimit);
        Assert.Equal(ModelCooldownReason.RateLimit, tracker.GetCooldown("ollama-local", "slow-model")!.Reason);
        Assert.Equal(TimeSpan.FromMinutes(15), tracker.GetRemaining("ollama-local", "slow-model"));
    }

    [Fact]
    public async Task TimeoutBeforeOutput_IsNotRetried_SwitchesToFallback_AndExcludesModelDuringCooldown()
    {
        var primaryAttempts = 0;
        var fallbackAttempts = 0;
        var delays = new List<TimeSpan>();
        var cooldowns = new ModelCooldownTracker();
        var provider = new FakeChatProvider
        {
            Kind = ProviderKind.Gemini,
            StreamHandler = (_, request, _) =>
            {
                if (request.ModelId == "gemini-3-flash-preview")
                {
                    primaryAttempts++;
                    return ThrowStream(new ProviderException("timed out waiting for first token", isTransient: true)
                    {
                        IsTimeout = true,
                    });
                }

                fallbackAttempts++;
                return TestStreams.From(ChatStreamEvent.Delta("lite-ok"), ChatStreamEvent.Completed("stop"));
            },
        };
        var settings = WithProviderEnabled(AppSettingsDefaults.Create(), "google-gemini") with
        {
            RequestRetries = 5,
            FallbackProviderId = "google-gemini",
            FallbackModelId = "gemini-3.1-flash-lite",
        };
        var service = CreateService(settings, [provider], delays, cooldowns);

        var first = await StreamAssertions.CollectAsync(service.StreamAsync("google-gemini", GeminiRequest("gemini-3-flash-preview")));

        Assert.Equal(1, primaryAttempts);
        Assert.Equal(1, fallbackAttempts);
        Assert.Empty(delays);
        Assert.Contains(first, e => e.Kind == ChatStreamEventKind.ModelSwitched && e.ModelId == "gemini-3.1-flash-lite");
        Assert.Contains(first, e => e.TextDelta == "lite-ok");
        var cooldown = cooldowns.GetCooldown("google-gemini", "gemini-3-flash-preview");
        Assert.NotNull(cooldown);
        Assert.Equal(ModelCooldownReason.Unresponsive, cooldown!.Reason);
        Assert.True(cooldown.Remaining > TimeSpan.FromMinutes(9));

        var second = await StreamAssertions.CollectAsync(service.StreamAsync("google-gemini", GeminiRequest("gemini-3-flash-preview")));

        Assert.Equal(1, primaryAttempts);
        Assert.Equal(2, fallbackAttempts);
        Assert.Contains(second, e => e.TextDelta == "lite-ok");
    }

    [Fact]
    public async Task UnresponsiveCooldown_AutoSwitchesToFallback_WithoutCallingCooledModel()
    {
        using var workspace = new TempDirectory();
        var cooldowns = new ModelCooldownTracker();
        cooldowns.ReportCooldown("ollama-local", "slow-model", TimeSpan.FromMinutes(10), ModelCooldownReason.Unresponsive);
        var delays = new List<TimeSpan>();
        var provider = new FakeChatProvider
        {
            Kind = ProviderKind.Ollama,
            StreamHandler = (_, request, _) =>
            {
                if (request.ModelId == "slow-model")
                {
                    return ThrowStream(new ProviderException("unexpected call to cooled-down model"));
                }

                return TestStreams.From(ChatStreamEvent.Delta("fast-ok"), ChatStreamEvent.Completed("stop"));
            },
        };
        var settings = AppSettingsDefaults.Create() with
        {
            RequestRetries = 0,
            FallbackProviderId = "ollama-local",
            FallbackModelId = "fast-model",
        };
        var service = CreateService(settings, [provider], delays, cooldowns);

        var events = await StreamAssertions.CollectAsync(service.StreamAsync("ollama-local", new ChatRequest
        {
            ModelId = "slow-model",
            Messages = [new ChatMessage(ChatRole.User, "Hi")],
        }));

        Assert.Contains(events, e => e.Kind == ChatStreamEventKind.ModelSwitched && e.ModelId == "fast-model");
        Assert.Contains(events, e => e.TextDelta == "fast-ok");
    }

    [Fact]
    public async Task ReasoningOnlyStream_TimesOutAtFirstOutputDeadline_AndMarksModelUnresponsive()
    {
        var delays = new List<TimeSpan>();
        var cooldowns = new ModelCooldownTracker();
        var attempts = 0;
        var provider = new FakeChatProvider
        {
            Kind = ProviderKind.Gemini,
            StreamHandler = (_, _, token) =>
            {
                attempts++;
                return ReasoningThenHangAsync(token);
            },
        };
        var defaults = WithProviderEnabled(AppSettingsDefaults.Create(), "google-gemini");
        var settings = defaults with
        {
            RequestRetries = 2,
            Providers = defaults.Providers
                .Select(provider => string.Equals(provider.Id, "google-gemini", StringComparison.OrdinalIgnoreCase)
                    ? provider with { TimeoutSeconds = 1 }
                    : provider)
                .ToList(),
        };
        var service = CreateService(settings, [provider], delays, cooldowns);

        var exception = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAssertions.CollectAsync(service.StreamAsync("google-gemini", GeminiRequest("gemini-3-flash-preview"))));

        Assert.True(exception.IsTimeout);
        Assert.Empty(delays);
        Assert.Equal(1, attempts);
        var cooldown = cooldowns.GetCooldown("google-gemini", "gemini-3-flash-preview");
        Assert.NotNull(cooldown);
        Assert.Equal(ModelCooldownReason.Unresponsive, cooldown!.Reason);
    }

    private static async IAsyncEnumerable<ChatStreamEvent> ReasoningThenHangAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        yield return ChatStreamEvent.Reasoning("still thinking");
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
    }

    [Fact]
    public async Task PerMinute429_WithoutRetryAfter_WaitsAtLeastFifteenSeconds_BeforeRetrying()
    {
        var attempts = 0;
        var delays = new List<TimeSpan>();
        var provider = new FakeChatProvider
        {
            Kind = ProviderKind.Gemini,
            StreamHandler = (_, _, _) =>
            {
                attempts++;
                return attempts == 1
                    ? ThrowStream(new ProviderException("429 RESOURCE_EXHAUSTED: per-minute tokens exceeded", 429, isTransient: true))
                    : TestStreams.From(ChatStreamEvent.Delta("ok"), ChatStreamEvent.Completed("stop"));
            },
        };
        var settings = WithProviderEnabled(AppSettingsDefaults.Create(), "google-gemini") with { RequestRetries = 2 };
        var service = CreateService(settings, [provider], delays);

        var events = await StreamAssertions.CollectAsync(service.StreamAsync("google-gemini", GeminiRequest("gemini-3.5-flash-lite")));

        Assert.Equal(2, attempts);
        Assert.Equal(new[] { TimeSpan.FromSeconds(15) }, delays);
        Assert.Contains(events, e => e.TextDelta == "ok");
    }

    [Fact]
    public async Task PerMinute429_WithServerRetryAfter_HonorsServerDelayPlusSmallBuffer()
    {
        var attempts = 0;
        var delays = new List<TimeSpan>();
        var provider = new FakeChatProvider
        {
            Kind = ProviderKind.Gemini,
            StreamHandler = (_, _, _) =>
            {
                attempts++;
                return attempts == 1
                    ? ThrowStream(new ProviderException("429 RESOURCE_EXHAUSTED", 429, isTransient: true)
                    {
                        RetryAfter = TimeSpan.FromSeconds(8),
                    })
                    : TestStreams.From(ChatStreamEvent.Delta("ok"), ChatStreamEvent.Completed("stop"));
            },
        };
        var settings = WithProviderEnabled(AppSettingsDefaults.Create(), "google-gemini") with { RequestRetries = 2 };
        var service = CreateService(settings, [provider], delays);

        await StreamAssertions.CollectAsync(service.StreamAsync("google-gemini", GeminiRequest("gemini-3.5-flash-lite")));

        Assert.Equal(2, attempts);
        Assert.Equal(new[] { TimeSpan.FromSeconds(8.5) }, delays);
    }

    [Fact]
    public async Task ZeroLimitQuota429_IsNotRetried_WhenNoFallbackAvailable()
    {
        var attempts = 0;
        var delays = new List<TimeSpan>();
        var provider = new FakeChatProvider
        {
            Kind = ProviderKind.Gemini,
            StreamHandler = (_, _, _) =>
            {
                attempts++;
                return ThrowStream(new ProviderException("limit: 0 quota exceeded", 429, isTransient: true)
                {
                    IsZeroQuota = true,
                    IsDailyQuota = true,
                });
            },
        };
        var settings = WithProviderEnabled(AppSettingsDefaults.Create(), "google-gemini") with { RequestRetries = 5 };
        var service = CreateService(settings, [provider], delays);

        await Assert.ThrowsAsync<ProviderException>(async () =>
            await StreamAssertions.CollectAsync(service.StreamAsync("google-gemini", GeminiRequest("gemini-image-only"))));

        Assert.Equal(1, attempts);
        Assert.Empty(delays);
    }

    [Fact]
    public async Task NonChatFallbacks_AreSkippedWithoutNetworkCalls_WhenToolsArePresent()
    {
        var attemptedModels = new List<string>();
        var delays = new List<TimeSpan>();
        var provider = new FakeChatProvider
        {
            Kind = ProviderKind.Gemini,
            StreamHandler = (_, request, _) =>
            {
                attemptedModels.Add(request.ModelId);
                if (request.ModelId == "gemini-3-flash-preview")
                {
                    return ThrowStream(new ProviderException("server overloaded", 503, isTransient: true));
                }

                return TestStreams.From(ChatStreamEvent.Delta("chat-fallback-ok"), ChatStreamEvent.Completed("stop"));
            },
        };
        var settings = WithProviderEnabled(AppSettingsDefaults.Create(), "google-gemini") with { RequestRetries = 0 };
        var service = CreateService(settings, [provider], delays);
        var request = GeminiRequest("gemini-3-flash-preview") with
        {
            Tools = [new ToolDefinition { Name = "read_file", Description = "Read a file", ParametersSchemaJson = "{\"type\":\"object\"}" }],
            FallbackModels =
            [
                new ModelDescriptor("google-gemini", "Google Gemini", "gemini-2.5-flash-image-preview", "Image"),
                new ModelDescriptor("google-gemini", "Google Gemini", "gemini-2.5-flash-preview-tts", "TTS"),
                new ModelDescriptor("google-gemini", "Google Gemini", "gemini-3.1-flash-lite", "Lite") { SupportsTools = true },
            ],
        };

        var events = await StreamAssertions.CollectAsync(service.StreamAsync("google-gemini", request));

        Assert.Equal(new[] { "gemini-3-flash-preview", "gemini-3.1-flash-lite" }, attemptedModels);
        Assert.Contains(events, e => e.TextDelta == "chat-fallback-ok");
    }

    [Fact]
    public async Task AgentLoop_WithoutFixedIterationLimit_KeepsRetryingThroughRepeatedQuotaFailures()
    {
        using var workspace = new TempDirectory();
        var chat = new ScriptedChatService();
        for (var index = 0; index < 8; index++)
        {
            chat.Enqueue((_, _) => ThrowStream(new ProviderException("RESOURCE_EXHAUSTED: daily quota exceeded", 429, isTransient: true)
            {
                IsDailyQuota = true,
                RetryAfter = TimeSpan.FromSeconds(2),
            }));
        }

        chat.Enqueue(AgentScripts.Reply("The answer is 42."));
        var delays = new List<TimeSpan>();
        var events = new List<AgentEvent>();
        var loop = new AgentExecutionLoop(
            chat,
            ToolFrameworkTests.CreateRegistry(),
            new DefaultAgentPlanner(),
            NullLogger<AgentExecutionLoop>.Instance,
            delayAsync: (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });
        var agent = new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance);

        var result = await agent.RunAsync(
            new AgentTask
            {
                TaskId = "task-1",
                UserRequest = "Keep going until you can answer.",
                ProviderId = "google-gemini",
                ModelId = "gemini-3-flash-preview",
            },
            new AgentExecutionContext
            {
                TaskId = "task-1",
                WorkspaceRoot = workspace.Path,
                MaxIterations = 0,
                GeneralChat = true,
                CompactionModelSummaries = false,
            },
            new InlineProgress(events));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("The answer is 42.", result.FinalResponse);
        Assert.Equal(9, chat.Requests.Count);
        Assert.Equal(8, delays.Count);
        Assert.All(delays, d => Assert.Equal(TimeSpan.FromSeconds(3), d));
        Assert.Contains(events, e => e.Kind == AgentEventKind.ContinuationRequested && e.Text != null && e.Text.Contains("retrying automatically", StringComparison.Ordinal));
        Assert.DoesNotContain(events, e => e.Text != null && e.Text.Contains("of 0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AgentLoop_RetriesUpstream429WithBackoff_InsteadOfStopping()
    {
        using var workspace = new TempDirectory();
        var chat = new ScriptedChatService();
        for (var index = 0; index < 3; index++)
        {
            chat.Enqueue((_, _) => ThrowStream(new ProviderException(
                "OpenAI-compatible endpoint returned HTTP 429 Too Many Requests: model is temporarily rate-limited upstream.",
                429,
                isTransient: true)));
        }

        chat.Enqueue(AgentScripts.Reply("Recovered after waiting."));
        var delays = new List<TimeSpan>();
        var events = new List<AgentEvent>();
        var loop = new AgentExecutionLoop(
            chat,
            ToolFrameworkTests.CreateRegistry(),
            new DefaultAgentPlanner(),
            NullLogger<AgentExecutionLoop>.Instance,
            delayAsync: (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });
        var agent = new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance);

        var result = await agent.RunAsync(
            new AgentTask { TaskId = "task-1", UserRequest = "hi", ProviderId = "openrouter", ModelId = "google/gemma-4-31b-it:free" },
            new AgentExecutionContext
            {
                TaskId = "task-1",
                WorkspaceRoot = workspace.Path,
                MaxIterations = 0,
                GeneralChat = true,
                CompactionModelSummaries = false,
            },
            new InlineProgress(events));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("Recovered after waiting.", result.FinalResponse);
        Assert.Equal(4, chat.Requests.Count);
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)], delays);
        Assert.Contains(events, e => e.Kind == AgentEventKind.ContinuationRequested && e.Text != null && e.Text.Contains("retrying automatically", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AgentLoop_ContinuesAfterPartialStreamIsInterrupted_KeepingPartialText()
    {
        using var workspace = new TempDirectory();
        var chat = new ScriptedChatService();
        chat.Enqueue((_, _) => PartialThenFailAsync("Partial answer. ", new ProviderException("stream interrupted", isTransient: true)));
        chat.Enqueue(AgentScripts.Reply("Continued and finished."));
        var delays = new List<TimeSpan>();
        var events = new List<AgentEvent>();
        var loop = new AgentExecutionLoop(
            chat,
            ToolFrameworkTests.CreateRegistry(),
            new DefaultAgentPlanner(),
            NullLogger<AgentExecutionLoop>.Instance,
            delayAsync: (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });
        var agent = new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance);

        var result = await agent.RunAsync(
            new AgentTask { TaskId = "task-1", UserRequest = "Write an answer.", ProviderId = "openrouter", ModelId = "model-a" },
            new AgentExecutionContext
            {
                TaskId = "task-1",
                WorkspaceRoot = workspace.Path,
                MaxIterations = 0,
                GeneralChat = true,
                CompactionModelSummaries = false,
            },
            new InlineProgress(events));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("Continued and finished.", result.FinalResponse);
        Assert.Equal(2, chat.Requests.Count);
        Assert.Contains(chat.Requests[1].Messages, message => message.Role == ChatRole.Assistant && message.Content == "Partial answer. ");
        Assert.Single(delays);
        Assert.Contains(events, e => e.Kind == AgentEventKind.ContinuationRequested && e.Text != null && e.Text.Contains("interrupted", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AgentLoop_QuotaRetryWait_DoesNotConsumeUnlimitedSafetyTimeout()
    {
        using var workspace = new TempDirectory();
        var chat = new ScriptedChatService();
        chat.Enqueue((_, _) => ThrowStream(new ProviderException(
            "temporarily rate-limited upstream",
            429,
            isTransient: true)));
        chat.Enqueue(AgentScripts.Reply("ok"));
        var loop = new AgentExecutionLoop(
            chat,
            ToolFrameworkTests.CreateRegistry(),
            new DefaultAgentPlanner(),
            NullLogger<AgentExecutionLoop>.Instance,
            delayAsync: async (_, cancellationToken) => await Task.Delay(300, cancellationToken),
            unlimitedIterationsSafetyTimeout: TimeSpan.FromMilliseconds(150));
        var agent = new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance);

        var result = await agent.RunAsync(
            new AgentTask { TaskId = "task-1", UserRequest = "hi", ProviderId = "openrouter", ModelId = "model-a" },
            new AgentExecutionContext
            {
                TaskId = "task-1",
                WorkspaceRoot = workspace.Path,
                MaxIterations = 0,
                GeneralChat = true,
                CompactionModelSummaries = false,
            },
            new InlineProgress([])).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("ok", result.FinalResponse);
    }

    [Fact]
    public async Task AgentLoop_RepeatedEmptyResponses_SwitchToFallbackModelAndKeepCleanHistory()
    {
        using var workspace = new TempDirectory();
        var chat = new ScriptedChatService();
        for (var index = 0; index < 3; index++)
        {
            chat.Enqueue(AgentScripts.Reply(string.Empty));
        }

        chat.Enqueue(AgentScripts.Reply("Recovered on the fallback model."));
        var events = new List<AgentEvent>();
        var loop = new AgentExecutionLoop(
            chat,
            ToolFrameworkTests.CreateRegistry(),
            new DefaultAgentPlanner(),
            NullLogger<AgentExecutionLoop>.Instance);
        var agent = new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance);

        var result = await agent.RunAsync(
            new AgentTask { TaskId = "task-1", UserRequest = "hi", ProviderId = "google-gemini", ModelId = "empty-model" },
            new AgentExecutionContext
            {
                TaskId = "task-1",
                WorkspaceRoot = workspace.Path,
                MaxIterations = 0,
                GeneralChat = true,
                CompactionModelSummaries = false,
                FallbackModels =
                [
                    new ModelDescriptor("google-gemini", "Google Gemini", "working-model", "Working Model"),
                ],
            },
            new InlineProgress(events));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("Recovered on the fallback model.", result.FinalResponse);
        Assert.Equal(
            ["empty-model", "empty-model", "empty-model", "working-model"],
            chat.Requests.Select(request => request.ModelId).ToArray());
        var switched = Assert.Single(events, item => item.Kind == AgentEventKind.ModelSwitched);
        Assert.Equal("working-model", switched.ModelId);
        Assert.Contains("repeated empty responses", switched.Text!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            chat.Requests[^1].Messages,
            message => message.Role == ChatRole.Assistant && string.IsNullOrWhiteSpace(message.Content));
    }

    [Fact]
    public async Task AgentLoop_RepeatedEmptyResponses_KeepOnlyOneContinuationPromptInHistory()
    {
        using var workspace = new TempDirectory();
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply(string.Empty));
        chat.Enqueue(AgentScripts.Reply(string.Empty));
        chat.Enqueue(AgentScripts.Reply("Recovered after retries."));
        var loop = new AgentExecutionLoop(
            chat,
            ToolFrameworkTests.CreateRegistry(),
            new DefaultAgentPlanner(),
            NullLogger<AgentExecutionLoop>.Instance);
        var agent = new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance);

        var result = await agent.RunAsync(
            new AgentTask { TaskId = "task-1", UserRequest = "hi", ProviderId = "google-gemini", ModelId = "empty-model" },
            new AgentExecutionContext
            {
                TaskId = "task-1",
                WorkspaceRoot = workspace.Path,
                MaxIterations = 0,
                GeneralChat = true,
                CompactionModelSummaries = false,
            },
            new InlineProgress([]));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("Recovered after retries.", result.FinalResponse);
        Assert.Equal(3, chat.Requests.Count);
        var userPrompts = chat.Requests[^1].Messages
            .Where(message => message.Role == ChatRole.User)
            .Select(message => message.Content)
            .ToArray();
        Assert.Equal(2, userPrompts.Length);
        Assert.Equal("hi", userPrompts[0]);
        Assert.Contains("previous turn produced no text", userPrompts[1], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AgentLoop_EchoedContinuationPrompt_IsDiscardedAndNotAcceptedAsAnswer()
    {
        using var workspace = new TempDirectory();
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply(string.Empty));
        chat.Enqueue((request, _) =>
        {
            var prompt = request.Messages.Last(message => message.Role == ChatRole.User).Content;
            var echo = string.Concat(Enumerable.Repeat(prompt, 3));
            return AgentScripts.Reply(echo)(request, CancellationToken.None);
        });
        chat.Enqueue(AgentScripts.Reply("Actual answer."));
        var loop = new AgentExecutionLoop(
            chat,
            ToolFrameworkTests.CreateRegistry(),
            new DefaultAgentPlanner(),
            NullLogger<AgentExecutionLoop>.Instance);
        var agent = new AgentOrchestrator(loop, NullLogger<AgentOrchestrator>.Instance);

        var result = await agent.RunAsync(
            new AgentTask { TaskId = "task-1", UserRequest = "hi", ProviderId = "google-gemini", ModelId = "echo-model" },
            new AgentExecutionContext
            {
                TaskId = "task-1",
                WorkspaceRoot = workspace.Path,
                MaxIterations = 0,
                GeneralChat = true,
                CompactionModelSummaries = false,
            },
            new InlineProgress([]));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("Actual answer.", result.FinalResponse);
        Assert.Equal(3, chat.Requests.Count);
        var finalMessages = chat.Requests[^1].Messages;
        Assert.DoesNotContain(
            finalMessages,
            message => message.Role == ChatRole.Assistant
                && message.Content.Contains("previous turn produced no text", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, finalMessages.Count(message => message.Role == ChatRole.User));
    }

    private static async IAsyncEnumerable<ChatStreamEvent> PartialThenFailAsync(
        string partialText,
        ProviderException failure,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        yield return ChatStreamEvent.Delta(partialText);
        throw failure;
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(25, true)]
    [InlineData(-1, false)]
    [InlineData(10001, false)]
    public async Task Orchestrator_ValidatesUnlimitedOrBoundedIterations(int maxIterations, bool expectedAccepted)
    {
        using var workspace = new TempDirectory();
        var chat = new ScriptedChatService();
        chat.Enqueue(AgentScripts.Reply("The answer is 42."));
        var agent = new AgentOrchestrator(
            new AgentExecutionLoop(
                chat,
                ToolFrameworkTests.CreateRegistry(),
                new DefaultAgentPlanner(),
                NullLogger<AgentExecutionLoop>.Instance),
            NullLogger<AgentOrchestrator>.Instance);

        var result = await agent.RunAsync(
            new AgentTask { TaskId = "task-1", UserRequest = "Answer.", ProviderId = "google-gemini", ModelId = "m" },
            new AgentExecutionContext
            {
                TaskId = "task-1",
                WorkspaceRoot = workspace.Path,
                MaxIterations = maxIterations,
                GeneralChat = true,
                CompactionModelSummaries = false,
            },
            new InlineProgress([]));

        Assert.Equal(expectedAccepted, result.Succeeded);
    }

    private static AppSettings WithProviderEnabled(AppSettings settings, string providerId) => settings with
    {
        Providers = settings.Providers
            .Select(provider => string.Equals(provider.Id, providerId, StringComparison.OrdinalIgnoreCase)
                ? provider with { IsEnabled = true }
                : provider)
            .ToList(),
    };

    private static ChatService CreateService(
        AppSettings settings,
        IEnumerable<FakeChatProvider> providers,
        List<TimeSpan> delays,
        IModelCooldownTracker? cooldowns = null) =>
        new(
            new FakeSettingsService(settings),
            new ChatProviderRegistry(providers.Cast<IChatProvider>()),
            NullLogger<ChatService>.Instance,
            null,
            (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            },
            cooldowns);

    private static ChatRequest GeminiRequest(string modelId) => new()
    {
        ModelId = modelId,
        Messages = [new ChatMessage(ChatRole.User, "Hi")],
    };

    private static async IAsyncEnumerable<ChatStreamEvent> ThrowStream(
        ProviderException exception,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        throw exception;
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    private sealed class InlineProgress(List<AgentEvent> events) : IProgress<AgentEvent>
    {
        public void Report(AgentEvent value)
        {
            lock (events)
            {
                events.Add(value);
            }
        }
    }
}
