using Microsoft.Extensions.Logging.Abstractions;
using MOSMOS.Core.Abstractions;
using MOSMOS.Desktop.Services;
using MOSMOS.Desktop.ViewModels;
using MOSMOS.Models;

namespace MOSMOS.Desktop.Tests;

[Collection("WpfVisualState")]
public sealed class SettingsViewModelTests
{
    [Theory]
    [InlineData(0, "0")]
    [InlineData(5000, "5000")]
    [InlineData(10_000_000, "10000000")]
    public void LoadFromCurrent_ReflectsStoredTokenBudget(int storedBudget, string expectedText)
    {
        var settings = AppSettingsDefaults.Create() with { AgentMaxTotalTokens = storedBudget };
        var viewModel = CreateViewModel(settings);

        viewModel.LoadFromCurrent();

        Assert.Equal(expectedText, viewModel.AgentMaxTotalTokensText);
    }

    [Fact]
    public void SaveCommand_PersistsTokenBudget_AndRaisesSaved()
    {
        var service = new FakeSettingsService(AppSettingsDefaults.Create());
        var viewModel = CreateViewModel(service);
        viewModel.LoadFromCurrent();
        viewModel.AgentMaxTotalTokensText = "250000";
        var savedRaised = false;
        viewModel.Saved += (_, _) => savedRaised = true;

        viewModel.SaveCommand.Execute(null);

        Assert.True(savedRaised);
        Assert.Equal(1, service.SaveCount);
        Assert.Equal(250_000, service.Current.AgentMaxTotalTokens);
        Assert.False(viewModel.HasValidationMessage, viewModel.ValidationMessage);
    }

    [Fact]
    public void SaveCommand_PreservesSavedPermissionAndPlanModes()
    {
        var service = new FakeSettingsService(AppSettingsDefaults.Create() with
        {
            FullAccess = true,
            PlanMode = true,
        });
        var viewModel = CreateViewModel(service);
        viewModel.LoadFromCurrent();

        viewModel.SaveCommand.Execute(null);

        Assert.Equal(1, service.SaveCount);
        Assert.True(service.Current.FullAccess);
        Assert.True(service.Current.PlanMode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("-5")]
    [InlineData("abc")]
    [InlineData("10000001")]
    public void SaveCommand_RejectsInvalidTokenBudget_WithoutPersisting(string budgetText)
    {
        var service = new FakeSettingsService(AppSettingsDefaults.Create());
        var viewModel = CreateViewModel(service);
        viewModel.LoadFromCurrent();
        viewModel.AgentMaxTotalTokensText = budgetText;

        viewModel.SaveCommand.Execute(null);

        Assert.Equal(0, service.SaveCount);
        Assert.True(viewModel.HasValidationMessage);
        Assert.Contains("token budget", viewModel.ValidationMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, service.Current.AgentMaxTotalTokens);
    }

    private static SettingsViewModel CreateViewModel(AppSettings settings) =>
        CreateViewModel(new FakeSettingsService(settings));

    private static SettingsViewModel CreateViewModel(FakeSettingsService service) =>
        new(
            service,
            new FakeLocalProviderDetector(),
            new ThemeService(),
            new LocalizationService(),
            NullLogger<SettingsViewModel>.Instance);

    private sealed class FakeSettingsService : ISettingsService
    {
        public FakeSettingsService(AppSettings initial) => Current = initial;

        public AppSettings Current { get; private set; }

        public string? LastLoadWarning => null;

        public int SaveCount { get; private set; }

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
        {
            SaveCount++;
            Current = settings;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeLocalProviderDetector : ILocalProviderDetector
    {
        public LocalProviderScanResult? LastResult => null;

        public Task<LocalProviderScanResult> ScanAsync(bool applyChanges, CancellationToken cancellationToken = default) =>
            Task.FromResult(new LocalProviderScanResult([], SettingsChanged: false));
    }
}
