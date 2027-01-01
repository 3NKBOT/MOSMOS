using System.Globalization;
using System.IO;
using MOSMOS.Core.Localization;
using MOSMOS.Desktop.Services;

namespace MOSMOS.Desktop.ViewModels;

/// <summary>Builds the one-line fold header for a turn's tool activity, such as "Edited app.cs · Ran 47 commands".</summary>
internal static class ToolActivitySummary
{
    public static string Format(IReadOnlyCollection<ToolActivityViewModel> activities, string? language = null)
    {
        if (activities.Count == 0)
        {
            return string.Empty;
        }

        language ??= LocalizationService.ActiveLanguage;
        var edited = CollectFileNames(activities, ToolKind.Edit, language);
        var deleted = CollectFileNames(activities, ToolKind.Delete, language);
        var commandCount = activities.Count(item => item.Kind == ToolKind.Shell);
        var otherCount = activities.Count(item => item.Kind is not (ToolKind.Edit or ToolKind.Delete or ToolKind.Shell));

        var parts = new List<string>();
        if (edited.Count > 0)
        {
            parts.Add(edited.Count == 1
                ? Format(language, "Loc.Chat.Summary.EditedFile", edited[0])
                : Format(language, "Loc.Chat.Summary.EditedFiles", edited.Count));
        }

        if (deleted.Count > 0)
        {
            parts.Add(deleted.Count == 1
                ? Format(language, "Loc.Chat.Summary.DeletedFile", deleted[0])
                : Format(language, "Loc.Chat.Summary.DeletedFiles", deleted.Count));
        }

        if (commandCount > 0)
        {
            parts.Add(commandCount == 1
                ? UiTextCatalog.Get(language, "Loc.Chat.Summary.RanOneCommand")
                : Format(language, "Loc.Chat.Summary.RanCommands", commandCount));
        }

        if (otherCount > 0)
        {
            parts.Add(otherCount == 1
                ? UiTextCatalog.Get(language, "Loc.Chat.Summary.UsedOneTool")
                : Format(language, "Loc.Chat.Summary.UsedTools", otherCount));
        }

        if (parts.Count == 0)
        {
            parts.Add(activities.Count == 1
                ? UiTextCatalog.Get(language, "Loc.Chat.Summary.UsedOneTool")
                : Format(language, "Loc.Chat.Summary.UsedTools", activities.Count));
        }

        return string.Join(" · ", parts);
    }

    public static string FormatFailures(IReadOnlyCollection<ToolActivityViewModel> activities, string? language = null)
    {
        var failed = activities.Count(item => item.IsFailure);
        if (failed == 0)
        {
            return string.Empty;
        }

        language ??= LocalizationService.ActiveLanguage;
        return failed == 1
            ? UiTextCatalog.Get(language, "Loc.Chat.Summary.OneFailed")
            : Format(language, "Loc.Chat.Summary.Failed", failed);
    }

    private static List<string> CollectFileNames(
        IReadOnlyCollection<ToolActivityViewModel> activities,
        ToolKind kind,
        string language)
    {
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var activity in activities)
        {
            if (activity.Kind != kind)
            {
                continue;
            }

            var key = string.IsNullOrWhiteSpace(activity.FilePath) ? $"key:{activity.Key}" : activity.FilePath.Trim();
            if (!seen.Add(key))
            {
                continue;
            }

            names.Add(FileName(activity.FilePath, language));
        }

        return names;
    }

    private static string FileName(string? path, string language)
    {
        var fallback = UiTextCatalog.Get(language, "Loc.Chat.Summary.UnnamedFile");
        if (string.IsNullOrWhiteSpace(path))
        {
            return fallback;
        }

        var trimmed = path.Trim().TrimEnd('\\', '/');
        if (trimmed.Length == 0)
        {
            return path.Trim();
        }

        var name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? trimmed : name;
    }

    private static string Format(string language, string key, params object[] args) =>
        string.Format(CultureInfo.CurrentCulture, UiTextCatalog.Get(language, key), args);
}
