using MOSMOS.Infrastructure.Mcp;
using Xunit;

namespace MOSMOS.Tests.Infrastructure;

public sealed class StdioMcpClientTests
{
    [Fact]
    public async Task ListToolsAndCallTool_WorkOverStdioProcess()
    {
        const string script =
            "$ErrorActionPreference='Stop';" +
            "while($null -ne ($line=[Console]::In.ReadLine())){" +
            "if([string]::IsNullOrWhiteSpace($line)){continue};" +
            "$req=$line|ConvertFrom-Json;" +
            "if($req.method -eq 'tools/list'){" +
            "@{jsonrpc='2.0';id=$req.id;result=@{tools=@(@{name='echo_tool';description='Echoes input';inputSchema=@{type='object'}})}}|ConvertTo-Json -Compress -Depth 6" +
            "}elseif($req.method -eq 'tools/call'){" +
            "@{jsonrpc='2.0';id=$req.id;result=@{content=@(@{type='text';text=('echo:'+$req.params.arguments.msg)})}}|ConvertTo-Json -Compress -Depth 6" +
            "}}";

        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
        using var client = new StdioMcpClient("powershell", $"-NoProfile -NonInteractive -InputFormat Text -EncodedCommand {encoded}");

        var tools = await client.ListToolsAsync();
        var tool = Assert.Single(tools);
        Assert.Equal("echo_tool", tool.Name);
        Assert.Equal("Echoes input", tool.Description);

        var result = await client.CallToolAsync("echo_tool", "{\"msg\":\"hello\"}");
        Assert.True(result.Success);
        Assert.Equal("echo:hello", result.Content);
    }
}
