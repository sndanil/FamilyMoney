using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using FamilyMoney.Updates;
using Xunit;

namespace FamilyMoney.Tests;

public sealed class GitHubReleaseClientTests
{
    [Fact]
    public async Task FetchLatestRelease_SendsEtagAndReadsRelease()
    {
        HttpRequestMessage? captured = null;
        var handler = new StubHttpMessageHandler(request =>
        {
            captured = request;
            var response = UpdateTestData.Json(UpdateTestData.ReleaseJson);
            response.Headers.ETag = new EntityTagHeaderValue("\"release-1\"");
            return response;
        });
        var client = new GitHubReleaseClient(new HttpClient(handler));

        var result = await client.FetchLatestReleaseAsync("\"old\"");

        Assert.Equal(ReleaseFetchStatus.Success, result.Status);
        Assert.Equal("v0.261206.3", result.Release?.TagName);
        Assert.Equal("\"release-1\"", result.ETag);
        Assert.True(captured!.Headers.TryGetValues("If-None-Match", out var etags));
        Assert.Equal("\"old\"", etags.Single());
        Assert.True(captured.Headers.TryGetValues("User-Agent", out var userAgents));
        Assert.Contains(userAgents, value => value.StartsWith("FamilyMoney/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FetchLatestRelease_NotModifiedKeepsEtag()
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotModified)
        {
            Headers = { ETag = new EntityTagHeaderValue("\"release-1\"") },
        });
        var client = new GitHubReleaseClient(new HttpClient(handler));

        var result = await client.FetchLatestReleaseAsync("\"release-1\"");

        Assert.Equal(ReleaseFetchStatus.NotModified, result.Status);
        Assert.Equal("\"release-1\"", result.ETag);
        Assert.Null(result.Release);
    }

    [Fact]
    public async Task FetchLatestRelease_NotFoundMeansNoReleases()
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var client = new GitHubReleaseClient(new HttpClient(handler));

        var result = await client.FetchLatestReleaseAsync(null);

        Assert.Equal(ReleaseFetchStatus.NoReleases, result.Status);
    }

    [Fact]
    public async Task FetchLatestRelease_ForbiddenWithResetIsRateLimited()
    {
        var handler = new StubHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
            response.Headers.TryAddWithoutValidation(
                "X-RateLimit-Reset",
                DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds().ToString());
            return response;
        });
        var client = new GitHubReleaseClient(new HttpClient(handler));

        var result = await client.FetchLatestReleaseAsync(null);

        Assert.Equal(ReleaseFetchStatus.RateLimited, result.Status);
        Assert.NotNull(result.RateLimitReset);
    }

    [Fact]
    public async Task DownloadFile_WritesAndVerifiesHash()
    {
        var payload = Encoding.UTF8.GetBytes("update package");
        var expected = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(payload),
        });
        var client = new GitHubReleaseClient(new HttpClient(handler));
        var root = Path.Combine(
            Path.GetTempPath(),
            "FamilyMoneyDownloadTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "package.zip");

        try
        {
            var result = await client.DownloadFileAsync(
                "https://example.test/app.zip",
                path,
                payload.Length,
                expected);

            Assert.Equal(DownloadStatus.Success, result.Status);
            Assert.True(File.Exists(path));
            Assert.Equal(payload, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DownloadFile_RejectsWrongHash()
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes("update package")),
        });
        var client = new GitHubReleaseClient(new HttpClient(handler));
        var root = Path.Combine(
            Path.GetTempPath(),
            "FamilyMoneyDownloadTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "package.zip");

        try
        {
            var result = await client.DownloadFileAsync(
                "https://example.test/app.zip",
                path,
                expectedSize: 14,
                expectedSha256: new string('0', 64));

            Assert.Equal(DownloadStatus.Failed, result.Status);
            Assert.False(File.Exists(path));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
