using System.Net;
using System.Net.Http.Headers;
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
}
