using System.Text.Json;
using MOSMOS.Core.Agents;
using MOSMOS.Models;
using MOSMOS.Tools;
using MOSMOS.Tools.Computer;
using MOSMOS.Tools.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MOSMOS.Tests.Tools;

public sealed class ComputerToolTests
{
    private static readonly byte[] JpegBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x01, 0x02, 0xFF, 0xD9];

    [Fact]
    public void AddMOSMOSComputer_RegistersAllDesktopToolsAndTheDispatcher()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMOSMOSComputer();

        using var provider = services.BuildServiceProvider();

        var dispatcher = provider.GetRequiredService<IToolDispatcher>();
        Assert.IsType<ToolRegistry>(dispatcher);
        Assert.IsAssignableFrom<IComputerAutomation>(provider.GetRequiredService<IComputerAutomation>());
        Assert.Equal(
            ["activate_window", "capture_screen", "get_ui_tree", "key_press", "list_windows", "mouse_click", "type_text"],
            provider.GetServices<ITool>().Select(tool => tool.Definition.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray());
        Assert.Equal(7, dispatcher.GetTools().Count);
        Assert.All(dispatcher.GetTools(), tool =>
        {
            Assert.False(string.IsNullOrWhiteSpace(tool.Description));
            using var schema = JsonDocument.Parse(tool.ParametersSchemaJson);
            Assert.Equal(JsonValueKind.Object, schema.RootElement.ValueKind);
            Assert.Equal("object", schema.RootElement.GetProperty("type").GetString());
        });
    }

    [Fact]
    public async Task CaptureScreen_DefaultCapture_SavesJpegAndAttachesImage()
    {
        using var workspace = new TempDirectory();
        var automation = new FakeComputerAutomation();
        var registry = CreateRegistry(automation);

        var result = await Dispatch(registry, workspace.Path, "capture_screen", "{}");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(new ScreenCaptureRequest(null, null, null, null, null), automation.LastCaptureRequest);
        Assert.Contains("Captured primary screen (800x600) (800x600 px).", result.Content, StringComparison.Ordinal);
        Assert.Contains("attached to your context as an image", result.Content, StringComparison.Ordinal);

        var image = Assert.Single(result.Images!);
        Assert.Equal("image/jpeg", image.MediaType);
        Assert.Equal(Convert.ToBase64String(JpegBytes), image.Base64Data);
        Assert.NotNull(image.Name);
        Assert.StartsWith(".mosmos/screenshots/screenshot-", image.Name, StringComparison.Ordinal);
        Assert.EndsWith(".jpg", image.Name, StringComparison.Ordinal);
        Assert.Contains(image.Name!, result.Content, StringComparison.Ordinal);
        Assert.Equal(JpegBytes, await File.ReadAllBytesAsync(Path.Combine(workspace.Path, image.Name!.Replace('/', Path.DirectorySeparatorChar))));
    }

    [Fact]
    public async Task CaptureScreen_DownscaledCapture_MentionsDownscaleInResult()
    {
        using var workspace = new TempDirectory();
        var automation = new FakeComputerAutomation
        {
            NextCapture = new ScreenCapture(JpegBytes, "image/jpeg", 1280, 720, 2560, 1440, "primary screen (2560x1440)"),
        };
        var registry = CreateRegistry(automation);

        var result = await Dispatch(registry, workspace.Path, "capture_screen", "{}");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains("downscaled to 1280x720 px from 2560x1440", result.Content, StringComparison.Ordinal);
        Assert.Contains("capture a region or window for detail", result.Content, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"region":{"x":10,"y":20,"width":300,"height":200}}""", null, 10, 20, 300, 200)]
    [InlineData("""{"window_handle":6699}""", 6699L, null, null, null, null)]
    [InlineData("""{"window_handle":"0x1A2B"}""", 6699L, null, null, null, null)]
    [InlineData("""{"window_handle":"6699"}""", 6699L, null, null, null, null)]
    public async Task CaptureScreen_TargetArguments_ReachAutomation(
        string argumentsJson, long? expectedHandle, int? x, int? y, int? width, int? height)
    {
        using var workspace = new TempDirectory();
        var automation = new FakeComputerAutomation();
        var registry = CreateRegistry(automation);

        var result = await Dispatch(registry, workspace.Path, "capture_screen", argumentsJson);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(new ScreenCaptureRequest(x, y, width, height, expectedHandle), automation.LastCaptureRequest);
    }

    [Fact]
    public async Task CaptureScreen_AutomationFailure_ReturnsCaptureFailedResult()
    {
        using var workspace = new TempDirectory();
        var automation = new FakeComputerAutomation { CaptureFailure = new ComputerAutomationException("The desktop is locked.") };
        var registry = CreateRegistry(automation);

        var result = await Dispatch(registry, workspace.Path, "capture_screen", "{}");

        Assert.False(result.Success);
        Assert.Equal("capture_failed", result.ErrorCode);
        Assert.Contains("The desktop is locked.", result.Content, StringComparison.Ordinal);
        Assert.Null(result.Images);
        Assert.Empty(Directory.Exists(Path.Combine(workspace.Path, ".mosmos", "screenshots"))
            ? Directory.GetFiles(Path.Combine(workspace.Path, ".mosmos", "screenshots"))
            : []);
    }

    [Fact]
    public async Task CaptureScreen_PrunesOldestScreenshotsBeyondRetentionLimit()
    {
        using var workspace = new TempDirectory();
        var directory = Path.Combine(workspace.Path, ".mosmos", "screenshots");
        Directory.CreateDirectory(directory);
        for (var i = 0; i < 41; i++)
        {
            await File.WriteAllBytesAsync(Path.Combine(directory, $"screenshot-20000101-000000-{i:000}.jpg"), [0x01]);
        }

        var registry = CreateRegistry(new FakeComputerAutomation());

        var result = await Dispatch(registry, workspace.Path, "capture_screen", "{}");

        Assert.True(result.Success, result.ErrorMessage);
        var remaining = Directory.GetFiles(directory, "screenshot-*.jpg");
        Assert.Equal(40, remaining.Length);
        Assert.False(File.Exists(Path.Combine(directory, "screenshot-20000101-000000-000.jpg")));
        Assert.False(File.Exists(Path.Combine(directory, "screenshot-20000101-000000-001.jpg")));
        Assert.True(File.Exists(Path.Combine(directory, "screenshot-20000101-000000-002.jpg")));
        Assert.True(File.Exists(Path.Combine(workspace.Path, result.Images![0].Name!.Replace('/', Path.DirectorySeparatorChar))));
    }

    [Fact]
    public async Task ListWindows_FormatsHandlesBoundsAndForegroundMarker()
    {
        using var workspace = new TempDirectory();
        var automation = new FakeComputerAutomation
        {
            Windows =
            [
                new ComputerWindow(0xABC, "Notes - Untitled", "notepad", 10, 20, 800, 600, true),
                new ComputerWindow(0xDEF, "Terminal", "app", 0, 0, 640, 480, false),
            ],
        };
        var registry = CreateRegistry(automation);

        var result = await Dispatch(registry, workspace.Path, "list_windows", "{}");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("2 visible window(s)", result.Summary);
        Assert.Contains("""handle=0xABC  notepad  "Notes - Untitled"  [10,20 800x600]  (foreground)""", result.Content, StringComparison.Ordinal);
        Assert.Contains("""handle=0xDEF  app  "Terminal"  [0,0 640x480]""", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("(foreground)", result.Content.Split('\n')[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListWindows_NoWindows_ReturnsEmptyMessage()
    {
        using var workspace = new TempDirectory();
        var registry = CreateRegistry(new FakeComputerAutomation());

        var result = await Dispatch(registry, workspace.Path, "list_windows", "{}");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains("No visible top-level windows", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetUiTree_DefaultsAndFilteredRequest_ReachAutomation()
    {
        using var workspace = new TempDirectory();
        var automation = new FakeComputerAutomation();
        var registry = CreateRegistry(automation);

        var defaults = await Dispatch(registry, workspace.Path, "get_ui_tree", "{}");
        Assert.True(defaults.Success, defaults.ErrorMessage);
        Assert.Equal(new UiTreeRequest(null, 5, 100, null), automation.LastUiTreeRequest);
        Assert.Equal("UI tree: 2 element(s) from window 0x123", defaults.Summary);
        Assert.Contains("Button name=Save", defaults.Content, StringComparison.Ordinal);

        var filtered = await Dispatch(registry, workspace.Path, "get_ui_tree",
            """{"window_handle":"0x1A2B","max_depth":3,"max_elements":50,"filter":"  Save  "}""");
        Assert.True(filtered.Success, filtered.ErrorMessage);
        Assert.Equal(new UiTreeRequest(0x1A2B, 3, 50, "Save"), automation.LastUiTreeRequest);
    }

    [Fact]
    public async Task ActivateWindow_ApprovedCall_ActivatesAndReportsHandle()
    {
        using var workspace = new TempDirectory();
        var automation = new FakeComputerAutomation();
        var registry = CreateRegistry(automation);
        var requests = new List<ToolApprovalRequest>();

        var result = await Dispatch(registry, workspace.Path, "activate_window", """{"window_handle":"0xABC"}""",
            (request, _) =>
            {
                requests.Add(request);
                return Task.FromResult(ToolApprovalDecision.Allow);
            });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal([0xABC], automation.Activated);
        Assert.Contains("0xABC", result.Content, StringComparison.Ordinal);
        var approval = Assert.Single(requests);
        Assert.Equal("activate_window", approval.ToolName);
        Assert.Equal("Activate desktop window", approval.Operation);
    }

    [Fact]
    public async Task MouseClick_ApprovedCall_NormalizesButtonAndClicks()
    {
        using var workspace = new TempDirectory();
        var automation = new FakeComputerAutomation();
        var registry = CreateRegistry(automation);

        var explicitResult = await Dispatch(registry, workspace.Path, "mouse_click",
            """{"x":120,"y":340,"button":"RIGHT","clicks":2}""", AllowApproval);
        var defaultResult = await Dispatch(registry, workspace.Path, "mouse_click", """{"x":5,"y":6}""", AllowApproval);

        Assert.True(explicitResult.Success, explicitResult.ErrorMessage);
        Assert.True(defaultResult.Success, defaultResult.ErrorMessage);
        Assert.Equal([(120, 340, "right", 2), (5, 6, "left", 1)], automation.Clicks);
        Assert.Contains("Clicked the right mouse button at (120, 340) 2 time(s)", explicitResult.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TypeText_ApprovedCall_TypesFullText()
    {
        using var workspace = new TempDirectory();
        var automation = new FakeComputerAutomation();
        var registry = CreateRegistry(automation);

        var result = await Dispatch(registry, workspace.Path, "type_text", """{"text":"hello \u2713"}""", AllowApproval);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(["hello \u2713"], automation.Typed);
        Assert.Contains("Typed 7 character(s)", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KeyPress_ApprovedCall_NormalizesAliasesAndRepeats()
    {
        using var workspace = new TempDirectory();
        var automation = new FakeComputerAutomation();
        var registry = CreateRegistry(automation);

        var result = await Dispatch(registry, workspace.Path, "key_press", """{"keys":["Control","S"],"repeat":2}""", AllowApproval);

        Assert.True(result.Success, result.ErrorMessage);
        var pressed = Assert.Single(automation.PressedKeys);
        Assert.Equal(["ctrl", "s"], pressed.Keys);
        Assert.Equal(2, pressed.Repeat);
        Assert.Contains("Pressed ctrl+s (2 time(s))", result.Content, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("activate_window", """{"window_handle":7}""", "Activate desktop window")]
    [InlineData("mouse_click", """{"x":1,"y":2}""", "Click on the screen")]
    [InlineData("type_text", """{"text":"hi"}""", "Type text on the desktop")]
    [InlineData("key_press", """{"keys":["enter"]}""", "Press keys on the desktop")]
    public async Task InputTools_RequireApprovalAndDoNothingWhenDenied(string toolName, string argumentsJson, string expectedOperation)
    {
        using var workspace = new TempDirectory();
        var automation = new FakeComputerAutomation();
        var registry = CreateRegistry(automation);

        var denied = await Dispatch(registry, workspace.Path, toolName, argumentsJson,
            (_, _) => Task.FromResult(ToolApprovalDecision.Deny("User declined the operation.")));
        Assert.False(denied.Success);
        Assert.Equal("approval_denied", denied.ErrorCode);
        Assert.Equal(0, automation.Calls);

        var noHandler = await Dispatch(registry, workspace.Path, toolName, argumentsJson);
        Assert.False(noHandler.Success);
        Assert.Equal("approval_denied", noHandler.ErrorCode);
        Assert.Equal(0, automation.Calls);

        ToolApprovalRequest? seen = null;
        var allowed = await Dispatch(registry, workspace.Path, toolName, argumentsJson, (request, _) =>
        {
            seen = request;
            return Task.FromResult(ToolApprovalDecision.Allow);
        });
        Assert.True(allowed.Success, allowed.ErrorMessage);
        Assert.NotNull(seen);
        Assert.Equal(toolName, seen!.ToolName);
        Assert.Equal(expectedOperation, seen.Operation);
        Assert.Equal(1, automation.Calls);
    }

    [Fact]
    public async Task InputTools_AreDeniedInReadOnlyModeWithoutAskingForApproval()
    {
        using var workspace = new TempDirectory();
        var automation = new FakeComputerAutomation();
        var registry = CreateRegistry(automation);
        var policy = ToolPermissionPolicy.Default with { ReadOnly = true };
        var asked = false;

        foreach (var (toolName, argumentsJson) in new[]
        {
            ("activate_window", """{"window_handle":7}"""),
            ("mouse_click", """{"x":1,"y":2}"""),
            ("type_text", """{"text":"hi"}"""),
            ("key_press", """{"keys":["enter"]}"""),
        })
        {
            var result = await Dispatch(registry, workspace.Path, toolName, argumentsJson, (_, _) =>
            {
                asked = true;
                return Task.FromResult(ToolApprovalDecision.Allow);
            }, policy);

            Assert.False(result.Success);
            Assert.Equal("read_only_restricted", result.ErrorCode);
        }

        Assert.False(asked);
        Assert.Equal(0, automation.Calls);
    }

    [Fact]
    public async Task ObservationTools_RunWithoutApprovalAndAreAllowedInReadOnlyMode()
    {
        using var workspace = new TempDirectory();
        var automation = new FakeComputerAutomation();
        var registry = CreateRegistry(automation);
        var policy = ToolPermissionPolicy.Default with { ReadOnly = true };
        var asked = false;
        Func<ToolApprovalRequest, CancellationToken, Task<ToolApprovalDecision>> handler = (_, _) =>
        {
            asked = true;
            return Task.FromResult(ToolApprovalDecision.Deny());
        };

        foreach (var (toolName, argumentsJson) in new[]
        {
            ("capture_screen", "{}"),
            ("list_windows", "{}"),
            ("get_ui_tree", "{}"),
        })
        {
            var result = await Dispatch(registry, workspace.Path, toolName, argumentsJson, handler, policy);
            Assert.True(result.Success, result.ErrorMessage);
        }

        Assert.False(asked);
        Assert.Equal(3, automation.Calls);
    }

    [Fact]
    public async Task UnsupportedPlatform_ReturnsComputerUnsupportedForEveryTool()
    {
        using var workspace = new TempDirectory();
        var automation = new FakeComputerAutomation
        {
            IsSupported = false,
            UnsupportedMessage = "Desktop capture is only supported on Windows.",
        };
        var registry = CreateRegistry(automation);

        foreach (var (toolName, argumentsJson) in new[]
        {
            ("capture_screen", "{}"),
            ("list_windows", "{}"),
            ("get_ui_tree", "{}"),
            ("activate_window", """{"window_handle":7}"""),
            ("mouse_click", """{"x":1,"y":2}"""),
            ("type_text", """{"text":"hi"}"""),
            ("key_press", """{"keys":["enter"]}"""),
        })
        {
            var result = await Dispatch(registry, workspace.Path, toolName, argumentsJson, AllowApproval);

            Assert.False(result.Success);
            Assert.Equal("computer_unsupported", result.ErrorCode);
            Assert.Contains("Desktop capture is only supported on Windows.", result.Content, StringComparison.Ordinal);
        }

        Assert.Equal(0, automation.Calls);
    }

    [Theory]
    [InlineData("capture_screen", """{"region":{"x":0,"y":0,"width":10}}""", "height")]
    [InlineData("capture_screen", """{"region":{"x":0,"y":0,"width":10,"height":10,"z":1}}""", "Unknown region property")]
    [InlineData("capture_screen", """{"region":[1,2,3,4]}""", "must be an object")]
    [InlineData("capture_screen", """{"window_handle":"nope"}""", "window handle")]
    [InlineData("capture_screen", """{"window_handle":0}""", "positive")]
    [InlineData("capture_screen", """{"window_handle":true}""", "window handle")]
    [InlineData("capture_screen", """{"region":{"x":0,"y":0,"width":0,"height":10}}""", "region must have")]
    [InlineData("capture_screen", """{"window_handle":123,"region":{"x":0,"y":0,"width":10,"height":10}}""", "not both")]
    [InlineData("capture_screen", """{"extra":1}""", "Unknown argument 'extra'")]
    [InlineData("list_windows", """{"anything":1}""", "takes no arguments")]
    [InlineData("get_ui_tree", """{"max_depth":0}""", "max_depth")]
    [InlineData("get_ui_tree", """{"max_depth":11}""", "max_depth")]
    [InlineData("get_ui_tree", """{"max_elements":301}""", "max_elements")]
    [InlineData("get_ui_tree", """{"filter":42}""", "filter")]
    [InlineData("get_ui_tree", """{"window_handle":-5}""", "positive")]
    [InlineData("get_ui_tree", """{"other":1}""", "Unknown argument 'other'")]
    [InlineData("activate_window", "{}", "window_handle")]
    [InlineData("activate_window", """{"window_handle":0}""", "positive")]
    [InlineData("activate_window", """{"window_handle":"xyz"}""", "window handle")]
    [InlineData("activate_window", """{"window_handle":5,"other":1}""", "Unknown argument 'other'")]
    [InlineData("mouse_click", """{"y":2}""", "x")]
    [InlineData("mouse_click", """{"x":"1","y":2}""", "x")]
    [InlineData("mouse_click", """{"x":1,"y":2,"button":"back"}""", "button")]
    [InlineData("mouse_click", """{"x":1,"y":2,"clicks":0}""", "clicks")]
    [InlineData("mouse_click", """{"x":1,"y":2,"clicks":4}""", "clicks")]
    [InlineData("mouse_click", """{"x":100001,"y":2}""", "within")]
    [InlineData("mouse_click", """{"x":1,"y":2,"z":3}""", "Unknown argument 'z'")]
    [InlineData("type_text", "{}", "text")]
    [InlineData("type_text", """{"text":""}""", "1 to 4000")]
    [InlineData("type_text", """{"text":42}""", "text")]
    [InlineData("type_text", """{"text":"hi","other":1}""", "Unknown argument 'other'")]
    [InlineData("key_press", """{"keys":[]}""", "keys")]
    [InlineData("key_press", """{"keys":"ctrl+s"}""", "keys")]
    [InlineData("key_press", """{"keys":["ctrl","s","a","b","c","d","e"]}""", "keys")]
    [InlineData("key_press", """{"keys":["banana"]}""", "Unknown key name 'banana'")]
    [InlineData("key_press", """{"keys":[1]}""", "must be a string")]
    [InlineData("key_press", """{"keys":["enter"],"repeat":0}""", "repeat")]
    [InlineData("key_press", """{"keys":["enter"],"repeat":11}""", "repeat")]
    [InlineData("key_press", """{"keys":["enter"],"extra":1}""", "Unknown argument 'extra'")]
    public void ValidateArguments_RejectsInvalidComputerToolInput(string toolName, string argumentsJson, string expectedFragment)
    {
        var validation = CreateTool(toolName, new FakeComputerAutomation()).ValidateArguments(argumentsJson);

        Assert.False(validation.IsValid);
        Assert.Contains(expectedFragment, validation.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateArguments_RejectsOversizedText()
    {
        var tool = new TypeTextTool(new FakeComputerAutomation());

        var validation = tool.ValidateArguments(JsonSerializer.Serialize(new { text = new string('a', 4001) }));

        Assert.False(validation.IsValid);
        Assert.Contains("1 to 4000", validation.ErrorMessage!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a", 0x41, false)]
    [InlineData("Z", 0x5A, false)]
    [InlineData("5", 0x35, false)]
    [InlineData("f1", 0x70, false)]
    [InlineData("f12", 0x7B, false)]
    [InlineData("f24", 0x87, false)]
    [InlineData("enter", 0x0D, false)]
    [InlineData("delete", 0x2E, true)]
    [InlineData("win", 0x5B, true)]
    [InlineData("left", 0x25, true)]
    [InlineData("pageup", 0x21, true)]
    [InlineData("ctrl", 0x11, false)]
    public void ComputerKeys_ResolvesSupportedNamesToVirtualKeys(string key, int expectedVirtualKey, bool expectedExtended)
    {
        Assert.True(ComputerKeys.TryResolve(key, out var virtualKey, out var extended));
        Assert.Equal(expectedVirtualKey, virtualKey);
        Assert.Equal(expectedExtended, extended);
    }

    [Theory]
    [InlineData("  Control ", "ctrl")]
    [InlineData("ESCAPE", "esc")]
    [InlineData("Return", "enter")]
    [InlineData("Del", "delete")]
    [InlineData("Cmd", "win")]
    [InlineData("Option", "alt")]
    [InlineData("PrtSc", "printscreen")]
    [InlineData("F24", "f24")]
    public void ComputerKeys_NormalizesAliases(string raw, string expected)
    {
        Assert.True(ComputerKeys.TryNormalize(raw, out var normalized, out var error));
        Assert.Null(error);
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("f25")]
    [InlineData("f0")]
    [InlineData("ctrl+s")]
    [InlineData("banana")]
    public void ComputerKeys_RejectsUnknownOrEmptyKeys(string? raw)
    {
        Assert.False(ComputerKeys.TryNormalize(raw, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    private static Task<ToolApprovalDecision> AllowApproval(ToolApprovalRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(ToolApprovalDecision.Allow);

    private static ToolRegistry CreateRegistry(IComputerAutomation automation) => new(
        [
            new CaptureScreenTool(automation),
            new ListWindowsTool(automation),
            new GetUiTreeTool(automation),
            new ActivateWindowTool(automation),
            new MouseClickTool(automation),
            new TypeTextTool(automation),
            new KeyPressTool(automation),
        ],
        NullLogger<ToolRegistry>.Instance);

    private static ITool CreateTool(string toolName, IComputerAutomation automation) => toolName switch
    {
        "capture_screen" => new CaptureScreenTool(automation),
        "list_windows" => new ListWindowsTool(automation),
        "get_ui_tree" => new GetUiTreeTool(automation),
        "activate_window" => new ActivateWindowTool(automation),
        "mouse_click" => new MouseClickTool(automation),
        "type_text" => new TypeTextTool(automation),
        "key_press" => new KeyPressTool(automation),
        _ => throw new ArgumentOutOfRangeException(nameof(toolName)),
    };

    private static Task<ToolResult> Dispatch(
        ToolRegistry registry,
        string workspaceRoot,
        string toolName,
        string argumentsJson,
        Func<ToolApprovalRequest, CancellationToken, Task<ToolApprovalDecision>>? approval = null,
        ToolPermissionPolicy? policy = null) =>
        registry.DispatchAsync(
            new ToolCall("call-1", toolName, argumentsJson),
            new ToolExecutionContext
            {
                WorkspaceRoot = workspaceRoot,
                TaskId = "computer-test",
                ApprovalHandler = approval,
                PermissionPolicy = policy,
            });

    private sealed class FakeComputerAutomation : IComputerAutomation
    {
        public bool IsSupported { get; set; } = true;

        public string UnsupportedMessage { get; set; } = "Desktop automation is not supported on this platform.";

        public ScreenCapture NextCapture { get; set; } =
            new(JpegBytes, "image/jpeg", 800, 600, 800, 600, "primary screen (800x600)");

        public Exception? CaptureFailure { get; set; }

        public ScreenCaptureRequest? LastCaptureRequest { get; private set; }

        public IReadOnlyList<ComputerWindow> Windows { get; set; } = [];

        public UiTreeResult NextUiTree { get; set; } =
            new("Window \"App\"\n  Button name=Save id=save [10,20 80x24]", 2, false, "window 0x123");

        public UiTreeRequest? LastUiTreeRequest { get; private set; }

        public List<long> Activated { get; } = [];

        public List<(int X, int Y, string Button, int Clicks)> Clicks { get; } = [];

        public List<string> Typed { get; } = [];

        public List<(IReadOnlyList<string> Keys, int Repeat)> PressedKeys { get; } = [];

        public int Calls { get; private set; }

        public ScreenCapture CaptureScreen(ScreenCaptureRequest request)
        {
            Calls++;
            LastCaptureRequest = request;
            if (CaptureFailure is not null)
            {
                throw CaptureFailure;
            }

            return NextCapture;
        }

        public IReadOnlyList<ComputerWindow> ListWindows()
        {
            Calls++;
            return Windows;
        }

        public UiTreeResult ReadUiTree(UiTreeRequest request)
        {
            Calls++;
            LastUiTreeRequest = request;
            return NextUiTree;
        }

        public void ActivateWindow(long windowHandle)
        {
            Calls++;
            Activated.Add(windowHandle);
        }

        public void Click(int x, int y, string button, int clickCount)
        {
            Calls++;
            Clicks.Add((x, y, button, clickCount));
        }

        public void TypeText(string text)
        {
            Calls++;
            Typed.Add(text);
        }

        public void PressKeys(IReadOnlyList<string> keys, int repeat)
        {
            Calls++;
            PressedKeys.Add((keys.ToArray(), repeat));
        }
    }
}
