using System.Diagnostics;
using System.Security.Cryptography;
using FamilyMoney.Updates;

namespace FamilyMoney.Services;

/// <summary>
/// Windows-установщик: распаковывает пакет рядом с приложением, запускает
/// updater и просит приложение завершиться. Файлы меняет только updater.
/// </summary>
public sealed class WindowsUpdateInstaller : IUpdateInstaller
{
    private const string DefaultEntryPoint = "FamilyMoney.Desktop.exe";
    private const string UpdaterFileName = "FamilyMoney.Updater.exe";

    public bool CanSelfUpdate
    {
        get
        {
            if (!OperatingSystem.IsWindows())
            {
                return false;
            }

            var installDir = InstallDirectory;
            var parent = Path.GetDirectoryName(installDir);
            if (string.IsNullOrWhiteSpace(parent)
                || string.Equals(installDir, Path.GetPathRoot(installDir)?.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
                || IsUnderTemp(installDir)
                || !IsLocalFixedDrive(installDir)
                || !File.Exists(Path.Combine(installDir, UpdaterFileName))
                || !File.Exists(Path.Combine(installDir, DefaultEntryPoint)))
            {
                return false;
            }

            try
            {
                if ((new DirectoryInfo(installDir).Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return false;
                }
            }
            catch (Exception)
            {
                return false;
            }

            return CanWrite(installDir) && CanWrite(parent);
        }
    }

    public async Task<InstallResult> InstallAsync(
        UpdateInfo update,
        string packagePath,
        IProgress<UpdateProgress>? progress,
        CancellationToken ct = default)
    {
        if (!CanSelfUpdate)
        {
            return new InstallResult(
                InstallStatus.Failed,
                "Автоматическое обновление недоступно: каталог приложения защищён или updater не найден.");
        }

        if (!update.HasManifest
            || string.IsNullOrWhiteSpace(update.Asset.Sha256)
            || string.IsNullOrWhiteSpace(update.Asset.Asset)
            || Path.GetFileName(update.Asset.Asset) != update.Asset.Asset
            || !File.Exists(packagePath))
        {
            return new InstallResult(
                InstallStatus.Failed,
                "Пакет обновления неполный: нет контрольной суммы или файла.");
        }

        var installDir = InstallDirectory;
        var stagingDir = installDir + ".update-" + update.Version;
        var backupDir = installDir + ".old-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
        var entryPoint = string.IsNullOrWhiteSpace(update.Asset.EntryPoint)
            ? DefaultEntryPoint
            : update.Asset.EntryPoint!;

        if (Path.GetFileName(entryPoint) != entryPoint
            || entryPoint.Contains(Path.DirectorySeparatorChar)
            || entryPoint.Contains(Path.AltDirectorySeparatorChar))
        {
            return new InstallResult(InstallStatus.Failed, "Некорректное имя точки входа.");
        }

        try
        {
            await using (var stream = File.OpenRead(packagePath))
            {
                var hash = await SHA256.HashDataAsync(stream, ct);
                if (!string.Equals(
                    Convert.ToHexString(hash),
                    update.Asset.Sha256,
                    StringComparison.OrdinalIgnoreCase))
                {
                    return new InstallResult(
                        InstallStatus.Failed,
                        "SHA-256 пакета не совпадает с манифестом.");
                }
            }

            DeleteDirectory(stagingDir);
            UpdatePackageExtractor.Extract(packagePath, stagingDir);

            if (!File.Exists(Path.Combine(stagingDir, entryPoint)))
            {
                DeleteDirectory(stagingDir);
                return new InstallResult(
                    InstallStatus.Failed,
                    $"В пакете нет {entryPoint}.");
            }

            if (Directory.Exists(backupDir))
            {
                backupDir += "-" + Guid.NewGuid().ToString("N")[..6];
            }

            var plan = new UpdatePlan
            {
                Pid = Environment.ProcessId,
                ProcessName = Process.GetCurrentProcess().ProcessName,
                ProcessStartedAt = Process.GetCurrentProcess().StartTime.ToUniversalTime(),
                InstallDir = installDir,
                StagingDir = stagingDir,
                BackupDir = backupDir,
                EntryPoint = entryPoint,
                Arguments = Environment.GetCommandLineArgs().Skip(1).ToArray(),
                AckPath = UpdatePaths.AckPath,
                ResultPath = UpdatePaths.ResultPath,
                JournalPath = Path.Combine(UpdatePaths.Root, "journal.json"),
                LogPath = Path.Combine(UpdatePaths.LogsDirectory, "updater.log"),
                Version = update.Version,
            };

            var planPath = Path.Combine(
                UpdatePaths.PlansDirectory,
                $"update-{update.Version}-{Guid.NewGuid():N}.json");
            UpdatePlanJson.Save(planPath, plan);

            var updaterPath = Path.Combine(installDir, UpdaterFileName);
            var updaterDirectory = Path.Combine(
                Path.GetTempPath(),
                "FamilyMoneyUpdater",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(updaterDirectory);
            var temporaryUpdater = Path.Combine(updaterDirectory, UpdaterFileName);
            File.Copy(updaterPath, temporaryUpdater, overwrite: true);

            var startInfo = new ProcessStartInfo(temporaryUpdater)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = updaterDirectory,
            };
            startInfo.ArgumentList.Add("--plan");
            startInfo.ArgumentList.Add(planPath);

            var process = Process.Start(startInfo);
            if (process == null)
            {
                DeleteDirectory(stagingDir);
                return new InstallResult(InstallStatus.Failed, "Не удалось запустить updater.");
            }

            progress?.Report(new UpdateProgress(update.Asset.Size, update.Asset.Size));
            await Task.CompletedTask;
            return new InstallResult(
                InstallStatus.RestartPending,
                "Приложение будет закрыто, обновление установится и запустится снова.");
        }
        catch (Exception ex)
        {
            DeleteDirectory(stagingDir);
            return new InstallResult(
                InstallStatus.Failed,
                $"Не удалось подготовить обновление: {ex.Message}");
        }
    }

    private static string InstallDirectory =>
        AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static bool IsUnderTemp(string path)
    {
        var temp = Path.GetFullPath(Path.GetTempPath())
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path)
            .StartsWith(temp, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLocalFixedDrive(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrWhiteSpace(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return false;
            }

            return new DriveInfo(root).DriveType == DriveType.Fixed;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool CanWrite(string directory)
    {
        try
        {
            var probe = Path.Combine(directory, ".familymoney-write-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "probe");
            File.Delete(probe);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void DeleteDirectory(string path)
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
            // Следующая попытка перезапишет staging.
        }
    }
}
