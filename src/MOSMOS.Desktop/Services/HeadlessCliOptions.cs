namespace MOSMOS.Desktop.Services;

/// <summary>
/// Parses command-line arguments for headless non-interactive execution (<c>--exec</c>).
/// </summary>
public sealed record HeadlessCliOptions(string Prompt, string? WorkspacePath)
{
    public static bool TryParse(string[] args, out HeadlessCliOptions? options)
    {
        options = null;
        if (args is null || args.Length == 0)
        {
            return false;
        }

        string? prompt = null;
        string? workspace = null;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, "--exec", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                prompt = args[++i];
            }
            else if (arg.StartsWith("--exec=", StringComparison.OrdinalIgnoreCase))
            {
                prompt = arg["--exec=".Length..];
            }
            else if (string.Equals(arg, "--workspace", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                workspace = args[++i];
            }
            else if (arg.StartsWith("--workspace=", StringComparison.OrdinalIgnoreCase))
            {
                workspace = arg["--workspace=".Length..];
            }
        }

        if (string.IsNullOrWhiteSpace(prompt))
        {
            return false;
        }

        options = new HeadlessCliOptions(prompt, string.IsNullOrWhiteSpace(workspace) ? null : workspace);
        return true;
    }
}
