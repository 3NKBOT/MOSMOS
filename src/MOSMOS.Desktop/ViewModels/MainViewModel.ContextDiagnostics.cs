using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using MOSMOS.Context;
using MOSMOS.Core.Abstractions;
using MOSMOS.Core.Agents;
using MOSMOS.Core.Catalog;
using MOSMOS.Core.Localization;
using MOSMOS.Core.Commands;
using MOSMOS.Core.Services;
using MOSMOS.Core.Skills;
using MOSMOS.Core.Text;
using MOSMOS.Infrastructure.Configuration;
using MOSMOS.Models;
using MOSMOS.Tools;
using MOSMOS.Tools.Changes;
using MOSMOS.Tools.Editing;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace MOSMOS.Desktop.ViewModels;

/// <summary>
/// Manual context compaction, lifecycle hooks and post-edit diagnostics for the main window.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private void ResetCompactedHistory()
    {
        _compactedSummary = null;
        _compactedAnchorMessage = null;
    }

    private List<(ChatMessage Message, ChatMessageViewModel? Source)> CollectModelHistoryEntries()
    {
        var entries = new List<(ChatMessage Message, ChatMessageViewModel? Source)>();
        var skipUntil = -1;
        if (_compactedSummary is not null)
        {
            var anchorIndex = _compactedAnchorMessage is null ? -1 : Messages.IndexOf(_compactedAnchorMessage);
            if (anchorIndex < 0)
            {
                ResetCompactedHistory();
            }
            else
            {
                skipUntil = anchorIndex;
                entries.Add((_compactedSummary, null));
            }
        }

        for (var index = skipUntil + 1; index < Messages.Count; index++)
        {
            var message = Messages[index];
            if (message.IsStreaming)
            {
                continue;
            }

            if (message.IsUser)
            {
                entries.Add((new ChatMessage(ChatRole.User, message.ContextContent ?? message.Content)
                {
                    Images = message.Images.Count > 0 ? message.Images : null,
                }, message));
                continue;
            }

            var content = message.IsError
                ? "The previous response was interrupted or unsuccessful."
                : message.Content;
            if (!string.IsNullOrWhiteSpace(message.WorkSummary))
                content += "\n\nRecorded tool activity from this turn:\n" + message.WorkSummary;

            if (!string.IsNullOrWhiteSpace(content))
                entries.Add((new ChatMessage(ChatRole.Assistant, content), message));
        }

        return entries;
    }

    private void RebuildModelHistory()
    {
        _history.Clear();
        foreach (var entry in CollectModelHistoryEntries())
        {
            _history.Add(entry.Message);
        }
    }

    private async Task CompactConversationAsync(string focusArgument)
    {
        if (_isCompactingConversation)
        {
            return;
        }

        var entries = CollectModelHistoryEntries();
        _history.Clear();
        foreach (var entry in entries)
        {
            _history.Add(entry.Message);
        }

        const int keepTail = 2;
        if (_history.Count <= keepTail)
        {
            NotifySlash("There is not enough conversation to compact yet.", isError: true);
            return;
        }

        var settings = _settingsService.Current;
        var focus = string.IsNullOrWhiteSpace(focusArgument) ? null : UnquoteSlashArgument(focusArgument);
        _isCompactingConversation = true;
        try
        {
            var options = new CompactionOptions
            {
                Focus = string.IsNullOrWhiteSpace(focus) ? null : focus,
                ModelSummary = settings.CompactionModelSummaries,
                KeepTailMessages = keepTail,
            };
            var result = await ContextCompactor.CompactHistoryAsync(
                _history.ToArray(),
                ResolveContextCapacity(SelectedModel),
                tools: null,
                options,
                BuildManualCompactionSummarizer(),
                CancellationToken.None);
            if (!result.Compacted || result.SummaryMessage is null)
            {
                NotifySlash("The conversation was not compacted.", isError: true);
                return;
            }

            var removed = Math.Clamp(result.RemovedMessages, 0, entries.Count);
            var newAnchor = _compactedAnchorMessage;
            for (var index = removed - 1; index >= 0; index--)
            {
                if (entries[index].Source is { } source)
                {
                    newAnchor = source;
                    break;
                }
            }

            _compactedSummary = result.SummaryMessage;
            _compactedAnchorMessage = newAnchor;
            RebuildModelHistory();
            var note = $"Conversation compacted ({result.BeforeTokens:N0} → {result.AfterTokens:N0} estimated tokens; {result.RemovedMessages} earlier message(s) summarized{(result.UsedModelSummary ? " by the model" : string.Empty)}). Older details are compressed, so quality may degrade for very old details; re-read files or re-run tools if something seems missing.";
            ContextCompactionNote = note;
            NotifySlash(note, isError: false);
            _logger.LogInformation(
                "Manual conversation compaction reduced estimated history from {Before} to {After} tokens and removed {Removed} message(s).",
                result.BeforeTokens,
                result.AfterTokens,
                result.RemovedMessages);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Manual conversation compaction failed.");
            NotifySlash($"Conversation compaction failed: {ex.Message}", isError: true);
        }
        finally
        {
            _isCompactingConversation = false;
        }
    }

    private Func<string, CancellationToken, Task<string?>>? BuildManualCompactionSummarizer()
    {
        if (_chatService is null)
        {
            return null;
        }

        var settings = _settingsService.Current;
        string? providerId;
        string? modelId;
        if (!string.IsNullOrWhiteSpace(settings.UtilityProviderId) && !string.IsNullOrWhiteSpace(settings.UtilityModelId))
        {
            providerId = settings.UtilityProviderId;
            modelId = settings.UtilityModelId;
        }
        else if (SelectedModel is { } selected)
        {
            providerId = selected.ProviderId;
            modelId = selected.ModelId;
        }
        else
        {
            return null;
        }

        var chat = _chatService;
        return async (prompt, cancellationToken) =>
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                var request = new ChatRequest
                {
                    ModelId = modelId,
                    Temperature = 0,
                    Messages =
                    [
                        new ChatMessage(ChatRole.System, ContextCompactor.SummarizationSystemPrompt),
                        new ChatMessage(ChatRole.User, prompt),
                    ],
                };
                var builder = new StringBuilder();
                await foreach (var streamEvent in chat
                    .StreamAsync(providerId, request, timeoutCts.Token)
                    .WithCancellation(timeoutCts.Token)
                    .ConfigureAwait(false))
                {
                    if (streamEvent.Kind == ChatStreamEventKind.TextDelta && !string.IsNullOrEmpty(streamEvent.TextDelta))
                    {
                        builder.Append(streamEvent.TextDelta);
                    }
                }

                var text = builder.ToString().Trim();
                return text.Length > 0 ? text : null;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning("Compaction summary request timed out after 60 seconds; using the extractive summary.");
                return null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Compaction summary request failed; using the extractive summary.");
                return null;
            }
        };
    }

    private AgentHookRunner? LoadHooks(string workspace, bool generalChat)
    {
        try
        {
            var userHooksPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".mosmos", "hooks.json");
            var configuration = AgentHookLoader.LoadFromWorkspace(
                generalChat ? null : workspace,
                userHooksPath,
                warning => _logger.LogWarning("Hook configuration: {Warning}", warning));
            return configuration.Hooks.Count == 0
                ? null
                : new AgentHookRunner(configuration, warning => _logger.LogWarning("Hook: {Warning}", warning));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not load lifecycle hooks.");
            return null;
        }
    }

    private async Task<string?> GetPostEditDiagnosticsAsync(string relativePath, CancellationToken cancellationToken)
    {
        if (_codeIntelligence is null || string.IsNullOrWhiteSpace(_workspacePath) || string.IsNullOrWhiteSpace(relativePath))
        {
            return null;
        }

        var workspace = _workspacePath!;
        var normalized = relativePath.Replace('\\', '/').TrimStart('.', '/');
        if (!normalized.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(Path.IsPathRooted(relativePath) ? relativePath : Path.Combine(workspace, relativePath));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }

            var workspaceFull = Path.GetFullPath(workspace);
            if (!fullPath.StartsWith(workspaceFull.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var indexedPath = Path.GetRelativePath(workspaceFull, fullPath).Replace('\\', '/');
            await _codeIndex.IndexWorkspaceAsync(workspace, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var diagnostics = _codeIntelligence
                .GetDiagnostics(workspace, indexedPath, limit: 40)
                .Where(diagnostic => string.Equals(diagnostic.Severity, "Error", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(diagnostic.Severity, "Warning", StringComparison.OrdinalIgnoreCase))
                .Take(12)
                .ToList();
            if (diagnostics.Count == 0)
            {
                return null;
            }

            var builder = new StringBuilder();
            builder.Append(indexedPath).AppendLine(": post-edit C# diagnostics:");
            foreach (var diagnostic in diagnostics)
            {
                builder.Append(diagnostic.Path).Append('(').Append(diagnostic.Line).Append(',')
                    .Append(diagnostic.Column).Append(") [").Append(diagnostic.Severity).Append("] ")
                    .Append(diagnostic.Id).Append(": ").AppendLine(diagnostic.Message);
            }

            var text = builder.ToString().TrimEnd();
            return text.Length <= 2000 ? text : text[..2000] + "\n[diagnostics truncated]";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Post-edit C# diagnostics failed for {Path}.", relativePath);
            return null;
        }
    }
    internal static string? SummarizeWork(IReadOnlyList<ToolInvocationRecord> invocations)
    {
        if (invocations.Count == 0)
        {
            return null;
        }

        const int maxEntries = 24;
        var lines = new List<string>();
        if (invocations.Count > maxEntries)
        {
            lines.Add($"Earlier tool calls omitted ({invocations.Count - maxEntries}).");
        }

        foreach (var invocation in invocations.TakeLast(maxEntries))
        {
            string? target = null;
            try
            {
                using var arguments = JsonDocument.Parse(invocation.ArgumentsJson);
                if (arguments.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var key in new[] { "path", "filePath", "file_path", "directory" })
                    {
                        if (arguments.RootElement.TryGetProperty(key, out var value) &&
                            value.ValueKind == JsonValueKind.String)
                        {
                            target = value.GetString();
                            break;
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // A rejected call can contain malformed arguments.
            }

            target = target?.Replace('\r', ' ').Replace('\n', ' ');
            if (target?.Length > 200) target = target[..200] + "…";
            var outcome = invocation.Result.Success ? "completed" : "failed";
            lines.Add($"- {invocation.ToolName}{(string.IsNullOrWhiteSpace(target) ? "" : " " + target)} ({outcome})");
        }

        return string.Join("\n", lines);
    }
}
