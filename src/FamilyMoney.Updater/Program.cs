using System.Diagnostics;
using System.Text.Json;
using FamilyMoney.Updates;

namespace FamilyMoney.Updater;

internal static class Program
{
    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan AckTimeout = TimeSpan.FromSeconds(60);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    public static int Main(string[] args)
    {
        try
        {
            return RunAsync(args).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            TryLog(null, $"fatal: {ex}");
            return 1;
        }
    }

    private static async Task<int> RunAsync(string[] args)
    {
        var planPath = GetPlanPath(args);
        if (planPath == null || !File.Exists(planPath))
        {
            TryLog(null, "plan path is missing");
            return 1;
        }

        var plan = UpdatePlanJson.Load(planPath);
        if (plan == null)
        {
            TryLog(null, "plan is invalid");
            return 1;
        }

        Log(plan, $"start version={plan.Version} pid={plan.Pid}");
        if (!Validate(plan, out var validationError))
        {
            Log(plan, $"invalid plan: {validationError}");
            WriteResult(plan, UpdateResultStatus.Failed, validationError);
            return 1;
        }

        try
        {
            File.Delete(plan.AckPath);
        }
        catch (Exception)
        {
            // Старый ack не критичен: новый файл перезапишет его.
        }
        if (!await WaitForExitAsync(plan))
        {
            var message = "Приложение не завершилось за 120 секунд; файлы не тронуты.";
            Log(plan, message);
            WriteResult(plan, UpdateResultStatus.Failed, message);
            return 1;
        }

        WriteJournal(plan);
        var backup = plan.BackupDir;
        try
        {
            Directory.Move(plan.InstallDir, backup);
        }
        catch (Exception ex)
        {
            Log(plan, $"cannot move install dir: {ex.Message}");
            WriteResult(plan, UpdateResultStatus.Failed, "Не удалось подготовить каталог приложения.");
            return 1;
        }

        try
        {
            Directory.Move(plan.StagingDir, plan.InstallDir);
        }
        catch (Exception ex)
        {
            Log(plan, $"cannot move staging dir: {ex.Message}");
            TryRestore(plan, backup);
            WriteResult(plan, UpdateResultStatus.Failed, "Не удалось заменить файлы приложения.");
            TryStartOld(plan);
            return 1;
        }

        var newProcess = StartApp(plan, plan.InstallDir);
        if (newProcess == null)
        {
            Log(plan, "cannot start new app");
            Rollback(plan, backup, "Не удалось запустить новую версию.");
            return 1;
        }

        if (await WaitForAckAsync(plan))
        {
            Log(plan, "update succeeded");
            DeleteDirectoryQuietly(backup);
            DeleteQuietly(plan.JournalPath);
            WriteResult(plan, UpdateResultStatus.Success, "Обновление установлено.");
            return 0;
        }

        Log(plan, "new app did not acknowledge startup; rolling back");
        TryKill(newProcess);
        Rollback(plan, backup, "Новая версия не подтвердила запуск.");
        return 1;
    }

    private static void Rollback(UpdatePlan plan, string backup, string message)
    {
        try
        {
            var failed = plan.InstallDir + ".failed-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
            if (Directory.Exists(plan.InstallDir))
            {
                Directory.Move(plan.InstallDir, failed);
            }

            Directory.Move(backup, plan.InstallDir);
            Log(plan, $"rolled back to previous version; failed dir={failed}");
        }
        catch (Exception ex)
        {
            Log(plan, $"rollback failed: {ex.Message}");
        }

        WriteResult(plan, UpdateResultStatus.RolledBack, message);
        TryStartOld(plan);
    }

    private static void TryRestore(UpdatePlan plan, string backup)
    {
        try
        {
            if (Directory.Exists(plan.InstallDir))
            {
                Directory.Move(
                    plan.InstallDir,
                    plan.InstallDir + ".failed-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"));
            }

            Directory.Move(backup, plan.InstallDir);
        }
        catch (Exception ex)
        {
            Log(plan, $"restore failed: {ex.Message}");
        }
    }

    private static void TryStartOld(UpdatePlan plan)
    {
        try
        {
            StartApp(plan, plan.InstallDir);
        }
        catch (Exception ex)
        {
            Log(plan, $"cannot restart old app: {ex.Message}");
        }
    }

    private static Process? StartApp(UpdatePlan plan, string installDir)
    {
        var executable = Path.Combine(installDir, plan.EntryPoint);
        if (!File.Exists(executable))
        {
            return null;
        }

        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = installDir,
            UseShellExecute = false,
        };

        foreach (var argument in plan.Arguments)
        {
            info.ArgumentList.Add(argument);
        }

        return Process.Start(info);
    }

    private static async Task<bool> WaitForExitAsync(UpdatePlan plan)
    {
        try
        {
            var process = Process.GetProcessById(plan.Pid);
            if (!string.IsNullOrWhiteSpace(plan.ProcessName)
                && !string.Equals(process.ProcessName, plan.ProcessName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (plan.ProcessStartedAt is { } startedAt
                && Math.Abs((process.StartTime.ToUniversalTime() - startedAt.UtcDateTime).TotalSeconds) > 5)
            {
                return true;
            }

            using var timeout = new CancellationTokenSource(ExitTimeout);
            await process.WaitForExitAsync(timeout.Token);
            return true;
        }
        catch (ArgumentException)
        {
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static async Task<bool> WaitForAckAsync(UpdatePlan plan)
    {
        var deadline = DateTime.UtcNow + AckTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(plan.AckPath))
            {
                try
                {
                    var ack = JsonSerializer.Deserialize<UpdateAck>(
                        File.ReadAllText(plan.AckPath),
                        JsonOptions);
                    if (ack != null && string.Equals(ack.Version, plan.Version, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
                catch (Exception)
                {
                    // Файл мог ещё дописываться; повторим.
                }
            }

            await Task.Delay(500);
        }

        return false;
    }

    private static bool Validate(UpdatePlan plan, out string error)
    {
        error = string.Empty;
        if (plan.Pid <= 0
            || string.IsNullOrWhiteSpace(plan.InstallDir)
            || string.IsNullOrWhiteSpace(plan.StagingDir)
            || string.IsNullOrWhiteSpace(plan.BackupDir)
            || string.IsNullOrWhiteSpace(plan.EntryPoint)
            || string.IsNullOrWhiteSpace(plan.Version)
            || string.IsNullOrWhiteSpace(plan.AckPath)
            || string.IsNullOrWhiteSpace(plan.ResultPath)
            || string.IsNullOrWhiteSpace(plan.JournalPath)
            || string.IsNullOrWhiteSpace(plan.LogPath))
        {
            error = "В плане не хватает обязательных полей.";
            return false;
        }

        plan.InstallDir = Path.GetFullPath(plan.InstallDir).TrimEnd(Path.DirectorySeparatorChar);
        plan.StagingDir = Path.GetFullPath(plan.StagingDir).TrimEnd(Path.DirectorySeparatorChar);
        plan.BackupDir = Path.GetFullPath(plan.BackupDir).TrimEnd(Path.DirectorySeparatorChar);

        var root = Path.GetPathRoot(plan.InstallDir)?.TrimEnd(Path.DirectorySeparatorChar);
        if (string.Equals(plan.InstallDir, root, StringComparison.OrdinalIgnoreCase))
        {
            error = "Каталог установки не может быть корнем диска.";
            return false;
        }

        if (Path.GetFileName(plan.EntryPoint) != plan.EntryPoint
            || plan.EntryPoint.Contains(Path.DirectorySeparatorChar)
            || plan.EntryPoint.Contains(Path.AltDirectorySeparatorChar))
        {
            error = "Некорректное имя точки входа.";
            return false;
        }

        var parent = Path.GetDirectoryName(plan.InstallDir);
        if (!string.Equals(parent, Path.GetDirectoryName(plan.StagingDir), StringComparison.OrdinalIgnoreCase)
            || !string.Equals(parent, Path.GetDirectoryName(plan.BackupDir), StringComparison.OrdinalIgnoreCase))
        {
            error = "Staging и backup должны лежать рядом с каталогом установки.";
            return false;
        }

        if (!Directory.Exists(plan.InstallDir) || !Directory.Exists(plan.StagingDir))
        {
            error = "Каталог установки или staging не найден.";
            return false;
        }

        if (!File.Exists(Path.Combine(plan.StagingDir, plan.EntryPoint)))
        {
            error = "В staging нет точки входа.";
            return false;
        }

        try
        {
            if ((new DirectoryInfo(plan.InstallDir).Attributes & FileAttributes.ReparsePoint) != 0)
            {
                error = "Каталог установки является reparse point.";
                return false;
            }
        }
        catch (Exception ex)
        {
            error = $"Не удалось проверить каталог установки: {ex.Message}";
            return false;
        }

        return true;
    }

    private static void WriteJournal(UpdatePlan plan)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(plan.JournalPath)!);
            File.WriteAllText(plan.JournalPath, JsonSerializer.Serialize(plan, JsonOptions));
        }
        catch (Exception ex)
        {
            Log(plan, $"cannot write journal: {ex.Message}");
        }
    }

    private static void WriteResult(UpdatePlan? plan, UpdateResultStatus status, string message)
    {
        if (plan == null || string.IsNullOrWhiteSpace(plan.ResultPath))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(plan.ResultPath)!);
            var result = new UpdateResult(status, plan.Version, message, DateTimeOffset.UtcNow);
            File.WriteAllText(plan.ResultPath, JsonSerializer.Serialize(result, JsonOptions));
        }
        catch (Exception ex)
        {
            Log(plan, $"cannot write result: {ex.Message}");
        }
    }

    private static void Log(UpdatePlan? plan, string message)
    {
        if (plan == null || string.IsNullOrWhiteSpace(plan.LogPath))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(plan.LogPath)!);
            File.AppendAllText(
                plan.LogPath,
                $"{DateTimeOffset.UtcNow:O} {message}{Environment.NewLine}");
        }
        catch (Exception)
        {
            // Логирование не должно мешать обновлению.
        }
    }

    private static void TryLog(UpdatePlan? plan, string message)
    {
        Log(plan, message);
    }

    private static string? GetPlanPath(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--plan", StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch (Exception)
        {
            // Процесс мог уже завершиться.
        }
    }

    private static void DeleteDirectoryQuietly(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception)
        {
            // Каталог уберётся при следующем обновлении.
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception)
        {
            // Не критично.
        }
    }
}
