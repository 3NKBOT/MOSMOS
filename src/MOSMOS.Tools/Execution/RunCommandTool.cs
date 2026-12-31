using System.Text;
using System.Text.Json;
using MOSMOS.Core.Abstractions;
using MOSMOS.Models;

namespace MOSMOS.Tools.Execution;

/// <summary>
/// Executes a workspace-contained command after explicit user approval.
/// </summary>
public sealed class RunCommandTool(IProcessRunner processRunner) : ToolBase
{
    public override ToolDefinition Definition { get; } = new()
    {
        Name = "run_command",
        Description = "Run one short-lived CLI executable inside the workspace directory and wait for it to exit. NEVER use run_command to launch GUI apps, desktop applications, or dev servers—they will block until closed; ALWAYS use job_start for those. Requires explicit user approval before execution.",
        ParametersSchemaJson = """
        {
          "type": "object",
          "properties": {
            "command": {
              "type": "string",
              "description": "Executable name or path only, without arguments (for example, 'dotnet' or 'cmake'). Do not put a whole command line or shell syntax here."
            },
            "arguments": {
              "type": "string",
              "description": "Optional arguments passed to the executable (for example, 'build -c Release'). Do not repeat the executable name and do not use shell operators such as &&, |, >, < or ;."
            },
            "working_directory": {
              "type": "string",
              "description": "Optional working directory relative to the workspace root. Defaults to the workspace root. Use this instead of 'cd'."
            },
            "timeout_seconds": {
              "type": "integer",
              "description": "Optional timeout in seconds (5-900). Defaults to 60."
            }
          },
          "required": ["command"]
        }
        """,
    };

    protected override ToolArgumentValidationResult Validate(JsonElement arguments)
    {
        var args = new JsonArguments(arguments);
        string? error = null;
        if (!args.TryGetString("command", out var command, out error) || string.IsNullOrWhiteSpace(command))
        {
            return ToolArgumentValidationResult.Invalid(error ?? "command is required.");
        }

        if (arguments.TryGetProperty("working_directory", out var workingDirectoryProp)
            && workingDirectoryProp.ValueKind != JsonValueKind.String)
        {
            return ToolArgumentValidationResult.Invalid("working_directory must be a string.");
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
        var jsonArgs = new JsonArguments(arguments);
        jsonArgs.TryGetString("command", out var rawCommand, out _);
        var rawArgs = jsonArgs.TryGetString("arguments", out var suppliedArgs, out _) && suppliedArgs is not null
            ? suppliedArgs
            : string.Empty;
        if (!RunCommandInvocationParser.TryParse(rawCommand!, rawArgs, out var invocation, out var commandError)
            || invocation is null)
        {
            return ToolResult.Fail(
                "unsupported_command_syntax",
                commandError ?? RunCommandInvocationParser.ShellSyntaxGuidance);
        }

        var command = invocation.Executable;
        var args = invocation.Arguments;
        var timeoutSeconds = arguments.TryGetProperty("timeout_seconds", out var timeoutProp)
            && timeoutProp.ValueKind == JsonValueKind.Number
            && timeoutProp.TryGetInt32(out var t)
                ? t
                : 60;

        var workingDirectory = context.WorkspaceRoot;
        if (jsonArgs.TryGetString("working_directory", out var rawWorkingDirectory, out _)
            && !string.IsNullOrWhiteSpace(rawWorkingDirectory))
        {
            var resolved = new WorkspacePathResolver(context.WorkspaceRoot, context.AllowOutsideWorkspace).Resolve(rawWorkingDirectory.Trim());
            if (File.Exists(resolved) && !Directory.Exists(resolved))
            {
                return ToolResult.Fail("not_a_directory", $"Working directory '{rawWorkingDirectory}' is a file, not a directory.");
            }

            if (!Directory.Exists(resolved))
            {
                return ToolResult.Fail("not_found", $"Working directory '{rawWorkingDirectory}' was not found.");
            }

            workingDirectory = resolved;
        }

        var commandLine = string.IsNullOrWhiteSpace(args) ? command : $"{command} {args}";
        var request = new ToolApprovalRequest
        {
            ToolName = Definition.Name,
            Operation = $"Run command: {commandLine}",
            Path = workingDirectory,
            CommandLine = commandLine,
            Details = $"Working directory: {workingDirectory}\nTimeout: {timeoutSeconds}s\n" +
                "This starts an external program on this computer. Approve only a command you understand; it runs with your user permissions.",
        };

        ToolApprovalDecision decision;
        if (context.PermissionDecision?.Verdict == ToolPermissionVerdict.Allow)
        {
            decision = ToolApprovalDecision.Allow;
        }
        else if (context.ApprovalHandler is null)
        {
            decision = ToolApprovalDecision.Deny("No approval handler is available, so terminal command execution is denied by default.");
        }
        else
        {
            try
            {
                decision = await context.ApprovalHandler(request, cancellationToken).ConfigureAwait(false)
                    ?? ToolApprovalDecision.Deny("The approval handler returned no decision.");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                decision = ToolApprovalDecision.Deny($"The approval request failed: {ex.Message}");
            }
        }

        if (!decision.Approved)
        {
            return ToolResult.Fail("approval_denied", decision.Reason ?? "Command execution was not approved by the user.");
        }

        var commandToken = context.AcquireCommandCancellationToken?.Invoke() ?? CancellationToken.None;
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, commandToken);

        var result = await processRunner.RunAsync(new ProcessExecutionRequest
        {
            FileName = command,
            Arguments = args,
            WorkingDirectory = workingDirectory,
            Timeout = TimeSpan.FromSeconds(timeoutSeconds),
            MaxOutputCharacters = context.MaxOutputCharacters,
            FullOutputLogPath = ToolOutputLog.CreatePath(context.WorkspaceRoot, "run-command"),
            OnOutput = chunk => context.ReportOutputProgress?.Invoke((chunk.IsError ? "[stderr] " : string.Empty) + chunk.Text),
        }, linkedCts.Token).ConfigureAwait(false);

        var sb = new StringBuilder();
        sb.AppendLine($"Exit code: {result.ExitCode} ({result.Elapsed.TotalSeconds:0.1}s)");
        if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
        {
            sb.AppendLine(result.ErrorMessage);
            if (result.ErrorMessage.Contains("Failed to start", StringComparison.Ordinal))
            {
                sb.AppendLine(
                    "Hint: pass only the executable in 'command', its arguments in 'arguments', and a subdirectory in 'working_directory' instead of using shell syntax. " +
                    "If the executable is not installed, use search_web and read_webpage when available to find the official install steps, install it with a separate approved run_command call " +
                    "(for example 'winget install --id <PackageId> -e --accept-source-agreements --accept-package-agreements', or download the official installer with " +
                    "'curl.exe -L -o <file> <https-url>' and run it), then retry. " +
                    "Use list_files or search_files to inspect the workspace without a command.");
            }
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
        ToolOutputLog.AppendTruncationNotice(sb, result, context.WorkspaceRoot);

        var output = sb.ToString().TrimEnd();
        return result.Succeeded
            ? ToolResult.Ok(output, $"Command '{command}' exited with code 0.")
            : ToolResult.Fail("command_failed", output);
    }
}
