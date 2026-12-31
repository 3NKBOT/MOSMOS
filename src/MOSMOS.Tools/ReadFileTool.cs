using System.Globalization;
using System.Text;
using System.Text.Json;
using MOSMOS.Core.Abstractions;
using MOSMOS.Models;

namespace MOSMOS.Tools;

/// <summary>
/// Reads a range of lines from a UTF-8/text file. Read-only. When the embedded editor holds an
/// unsaved buffer for the file, the buffer content is shown so the agent and the user see the same state; each read is
/// recorded as the modification baseline for the current task.
/// </summary>
public sealed class ReadFileTool : ToolBase
{
    private readonly WorkspaceReadTracker? _readTracker;
    private readonly IUnsavedBufferProvider? _unsavedBuffers;

    public ReadFileTool(WorkspaceReadTracker? readTracker = null, IUnsavedBufferProvider? unsavedBuffers = null)
    {
        _readTracker = readTracker;
        _unsavedBuffers = unsavedBuffers;
    }

    private static readonly HashSet<string> AllowedArguments = new(StringComparer.Ordinal)
    {
        "path", "start_line", "max_lines",
    };

    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "path": { "type": "string", "description": "File to read, relative to the workspace root or an absolute path." },
            "start_line": { "type": "integer", "minimum": 1, "description": "First line to return (1-based). Defaults to 1." },
            "max_lines": { "type": "integer", "minimum": 1, "maximum": 1000, "description": "Maximum number of lines to return. Defaults to 400." }
          },
          "required": ["path"],
          "additionalProperties": false
        }
        """;

    public override ToolDefinition Definition { get; } = new()
    {
        Name = "read_file",
        Description = "Read a text file with line numbers. Supports reading a line range with start_line and max_lines. Files larger than 1 MB or binary files are rejected.",
        ParametersSchemaJson = Schema,
    };

    protected override ToolArgumentValidationResult Validate(JsonElement arguments)
    {
        var args = new JsonArguments(arguments);
        if (!args.RejectUnknownProperties(AllowedArguments, out var error)
            || !args.TryGetString("path", out var path, out error)
            || !args.TryGetInt("start_line", 1, out var startLine, out error)
            || !args.TryGetInt("max_lines", 400, out var maxLines, out error))
        {
            return ToolArgumentValidationResult.Invalid(error!);
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return ToolArgumentValidationResult.Invalid("Argument 'path' is required and must be a non-empty string.");
        }

        if (startLine < 1)
        {
            return ToolArgumentValidationResult.Invalid("Argument 'start_line' must be 1 or greater.");
        }

        if (maxLines is < 1 or > 1000)
        {
            return ToolArgumentValidationResult.Invalid("Argument 'max_lines' must be between 1 and 1000.");
        }

        return ToolArgumentValidationResult.Valid;
    }

    protected override async Task<ToolResult> ExecuteCoreAsync(JsonElement arguments, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        var args = new JsonArguments(arguments);
        args.TryGetString("path", out var path, out _);
        args.TryGetInt("start_line", 1, out var startLine, out _);
        args.TryGetInt("max_lines", 400, out var maxLines, out _);

        var displayPath = path!.Trim();
        var resolver = new WorkspacePathResolver(context.WorkspaceRoot, context.AllowOutsideWorkspace);
        var resolved = resolver.Resolve(displayPath);

        if (Directory.Exists(resolved))
        {
            return ToolResult.Fail("not_a_file", $"'{displayPath}' is a directory. Use list_files or get_project_structure instead.");
        }

        var relative = resolver.ToRelativeOrAbsolute(resolved);

        // The embedded editor's unsaved buffer is the shared state: the agent reads what the user currently sees.
        if (_unsavedBuffers?.TryGetUnsavedBuffer(context.WorkspaceRoot, resolved, out var bufferedContent) == true)
        {
            var bufferLines = TextFileCodec.SplitLines(bufferedContent);
            var bufferSize = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetByteCount(bufferedContent);
            _readTracker?.RecordRead(context.TaskId, resolved, FileHashes.Sha256(new UTF8Encoding(false).GetBytes(bufferedContent)));
            return FormatResult(
                relative,
                bufferLines,
                bufferSize,
                startLine,
                maxLines,
                context,
                cancellationToken,
                " (unsaved editor buffer, not yet written to disk)",
                "[Note: this is the unsaved editor buffer. Modifying tools refuse to overwrite the file until the user saves or reverts it.]");
        }

        if (!File.Exists(resolved))
        {
            return ToolResult.Fail("not_found", $"File '{displayPath}' was not found.");
        }

        var size = new FileInfo(resolved).Length;
        if (size > WorkspaceEnumeration.MaximumTextFileBytes)
        {
            return ToolResult.Fail(
                "file_too_large",
                $"'{displayPath}' is {size} bytes; read_file supports text files up to {WorkspaceEnumeration.MaximumTextFileBytes} bytes.");
        }

        if (await WorkspaceEnumeration.IsBinaryAsync(resolved, cancellationToken).ConfigureAwait(false))
        {
            return ToolResult.Fail("binary_file", $"'{displayPath}' appears to be a binary file and cannot be read as text.");
        }

        var bytes = await File.ReadAllBytesAsync(resolved, cancellationToken).ConfigureAwait(false);
        var lines = await File.ReadAllLinesAsync(resolved, cancellationToken).ConfigureAwait(false);
        _readTracker?.RecordRead(context.TaskId, resolved, FileHashes.Sha256(bytes));
        return FormatResult(relative, lines, size, startLine, maxLines, context, cancellationToken, string.Empty, null);
    }

    private static ToolResult FormatResult(
        string relative,
        string[] lines,
        long size,
        int startLine,
        int maxLines,
        ToolExecutionContext context,
        CancellationToken cancellationToken,
        string headerSuffix,
        string? note)
    {
        if (lines.Length == 0)
        {
            var emptyContent = $"File: {relative}{headerSuffix} (empty, 0 lines, {size} bytes)";
            return ToolResult.Ok(emptyContent, $"0 lines from {relative}");
        }

        if (startLine > lines.Length)
        {
            return ToolResult.Fail(
                "line_out_of_range",
                $"start_line {startLine} is beyond the end of '{relative}', which has {lines.Length} line(s).");
        }

        var limit = Math.Max(256, context.MaxOutputCharacters);
        var builder = new StringBuilder();
        builder.Append("File: ").Append(relative).Append(headerSuffix)
            .Append(" (").Append(lines.Length).Append(" line(s), ").Append(size).Append(" bytes)");

        var width = Math.Max(3, lines.Length.ToString(CultureInfo.InvariantCulture).Length);
        var lastExclusive = Math.Min(lines.Length, startLine - 1 + maxLines);
        var shown = 0;
        var budgetTruncated = false;

        for (var index = startLine - 1; index < lastExclusive; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var numbered = "\n" + (index + 1).ToString(CultureInfo.InvariantCulture).PadLeft(width) + "| " + lines[index];
            if (builder.Length + numbered.Length > limit)
            {
                budgetTruncated = true;
                break;
            }

            builder.Append(numbered);
            shown++;
        }

        if (budgetTruncated)
        {
            var nextLine = startLine + shown;
            builder.Append("\n[output truncated at the tool output limit; ").Append(lines.Length - (nextLine - 1))
                .Append(" line(s) remain. Continue with start_line=").Append(nextLine).Append(']');
        }
        else if (lastExclusive < lines.Length)
        {
            var remaining = lines.Length - lastExclusive;
            builder.Append("\n[").Append(remaining).Append(" more line(s) not shown; continue with start_line=")
                .Append(lastExclusive + 1).Append(']');
        }

        if (!string.IsNullOrEmpty(note))
        {
            builder.Append('\n').Append(note);
        }

        return ToolResult.Ok(builder.ToString(), $"{shown} line(s) from {relative}");
    }
}
