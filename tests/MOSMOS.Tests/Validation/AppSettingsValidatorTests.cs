using MOSMOS.Core.Validation;
using MOSMOS.Models;

namespace MOSMOS.Tests.Validation;

public sealed class AppSettingsValidatorTests
{
    [Theory]
    [InlineData(1, true)]
    [InlineData(30, true)]
    [InlineData(50, true)]
    [InlineData(51, true)]
    [InlineData(0, true)]
    [InlineData(10000, true)]
    [InlineData(-1, false)]
    [InlineData(10001, false)]
    public void Validate_AgentIterationLimit_UsesConfiguredRange(int limit, bool valid)
    {
        var issues = AppSettingsValidator.Validate(AppSettingsDefaults.Create() with { AgentMaxIterations = limit });
        Assert.Equal(valid, issues.Count == 0);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(10_000_000, true)]
    [InlineData(-1, false)]
    [InlineData(10_000_001, false)]
    public void Validate_AgentTokenBudget_UsesConfiguredRange(int budget, bool valid)
    {
        var issues = AppSettingsValidator.Validate(AppSettingsDefaults.Create() with { AgentMaxTotalTokens = budget });
        Assert.Equal(valid, issues.Count == 0);
    }

    [Fact]
    public void Validate_DefaultSettings_AreValid()
    {
        var issues = AppSettingsValidator.Validate(AppSettingsDefaults.Create());

        Assert.Empty(issues);
    }

    [Fact]
    public void Validate_RequiresAtLeastOneProvider()
    {
        var settings = AppSettingsDefaults.Create() with { Providers = [] };

        var issues = AppSettingsValidator.Validate(settings);

        var issue = Assert.Single(issues);
        Assert.Contains("At least one provider", issue, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_RejectsDuplicateProviderIdsIgnoringCase()
    {
        var defaults = AppSettingsDefaults.Create();
        var duplicate = defaults.Providers[0] with { Id = "OLLAMA-LOCAL", DisplayName = "Duplicate" };
        var settings = defaults with { Providers = [defaults.Providers[0], duplicate] };

        var issues = AppSettingsValidator.Validate(settings);

        var issue = Assert.Single(issues);
        Assert.Contains("used more than once", issue, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_RejectsInvalidUrlsAndTimeouts()
    {
        var defaults = AppSettingsDefaults.Create();
        var settings = defaults with
        {
            Providers =
            [
                defaults.Providers[0] with { BaseUrl = "ftp://localhost:11434" },
                defaults.Providers[1] with { BaseUrl = "https://api.example.test/v1?key=1", TimeoutSeconds = 1 },
            ],
        };

        var issues = AppSettingsValidator.Validate(settings);

        Assert.Equal(3, issues.Count);
        Assert.Contains(issues, issue => issue.Contains("Ollama (local)", StringComparison.Ordinal) && issue.Contains("base URL", StringComparison.Ordinal));
        Assert.Contains(issues, issue => issue.Contains("OpenAI-compatible", StringComparison.Ordinal) && issue.Contains("base URL", StringComparison.Ordinal));
        Assert.Contains(issues, issue => issue.Contains("OpenAI-compatible", StringComparison.Ordinal) && issue.Contains("timeout", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_ProviderLocalModelControls_AcceptsValidValues()
    {
        var defaults = AppSettingsDefaults.Create();
        var settings = defaults with
        {
            Providers =
            [
                defaults.Providers[0] with
                {
                    ContextWindowTokens = 16384,
                    MaxOutputTokens = 4096,
                    ReasoningEffort = "off",
                    KeepAlive = "-1",
                },
                defaults.Providers[1] with { ReasoningEffort = "", KeepAlive = "30m" },
            ],
        };

        Assert.Empty(AppSettingsValidator.Validate(settings));
    }

    [Fact]
    public void Validate_ProviderLocalModelControls_RejectsInvalidValues()
    {
        var defaults = AppSettingsDefaults.Create();
        var settings = defaults with
        {
            Providers =
            [
                defaults.Providers[0] with
                {
                    ContextWindowTokens = 8192,
                    MaxOutputTokens = 8192,
                    ReasoningEffort = "extreme",
                    KeepAlive = "forever",
                },
            ],
        };

        var issues = AppSettingsValidator.Validate(settings);

        Assert.Equal(3, issues.Count);
        Assert.Contains(issues, issue => issue.Contains("max output tokens must be less than the context capacity", StringComparison.Ordinal));
        Assert.Contains(issues, issue => issue.Contains("reasoning effort", StringComparison.Ordinal));
        Assert.Contains(issues, issue => issue.Contains("keep-alive", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("30m")]
    [InlineData("1.5h")]
    [InlineData("500ms")]
    public void IsValidKeepAlive_AcceptsOllamaDurations(string value)
    {
        Assert.True(AppSettingsValidator.IsValidKeepAlive(value));
    }

    [Theory]
    [InlineData("forever")]
    [InlineData("m")]
    [InlineData("--1")]
    [InlineData("1d")]
    [InlineData("30 m")]
    public void IsValidKeepAlive_RejectsMalformedDurations(string value)
    {
        Assert.False(AppSettingsValidator.IsValidKeepAlive(value));
    }

    [Theory]
    [InlineData(-0.01)]
    [InlineData(2.01)]
    [InlineData(double.NaN)]
    public void Validate_RejectsTemperatureOutsideRange(double temperature)
    {
        var settings = AppSettingsDefaults.Create() with { Temperature = temperature };

        var issues = AppSettingsValidator.Validate(settings);

        var issue = Assert.Single(issues);
        Assert.Contains("Temperature", issue, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(2, true)]
    [InlineData(5, true)]
    [InlineData(-1, false)]
    [InlineData(6, false)]
    public void Validate_RequestRetries_UsesConfiguredRange(int retries, bool valid)
    {
        var issues = AppSettingsValidator.Validate(AppSettingsDefaults.Create() with { RequestRetries = retries });
        Assert.Equal(valid, issues.Count == 0);
        if (!valid)
        {
            Assert.Contains(issues, issue => issue.Contains("Request retries", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Validate_AcceptsConfiguredFallbackPair()
    {
        var settings = AppSettingsDefaults.Create() with
        {
            FallbackProviderId = "anthropic",
            FallbackModelId = "claude-sonnet-4-5",
        };

        Assert.Empty(AppSettingsValidator.Validate(settings));
    }

    [Theory]
    [InlineData(1500, true)]
    [InlineData(6000, true)]
    [InlineData(20000, true)]
    [InlineData(1499, false)]
    [InlineData(20001, false)]
    public void Validate_ContextReferenceBudget_UsesConfiguredRange(int budget, bool valid)
    {
        var issues = AppSettingsValidator.Validate(
            AppSettingsDefaults.Create() with { ContextReferenceBudgetCharacters = budget });
        Assert.Equal(valid, issues.Count == 0);
        if (!valid)
        {
            Assert.Contains(issues, issue => issue.Contains("Context reference budget", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Validate_DefaultProtectedPathsIncludeGitAndMosmosFolders()
    {
        var settings = AppSettingsDefaults.Create();

        Assert.Equal([".git/**", ".mosmos/**"], settings.ProtectedPaths);
    }

    [Fact]
    public void Validate_AcceptsValidPermissionRulesCommandPatternsProtectedPathsAndTrustedWorkspaces()
    {
        using var temp = new TempDirectory();
        var settings = AppSettingsDefaults.Create() with
        {
            ToolPermissionRules =
            [
                new ToolPermissionRule { Action = ToolPermissionAction.Deny, Tool = "run_command" },
                new ToolPermissionRule { Action = ToolPermissionAction.Ask, Tool = "edit_file", PathPattern = "src/**/*.cs" },
                new ToolPermissionRule { Action = ToolPermissionAction.Allow, Tool = "mcp_echo", PathPattern = "docs/*" },
                new ToolPermissionRule { Action = ToolPermissionAction.Deny, Tool = "*", PathPattern = "secrets/**" },
            ],
            AllowedCommands = ["dotnet build*", "git status"],
            DeniedCommands = ["rm *", "git push*"],
            ProtectedPaths = [".git/**", ".mosmos/**", "secrets/**"],
            TrustedWorkspacePaths = [temp.Path],
        };

        var issues = AppSettingsValidator.Validate(settings);

        Assert.Empty(issues);
    }

    [Fact]
    public void Validate_RejectsInvalidPermissionRules()
    {
        var defaults = AppSettingsDefaults.Create();
        var cases = new[]
        {
            (new ToolPermissionRule { Action = (ToolPermissionAction)99, Tool = "read_file" }, "action"),
            (new ToolPermissionRule { Action = ToolPermissionAction.Deny, Tool = "" }, "tool"),
            (new ToolPermissionRule { Action = ToolPermissionAction.Deny, Tool = "bad tool" }, "tool"),
            (new ToolPermissionRule { Action = ToolPermissionAction.Deny, Tool = "mcp:echo" }, "tool"),
            (new ToolPermissionRule { Action = ToolPermissionAction.Deny, Tool = "read_file", PathPattern = "../escape" }, "path pattern"),
            (new ToolPermissionRule { Action = ToolPermissionAction.Deny, Tool = "read_file", PathPattern = "/rooted" }, "path pattern"),
            (new ToolPermissionRule { Action = ToolPermissionAction.Deny, Tool = "read_file", PathPattern = @"C:\rooted" }, "path pattern"),
            (new ToolPermissionRule { Action = ToolPermissionAction.Deny, Tool = "read_file", PathPattern = "src/../escape" }, "path pattern"),
        };

        foreach (var (rule, expectedFragment) in cases)
        {
            var issues = AppSettingsValidator.Validate(defaults with { ToolPermissionRules = [rule] });
            var issue = Assert.Single(issues);
            Assert.Contains(expectedFragment, issue, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Validate_RejectsInvalidCommandPatternsAndProtectedPaths()
    {
        var defaults = AppSettingsDefaults.Create();

        var denied = AppSettingsValidator.Validate(defaults with { DeniedCommands = ["tab\there"] });
        var allowed = AppSettingsValidator.Validate(defaults with { AllowedCommands = ["line\nbreak"] });
        var protectedTraversal = AppSettingsValidator.Validate(defaults with { ProtectedPaths = ["../outside/**"] });
        var protectedRooted = AppSettingsValidator.Validate(defaults with { ProtectedPaths = ["/absolute/**"] });
        var protectedLong = AppSettingsValidator.Validate(defaults with { ProtectedPaths = [new string('a', 513)] });

        Assert.Contains("Denied command", Assert.Single(denied), StringComparison.Ordinal);
        Assert.Contains("Allowed command", Assert.Single(allowed), StringComparison.Ordinal);
        Assert.Contains("Protected path", Assert.Single(protectedTraversal), StringComparison.Ordinal);
        Assert.Contains("Protected path", Assert.Single(protectedRooted), StringComparison.Ordinal);
        Assert.Contains("Protected path", Assert.Single(protectedLong), StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_RejectsRelativeAndInvalidTrustedWorkspacePaths()
    {
        var defaults = AppSettingsDefaults.Create();

        var relative = AppSettingsValidator.Validate(defaults with { TrustedWorkspacePaths = [@"relative\workspace"] });
        var driveRelative = AppSettingsValidator.Validate(defaults with { TrustedWorkspacePaths = [@"C:relative"] });
        var control = AppSettingsValidator.Validate(defaults with { TrustedWorkspacePaths = ["C:\\bad\tpath"] });
        var blank = AppSettingsValidator.Validate(defaults with { TrustedWorkspacePaths = ["  "] });

        Assert.Contains("absolute folder path", Assert.Single(relative), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("absolute folder path", Assert.Single(driveRelative), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("absolute folder path", Assert.Single(control), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("absolute folder path", Assert.Single(blank), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("anthropic", null)]
    [InlineData(null, "claude-sonnet-4-5")]
    [InlineData("", "claude-sonnet-4-5")]
    [InlineData("anthropic", "  ")]
    public void Validate_RejectsPartialFallbackConfiguration(string? providerId, string? modelId)
    {
        var settings = AppSettingsDefaults.Create() with
        {
            FallbackProviderId = providerId,
            FallbackModelId = modelId,
        };

        var issues = AppSettingsValidator.Validate(settings);

        var issue = Assert.Single(issues);
        Assert.Contains("Fallback model requires both", issue, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_RejectsFallbackProviderThatIsNotConfigured()
    {
        var settings = AppSettingsDefaults.Create() with
        {
            FallbackProviderId = "missing-provider",
            FallbackModelId = "some-model",
        };

        var issues = AppSettingsValidator.Validate(settings);

        var issue = Assert.Single(issues);
        Assert.Contains("Fallback provider 'missing-provider' is not configured", issue, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_BlankFallbackValues_AreTreatedAsUnset()
    {
        var settings = AppSettingsDefaults.Create() with
        {
            FallbackProviderId = "   ",
            FallbackModelId = " ",
        };

        Assert.Empty(AppSettingsValidator.Validate(settings));
    }

    [Fact]
    public void Validate_RejectsUndefinedProviderKind()
    {
        var defaults = AppSettingsDefaults.Create();
        var settings = defaults with
        {
            Providers = [defaults.Providers[0] with { Kind = (ProviderKind)999 }],
        };

        var issues = AppSettingsValidator.Validate(settings);

        var issue = Assert.Single(issues);
        Assert.Contains("provider type is not supported", issue, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://localhost:11434", true)]
    [InlineData("https://api.openai.com/v1", true)]
    [InlineData("http://127.0.0.1:8080/v1/", true)]
    [InlineData("localhost:11434", false)]
    [InlineData("ftp://example.test/v1", false)]
    [InlineData("https://example.test/v1#fragment", false)]
    [InlineData("", false)]
    public void IsValidBaseUrl_AcceptsOnlyAbsoluteHttpUrlsWithoutQueryOrFragment(string value, bool expected)
    {
        Assert.Equal(expected, AppSettingsValidator.IsValidBaseUrl(value));
    }

    [Theory]
    [InlineData("https://mcp.example.test/mcp", true)]
    [InlineData("http://127.0.0.1:9000/mcp", true)]
    [InlineData("ftp://mcp.example.test/mcp", false)]
    [InlineData("https://mcp.example.test/mcp?token=1", false)]
    [InlineData("mcp.example.test/mcp", false)]
    public void Validate_McpServerUrl_AcceptsOnlyAbsoluteHttpUrlsWithoutQueryOrFragment(string url, bool valid)
    {
        var settings = AppSettingsDefaults.Create() with
        {
            McpEnabled = false,
            McpServerUrl = url,
        };

        var issues = AppSettingsValidator.Validate(settings);

        if (valid)
        {
            Assert.Empty(issues);
        }
        else
        {
            var issue = Assert.Single(issues);
            Assert.Contains("MCP server URL", issue, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Validate_McpEnabledRequiresServerUrl(string? url)
    {
        var settings = AppSettingsDefaults.Create() with
        {
            McpEnabled = true,
            McpServerUrl = url,
        };

        var issues = AppSettingsValidator.Validate(settings);

        var issue = Assert.Single(issues);
        Assert.Contains("MCP server URL is required", issue, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_McpEnabledWithValidUrl_IsValid()
    {
        var settings = AppSettingsDefaults.Create() with
        {
            McpEnabled = true,
            McpServerUrl = "https://mcp.example.test/mcp",
        };

        Assert.Empty(AppSettingsValidator.Validate(settings));
    }

    [Fact]
    public void Defaults_EnableInternetWithDuckDuckGoProvider()
    {
        var settings = AppSettingsDefaults.Create();

        Assert.True(settings.InternetAccessEnabled);
        Assert.Equal("duckduckgo", settings.WebSearchProvider);
        Assert.Equal("http://localhost:8080", settings.SearchEndpoint);
        Assert.Equal("forge", settings.Theme);
    }

    [Theory]
    [InlineData("forge", true)]
    [InlineData("midnight", true)]
    [InlineData(" VERDANT ", true)]
    [InlineData("Amethyst", true)]
    [InlineData("daylight", true)]
    [InlineData(" MONO ", true)]
    [InlineData("hacker", true)]
    [InlineData(" HACKER ", true)]
    [InlineData("tokyo", true)]
    [InlineData(" Catppuccin ", true)]
    [InlineData("dracula", true)]
    [InlineData("gruvbox", true)]
    [InlineData("nord", true)]
    [InlineData("rosepine", true)]
    [InlineData("solarized", true)]
    [InlineData("amber", true)]
    [InlineData("cyan", true)]
    [InlineData("paper", true)]
    [InlineData("solarized-light", true)]
    [InlineData("gruvbox-light", true)]
    [InlineData(" NORD-LIGHT ", true)]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("vaporwave", false)]
    [InlineData("dark", true)]
    public void Validate_Theme_AcceptsOnlyKnownThemes(string? theme, bool valid)
    {
        var settings = AppSettingsDefaults.Create() with { Theme = theme! };

        var issues = AppSettingsValidator.Validate(settings);

        if (valid)
        {
            Assert.Empty(issues);
        }
        else
        {
            Assert.Contains("Theme must be one of", Assert.Single(issues), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("duckduckgo", true)]
    [InlineData(" DuckDuckGo ", true)]
    [InlineData("searxng", true)]
    [InlineData(" SearXNG ", true)]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("google", false)]
    public void Validate_WebSearchProvider_AcceptsOnlyKnownProviders(string? provider, bool valid)
    {
        var settings = AppSettingsDefaults.Create() with { WebSearchProvider = provider! };

        var issues = AppSettingsValidator.Validate(settings);

        if (valid)
        {
            Assert.Empty(issues);
        }
        else
        {
            Assert.Contains("Web search provider", Assert.Single(issues), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("duckduckgo", "not a url", true, true)]
    [InlineData("searxng", "http://localhost:8080", true, true)]
    [InlineData("searxng", "https://search.example.test", true, true)]
    [InlineData("searxng", "not a url", true, false)]
    [InlineData("searxng", "ftp://search.example.test", true, false)]
    [InlineData("searxng", "https://search.example.test?x=1", true, false)]
    [InlineData("searxng", "", true, false)]
    [InlineData("searxng", "not a url", false, true)]
    public void Validate_SearxngEndpoint_OnlyValidatedWhenProviderSelectedAndInternetEnabled(
        string provider, string endpoint, bool internetEnabled, bool valid)
    {
        var settings = AppSettingsDefaults.Create() with
        {
            WebSearchProvider = provider,
            SearchEndpoint = endpoint,
            InternetAccessEnabled = internetEnabled,
        };

        var issues = AppSettingsValidator.Validate(settings);

        if (valid)
        {
            Assert.Empty(issues);
        }
        else
        {
            Assert.Contains("SearXNG", Assert.Single(issues), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(75, 65, true)]
    [InlineData(40, 20, true)]
    [InlineData(95, 90, true)]
    [InlineData(39, 30, false)]
    [InlineData(96, 50, false)]
    [InlineData(80, 19, false)]
    [InlineData(80, 91, false)]
    [InlineData(70, 70, false)]
    [InlineData(65, 75, false)]
    public void Validate_CompactionPercentages_UseRangesAndTargetBelowTrigger(int trigger, int target, bool valid)
    {
        var settings = AppSettingsDefaults.Create() with
        {
            CompactionTriggerPercent = trigger,
            CompactionTargetPercent = target,
        };

        var issues = AppSettingsValidator.Validate(settings);

        Assert.Equal(valid, issues.Count == 0);
    }

    [Fact]
    public void Validate_CompactionPercentageErrors_ExplainTheConstraint()
    {
        var outOfRange = AppSettingsDefaults.Create() with { CompactionTriggerPercent = 10, CompactionTargetPercent = 5 };
        var outOfRangeIssues = AppSettingsValidator.Validate(outOfRange);
        Assert.Contains(outOfRangeIssues, issue => issue.Contains("Compaction trigger percent", StringComparison.Ordinal));
        Assert.Contains(outOfRangeIssues, issue => issue.Contains("Compaction target percent", StringComparison.Ordinal));

        var order = AppSettingsDefaults.Create() with { CompactionTriggerPercent = 60, CompactionTargetPercent = 65 };
        var orderIssue = Assert.Single(AppSettingsValidator.Validate(order));
        Assert.Contains("lower than the compaction trigger percent", orderIssue, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_UtilityModel_RequiresCompletePairAndConfiguredProvider()
    {
        var complete = AppSettingsDefaults.Create() with { UtilityProviderId = "ollama-local", UtilityModelId = "qwen2.5:3b" };
        Assert.Empty(AppSettingsValidator.Validate(complete));

        var providerOnly = AppSettingsDefaults.Create() with { UtilityProviderId = "ollama-local" };
        Assert.Contains("Utility model requires both", Assert.Single(AppSettingsValidator.Validate(providerOnly)), StringComparison.Ordinal);

        var modelOnly = AppSettingsDefaults.Create() with { UtilityModelId = "qwen2.5:3b" };
        Assert.Contains("Utility model requires both", Assert.Single(AppSettingsValidator.Validate(modelOnly)), StringComparison.Ordinal);

        var unknownProvider = AppSettingsDefaults.Create() with { UtilityProviderId = "missing", UtilityModelId = "qwen2.5:3b" };
        Assert.Contains("'missing' is not configured", Assert.Single(AppSettingsValidator.Validate(unknownProvider)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("run_command", true)]
    [InlineData("desktop_*", true)]
    [InlineData("mcp_?", true)]
    [InlineData("job_*", true)]
    [InlineData("bad tool", false)]
    [InlineData("bad/tool", false)]
    [InlineData("bad,tool", false)]
    [InlineData("", false)]
    public void Validate_DisabledTools_AcceptsToolNamesAndGlobsOnly(string pattern, bool valid)
    {
        var settings = AppSettingsDefaults.Create() with { DisabledTools = [pattern] };

        var issues = AppSettingsValidator.Validate(settings);

        Assert.Equal(valid, issues.Count == 0);
    }

    [Fact]
    public void Validate_DisabledTools_RejectsOverlyLongPatterns()
    {
        var settings = AppSettingsDefaults.Create() with { DisabledTools = [new string('a', 65)] };

        var issue = Assert.Single(AppSettingsValidator.Validate(settings));
        Assert.Contains("Disabled tool pattern", issue, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("mcp_*", true)]
    [InlineData("desktop_*", true)]
    [InlineData("*", true)]
    [InlineData("mcp_github_get_issue", true)]
    [InlineData("mcp://server/tool", false)]
    [InlineData("mcp tool", false)]
    [InlineData("", false)]
    public void Validate_PermissionRuleTool_AcceptsWildcardsAndMcpNames(string tool, bool valid)
    {
        var settings = AppSettingsDefaults.Create() with
        {
            ToolPermissionRules = [new ToolPermissionRule { Action = ToolPermissionAction.Deny, Tool = tool }],
        };

        var issues = AppSettingsValidator.Validate(settings);

        Assert.Equal(valid, issues.Count == 0);
    }
}
