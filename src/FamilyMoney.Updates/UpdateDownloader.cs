namespace FamilyMoney.Updates;

/// <summary>
/// Загрузка пакета обновления. На Windows/Linux используется общий HttpClient,
/// на Android — системный DownloadManager, который продолжает работу в фоне.
/// </summary>
public interface IUpdateDownloader
{
    Task<DownloadResult> DownloadAsync(
        UpdateInfo update,
        string destination,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken ct = default);

    /// <summary>
    /// Возвращает обновление, загрузка которого уже запущена/завершена и должна
    /// быть продолжена после перезапуска приложения.
    /// </summary>
    Task<UpdateInfo?> GetPendingUpdateAsync(CancellationToken ct = default);
}

public sealed class HttpUpdateDownloader : IUpdateDownloader
{
    private readonly GitHubReleaseClient _client;

    public HttpUpdateDownloader(GitHubReleaseClient client)
    {
        _client = client;
    }

    public Task<DownloadResult> DownloadAsync(
        UpdateInfo update,
        string destination,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken ct = default)
    {
        return _client.DownloadFileAsync(
            update.DownloadUrl,
            destination,
            update.Asset.Size,
            update.Asset.Sha256,
            progress,
            ct);
    }

    public Task<UpdateInfo?> GetPendingUpdateAsync(CancellationToken ct = default)
    {
        return Task.FromResult<UpdateInfo?>(null);
    }
}
