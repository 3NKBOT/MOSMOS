using System.Text.Json;
using System.Text.RegularExpressions;
using MOSMOS.Core.Agents;
using MOSMOS.Models;
using Microsoft.Extensions.Logging;

namespace MOSMOS.Core.Mcp;

/// <summary>
/// Adds tools discovered from an MCP server to the local tool registry. MCP tools are treated as external side-effecting
/// calls: they always run sequentially and require explicit approval through the active tool context.
/// </summary>
public sealed partial class McpToolDispatcher(
    IToolDispatcher inner,
    IMcpClient client,
    Func<bool> isEnabled,
    ILogger<McpToolDispatcher> logger) : IToolDispatcher
{
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly object _toolsLock = new();
    private IReadOnlyList<ToolDefinition> _mcpTools = [];
    private IReadOnlyDictionary<string, ToolDefinition> _mcpByName =
        new Dictionary<string, ToolDefinition>(StringComparer.OrdinalIgnoreCase);

    /// <summary>True when an MCP server is configured and its tool list is active.</summary>
    public bool HasMcpTools
    {
        get
        {
            lock (_toolsLock)
            {
                return _mcpTools.Count > 0;
            }
        }
    }

    private (IReadOnlyList<ToolDefinition> Tools, IReadOnlyDictionary<string, ToolDefinition> ByName) SnapshotTools()
    {
        lock (_toolsLock)
        {
            return (_mcpTools, _mcpByName);
        }
    }

    /// <summary>Fetches the tool list from the configured MCP server. When MCP is disabled the cached list is cleared.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (!isEnabled())
        {
            await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                SetTools([]);
            }
            finally
            {
                _refreshGate.Release();
            }

            return;
        }

        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!isEnabled())
            {
                SetTools([]);
                return;
            }
            var bridge = new McpToolBridge(client);
            var discovered = await bridge.GetToolDefinitionsAsync(cancellationToken).ConfigureAwait(false);
            var localNames = inner.GetTools().Select(tool => tool.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var accepted = new List<ToolDefinition>();
            foreach (var tool in discovered)
            {
                var name = tool.Name?.Trim() ?? string.Empty;
                if (!ToolNamePattern().IsMatch(name))
                {
                    logger.LogWarning("Ignoring MCP tool with unsupported name '{ToolName}'.", tool.Name);
                    continue;
                }

                if (localNames.Contains(name) || accepted.Any(existing => string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase)))
                {
                    logger.LogWarning("Ignoring MCP tool '{ToolName}' because its name is already in use.", name);
                    continue;
                }

                accepted.Add(tool with { Name = name });
            }

            if (!isEnabled())
            {
                SetTools([]);
                return;
            }

            SetTools(accepted);
            logger.LogInformation("Loaded {Count} MCP tool definition(s).", accepted.Count);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            SetTools([]);
            logger.LogWarning(ex, "Could not load MCP tools; continuing with local tools only.");
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public IReadOnlyList<ToolDefinition> GetTools() => inner.GetTools().Concat(SnapshotTools().Tools).ToArray();

    public ToolCallValidation Validate(ToolCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        var name = call.Name?.Trim() ?? string.Empty;
        if (!SnapshotTools().ByName.ContainsKey(name))
        {
            return inner.Validate(call);
        }

        if (!IsJsonObject(call.ArgumentsJson))
        {
            return ToolCallValidation.Invalid(
                "invalid_arguments",
                $"Invalid arguments for MCP tool '{name}': arguments must be a JSON object.");
        }

        return ToolCallValidation.Valid;
    }

    public async Task<ToolResult> DispatchAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);

        var name = call.Name?.Trim() ?? string.Empty;
        if (!SnapshotTools().ByName.ContainsKey(name))
        {
            return await inner.DispatchAsync(call, context, cancellationToken).ConfigureAwait(false);
        }

        var validation = Validate(call);
        if (!validation.IsValid)
        {
            return ToolResult.Fail(validation.ErrorCode ?? "invalid_tool_call", validation.ErrorMessage ?? "The tool call was rejected.");
        }

        var policy = context.PermissionPolicy ?? ToolPermissionPolicy.Default;
        var permission = ToolPermissionEvaluator.Evaluate(policy, name);
        if (permission.Verdict == ToolPermissionVerdict.Deny)
        {
            logger.LogWarning(
                "MCP tool {ToolName} was denied by policy [{Code}]: {Reason}",
                name,
                permission.Code,
                permission.Reason);
            return ToolResult.Fail(permission.Code, permission.Reason ?? $"MCP tool '{name}' is denied by policy.");
        }

        if (permission.Verdict == ToolPermissionVerdict.Ask)
        {
            if (context.ApprovalHandler is null)
            {
                return ToolResult.Fail("approval_required", $"MCP tool '{name}' requires explicit user approval.");
            }

            var decision = await context.ApprovalHandler(
                new ToolApprovalRequest
                {
                    ToolName = name,
                    Operation = "Run MCP tool",
                    Path = "MCP server",
                    Details = $"Arguments: {Clip(call.ArgumentsJson, 600)}",
                },
                cancellationToken).ConfigureAwait(false);
            if (!decision.Approved)
            {
                return ToolResult.Fail("approval_denied", decision.Reason ?? "The user declined the MCP tool call.");
            }
        }

        try
        {
            var bridge = new McpToolBridge(client);
            return await bridge.InvokeAsync(call with { Name = name }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "MCP tool {ToolName} failed.", name);
            return ToolResult.Fail("mcp_error", $"MCP tool '{name}' failed: {ex.Message}");
        }
    }

    private void SetTools(IReadOnlyList<ToolDefinition> tools)
    {
        var byName = tools.ToDictionary(tool => tool.Name, StringComparer.OrdinalIgnoreCase);
        lock (_toolsLock)
        {
            _mcpTools = tools;
            _mcpByName = byName;
        }
    }

    private static bool IsJsonObject(string? json)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string Clip(string? text, int max)
    {
        var value = text ?? string.Empty;
        return value.Length <= max ? value : value[..max] + "…";
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex ToolNamePattern();
}
