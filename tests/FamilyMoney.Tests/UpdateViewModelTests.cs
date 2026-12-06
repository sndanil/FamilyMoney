using FamilyMoney.Updates;
using FamilyMoney.ViewModels.Settings;
using Xunit;

namespace FamilyMoney.Tests;

public sealed class UpdateViewModelTests
{
    [Fact]
    public async Task Check_ShowsAvailableVersionAndSkipRoundTrip()
    {
        var preferences = new FakeUpdatePreferences();
        var service = new FakeUpdateService
        {
            CurrentVersion = new BuildInfo("0.261205.1", "stable", null),
            Result = new UpdateCheckResult(
                UpdateCheckStatus.UpdateAvailable,
                "Доступна версия 0.261206.3.",
                new UpdateInfo(
                    "0.261206.3",
                    "v0.261206.3",
                    DateTimeOffset.UtcNow,
                    "Заметки",
                    "https://github.com/sndanil/FamilyMoney/releases/tag/v0.261206.3",
                    new UpdateAsset
                    {
                        Asset = "FamilyMoney.Desktop-win-x64.zip",
                        Size = 12 * 1024 * 1024,
                        Sha256 = "abc",
                    },
                    "https://example.test/app.zip",
                    "windows-x64",
                    HasManifest: true)),
        };
        var viewModel = new UpdateViewModel(service, preferences);

        await viewModel.CheckCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsUpdateAvailable);
        Assert.Equal("0.261206.3", viewModel.LatestVersionText);
        Assert.True(viewModel.HasReleaseNotes);
        Assert.True(viewModel.CanSkip);
        Assert.Equal("12 МБ", viewModel.ReleaseSizeText);

        viewModel.SkipVersionCommand.Execute(null);

        Assert.True(viewModel.IsSkipped);
        Assert.False(viewModel.CanSkip);
        Assert.Equal("0.261206.3", preferences.Value.SkippedVersion);

        viewModel.ClearSkippedCommand.Execute(null);

        Assert.False(viewModel.IsSkipped);
        Assert.Null(preferences.Value.SkippedVersion);
    }

    [Fact]
    public async Task Check_DevelopmentBuildDoesNotOfferUpdate()
    {
        var service = new FakeUpdateService
        {
            CurrentVersion = new BuildInfo(
                BuildInfo.DevelopmentVersion,
                BuildInfo.DevelopmentChannel,
                null),
            Result = new UpdateCheckResult(
                UpdateCheckStatus.DevelopmentBuild,
                "Локальная сборка: автоматическая проверка отключена."),
        };
        var viewModel = new UpdateViewModel(service, new FakeUpdatePreferences());

        await viewModel.CheckCommand.ExecuteAsync(null);

        Assert.False(viewModel.IsUpdateAvailable);
        Assert.Contains("Локальная сборка", viewModel.Status);
    }

    private sealed class FakeUpdateService : IUpdateService
    {
        public required BuildInfo CurrentVersion { get; init; }

        public required UpdateCheckResult Result { get; init; }

        public Task<UpdateCheckResult> CheckAsync(
            bool userInitiated,
            CancellationToken ct = default)
        {
            return Task.FromResult(Result);
        }
    }
}
