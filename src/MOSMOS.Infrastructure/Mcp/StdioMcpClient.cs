using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MOSMOS.Core.Mcp;
using MOSMOS.Models;

namespace MOSMOS.Infrastructure.Mcp;

/// <summary>
/// MCP client over a child process's standard input/output using newline-delimited JSON-RPC 2.0.
/// </summary>
public sealed class StdioMcpClient : IMcpClient, IDisposable
{
    private readonly string _command;
    private readonly string _arguments;
    private readonly string? _workingDirectory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _process;
    private int _nextId;

    public StdioMcpClient(string command, string arguments = "", string? workingDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        _command = command;
        _arguments = arguments ?? string.Empty;
        _workingDirectory = workingDirectory;
    }

    public async Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(CancellationToken cancellationToken = default)
    {
        var result = await SendRequestAsync("tools/list", new JsonObject(), cancellationToken).ConfigureAwait(false);
        var tools = new List<McpToolDescriptor>();
        if (result?["tools"] is JsonArray array)
        {
            foreach (var item in array.OfType<JsonObject>())
            {
                var name = item["name"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var description = item["description"]?.GetValue<string>() ?? string.Empty;
                var schema = item["inputSchema"]?.ToJsonString() ?? "{}";
                tools.Add(new McpToolDescriptor(name, description, schema));
            }
        }

        return tools;
    }

    public async Task<ToolResult> CallToolAsync(
        string toolName,
        string argumentsJson,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);

        JsonNode? argsNode;
        try
        {
            argsNode = string.IsNullOrWhiteSpace(argumentsJson)
                ? new JsonObject()
                : JsonNode.Parse(argumentsJson);
        }
        catch (JsonException ex)
        {
            return ToolResult.Fail("invalid_arguments", $"Invalid JSON arguments: {ex.Message}");
        }

        var @params = new JsonObject
        {
            ["name"] = toolName,
            ["arguments"] = argsNode ?? new JsonObject(),
        };

        try
        {
            var result = await SendRequestAsync("tools/call", @params, cancellationToken).ConfigureAwait(false);
            var isError = result?["isError"]?.GetValue<bool>() ?? false;
            var text = ExtractText(result);
            return isError
                ? ToolResult.Fail("mcp_tool_error", string.IsNullOrWhiteSpace(text) ? "MCP tool returned an error." : text)
                : ToolResult.Ok(text);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolResult.Fail("mcp_transport_error", ex.Message);
        }
    }

    private async Task<JsonNode?> SendRequestAsync(string method, JsonObject @params, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var process = EnsureProcessStarted();
            var id = Interlocked.Increment(ref _nextId);
            var request = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method,
                ["params"] = @params,
            };

            await process.StandardInput.WriteLineAsync(request.ToJsonString()).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);

            while (true)
            {
                var line = await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    throw new IOException("MCP stdio process closed stdout unexpectedly.");
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                var response = JsonNode.Parse(line) as JsonObject;
                if (response is null)
                {
                    continue;
                }

                if (response["error"] is JsonObject errorObj)
                {
                    var message = errorObj["message"]?.GetValue<string>() ?? "Unknown MCP error.";
                    throw new InvalidOperationException(message);
                }

                return response["result"];
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private Process EnsureProcessStarted()
    {
        if (_process is { HasExited: false })
        {
            return _process;
        }

        _process?.Dispose();
        var psi = new ProcessStartInfo
        {
            FileName = _command,
            Arguments = _arguments,
            WorkingDirectory = string.IsNullOrWhiteSpace(_workingDirectory) ? Environment.CurrentDirectory : _workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };

        _process = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start MCP process '{_command}'.");
        return _process;
    }

    private static string ExtractText(JsonNode? result)
    {
        if (result?["content"] is not JsonArray content)
        {
            return result?.ToJsonString() ?? string.Empty;
        }

        var sb = new StringBuilder();
        foreach (var item in content.OfType<JsonObject>())
        {
            var text = item["text"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(text))
            {
                if (sb.Length > 0)
                {
                    sb.AppendLine();
                }

                sb.Append(text);
            }
        }

        return sb.ToString();
    }

    public void Dispose()
    {
        if (_process is { HasExited: false } proc)
        {
            try
            {
                proc.Kill(entireProcessTree: true);
            }
            catch
            {
                // Best effort on shutdown.
            }
        }

        _process?.Dispose();
        _gate.Dispose();
    }
}
