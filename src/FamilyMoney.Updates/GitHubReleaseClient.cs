using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FamilyMoney.Updates;

public sealed class GitHubRelease
{
    [JsonPropertyName("tag_name")]
    public string TagName { get; set; } = string.Empty;

    [JsonPropertyName("body")]
    public string? Body { get; set; }

    [JsonPropertyName("published_at")]
    public DateTimeOffset? PublishedAt { get; set; }

    [JsonPropertyName("html_url")]
    public string? HtmlUrl { get; set; }

    [JsonPropertyName("assets")]
    public List<GitHubReleaseAsset> Assets { get; set; } = [];
}

public sealed class GitHubReleaseAsset
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("browser_download_url")]
    public string BrowserDownloadUrl { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("digest")]
    public string? Digest { get; set; }
}

public enum ReleaseFetchStatus
{
    Success,
    NotModified,
    NoReleases,
    RateLimited,
    Failed,
}

public sealed record ReleaseFetchResult(
    ReleaseFetchStatus Status,
    GitHubRelease? Release = null,
    string? ETag = null,
    DateTimeOffset? RateLimitReset = null,
    string? Message = null);

/// <summary>
/// Клиент GitHub Releases без авторизации. Хранит только ETag и JSON последнего
/// релиза; сам кеш лежит в UpdateStateStore.
/// </summary>
public sealed class GitHubReleaseClient
{
    public const string RepositoryOwner = "sndanil";
    public const string RepositoryName = "FamilyMoney";
    public const string LatestReleaseUrl =
        "https://api.github.com/repos/" + RepositoryOwner + "/" + RepositoryName + "/releases/latest";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _http;
    private readonly ILogger<GitHubReleaseClient> _logger;

    public GitHubReleaseClient(
        HttpClient http,
        ILogger<GitHubReleaseClient>? logger = null)
    {
        _http = http;
        _logger = logger ?? NullLogger<GitHubReleaseClient>.Instance;
        _http.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            $"FamilyMoney/{BuildInfo.Current.Version} ({RuntimeInformation.RuntimeIdentifier})");
        _http.DefaultRequestHeaders.TryAddWithoutValidation(
            "Accept",
            "application/vnd.github+json");
        _http.DefaultRequestHeaders.TryAddWithoutValidation(
            "X-GitHub-Api-Version",
            "2022-11-28");
    }

    public static GitHubReleaseClient Create(ILogger<GitHubReleaseClient>? logger = null)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(10),
        };

        var http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(30),
        };

        return new GitHubReleaseClient(http, logger);
    }

    public async Task<ReleaseFetchResult> FetchLatestReleaseAsync(
        string? etag,
        CancellationToken ct = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseUrl);
            if (!string.IsNullOrWhiteSpace(etag))
            {
                request.Headers.TryAddWithoutValidation("If-None-Match", etag);
            }

            using var response = await _http.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                ct);

            var newEtag = response.Headers.ETag?.ToString();
            var reset = ParseRateLimitReset(response.Headers);

            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                return new ReleaseFetchResult(ReleaseFetchStatus.NotModified, ETag: newEtag);
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new ReleaseFetchResult(ReleaseFetchStatus.NoReleases);
            }

            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                return new ReleaseFetchResult(
                    ReleaseFetchStatus.RateLimited,
                    RateLimitReset: reset,
                    Message: "GitHub ограничил частоту запросов.");
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "GitHub releases request failed: {StatusCode}",
                    (int)response.StatusCode);
                return new ReleaseFetchResult(
                    ReleaseFetchStatus.Failed,
                    Message: $"GitHub ответил {(int)response.StatusCode}.");
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            if (bytes.Length > 1024 * 1024)
            {
                return new ReleaseFetchResult(
                    ReleaseFetchStatus.Failed,
                    Message: "Ответ GitHub слишком большой.");
            }

            var release = JsonSerializer.Deserialize<GitHubRelease>(bytes, JsonOptions);
            if (release == null || string.IsNullOrWhiteSpace(release.TagName))
            {
                return new ReleaseFetchResult(
                    ReleaseFetchStatus.Failed,
                    Message: "GitHub вернул некорректный релиз.");
            }

            return new ReleaseFetchResult(
                ReleaseFetchStatus.Success,
                release,
                newEtag);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogWarning(ex, "GitHub releases request failed");
            return new ReleaseFetchResult(
                ReleaseFetchStatus.Failed,
                Message: "Не удалось связаться с GitHub.");
        }
    }

    public async Task<string?> FetchTextAsync(
        string url,
        int maxBytes,
        CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return null;
        }

        try
        {
            using var response = await _http.GetAsync(
                uri,
                HttpCompletionOption.ResponseHeadersRead,
                ct);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Update manifest request failed: {StatusCode} {Url}",
                    (int)response.StatusCode,
                    uri);
                return null;
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            if (bytes.Length > maxBytes)
            {
                _logger.LogWarning("Update manifest is too large: {Size} bytes", bytes.Length);
                return null;
            }

            return Encoding.UTF8.GetString(bytes);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Update manifest request failed");
            return null;
        }
    }

    private static DateTimeOffset? ParseRateLimitReset(HttpResponseHeaders headers)
    {
        if (headers.TryGetValues("X-RateLimit-Reset", out var values)
            && long.TryParse(values.FirstOrDefault(), out var seconds))
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }

        return null;
    }
}
