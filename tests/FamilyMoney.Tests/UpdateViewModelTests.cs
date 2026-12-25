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

    [Fact]
    public async Task Install_DownloadsAndRequestsRestart()
    {
        var preferences = new FakeUpdatePreferences();
        var service = new FakeUpdateService
        {
            CurrentVersion = new BuildInfo("0.261205.1", "stable", null),
            CanSelfUpdate = true,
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
                        Size = 1024,
                        Sha256 = "abc",
                    },
                    "https://example.test/app.zip",
                    "windows-x64",
                    HasManifest: true)),
            InstallResult = new InstallResult(InstallStatus.RestartPending, "Перезапуск."),
        };
        var lifecycle = new FakeLifecycle();
        var viewModel = new UpdateViewModel(service, preferences, lifecycle);

        await viewModel.CheckCommand.ExecuteAsync(null);
        Assert.True(viewModel.CanInstall);

        await viewModel.InstallCommand.ExecuteAsync(null);

        Assert.Equal(1, service.DownloadCalls);
        Assert.Equal(1, service.InstallCalls);
        Assert.True(lifecycle.ExitRequested);
    }

    [Fact]
    public async Task ResumePendingDownload_ContinuesAndInstalls()
    {
        var pending = new UpdateInfo(
            "0.261225.1",
            "v0.261225.1",
            DateTimeOffset.UtcNow,
            "Заметки",
            "https://github.com/sndanil/FamilyMoney/releases/tag/v0.261225.1",
            new UpdateAsset
            {
                Asset = "FamilyMoney.Android.apk",
                Size = 1024,
                Sha256 = "abc",
                VersionCode = 219999999,
            },
            "https://example.test/app.apk",
            "android",
            HasManifest: true);
        var service = new FakeUpdateService
        {
            CurrentVersion = new BuildInfo("0.261220.57", "stable", null),
            CanSelfUpdate = true,
            PendingUpdate = pending,
            Result = new UpdateCheckResult(
                UpdateCheckStatus.Throttled,
                "Проверено недавно."),
            InstallResult = new InstallResult(
                InstallStatus.UserActionPending,
                "Подтвердите установку."),
        };
        var viewModel = new UpdateViewModel(service, new FakeUpdatePreferences());

        await viewModel.ResumePendingDownloadAsync();

        Assert.True(viewModel.IsUpdateAvailable);
        Assert.Equal("0.261225.1", viewModel.LatestVersionText);
        Assert.Equal(1, service.DownloadCalls);
        Assert.Equal(1, service.InstallCalls);
    }

    private sealed class FakeLifecycle : IAppLifecycle
    {
        public bool ExitRequested { get; private set; }

        public void RequestExitForRestart() => ExitRequested = true;
    }

    private sealed class FakeUpdateService : IUpdateService
    {
        public required BuildInfo CurrentVersion { get; init; }

        public required UpdateCheckResult Result { get; init; }

        public bool CanSelfUpdate { get; init; }

        public DownloadResult DownloadResult { get; init; } =
            new(DownloadStatus.Success, "package.zip", "Скачано.");

        public InstallResult InstallResult { get; init; } =
            new(InstallStatus.Success, "Установлено.");

        public UpdateInfo? PendingUpdate { get; init; }

        public int DownloadCalls { get; private set; }

        public int InstallCalls { get; private set; }

        public Task<UpdateCheckResult> CheckAsync(
            bool userInitiated,
            CancellationToken ct = default)
        {
            return Task.FromResult(Result);
        }

        public Task<DownloadResult> DownloadAsync(
            UpdateInfo update,
            IProgress<UpdateProgress>? progress = null,
            CancellationToken ct = default)
        {
            DownloadCalls++;
            progress?.Report(new UpdateProgress(update.Size, update.Size));
            return Task.FromResult(DownloadResult);
        }

        public Task<InstallResult> InstallAsync(
            UpdateInfo update,
            string packagePath,
            CancellationToken ct = default)
        {
            InstallCalls++;
            return Task.FromResult(InstallResult);
        }

        public Task<UpdateInfo?> GetPendingUpdateAsync(CancellationToken ct = default)
        {
            return Task.FromResult(PendingUpdate);
        }
    }
}
