using System.Net;
using System.Net.Http.Headers;
using FamilyMoney.Updates;
using Xunit;

namespace FamilyMoney.Tests;

public sealed class UpdateServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "FamilyMoneyUpdateServiceTests",
        Guid.NewGuid().ToString("N"));

    public UpdateServiceTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Check_ThrottlesWhenRecentlyChecked()
    {
        var (service, store, _) = CreateService(Current("0.261205.1"));
        store.Save(new UpdateState { LastCheckedAt = DateTimeOffset.UtcNow });

        var result = await service.CheckAsync(userInitiated: false);

        Assert.Equal(UpdateCheckStatus.Throttled, result.Status);
    }

    [Fact]
    public async Task Check_DisabledWhenStartupCheckIsOff()
    {
        var (service, _, preferences) = CreateService(Current("0.261205.1"));
        preferences.Value.CheckOnStartup = false;

        var result = await service.CheckAsync(userInitiated: false);

        Assert.Equal(UpdateCheckStatus.Disabled, result.Status);
    }

    [Fact]
    public async Task Check_ReturnsAvailableWindowsUpdate()
    {
        var (service, store, _) = CreateService(Current("0.261205.1"));

        var result = await service.CheckAsync(userInitiated: false);

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.NotNull(result.Update);
        Assert.Equal("0.261206.3", result.Update!.Version);
        Assert.Equal("FamilyMoney.Desktop-win-x64.zip", result.Update.Asset.Asset);
        Assert.Equal("https://example.test/app.zip", result.Update.DownloadUrl);
        Assert.True(result.Update.HasManifest);
        Assert.Equal("0.261206.3", store.Load().LastAvailableVersion);
    }

    [Fact]
    public async Task Check_UpToDate()
    {
        var (service, store, _) = CreateService(Current("0.261207.1"));

        var result = await service.CheckAsync(userInitiated: false);

        Assert.Equal(UpdateCheckStatus.UpToDate, result.Status);
        Assert.Null(result.Update);
        Assert.Null(store.Load().LastAvailableVersion);
    }

    [Fact]
    public async Task Check_SkipsConfiguredVersion()
    {
        var (service, _, preferences) = CreateService(Current("0.261205.1"));
        preferences.Value.SkippedVersion = "0.261206.3";

        var result = await service.CheckAsync(userInitiated: false);

        Assert.Equal(UpdateCheckStatus.Skipped, result.Status);
        Assert.Contains("пропущена", result.Message);
    }

    [Fact]
    public async Task Check_NotModifiedUsesCachedRelease()
    {
        var (first, store, preferences) = CreateService(Current("0.261205.1"));
        var firstResult = await first.CheckAsync(userInitiated: false);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, firstResult.Status);

        var handler = new StubHttpMessageHandler(request =>
        {
            if (request.RequestUri == new Uri(GitHubReleaseClient.LatestReleaseUrl))
            {
                Assert.Equal("\"etag-1\"", request.Headers.IfNoneMatch.Single().Tag);
                return new HttpResponseMessage(HttpStatusCode.NotModified)
                {
                    Headers = { ETag = new EntityTagHeaderValue("\"etag-1\"") },
                };
            }

            return UpdateTestData.Json(UpdateTestData.ManifestJson);
        });
        var second = new UpdateService(
            new GitHubReleaseClient(new HttpClient(handler)),
            store,
            preferences,
            new UpdateOptions("windows-x64", CheckInterval: TimeSpan.Zero),
            current: Current("0.261205.1"));

        var result = await second.CheckAsync(userInitiated: false);

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.Equal("0.261206.3", result.Update?.Version);
    }

    [Fact]
    public async Task Check_RateLimitedReportsReset()
    {
        var reset = DateTimeOffset.UtcNow.AddMinutes(10);
        var handler = new StubHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
            response.Headers.TryAddWithoutValidation(
                "X-RateLimit-Reset",
                reset.ToUnixTimeSeconds().ToString());
            return response;
        });
        var service = new UpdateService(
            new GitHubReleaseClient(new HttpClient(handler)),
            new UpdateStateStore(_root),
            new FakeUpdatePreferences(),
            new UpdateOptions("windows-x64", CheckInterval: TimeSpan.Zero),
            current: Current("0.261205.1"));

        var result = await service.CheckAsync(userInitiated: false);

        Assert.Equal(UpdateCheckStatus.RateLimited, result.Status);
        Assert.NotNull(result.RateLimitReset);
    }

    [Fact]
    public async Task Check_MissingManifestFallsBackToAssetName()
    {
        var handler = new StubHttpMessageHandler(request =>
            request.RequestUri == new Uri(GitHubReleaseClient.LatestReleaseUrl)
                ? UpdateTestData.Json(UpdateTestData.ReleaseWithoutManifestJson)
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        var service = new UpdateService(
            new GitHubReleaseClient(new HttpClient(handler)),
            new UpdateStateStore(_root),
            new FakeUpdatePreferences(),
            new UpdateOptions("windows-x64", CheckInterval: TimeSpan.Zero),
            current: Current("0.261205.1"));

        var result = await service.CheckAsync(userInitiated: false);

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.False(result.Update?.HasManifest);
        Assert.Equal("FamilyMoney.Desktop-win-x64.zip", result.Update?.Asset.Asset);
    }

    [Fact]
    public async Task Check_UnsupportedWhenManifestHasNoPlatform()
    {
        const string manifest = """
        {
          "schema": 1,
          "channel": "stable",
          "version": "0.261206.3",
          "tag": "v0.261206.3",
          "platforms": {
            "android": {
              "asset": "FamilyMoney.Android.apk",
              "size": 456,
              "sha256": "def456",
              "versionCode": 1,
              "minSdk": 23
            }
          }
        }
        """;
        var handler = new StubHttpMessageHandler(request =>
            request.RequestUri == new Uri(GitHubReleaseClient.LatestReleaseUrl)
                ? UpdateTestData.Json(UpdateTestData.ReleaseJson)
                : UpdateTestData.Json(manifest));
        var service = new UpdateService(
            new GitHubReleaseClient(new HttpClient(handler)),
            new UpdateStateStore(_root),
            new FakeUpdatePreferences(),
            new UpdateOptions("windows-x64", CheckInterval: TimeSpan.Zero),
            current: Current("0.261205.1"));

        var result = await service.CheckAsync(userInitiated: false);

        Assert.Equal(UpdateCheckStatus.Unsupported, result.Status);
    }

    [Fact]
    public async Task Check_DevelopmentBuildAutoDoesNotCallNetwork()
    {
        var handler = new StubHttpMessageHandler(_ =>
            throw new InvalidOperationException("HTTP must not be called"));
        var service = new UpdateService(
            new GitHubReleaseClient(new HttpClient(handler)),
            new UpdateStateStore(_root),
            new FakeUpdatePreferences(),
            new UpdateOptions("windows-x64", CheckInterval: TimeSpan.Zero),
            current: new BuildInfo(BuildInfo.DevelopmentVersion, BuildInfo.DevelopmentChannel, null));

        var result = await service.CheckAsync(userInitiated: false);

        Assert.Equal(UpdateCheckStatus.DevelopmentBuild, result.Status);
    }

    [Fact]
    public async Task Check_ManualDevelopmentBuildShowsRelease()
    {
        var (service, _, _) = CreateService(
            new BuildInfo(BuildInfo.DevelopmentVersion, BuildInfo.DevelopmentChannel, null));

        var result = await service.CheckAsync(userInitiated: true);

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.Contains("локальная", result.Message);
    }

    private (UpdateService Service, UpdateStateStore Store, FakeUpdatePreferences Preferences)
        CreateService(BuildInfo current)
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            if (request.RequestUri == new Uri(GitHubReleaseClient.LatestReleaseUrl))
            {
                var response = UpdateTestData.Json(UpdateTestData.ReleaseJson);
                response.Headers.ETag = new EntityTagHeaderValue("\"etag-1\"");
                return response;
            }

            return UpdateTestData.Json(UpdateTestData.ManifestJson);
        });
        var store = new UpdateStateStore(_root);
        var preferences = new FakeUpdatePreferences();
        var service = new UpdateService(
            new GitHubReleaseClient(new HttpClient(handler)),
            store,
            preferences,
            new UpdateOptions("windows-x64"),
            current: current);
        return (service, store, preferences);
    }

    private static BuildInfo Current(string version) => new(version, "stable", null);
}
