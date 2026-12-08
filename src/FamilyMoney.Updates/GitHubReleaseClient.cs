using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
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
    private readonly HttpClient _downloadHttp;
    private readonly ILogger<GitHubReleaseClient> _logger;

    public GitHubReleaseClient(
        HttpClient http,
        ILogger<GitHubReleaseClient>? logger = null,
        HttpClient? downloadHttp = null)
    {
        _http = http;
        _downloadHttp = downloadHttp ?? http;
        _logger = logger ?? NullLogger<GitHubReleaseClient>.Instance;
        foreach (var client in new[] { _http, _downloadHttp }.Distinct())
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation(
                "User-Agent",
                $"FamilyMoney/{BuildInfo.Current.Version} ({RuntimeInformation.RuntimeIdentifier})");
            client.DefaultRequestHeaders.TryAddWithoutValidation(
                "Accept",
                "application/vnd.github+json");
            client.DefaultRequestHeaders.TryAddWithoutValidation(
                "X-GitHub-Api-Version",
                "2022-11-28");
        }
    }

    public static GitHubReleaseClient Create(ILogger<GitHubReleaseClient>? logger = null)
    {
        var api = new HttpClient(CreateHandler())
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        var download = new HttpClient(CreateHandler(decompress: false))
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

        return new GitHubReleaseClient(api, logger, download);
    }

    private static SocketsHttpHandler CreateHandler(bool decompress = true)
    {
        return new SocketsHttpHandler
        {
            AutomaticDecompression = decompress
                ? DecompressionMethods.All
                : DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(10),
        };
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

    public async Task<DownloadResult> DownloadFileAsync(
        string url,
        string destination,
        long expectedSize,
        string expectedSha256,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return new DownloadResult(DownloadStatus.Failed, null, "Неверная ссылка на файл.");
        }

        var temporary = destination + ".part";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Delete(temporary);

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("Accept", "application/octet-stream");

            using var response = await _downloadHttp.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                ct);

            if (!response.IsSuccessStatusCode)
            {
                return new DownloadResult(
                    DownloadStatus.Failed,
                    null,
                    $"GitHub вернул {(int)response.StatusCode} при скачивании.");
            }

            var total = response.Content.Headers.ContentLength
                ?? (expectedSize > 0 ? expectedSize : null);

            await using (var input = await response.Content.ReadAsStreamAsync(ct))
            await using (var output = new FileStream(
                temporary,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 128 * 1024,
                useAsync: true))
            {
                var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
                long received = 0;
                long reported = 0;
                try
                {
                    int read;
                    while ((read = await input.ReadAsync(buffer.AsMemory(), ct)) > 0)
                    {
                        await output.WriteAsync(buffer.AsMemory(0, read), ct);
                        received += read;
                        if (received - reported >= 256 * 1024 || received == total)
                        {
                            progress?.Report(new UpdateProgress(received, total));
                            reported = received;
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                await output.FlushAsync(ct);
                progress?.Report(new UpdateProgress(received, total));
            }

            var size = new FileInfo(temporary).Length;
            if (expectedSize > 0 && size != expectedSize)
            {
                File.Delete(temporary);
                return new DownloadResult(
                    DownloadStatus.Failed,
                    null,
                    "Размер скачанного файла не совпадает с манифестом.");
            }

            if (!string.IsNullOrWhiteSpace(expectedSha256))
            {
                var actual = await ComputeSha256Async(temporary, ct);
                if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(temporary);
                    return new DownloadResult(
                        DownloadStatus.Failed,
                        null,
                        "SHA-256 скачанного файла не совпадает с манифестом.");
                }
            }

            File.Move(temporary, destination, overwrite: true);
            return new DownloadResult(DownloadStatus.Success, destination, "Файл скачан.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            DeleteQuietly(temporary);
            return new DownloadResult(DownloadStatus.Canceled, null, "Скачивание отменено.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            DeleteQuietly(temporary);
            _logger.LogWarning(ex, "Update download failed");
            return new DownloadResult(
                DownloadStatus.Failed,
                null,
                "Не удалось скачать файл обновления.");
        }
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception)
        {
            // Временный файл уберётся при следующей попытке.
        }
    }

    public async Task<string?> FetchTextAsync(
        string url,
        int maxBytes,
        CancellationToken ct = default)
    {
        var bytes = await FetchBytesAsync(url, maxBytes, ct);
        return bytes == null ? null : Encoding.UTF8.GetString(bytes);
    }

    public async Task<byte[]?> FetchBytesAsync(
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

            return bytes;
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
