using System.Text.Json;

namespace FamilyMoney.Updates;

/// <summary>Пути общего состояния обновлений рядом с данными приложения.</summary>
public static class UpdatePaths
{
    public static string Root { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FamilyMoney",
        "updates");

    public static string StatePath => Path.Combine(Root, "state.json");

    public static string AckPath => Path.Combine(Root, "ack.json");

    public static string ResultPath => Path.Combine(Root, "result.json");

    public static string LogsDirectory => Path.Combine(Root, "logs");

    public static string PackagesDirectory => Path.Combine(Root, "packages");

    public static string PlansDirectory => Path.Combine(Root, "plans");
}

public enum UpdateResultStatus
{
    Success,
    RolledBack,
    Failed,
}

public sealed record UpdateResult(
    UpdateResultStatus Status,
    string? Version,
    string? Message,
    DateTimeOffset At);

public static class UpdateResultStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    public static void Write(UpdateResult result)
    {
        Directory.CreateDirectory(UpdatePaths.Root);
        var temporary = UpdatePaths.ResultPath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(result, JsonOptions));
        File.Move(temporary, UpdatePaths.ResultPath, overwrite: true);
    }

    public static UpdateResult? ReadAndDelete()
    {
        try
        {
            if (!File.Exists(UpdatePaths.ResultPath))
            {
                return null;
            }

            var json = File.ReadAllText(UpdatePaths.ResultPath);
            File.Delete(UpdatePaths.ResultPath);
            return JsonSerializer.Deserialize<UpdateResult>(json, JsonOptions);
        }
        catch (Exception)
        {
            try
            {
                File.Delete(UpdatePaths.ResultPath);
            }
            catch (Exception)
            {
                // Состояние не должно мешать запуску приложения.
            }

            return null;
        }
    }
}

public sealed record UpdateAck(string Version, DateTimeOffset StartedAt);

public static class UpdateAckStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    public static void Write(string version)
    {
        try
        {
            Directory.CreateDirectory(UpdatePaths.Root);
            var ack = new UpdateAck(version, DateTimeOffset.UtcNow);
            File.WriteAllText(UpdatePaths.AckPath, JsonSerializer.Serialize(ack, JsonOptions));
        }
        catch (Exception)
        {
            // Если ack не записался, updater откатится — это безопаснее.
        }
    }

    public static UpdateAck? TryRead()
    {
        try
        {
            if (!File.Exists(UpdatePaths.AckPath))
            {
                return null;
            }

            return JsonSerializer.Deserialize<UpdateAck>(
                File.ReadAllText(UpdatePaths.AckPath),
                JsonOptions);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static void Clear()
    {
        try
        {
            File.Delete(UpdatePaths.AckPath);
        }
        catch (Exception)
        {
            // Не критично.
        }
    }
}

public sealed class UpdatePlan
{
    public int Pid { get; set; }

    public string ProcessName { get; set; } = string.Empty;

    public DateTimeOffset? ProcessStartedAt { get; set; }

    public string InstallDir { get; set; } = string.Empty;

    public string StagingDir { get; set; } = string.Empty;

    public string BackupDir { get; set; } = string.Empty;

    public string EntryPoint { get; set; } = string.Empty;

    public string[] Arguments { get; set; } = [];

    public string AckPath { get; set; } = string.Empty;

    public string ResultPath { get; set; } = string.Empty;

    public string JournalPath { get; set; } = string.Empty;

    public string LogPath { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;
}

public static class UpdatePlanJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    public static void Save(string path, UpdatePlan plan)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(plan, Options));
    }

    public static UpdatePlan? Load(string path)
    {
        return JsonSerializer.Deserialize<UpdatePlan>(
            File.ReadAllText(path),
            Options);
    }
}

public sealed record UpdateProgress(long BytesReceived, long? TotalBytes)
{
    public double? Fraction => TotalBytes is > 0
        ? Math.Clamp((double)BytesReceived / TotalBytes.Value, 0, 1)
        : null;
}

public enum DownloadStatus
{
    Success,
    Failed,
    Canceled,
}

public sealed record DownloadResult(
    DownloadStatus Status,
    string? Path,
    string Message);

public enum InstallStatus
{
    Success,
    RestartPending,
    PermissionRequired,
    UserActionPending,
    Failed,
}

public sealed record InstallResult(InstallStatus Status, string Message);

public interface IUpdateInstaller
{
    bool CanSelfUpdate { get; }

    Task<InstallResult> InstallAsync(
        UpdateInfo update,
        string packagePath,
        IProgress<UpdateProgress>? progress,
        CancellationToken ct = default);
}

public sealed class NullUpdateInstaller : IUpdateInstaller
{
    public bool CanSelfUpdate => false;

    public Task<InstallResult> InstallAsync(
        UpdateInfo update,
        string packagePath,
        IProgress<UpdateProgress>? progress,
        CancellationToken ct = default)
    {
        return Task.FromResult(new InstallResult(
            InstallStatus.Failed,
            "Автоматическая установка на этой платформе пока не поддерживается."));
    }
}

public interface IAppLifecycle
{
    void RequestExitForRestart();
}

public sealed class NullAppLifecycle : IAppLifecycle
{
    public void RequestExitForRestart()
    {
    }
}
