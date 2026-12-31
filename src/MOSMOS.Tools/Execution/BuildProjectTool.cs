using System.Text;
using System.Text.Json;
using MOSMOS.Core.Abstractions;
using MOSMOS.Core.Agents;
using MOSMOS.Models;

namespace MOSMOS.Tools.Execution;

/// <summary>
/// Runs `dotnet build` in the authorized workspace and returns compiler diagnostics.
/// </summary>
public sealed class BuildProjectTool(IProcessRunner processRunner) : ToolBase
{
    public override ToolDefinition Definition { get; } = new()
    {
        Name = "build_project",
        Description = "Build a .NET project or solution inside the workspace using `dotnet build` and return compiler errors, warnings, and exit status. Use only for .NET projects (.sln, .slnx, .csproj), never for HTML, CSS, JavaScript, or other non-.NET files.",
        ParametersSchemaJson = """
        {
          "type": "object",
          "properties": {
            "target": {
              "type": "string",
              "description": "Optional workspace-relative path to a .sln or .csproj file. Defaults to the workspace root."
            },
            "configuration": {
              "type": "string",
              "description": "Build configuration (Debug or Release). Defaults to Debug."
            },
            "timeout_seconds": {
              "type": "integer",
              "description": "Optional timeout in seconds (5-900). Defaults to 300."
            }
          }
        }
        """,
    };

    protected override ToolArgumentValidationResult Validate(JsonElement arguments)
    {
        var args = new JsonArguments(arguments);
        if (args.TryGetString("configuration", out var config, out var error) && !string.IsNullOrWhiteSpace(config)
            && !string.Equals(config, "Debug", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(config, "Release", StringComparison.OrdinalIgnoreCase))
        {
            return ToolArgumentValidationResult.Invalid("configuration must be 'Debug' or 'Release'.");
        }
        if (error is not null)
        {
            return ToolArgumentValidationResult.Invalid(error);
        }

        if (arguments.TryGetProperty("timeout_seconds", out var timeoutProp)
            && (timeoutProp.ValueKind != JsonValueKind.Number
                || !timeoutProp.TryGetInt32(out var timeout)
                || timeout < 5
                || timeout > 900))
        {
            return ToolArgumentValidationResult.Invalid("timeout_seconds must be an integer between 5 and 900.");
        }

        return ToolArgumentValidationResult.Valid;
    }

    protected override async Task<ToolResult> ExecuteCoreAsync(
        JsonElement arguments,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var args = new JsonArguments(arguments);
        var workingDir = context.WorkspaceRoot;
        var targetArg = string.Empty;

        if (args.TryGetString("target", out var target, out _) && !string.IsNullOrWhiteSpace(target))
        {
            var resolved = new WorkspacePathResolver(context.WorkspaceRoot).Resolve(target);
            if (!File.Exists(resolved) && !Directory.Exists(resolved))
            {
                return ToolResult.Fail("not_found", $"Build target '{target}' does not exist in the workspace.");
            }
            targetArg = $"\"{resolved}\" ";
        }

        if (targetArg.Length == 0 && !DotNetWorkspace.HasRootTarget(workingDir))
        {
            return ToolResult.Fail("no_project", BuildMissingTargetMessage(workingDir));
        }

        var configuration = args.TryGetString("configuration", out var cfg, out _) && !string.IsNullOrWhiteSpace(cfg)
            ? cfg
            : "Debug";

        var timeoutSeconds = arguments.TryGetProperty("timeout_seconds", out var timeoutProp)
            && timeoutProp.ValueKind == JsonValueKind.Number
            && timeoutProp.TryGetInt32(out var t)
                ? t
                : 300;

        var result = await processRunner.RunAsync(new ProcessExecutionRequest
        {
            FileName = "dotnet",
            Arguments = $"build {targetArg}-c {configuration} --nologo",
            WorkingDirectory = workingDir,
            Timeout = TimeSpan.FromSeconds(timeoutSeconds),
            MaxOutputCharacters = context.MaxOutputCharacters,
            FullOutputLogPath = ToolOutputLog.CreatePath(context.WorkspaceRoot, "build-project"),
            OnOutput = chunk => context.ReportOutputProgress?.Invoke((chunk.IsError ? "[stderr] " : string.Empty) + chunk.Text),
        }, cancellationToken).ConfigureAwait(false);

        var output = FormatOutput(result, context.WorkspaceRoot);
        if (result.Succeeded)
        {
            return ToolResult.Ok(output, $"Build succeeded ({configuration}) in {result.Elapsed.TotalSeconds:0.1}s.");
        }

        return ToolResult.Fail("build_failed", output);
    }

    private static string BuildMissingTargetMessage(string workspaceRoot)
    {
        var targets = DotNetWorkspace.FindBuildTargets(workspaceRoot);
        if (targets.Count == 0)
        {
            return "No .sln, .slnx, or .csproj file exists at the workspace root or within two folders of it. build_project only applies to .NET projects; do not use it to verify HTML, CSS, JavaScript, or other non-.NET files.";
        }

        var listed = string.Join(", ", targets.Take(8));
        if (targets.Count > 8)
        {
            listed += $", and {targets.Count - 8} more";
        }

        return $"No .sln, .slnx, or .csproj file exists at the workspace root. Pass 'target' with the workspace-relative path of the .NET project or solution to build (available: {listed}). Use build_project only when the task changes a .NET project, not to verify HTML, CSS, JavaScript, or other non-.NET files.";
    }

    private static string FormatOutput(ProcessExecutionResult result, string workspaceRoot)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Exit code: {result.ExitCode} ({result.Elapsed.TotalSeconds:0.1}s)");
        if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
        {
            sb.AppendLine(result.ErrorMessage);
        }
        if (!string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            sb.AppendLine(result.StandardOutput.TrimEnd());
        }
        if (!string.IsNullOrWhiteSpace(result.StandardError))
        {
            sb.AppendLine("Standard error:");
            sb.AppendLine(result.StandardError.TrimEnd());
        }
        ToolOutputLog.AppendTruncationNotice(sb, result, workspaceRoot);
        return sb.ToString().TrimEnd();
    }
}
