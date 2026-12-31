using System.Text;

namespace MOSMOS.Tools.Execution;

internal sealed record ParsedRunCommand(string Executable, string Arguments)
{
    public string CommandLine => string.IsNullOrWhiteSpace(Arguments) ? Executable : $"{Executable} {Arguments}";
}

/// <summary>
/// Parses the model-facing run_command fields into a single executable plus raw arguments without invoking a shell.
/// This is normalization, not sanitization: arguments are still passed through to the approved process.
/// </summary>
internal static class RunCommandInvocationParser
{
    private static readonly HashSet<string> WindowsShellBuiltIns = new(StringComparer.OrdinalIgnoreCase)
    {
        "assoc", "break", "call", "cd", "chdir", "cls", "color", "copy", "date", "del", "dir", "echo",
        "endlocal", "erase", "exit", "for", "ftype", "goto", "if", "md", "mkdir", "mklink", "move",
        "path", "pause", "popd", "prompt", "pushd", "rd", "rem", "ren", "rename", "rmdir", "set",
        "setlocal", "shift", "start", "time", "title", "type", "verify", "vol",
    };

    internal const string ShellSyntaxGuidance =
        "run_command starts a single executable directly and does not use a shell, so shell syntax such as '&&', '||', '|', '>', '<' or ';' is not supported. " +
        "Pass only the executable in 'command' (for example 'cmake'), pass its arguments in 'arguments' (for example '--version'), " +
        "and pass a workspace subdirectory in 'working_directory' instead of using 'cd'. " +
        "Use the file tools (list_files, search_files, read_file) instead of shell commands.";

    internal static bool TryParse(string rawCommand, string? rawArguments, out ParsedRunCommand? invocation, out string? error)
    {
        invocation = null;
        error = null;
        var commandText = rawCommand.Trim();
        var argumentText = (rawArguments ?? string.Empty).Trim();
        if (ContainsUnquotedShellSyntax(commandText))
        {
            error = ShellSyntaxGuidance;
            return false;
        }

        if (!TryTakeFirstToken(commandText, out var executable, out var commandTail))
        {
            error = "The command field contains an unmatched quote. Pass only the executable name in 'command' and its arguments in 'arguments'.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(executable))
        {
            error = "The command field does not contain an executable name. Pass only the executable in 'command' and its arguments in 'arguments'.";
            return false;
        }

        var shellName = FileNameOf(executable);
        if (WindowsShellBuiltIns.Contains(shellName))
        {
            error = BuildBuiltInGuidance(shellName);
            return false;
        }

        var arguments = string.IsNullOrEmpty(commandTail)
            ? argumentText
            : string.IsNullOrEmpty(argumentText)
                ? commandTail
                : $"{commandTail} {argumentText}";
        if (ContainsUnquotedShellSyntax(arguments))
        {
            error = ShellSyntaxGuidance;
            return false;
        }

        invocation = new ParsedRunCommand(executable, StripLeadingExecutable(executable, arguments));
        return true;
    }

    private static bool ContainsUnquotedShellSyntax(string text)
    {
        char? quote = null;
        foreach (var ch in text)
        {
            if (quote.HasValue)
            {
                if (ch == quote.Value)
                {
                    quote = null;
                }

                continue;
            }

            if (ch is '"' or '\'')
            {
                quote = ch;
                continue;
            }

            if (ch is '&' or '|' or ';' or '>' or '<' or '`' or '\r' or '\n')
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryTakeFirstToken(string text, out string token, out string rest)
    {
        token = string.Empty;
        rest = string.Empty;
        var index = 0;
        while (index < text.Length && char.IsWhiteSpace(text[index]))
        {
            index++;
        }

        if (index >= text.Length)
        {
            return true;
        }

        var builder = new StringBuilder();
        char? quote = null;
        for (; index < text.Length; index++)
        {
            var ch = text[index];
            if (quote.HasValue)
            {
                if (ch == quote.Value)
                {
                    quote = null;
                }
                else
                {
                    builder.Append(ch);
                }
            }
            else if (ch is '"' or '\'')
            {
                quote = ch;
            }
            else if (char.IsWhiteSpace(ch))
            {
                break;
            }
            else
            {
                builder.Append(ch);
            }
        }

        if (quote.HasValue)
        {
            return false;
        }

        token = builder.ToString();
        rest = index < text.Length ? text[index..].Trim() : string.Empty;
        return true;
    }

    private static string StripLeadingExecutable(string executable, string arguments)
    {
        var remaining = arguments.Trim();
        while (!string.IsNullOrWhiteSpace(remaining)
            && TryTakeFirstToken(remaining, out var firstToken, out var rest)
            && !string.IsNullOrWhiteSpace(firstToken)
            && MatchesExecutable(executable, firstToken))
        {
            remaining = rest.Trim();
        }

        return remaining;
    }

    private static bool MatchesExecutable(string executable, string candidate)
    {
        var left = executable.Trim().Trim('"');
        var right = candidate.Trim().Trim('"');
        if (left.Length == 0 || right.Length == 0)
        {
            return false;
        }

        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var leftName = FileNameOf(left);
        var rightName = FileNameOf(right);
        if (string.Equals(leftName, rightName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.Equals(StripExeExtension(leftName), StripExeExtension(rightName), StringComparison.OrdinalIgnoreCase);
    }

    private static string FileNameOf(string value)
    {
        var trimmed = value.Trim().Trim('"');
        var slash = trimmed.LastIndexOfAny(['\\', '/']);
        return slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
    }

    private static string StripExeExtension(string fileName) =>
        fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? fileName[..^4] : fileName;

    private static string BuildBuiltInGuidance(string shellName)
    {
        var suggestion = shellName.ToLowerInvariant() switch
        {
            "dir" => "Use list_files or get_project_structure to inspect directories instead of 'dir'.",
            "cd" or "chdir" or "pushd" or "popd" => "Use the 'working_directory' field instead of 'cd'.",
            "type" or "more" => "Use read_file instead.",
            "copy" or "move" or "del" or "erase" or "md" or "mkdir" or "rd" or "rmdir" or "ren" or "rename" or "mklink" =>
                "Use the file tools (create_file, write_file, edit_file, delete_file) for file operations instead.",
            _ => "Pass arguments to the executable instead of using shell built-ins.",
        };

        return $"run_command starts one executable directly and does not use a shell, so the Windows built-in '{shellName}' cannot run. {suggestion} " +
            "Pass only the executable in 'command' (for example 'cmake') and its arguments in 'arguments' (for example '--version').";
    }
}
