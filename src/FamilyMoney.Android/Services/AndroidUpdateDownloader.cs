using System.Security.Cryptography;
using System.Text.Json;
using Android.App;
using Android.Content;
using FamilyMoney.Updates;
using Microsoft.Extensions.Logging;
using AndroidDownloadStatus = Android.App.DownloadStatus;
using UpdateDownloadStatus = FamilyMoney.Updates.DownloadStatus;
using Microsoft.Extensions.Logging.Abstractions;

namespace FamilyMoney.Android.Services;

/// <summary>
/// Android-загрузчик через системный DownloadManager. Загрузка продолжается
/// при свёрнутом приложении/блокировке экрана, а её ID и версия сохраняются,
/// чтобы после перезапуска процесса восстановить прогресс и установку.
/// </summary>
public sealed class AndroidUpdateDownloader : IUpdateDownloader
{
    private readonly Context _context;
    private readonly DownloadManager _downloadManager;
    private readonly ILogger<AndroidUpdateDownloader> _logger;

    public AndroidUpdateDownloader(ILogger<AndroidUpdateDownloader>? logger = null)
    {
        _context = Application.Context;
        _downloadManager = _context.GetSystemService(Context.DownloadService) as DownloadManager
            ?? throw new InvalidOperationException("DownloadManager недоступен.");
        _logger = logger ?? NullLogger<AndroidUpdateDownloader>.Instance;
    }

    public async Task<DownloadResult> DownloadAsync(
        UpdateInfo update,
        string destination,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken ct = default)
    {
        try
        {
            var record = AndroidDownloadRecordStore.Load();
            if (record != null && !Matches(record, update))
            {
                AndroidDownloadRecordStore.Clear(deleteFile: true);
                record = null;
            }

            if (record == null)
            {
                var path = GetDestinationPath(update);
                if (path == null)
                {
                    return new DownloadResult(
                        UpdateDownloadStatus.Failed,
                        null,
                        "Недоступен каталог для загрузки обновления.");
                }

                if (File.Exists(path) && IsFileValid(path, update))
                {
                    return new DownloadResult(UpdateDownloadStatus.Success, path, "Файл уже скачан.");
                }

                if (File.Exists(path))
                {
                    File.Delete(path);
                }

                var downloadId = Enqueue(update, path);
                if (downloadId <= 0)
                {
                    return new DownloadResult(
                        UpdateDownloadStatus.Failed,
                        null,
                        "Система не приняла загрузку обновления.");
                }

                record = new AndroidDownloadRecord
                {
                    DownloadId = downloadId,
                    Version = update.Version,
                    Path = path,
                    Update = update,
                };

                if (!AndroidDownloadRecordStore.Save(record))
                {
                    _downloadManager.Remove(downloadId);
                    return new DownloadResult(
                        UpdateDownloadStatus.Failed,
                        null,
                        "Не удалось сохранить состояние загрузки.");
                }
            }

            return await PollAsync(record, progress, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // DownloadManager продолжает качать; запись нужна для продолжения.
            return new DownloadResult(UpdateDownloadStatus.Canceled, null, "Загрузка приостановлена.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Cannot start Android update download");
            return new DownloadResult(
                UpdateDownloadStatus.Failed,
                null,
                $"Не удалось запустить загрузку: {ex.Message}");
        }
    }

    public Task<UpdateInfo?> GetPendingUpdateAsync(CancellationToken ct = default)
    {
        try
        {
            var record = AndroidDownloadRecordStore.Load();
            if (record?.Update == null)
            {
                return Task.FromResult<UpdateInfo?>(null);
            }

            if (IsCurrentOrOlder(record.Update.Version))
            {
                AndroidDownloadRecordStore.Clear(deleteFile: true);
                return Task.FromResult<UpdateInfo?>(null);
            }

            var snapshot = QueryDownload(record.DownloadId);
            if (snapshot == null)
            {
                if (File.Exists(record.Path) && IsFileValid(record.Path, record.Update))
                {
                    return Task.FromResult<UpdateInfo?>(record.Update);
                }

                AndroidDownloadRecordStore.Clear(deleteFile: true);
                return Task.FromResult<UpdateInfo?>(null);
            }

            if (snapshot.Status == AndroidDownloadStatus.Failed)
            {
                AndroidDownloadRecordStore.Clear(deleteFile: true);
                return Task.FromResult<UpdateInfo?>(null);
            }

            if (snapshot.Status == AndroidDownloadStatus.Successful)
            {
                if (IsFileValid(record.Path, record.Update))
                {
                    return Task.FromResult<UpdateInfo?>(record.Update);
                }

                AndroidDownloadRecordStore.Clear(deleteFile: true);
                return Task.FromResult<UpdateInfo?>(null);
            }

            return Task.FromResult<UpdateInfo?>(record.Update);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cannot restore Android update download state");
            return Task.FromResult<UpdateInfo?>(null);
        }
    }

    private async Task<DownloadResult> PollAsync(
        AndroidDownloadRecord record,
        IProgress<UpdateProgress>? progress,
        CancellationToken ct)
    {
        var update = record.Update;
        if (update == null)
        {
            return new DownloadResult(UpdateDownloadStatus.Failed, null, "Нет данных о загрузке.");
        }

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var snapshot = QueryDownload(record.DownloadId);
            if (snapshot == null)
            {
                if (File.Exists(record.Path) && IsFileValid(record.Path, update))
                {
                    return new DownloadResult(UpdateDownloadStatus.Success, record.Path, "Файл скачан.");
                }

                AndroidDownloadRecordStore.Clear(deleteFile: true);
                return new DownloadResult(
                    UpdateDownloadStatus.Failed,
                    null,
                    "Загрузка была удалена системой.");
            }

            long? total = snapshot.TotalBytes > 0
                ? snapshot.TotalBytes
                : update.Asset.Size > 0
                    ? update.Asset.Size
                    : (long?)null;
            progress?.Report(new UpdateProgress(snapshot.Bytes, total));

            if (snapshot.Status == AndroidDownloadStatus.Successful)
            {
                if (IsFileValid(record.Path, update))
                {
                    progress?.Report(new UpdateProgress(update.Asset.Size, update.Asset.Size));
                    return new DownloadResult(UpdateDownloadStatus.Success, record.Path, "Файл скачан.");
                }

                AndroidDownloadRecordStore.Clear(deleteFile: true);
                return new DownloadResult(
                    UpdateDownloadStatus.Failed,
                    null,
                    "Скачанный файл обновления повреждён.");
            }

            if (snapshot.Status == AndroidDownloadStatus.Failed)
            {
                AndroidDownloadRecordStore.Clear(deleteFile: true);
                return new DownloadResult(
                    UpdateDownloadStatus.Failed,
                    null,
                    "Не удалось скачать обновление.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(700), ct);
        }
    }

    private long Enqueue(UpdateInfo update, string path)
    {
        if (string.IsNullOrWhiteSpace(update.DownloadUrl))
        {
            throw new InvalidOperationException("Неверная ссылка на обновление.");
        }

        var uri = global::Android.Net.Uri.Parse(update.DownloadUrl);
        if (uri == null)
        {
            throw new InvalidOperationException("Неверная ссылка на обновление.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var fileName = Path.GetFileName(path);
        var request = new DownloadManager.Request(uri);
        request.SetTitle("Обновление FamilyMoney");
        request.SetDescription($"Версия {update.Version}");
        request.SetMimeType("application/vnd.android.package-archive");
        request.SetDestinationInExternalFilesDir(
            _context,
            global::Android.OS.Environment.DirectoryDownloads,
            fileName);
        request.SetNotificationVisibility(DownloadVisibility.VisibleNotifyCompleted);
        request.SetAllowedOverMetered(true);
        request.SetAllowedOverRoaming(false);
        return _downloadManager.Enqueue(request);
    }

    private string? GetDestinationPath(UpdateInfo update)
    {
        var directory = _context.GetExternalFilesDir(
            global::Android.OS.Environment.DirectoryDownloads);
        if (directory == null || string.IsNullOrWhiteSpace(directory.AbsolutePath))
        {
            return null;
        }

        Directory.CreateDirectory(directory.AbsolutePath);
        return Path.Combine(directory.AbsolutePath, $"FamilyMoney-{update.Version}.apk");
    }

    private DownloadSnapshot? QueryDownload(long downloadId)
    {
        using var cursor = _downloadManager.InvokeQuery(
            new DownloadManager.Query().SetFilterById(downloadId));
        if (cursor == null || !cursor.MoveToFirst())
        {
            return null;
        }

        var statusIndex = cursor.GetColumnIndex(DownloadManager.ColumnStatus);
        if (statusIndex < 0)
        {
            return null;
        }

        var bytesIndex = cursor.GetColumnIndex(DownloadManager.ColumnBytesDownloadedSoFar);
        var totalIndex = cursor.GetColumnIndex(DownloadManager.ColumnTotalSizeBytes);
        return new DownloadSnapshot(
            (AndroidDownloadStatus)cursor.GetInt(statusIndex),
            bytesIndex >= 0 ? cursor.GetLong(bytesIndex) : 0,
            totalIndex >= 0 ? cursor.GetLong(totalIndex) : -1);
    }

    private static bool Matches(AndroidDownloadRecord record, UpdateInfo update)
    {
        return record.Version == update.Version
            && record.Update?.Asset.Sha256 == update.Asset.Sha256
            && record.Update?.Asset.Asset == update.Asset.Asset;
    }

    private static bool IsCurrentOrOlder(string version)
    {
        return ReleaseVersion.TryParse(version, out var pending)
            && ReleaseVersion.TryParse(BuildInfo.Current.Version, out var current)
            && pending.CompareTo(current) <= 0;
    }

    private static bool IsFileValid(string path, UpdateInfo update)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            var info = new FileInfo(path);
            if (update.Asset.Size > 0 && info.Length != update.Asset.Size)
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(update.Asset.Sha256))
            {
                return false;
            }

            using var stream = File.OpenRead(path);
            var hash = Convert.ToHexString(SHA256.HashData(stream));
            return string.Equals(hash, update.Asset.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Очищает сохранённый ID/файл после результата PackageInstaller.</summary>
    public static void ClearStoredRecord()
    {
        AndroidDownloadRecordStore.Clear(deleteFile: true);
    }

    private sealed record DownloadSnapshot(AndroidDownloadStatus Status, long Bytes, long TotalBytes);
}

internal sealed class AndroidDownloadRecord
{
    public long DownloadId { get; set; }

    public string Version { get; set; } = string.Empty;

    public string Path { get; set; } = string.Empty;

    public UpdateInfo? Update { get; set; }
}

internal static class AndroidDownloadRecordStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private static string RecordPath =>
        System.IO.Path.Combine(UpdatePaths.Root, "android-download.json");

    public static AndroidDownloadRecord? Load()
    {
        try
        {
            return File.Exists(RecordPath)
                ? JsonSerializer.Deserialize<AndroidDownloadRecord>(
                    File.ReadAllText(RecordPath),
                    JsonOptions)
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static bool Save(AndroidDownloadRecord record)
    {
        try
        {
            Directory.CreateDirectory(UpdatePaths.Root);
            var temporary = RecordPath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(record, JsonOptions));
            File.Move(temporary, RecordPath, overwrite: true);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static void Clear(bool deleteFile)
    {
        try
        {
            var record = Load();
            if (deleteFile && !string.IsNullOrWhiteSpace(record?.Path))
            {
                File.Delete(record.Path);
            }

            File.Delete(RecordPath);
        }
        catch (Exception)
        {
            // Состояние загрузки не должно мешать запуску приложения.
        }
    }
}
