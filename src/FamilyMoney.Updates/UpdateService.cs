using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FamilyMoney.Updates;

public enum UpdateCheckStatus
{
    UpdateAvailable,
    UpToDate,
    Skipped,
    Throttled,
    Disabled,
    DevelopmentBuild,
    NoReleases,
    NetworkError,
    RateLimited,
    InvalidData,
    Unsupported,
}

public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    string Message,
    UpdateInfo? Update = null,
    DateTimeOffset? CheckedAt = null,
    DateTimeOffset? RateLimitReset = null);

public interface IUpdateService
{
    BuildInfo CurrentVersion { get; }

    bool CanSelfUpdate { get; }

    Task<UpdateCheckResult> CheckAsync(bool userInitiated, CancellationToken ct = default);

    Task<DownloadResult> DownloadAsync(
        UpdateInfo update,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken ct = default);

    Task<InstallResult> InstallAsync(
        UpdateInfo update,
        string packagePath,
        CancellationToken ct = default);

    Task<UpdateInfo?> GetPendingUpdateAsync(CancellationToken ct = default);
}

public sealed class UpdateService : IUpdateService
{
    private const string ManifestAssetName = "update.json";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly GitHubReleaseClient _client;
    private readonly UpdateStateStore _stateStore;
    private readonly IUpdatePreferences _preferences;
    private readonly UpdateOptions _options;
    private readonly ILogger<UpdateService> _logger;
    private readonly BuildInfo _current;
    private readonly IUpdateInstaller? _installer;
    private readonly IUpdateDownloader? _downloader;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public UpdateService(
        GitHubReleaseClient client,
        UpdateStateStore stateStore,
        IUpdatePreferences preferences,
        UpdateOptions options,
        ILogger<UpdateService>? logger = null,
        BuildInfo? current = null,
        IUpdateInstaller? installer = null,
        IUpdateDownloader? downloader = null)
    {
        _client = client;
        _stateStore = stateStore;
        _preferences = preferences;
        _options = options;
        _logger = logger ?? NullLogger<UpdateService>.Instance;
        _current = current ?? BuildInfo.Current;
        _installer = installer;
        _downloader = downloader;
    }

    public BuildInfo CurrentVersion => _current;

    public bool CanSelfUpdate => _installer?.CanSelfUpdate == true;

    public async Task<DownloadResult> DownloadAsync(
        UpdateInfo update,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!update.HasManifest || string.IsNullOrWhiteSpace(update.Asset.Sha256))
        {
            return new DownloadResult(
                DownloadStatus.Failed,
                null,
                "В релизе нет контрольной суммы файла.");
        }

        if (string.IsNullOrWhiteSpace(update.Asset.Asset)
            || Path.GetFileName(update.Asset.Asset) != update.Asset.Asset)
        {
            return new DownloadResult(
                DownloadStatus.Failed,
                null,
                "Некорректное имя файла обновления.");
        }

        var directory = Path.Combine(UpdatePaths.PackagesDirectory, update.Version);
        var path = Path.Combine(directory, update.Asset.Asset);

        if (File.Exists(path) && await IsPackageValidAsync(path, update, ct))
        {
            return new DownloadResult(DownloadStatus.Success, path, "Файл уже скачан.");
        }

        var result = _downloader != null
            ? await _downloader.DownloadAsync(update, path, progress, ct)
            : await _client.DownloadFileAsync(
                update.DownloadUrl,
                path,
                update.Asset.Size,
                update.Asset.Sha256,
                progress,
                ct);

        if (result.Status == DownloadStatus.Success
            && !string.IsNullOrWhiteSpace(result.Path)
            && !await IsPackageValidAsync(result.Path, update, ct))
        {
            _logger.LogWarning(
                "Update package failed validation after download: {Version}, {Path}",
                update.Version,
                result.Path);
            return new DownloadResult(
                DownloadStatus.Failed,
                null,
                "Скачанный файл обновления повреждён.");
        }

        if (result.Status == DownloadStatus.Success)
        {
            _logger.LogInformation(
                "Update package downloaded: {Version}, {Path}, {Size}",
                update.Version,
                result.Path,
                update.Asset.Size);
        }

        return result;
    }

    public Task<UpdateInfo?> GetPendingUpdateAsync(CancellationToken ct = default)
    {
        return _downloader?.GetPendingUpdateAsync(ct)
            ?? Task.FromResult<UpdateInfo?>(null);
    }

    public async Task<InstallResult> InstallAsync(
        UpdateInfo update,
        string packagePath,
        CancellationToken ct = default)
    {
        if (_installer == null || !_installer.CanSelfUpdate)
        {
            return new InstallResult(
                InstallStatus.Failed,
                "Автоматическая установка на этой платформе пока не поддерживается.");
        }

        if (!update.HasManifest || string.IsNullOrWhiteSpace(update.Asset.Sha256))
        {
            return new InstallResult(
                InstallStatus.Failed,
                "В релизе нет контрольной суммы файла.");
        }

        if (!File.Exists(packagePath))
        {
            return new InstallResult(InstallStatus.Failed, "Файл обновления не найден.");
        }

        return await _installer.InstallAsync(update, packagePath, progress: null, ct);
    }

    private static async Task<bool> IsPackageValidAsync(
        string path,
        UpdateInfo update,
        CancellationToken ct)
    {
        try
        {
            var file = new FileInfo(path);
            if (update.Asset.Size > 0 && file.Length != update.Asset.Size)
            {
                return false;
            }

            await using var stream = file.OpenRead();
            var hash = await SHA256.HashDataAsync(stream, ct);
            return string.Equals(
                Convert.ToHexString(hash),
                update.Asset.Sha256,
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public async Task<UpdateCheckResult> CheckAsync(
        bool userInitiated,
        CancellationToken ct = default)
    {
        if (!userInitiated && _current.IsDevelopment)
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.DevelopmentBuild,
                "Локальная сборка: автоматическая проверка отключена.");
        }

        var preferences = _preferences.Get();
        if (!userInitiated && !preferences.CheckOnStartup)
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.Disabled,
                "Автоматическая проверка обновлений выключена.");
        }

        var state = _stateStore.Load();
        var pendingUpdate = ReleaseVersion.TryParse(state.LastAvailableVersion, out var pendingVersion)
            && ReleaseVersion.TryParse(_current.Version, out var currentVersion)
            && pendingVersion.CompareTo(currentVersion) > 0;

        if (!userInitiated
            && !pendingUpdate
            && state.LastCheckedAt is { } lastChecked
            && DateTimeOffset.UtcNow - lastChecked < _options.EffectiveCheckInterval)
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.Throttled,
                $"Проверено недавно: {lastChecked.ToLocalTime():dd.MM.yyyy HH:mm}.",
                CheckedAt: lastChecked);
        }

        await _gate.WaitAsync(ct);
        try
        {
            _logger.LogInformation(
                "Update check started: current={CurrentVersion}, channel={Channel}, platform={Platform}, manual={Manual}",
                _current.Version,
                _current.Channel,
                _options.PlatformKey,
                userInitiated);

            var result = await CheckCoreAsync(userInitiated, preferences, state, ct);
            _logger.LogInformation(
                "Update check finished: status={Status}, message={Message}",
                result.Status,
                result.Message);
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<UpdateCheckResult> CheckCoreAsync(
        bool userInitiated,
        UpdateConfiguration preferences,
        UpdateState state,
        CancellationToken ct)
    {
        var fetch = await _client.FetchLatestReleaseAsync(state.ETag, ct);
        switch (fetch.Status)
        {
            case ReleaseFetchStatus.NoReleases:
                return new UpdateCheckResult(
                    UpdateCheckStatus.NoReleases,
                    "Опубликованных релизов пока нет.");
            case ReleaseFetchStatus.RateLimited:
                return new UpdateCheckResult(
                    UpdateCheckStatus.RateLimited,
                    RateLimitMessage(fetch.RateLimitReset),
                    RateLimitReset: fetch.RateLimitReset);
            case ReleaseFetchStatus.Failed:
                return new UpdateCheckResult(
                    UpdateCheckStatus.NetworkError,
                    fetch.Message ?? "Не удалось связаться с GitHub.");
        }

        var release = fetch.Release ?? state.CachedRelease;
        if (release == null)
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.InvalidData,
                "GitHub не вернул данные релиза.");
        }

        var tag = NormalizeTag(release.TagName);
        if (!ReleaseVersion.TryParse(tag, out var releaseVersion))
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.InvalidData,
                "В релизе неверный номер версии.");
        }

        var assets = release.Assets ?? [];
        var manifestAsset = assets.FirstOrDefault(
            asset => string.Equals(asset.Name, ManifestAssetName, StringComparison.Ordinal));

        UpdateManifest? manifest = null;
        if (manifestAsset != null)
        {
            var manifestBytes = await _client.FetchBytesAsync(
                manifestAsset.BrowserDownloadUrl,
                _options.MaxManifestBytes,
                ct);

            if (manifestBytes == null || manifestBytes.Length == 0)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.InvalidData,
                    "Не удалось прочитать манифест обновления.");
            }

            var signatureAsset = assets.FirstOrDefault(
                asset => string.Equals(
                    asset.Name,
                    ManifestSigner.SignatureAssetName,
                    StringComparison.Ordinal));
            var signature = signatureAsset == null
                ? null
                : await _client.FetchTextAsync(
                    signatureAsset.BrowserDownloadUrl,
                    _options.MaxManifestBytes,
                    ct);

            var signatureStatus = ManifestSignatureSettings.Verify(
                manifestBytes,
                signature?.Trim());
            if (signatureStatus is ManifestSignatureStatus.Missing
                or ManifestSignatureStatus.Invalid)
            {
                _logger.LogWarning(
                    "Update manifest signature rejected: {Status}",
                    signatureStatus);
                return new UpdateCheckResult(
                    UpdateCheckStatus.InvalidData,
                    signatureStatus == ManifestSignatureStatus.Missing
                        ? "В релизе нет подписи манифеста обновления."
                        : "Подпись манифеста обновления неверна.");
            }

            if (signatureStatus == ManifestSignatureStatus.Valid)
            {
                _logger.LogInformation("Update manifest signature verified.");
            }

            try
            {
                manifest = JsonSerializer.Deserialize<UpdateManifest>(manifestBytes, JsonOptions);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Update manifest is invalid");
                return new UpdateCheckResult(
                    UpdateCheckStatus.InvalidData,
                    "Манифест обновления повреждён.");
            }

            var manifestError = ValidateManifest(manifest, tag, releaseVersion);
            if (manifestError != null)
            {
                return new UpdateCheckResult(UpdateCheckStatus.InvalidData, manifestError);
            }
        }

        UpdateAsset? targetAsset = null;
        string? downloadUrl = null;

        if (manifest != null)
        {
            if (!manifest.Platforms.TryGetValue(_options.PlatformKey, out var platformAsset)
                || platformAsset == null
                || string.IsNullOrWhiteSpace(platformAsset.Asset)
                || Path.GetFileName(platformAsset.Asset) != platformAsset.Asset)
            {
                return UnsupportedPlatform(releaseVersion);
            }

            var releaseAsset = assets.FirstOrDefault(
                asset => string.Equals(asset.Name, platformAsset.Asset, StringComparison.Ordinal));
            if (releaseAsset == null)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.InvalidData,
                    $"В релизе нет файла {platformAsset.Asset}.");
            }

            if (releaseAsset.Size > 0 && platformAsset.Size > 0 && releaseAsset.Size != platformAsset.Size)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.InvalidData,
                    "Размер файла в манифесте не совпадает с релизом.");
            }

            targetAsset = platformAsset;
            downloadUrl = releaseAsset.BrowserDownloadUrl;
        }
        else
        {
            // Старые релизы до появления update.json. Проверка версии ещё
            // работает, но установка позже потребует манифест.
            var expectedAsset = _options.ExpectedAssetName;
            var releaseAsset = assets.FirstOrDefault(
                asset => string.Equals(asset.Name, expectedAsset, StringComparison.Ordinal));

            if (releaseAsset == null)
            {
                return UnsupportedPlatform(releaseVersion);
            }

            targetAsset = new UpdateAsset
            {
                Asset = expectedAsset,
                Size = releaseAsset.Size,
                Sha256 = string.Empty,
            };
            downloadUrl = releaseAsset.BrowserDownloadUrl;
        }

        if (targetAsset == null || string.IsNullOrWhiteSpace(downloadUrl))
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.InvalidData,
                "В релизе нет подходящего файла обновления.");
        }

        var checkedAt = DateTimeOffset.UtcNow;
        state.ETag = fetch.Status == ReleaseFetchStatus.Success ? fetch.ETag : state.ETag;
        state.LastCheckedAt = checkedAt;
        state.CachedRelease = release;

        var currentVersion = ReleaseVersion.TryParse(_current.Version, out var parsedCurrent)
            ? parsedCurrent
            : null;

        if (currentVersion != null && releaseVersion.CompareTo(currentVersion) <= 0)
        {
            state.LastAvailableVersion = null;
            _stateStore.Save(state);
            return new UpdateCheckResult(
                UpdateCheckStatus.UpToDate,
                "У вас последняя версия.",
                Update: null,
                CheckedAt: checkedAt);
        }

        if (!userInitiated
            && ReleaseVersion.TryParse(preferences.SkippedVersion, out var skipped)
            && skipped.CompareTo(releaseVersion) == 0)
        {
            state.LastAvailableVersion = releaseVersion.ToString();
            _stateStore.Save(state);
            return new UpdateCheckResult(
                UpdateCheckStatus.Skipped,
                $"Версия {releaseVersion} пропущена.",
                CheckedAt: checkedAt);
        }

        var info = new UpdateInfo(
            releaseVersion.ToString(),
            tag,
            release.PublishedAt ?? checkedAt,
            release.Body ?? string.Empty,
            string.IsNullOrWhiteSpace(release.HtmlUrl)
                ? ReleaseUrl(tag)
                : release.HtmlUrl!,
            targetAsset,
            downloadUrl,
            _options.PlatformKey,
            manifest != null);

        state.LastAvailableVersion = releaseVersion.ToString();
        _stateStore.Save(state);
        return new UpdateCheckResult(
            UpdateCheckStatus.UpdateAvailable,
            currentVersion == null
                ? $"Доступна версия {releaseVersion} (локальная сборка)."
                : $"Доступна версия {releaseVersion}.",
            info,
            checkedAt);
    }

    private string? ValidateManifest(
        UpdateManifest? manifest,
        string releaseTag,
        ReleaseVersion releaseVersion)
    {
        if (manifest == null)
        {
            return "Манифест обновления пуст.";
        }

        if (manifest.Schema != 1)
        {
            return $"Неизвестная схема манифеста: {manifest.Schema}.";
        }

        if (!string.Equals(manifest.Channel, _options.Channel, StringComparison.Ordinal))
        {
            return $"Релиз относится к каналу {manifest.Channel}.";
        }

        if (!ReleaseVersion.TryParse(manifest.Version, out var manifestVersion)
            || manifestVersion.CompareTo(releaseVersion) != 0)
        {
            return "Версия в манифесте не совпадает с тегом релиза.";
        }

        if (!string.Equals(NormalizeTag(manifest.Tag), releaseTag, StringComparison.Ordinal))
        {
            return "Тег в манифесте не совпадает с тегом релиза.";
        }

        manifest.Platforms ??= new Dictionary<string, UpdateAsset>(StringComparer.Ordinal);
        return null;
    }

    private UpdateCheckResult UnsupportedPlatform(ReleaseVersion releaseVersion)
    {
        return new UpdateCheckResult(
            UpdateCheckStatus.Unsupported,
            $"В версии {releaseVersion} нет файла для платформы {_options.PlatformKey}.");
    }

    private static string NormalizeTag(string? value)
    {
        var tag = (value ?? string.Empty).Trim();
        return tag.StartsWith('v') || tag.StartsWith('V') ? tag[1..] : tag;
    }

    private static string ReleaseUrl(string tag) =>
        $"https://github.com/{GitHubReleaseClient.RepositoryOwner}/{GitHubReleaseClient.RepositoryName}/releases/tag/v{tag}";

    private static string RateLimitMessage(DateTimeOffset? reset)
    {
        return reset is { } value
            ? $"GitHub ограничил запросы. Повторите после {value.ToLocalTime():HH:mm}."
            : "GitHub ограничил запросы. Попробуйте позже.";
    }
}
