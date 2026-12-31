using System.Text;
using System.Text.Json;
using MOSMOS.Memory;
using MOSMOS.Models;
using Microsoft.Extensions.Logging;

namespace MOSMOS.Context;

public sealed record PlanStep(string Text, string Status);
public sealed record ProjectTaskPlan(string Goal, string State, IReadOnlyList<PlanStep> Steps);
public sealed record SavedProjectPlan(string SessionId, ProjectTaskPlan Plan, DateTimeOffset UpdatedAtUtc);

public sealed record ProjectContextOptions
{
    public const int DefaultCharacterBudget = 6000;
    public const int MinimumCharacterBudget = 1500;
    public const int MaximumCharacterBudget = 20000;
    public const int DefaultMaxNotes = 8;
    public const int DefaultMaxNoteCharacters = 500;
    public const int DefaultMaxRepositoryMapCharacters = 1400;
    public const int DefaultMaxCodeReferences = 6;
    public const int DefaultMaxCodeReferenceCharacters = 200;

    public int CharacterBudget { get; init; } = DefaultCharacterBudget;
    public int MaxNotes { get; init; } = DefaultMaxNotes;
    public int MaxNoteCharacters { get; init; } = DefaultMaxNoteCharacters;
    public int MaxRepositoryMapCharacters { get; init; } = DefaultMaxRepositoryMapCharacters;
    public int MaxCodeReferences { get; init; } = DefaultMaxCodeReferences;
    public int MaxCodeReferenceCharacters { get; init; } = DefaultMaxCodeReferenceCharacters;

    public static ProjectContextOptions FromSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var budget = settings.ContextReferenceBudgetCharacters is >= MinimumCharacterBudget and <= MaximumCharacterBudget
            ? settings.ContextReferenceBudgetCharacters
            : DefaultCharacterBudget;
        return new ProjectContextOptions { CharacterBudget = budget };
    }
}

public sealed record ProjectContextReference(
    string Text,
    int CharacterBudget,
    int CharactersUsed,
    int NotesIncluded,
    int NotesOmitted,
    int PinnedNotesIncluded,
    int IgnoredNotes,
    bool RepositoryMapIncluded,
    int CodeReferencesIncluded,
    int CodeReferencesOmitted)
{
    public int ApproximateTokens => CharactersUsed == 0 ? 0 : (CharactersUsed + 3) / 4;
    public int RemainingCharacters => Math.Max(0, CharacterBudget - CharactersUsed);
}

public sealed class ProjectContextService(IProjectMemoryStore memory, IWorkspaceCodeIndex index, ILogger<ProjectContextService> logger)
{
    public const int MaximumNoteKeyLength = 120;
    public const int MaximumNoteContentLength = 1500;

    private const string PlanCategory = "task-plan";
    private const string FactCategory = "fact";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static string PlanKey(string sessionId) => "plan:" + sessionId;

    public async Task<ProjectTaskPlan> StartAsync(string root, string sessionId, string request, CancellationToken token)
    {
        var previous = await FindPlanAsync(root, sessionId, token).ConfigureAwait(false);
        var resume = System.Text.RegularExpressions.Regex.IsMatch(request.Trim(),
            @"^(continue|resume|go on|carry on|next)(\b|[.!])",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var plan = resume && previous is not null
            ? previous with { State = "in_progress" }
            : new ProjectTaskPlan(request, "in_progress", []);
        await SavePlanAsync(root, sessionId, plan, token).ConfigureAwait(false);
        return plan;
    }

    public async Task<string> BuildReferenceAsync(string root, string goal, CancellationToken token, ProjectContextOptions? options = null) =>
        (await BuildReferenceResultAsync(root, goal, token, options).ConfigureAwait(false)).Text;

    public async Task<ProjectContextReference> BuildReferenceResultAsync(
        string root,
        string goal,
        CancellationToken token,
        ProjectContextOptions? options = null)
    {
        options ??= new ProjectContextOptions();
        var budget = options.CharacterBudget > 0 ? options.CharacterBudget : ProjectContextOptions.DefaultCharacterBudget;
        var maxNotes = Math.Max(1, options.MaxNotes);
        var maxNoteCharacters = Math.Max(1, options.MaxNoteCharacters);
        var maxMapCharacters = Math.Max(0, options.MaxRepositoryMapCharacters);
        var maxCodeReferences = Math.Max(0, options.MaxCodeReferences);
        var maxCodeReferenceCharacters = Math.Max(1, options.MaxCodeReferenceCharacters);

        var output = new StringBuilder();
        bool TryAppendLine(string line, bool clipToFit)
        {
            var separator = output.Length == 0 ? 0 : 1;
            var remaining = budget - output.Length - separator;
            if (remaining <= 0)
            {
                return false;
            }

            if (line.Length <= remaining)
            {
                if (separator == 1)
                {
                    output.Append('\n');
                }
                output.Append(line);
                return true;
            }

            if (!clipToFit || remaining < 8)
            {
                return false;
            }

            if (separator == 1)
            {
                output.Append('\n');
            }
            output.Append(ClipToFit(line, remaining));
            return true;
        }

        var allNotes = await memory.ListAsync(root, FactCategory, 500, token).ConfigureAwait(false);
        var ignoredNotes = allNotes.Count(entry => entry.Ignored);
        var activeNotes = allNotes.Where(entry => !entry.Ignored).ToList();
        var pinned = activeNotes
            .Where(entry => entry.Pinned)
            .OrderByDescending(entry => entry.UpdatedAtUtc);

        IReadOnlyList<ProjectMemoryEntry> relevant = string.IsNullOrWhiteSpace(goal)
            ? []
            : await memory.RecallAsync(root, goal, FactCategory, maxNotes * 4, token).ConfigureAwait(false);
        var recent = await memory.RecallAsync(root, category: FactCategory, maxResults: maxNotes * 4, cancellationToken: token)
            .ConfigureAwait(false);
        var candidates = pinned
            .Concat(relevant)
            .Concat(recent)
            .DistinctBy(fact => fact.Key, StringComparer.OrdinalIgnoreCase)
            .Take(maxNotes)
            .ToList();

        var notesIncluded = 0;
        var pinnedIncluded = 0;
        foreach (var fact in candidates)
        {
            var line = $"Project note [{fact.Category}/{fact.Key}]: {Clip(fact.Content, maxNoteCharacters)}";
            if (TryAppendLine(line, clipToFit: false))
            {
                notesIncluded++;
                if (fact.Pinned)
                {
                    pinnedIncluded++;
                }
            }
        }

        var notesOmitted = Math.Max(0, activeNotes.Count - notesIncluded);
        var repositoryMapIncluded = false;
        var codeReferencesIncluded = 0;
        var codeReferencesOmitted = 0;

        try
        {
            await index.IndexWorkspaceAsync(root, token).ConfigureAwait(false);
            if (maxMapCharacters > 0)
            {
                var map = index.BuildRepositoryMap(root, maxMapCharacters);
                if (!string.IsNullOrWhiteSpace(map))
                {
                    repositoryMapIncluded = TryAppendLine("Repository map:\n" + map, clipToFit: true);
                }
            }

            if (maxCodeReferences > 0 && !string.IsNullOrWhiteSpace(goal))
            {
                var hits = index.Search(root, goal, maxCodeReferences)
                    .DistinctBy(hit => (hit.RelativePath, hit.LineNumber))
                    .ToList();
                foreach (var hit in hits)
                {
                    var line = $"Code reference {hit.RelativePath}:{hit.LineNumber} {Clip(hit.Snippet, maxCodeReferenceCharacters)}";
                    if (TryAppendLine(line, clipToFit: true))
                    {
                        codeReferencesIncluded++;
                    }
                    else
                    {
                        codeReferencesOmitted++;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Workspace indexing failed.");
        }

        return new ProjectContextReference(
            output.ToString(),
            budget,
            output.Length,
            notesIncluded,
            notesOmitted,
            pinnedIncluded,
            ignoredNotes,
            repositoryMapIncluded,
            codeReferencesIncluded,
            codeReferencesOmitted);
    }

    public async Task<ProjectTaskPlan> GetPlanAsync(string root, string sessionId, CancellationToken token)
    {
        return await FindPlanAsync(root, sessionId, token).ConfigureAwait(false)
            ?? throw new InvalidOperationException("No task plan exists for this conversation.");
    }

    public Task<ProjectTaskPlan?> GetPlanOrNullAsync(string root, string sessionId, CancellationToken token) =>
        FindPlanAsync(root, sessionId, token);

    private async Task<ProjectTaskPlan?> FindPlanAsync(string root, string sessionId, CancellationToken token)
    {
        var entries = await memory.RecallAsync(root, PlanKey(sessionId), PlanCategory, 10, token).ConfigureAwait(false);
        var entry = entries.FirstOrDefault(e => e.Key == PlanKey(sessionId));
        return entry is null ? null : JsonSerializer.Deserialize<ProjectTaskPlan>(entry.Content, Json);
    }

    public async Task<IReadOnlyList<SavedProjectPlan>> ListPlansAsync(string root, CancellationToken token)
    {
        var entries = await memory.ListAsync(root, PlanCategory, 500, token).ConfigureAwait(false);
        var plans = new List<SavedProjectPlan>();
        foreach (var entry in entries)
        {
            const string prefix = "plan:";
            if (!entry.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                var plan = JsonSerializer.Deserialize<ProjectTaskPlan>(entry.Content, Json);
                if (plan is not null)
                {
                    plans.Add(new SavedProjectPlan(entry.Key[prefix.Length..], plan, entry.UpdatedAtUtc));
                }
            }
            catch (JsonException ex)
            {
                logger.LogWarning(ex, "Skipped unreadable task plan {PlanKey}.", entry.Key);
            }
        }

        return plans.OrderByDescending(plan => plan.UpdatedAtUtc).ToList();
    }

    public Task<bool> ForgetPlanAsync(string root, string sessionId, CancellationToken token) =>
        memory.RemoveAsync(root, PlanCategory, PlanKey(sessionId), token);

    public async Task SavePlanAsync(string root, string sessionId, ProjectTaskPlan plan, CancellationToken token) =>
        _ = await memory.RememberAsync(root, PlanCategory, PlanKey(sessionId), JsonSerializer.Serialize(plan, Json), token)
            .ConfigureAwait(false);

    public async Task<ProjectTaskPlan> UpdateStepsAsync(string root, string sessionId, IReadOnlyList<PlanStep> steps, CancellationToken token)
    {
        var plan = (await GetPlanAsync(root, sessionId, token).ConfigureAwait(false)) with { Steps = steps };
        await SavePlanAsync(root, sessionId, plan, token).ConfigureAwait(false);
        return plan;
    }

    public async Task<ProjectTaskPlan> FinishAsync(string root, string sessionId, string state, CancellationToken token)
    {
        var plan = await GetPlanAsync(root, sessionId, token).ConfigureAwait(false);
        if (state == "completed" && plan.Steps.Count == 1 && plan.Steps[0].Text == "Complete the requested task")
            plan = plan with { Steps = [plan.Steps[0] with { Status = "completed" }] };
        else if (state == "completed" && plan.Steps.Any(step => step.Status != "completed"))
            state = "review_needed";
        plan = plan with { State = state };
        await SavePlanAsync(root, sessionId, plan, token).ConfigureAwait(false);
        return plan;
    }

    public Task<ProjectMemoryEntry> RememberAsync(string root, string key, string content, CancellationToken token) =>
        memory.RememberAsync(root, FactCategory, key, content, token);

    public Task<IReadOnlyList<ProjectMemoryEntry>> ListNotesAsync(string root, CancellationToken token) =>
        memory.ListAsync(root, FactCategory, 500, token);

    public async Task<ProjectMemoryEntry> SaveNoteAsync(
        string root,
        string key,
        string content,
        bool pinned,
        bool ignored,
        CancellationToken token)
    {
        var trimmedKey = key?.Trim() ?? string.Empty;
        var trimmedContent = content?.Trim() ?? string.Empty;
        if (trimmedKey.Length == 0)
        {
            throw new ArgumentException("A note key is required.", nameof(key));
        }
        if (trimmedKey.Length > MaximumNoteKeyLength)
        {
            throw new ArgumentException($"A note key can be at most {MaximumNoteKeyLength} characters.", nameof(key));
        }
        if (trimmedContent.Length == 0)
        {
            throw new ArgumentException("Note content is required.", nameof(content));
        }
        if (trimmedContent.Length > MaximumNoteContentLength)
        {
            throw new ArgumentException($"Note content can be at most {MaximumNoteContentLength} characters.", nameof(content));
        }

        return await memory.SaveAsync(root, FactCategory, trimmedKey, trimmedContent, pinned, ignored, token)
            .ConfigureAwait(false);
    }

    public Task<bool> SetNoteFlagsAsync(string root, string key, bool pinned, bool ignored, CancellationToken token) =>
        memory.SetFlagsAsync(root, FactCategory, key, pinned, ignored, token);

    public Task<bool> ForgetNoteAsync(string root, string key, CancellationToken token) =>
        memory.RemoveAsync(root, FactCategory, key, token);

    public static string Format(ProjectTaskPlan plan) =>
        $"{Clip(plan.Goal, 160)} · {plan.State}" +
        (plan.Steps.Count == 0
            ? string.Empty
            : "\n" + string.Join("\n", plan.Steps.Select(step =>
                $"{(step.Status == "completed" ? "✓" : step.Status == "in_progress" ? "▶" : "○")} {step.Text}")));

    private static string Clip(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        return ClipToFit(text, max + 1);
    }

    private static string ClipToFit(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        if (max <= 1)
        {
            return "…";
        }

        return text[..(max - 1)] + "…";
    }
}
