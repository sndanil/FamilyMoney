using System.Security.Cryptography;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Provider;
using FamilyMoney.Updates;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

// API ниже 26/28/31 вызывается только после проверок Build.VERSION;
// анализатор не умеет выводить это из тернарных условий.
#pragma warning disable CA1416, CA1422

namespace FamilyMoney.Android.Services;

/// <summary>
/// Android-установщик: проверяет APK, при необходимости открывает настройки
/// «Установка неизвестных приложений» и передаёт файл PackageInstaller.
/// </summary>
public sealed class AndroidUpdateInstaller : IUpdateInstaller
{
    public const string VersionExtra = "com.familymoney.app.UPDATE_VERSION";

    private const int StatusPendingUserAction = -1;
    private const int StatusSuccess = 0;
    private const int StatusFailureBlocked = 2;
    private const int StatusFailureAborted = 3;
    private const int StatusFailureInvalid = 4;
    private const int StatusFailureConflict = 5;
    private const int StatusFailureStorage = 6;
    private const int StatusFailureIncompatible = 7;

    private readonly Context _context;
    private readonly PackageManager _packageManager;
    private readonly ILogger<AndroidUpdateInstaller> _logger;

    private string? _pendingPath;
    private string? _pendingVersion;

    public static AndroidUpdateInstaller? Instance { get; private set; }

    public AndroidUpdateInstaller(ILogger<AndroidUpdateInstaller>? logger = null)
    {
        _context = Application.Context;
        _packageManager = _context.PackageManager
            ?? throw new InvalidOperationException("PackageManager недоступен.");
        _logger = logger ?? NullLogger<AndroidUpdateInstaller>.Instance;
        Instance = this;
    }

    public bool CanSelfUpdate => OperatingSystem.IsAndroid();

    public Task<InstallResult> InstallAsync(
        UpdateInfo update,
        string packagePath,
        IProgress<UpdateProgress>? progress,
        CancellationToken ct = default)
    {
        var error = VerifyApk(packagePath, update);
        if (error != null)
        {
            return Task.FromResult(new InstallResult(InstallStatus.Failed, error));
        }

        if (!CanInstallPackages())
        {
            _pendingPath = packagePath;
            _pendingVersion = update.Version;
            if (!OpenUnknownSourcesSettings())
            {
                return Task.FromResult(new InstallResult(
                    InstallStatus.Failed,
                    "Откройте настройки «Установка неизвестных приложений» вручную."));
            }

            return Task.FromResult(new InstallResult(
                InstallStatus.PermissionRequired,
                "Разрешите установку из этого источника и вернитесь в приложение."));
        }

        return StartInstallerAsync(packagePath, update.Version, ct);
    }

    /// <summary>Вызывается из MainActivity.OnResume после возврата из настроек.</summary>
    public async void ResumePendingInstall()
    {
        if (_pendingPath == null || _pendingVersion == null || !CanInstallPackages())
        {
            return;
        }

        var path = _pendingPath;
        var version = _pendingVersion;
        _pendingPath = null;
        _pendingVersion = null;

        try
        {
            var result = await StartInstallerAsync(path, version);
            _logger.LogInformation("Resumed Android install: {Status} {Message}", result.Status, result.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Cannot resume Android install");
            UpdateResultStore.Write(new UpdateResult(
                UpdateResultStatus.Failed,
                version,
                "Не удалось запустить установщик Android.",
                DateTimeOffset.UtcNow));
        }
    }

    private string? VerifyApk(string packagePath, UpdateInfo update)
    {
        if (!File.Exists(packagePath))
        {
            return "APK не найден.";
        }

        if (!string.Equals(update.Asset.Asset, "FamilyMoney.Android.apk", StringComparison.Ordinal))
        {
            return "В манифесте указан не тот APK.";
        }

        if (string.IsNullOrWhiteSpace(update.Asset.Sha256))
        {
            return "В манифесте нет SHA-256 APK.";
        }

        using (var stream = File.OpenRead(packagePath))
        {
            var actual = Convert.ToHexString(SHA256.HashData(stream));
            if (!string.Equals(actual, update.Asset.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return "SHA-256 APK не совпадает с манифестом.";
            }
        }

        var flags = SigningFlags;
        var archive = _packageManager.GetPackageArchiveInfo(packagePath, flags);
        if (archive == null)
        {
            return "Не удалось прочитать APK.";
        }

        if (!string.Equals(archive.PackageName, _context.PackageName, StringComparison.Ordinal))
        {
            return "APK относится к другому приложению.";
        }

        var current = _packageManager.GetPackageInfo(_context.PackageName!, flags);
        if (current == null)
        {
            return "Не удалось определить установленную версию.";
        }

        var archiveCode = GetVersionCode(archive);
        var currentCode = GetVersionCode(current);
        if (archiveCode <= currentCode)
        {
            return "Версия APK не новее установленной.";
        }

        if (update.Asset.VersionCode is int expected && archiveCode != expected)
        {
            return "versionCode APK не совпадает с манифестом.";
        }

        if (Build.VERSION.SdkInt >= BuildVersionCodes.N
            && archive.ApplicationInfo is { } application
            && application.MinSdkVersion > (int)Build.VERSION.SdkInt)
        {
            return "APK требует более новую версию Android.";
        }

        var archiveSigner = GetSignerHash(archive);
        var currentSigner = GetSignerHash(current);
        if (archiveSigner == null
            || currentSigner == null
            || !CryptographicOperations.FixedTimeEquals(archiveSigner, currentSigner))
        {
            return "Подпись APK не совпадает с установленным приложением.";
        }

        return null;
    }

    private async Task<InstallResult> StartInstallerAsync(
        string packagePath,
        string version,
        CancellationToken ct = default)
    {
        if (!CanInstallPackages())
        {
            return new InstallResult(
                InstallStatus.PermissionRequired,
                "Разрешите установку из этого источника.");
        }

        try
        {
            var file = new FileInfo(packagePath);
            var installer = _packageManager.PackageInstaller
                ?? throw new InvalidOperationException("PackageInstaller недоступен.");
            var parameters = new PackageInstaller.SessionParams(PackageInstallMode.FullInstall);
            parameters.SetAppPackageName(_context.PackageName);
            parameters.SetSize(file.Length);

            var sessionId = installer.CreateSession(parameters);
            using var session = installer.OpenSession(sessionId);
            using (var input = File.OpenRead(packagePath))
            using (var output = session.OpenWrite("base.apk", 0, file.Length))
            {
                await input.CopyToAsync(output, ct);
                session.Fsync(output);
            }

            var intent = new Intent(_context, typeof(InstallResultReceiver));
            intent.PutExtra(VersionExtra, version);
            var flags = PendingIntentFlags.UpdateCurrent;
            if (Build.VERSION.SdkInt >= BuildVersionCodes.S)
            {
                flags |= PendingIntentFlags.Mutable;
            }

            var pendingIntent = PendingIntent.GetBroadcast(_context, sessionId, intent, flags);
            if (pendingIntent?.IntentSender is not { } sender)
            {
                return new InstallResult(
                    InstallStatus.Failed,
                    "Не удалось подготовить установщик Android.");
            }

            session.Commit(sender);

            return new InstallResult(
                InstallStatus.UserActionPending,
                "Подтвердите установку в системном окне.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Cannot start Android PackageInstaller");
            return new InstallResult(
                InstallStatus.Failed,
                $"Не удалось запустить установщик: {ex.Message}");
        }
    }

    private bool CanInstallPackages()
    {
        return Build.VERSION.SdkInt < BuildVersionCodes.O
            || _packageManager.CanRequestPackageInstalls();
    }

    private bool OpenUnknownSourcesSettings()
    {
        try
        {
            var intent = Build.VERSION.SdkInt >= BuildVersionCodes.O
                ? new Intent(
                    Settings.ActionManageUnknownAppSources,
                    global::Android.Net.Uri.Parse("package:" + _context.PackageName))
                : new Intent(Settings.ActionSecuritySettings);
            intent.AddFlags(ActivityFlags.NewTask);
            _context.StartActivity(intent);
            return true;
        }
        catch (ActivityNotFoundException)
        {
            try
            {
                var fallback = new Intent(Settings.ActionSecuritySettings);
                fallback.AddFlags(ActivityFlags.NewTask);
                _context.StartActivity(fallback);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static PackageInfoFlags SigningFlags =>
        Build.VERSION.SdkInt >= BuildVersionCodes.P
            ? PackageInfoFlags.SigningCertificates
            : PackageInfoFlags.Signatures;

    private static long GetVersionCode(PackageInfo info)
    {
        return Build.VERSION.SdkInt >= BuildVersionCodes.P
            ? info.LongVersionCode
            : info.VersionCode;
    }

    private static byte[]? GetSignerHash(PackageInfo info)
    {
        byte[]? signature = null;
        if (Build.VERSION.SdkInt >= BuildVersionCodes.P)
        {
            var signers = info.SigningInfo?.GetApkContentsSigners();
            if (signers is { Length: > 0 })
            {
                signature = signers[0].ToByteArray();
            }
        }
        else
        {
            var signatures = info.Signatures;
            if (signatures is { Count: > 0 })
            {
                signature = signatures[0].ToByteArray();
            }
        }

        return signature == null ? null : SHA256.HashData(signature);
    }

    internal static string FailureMessage(int status)
    {
        return status switch
        {
            StatusFailureBlocked => "Установка заблокирована системой.",
            StatusFailureAborted => "Установка отменена.",
            StatusFailureInvalid => "APK повреждён.",
            StatusFailureConflict => "Конфликт с установленной версией.",
            StatusFailureStorage => "Недостаточно места.",
            StatusFailureIncompatible => "APK несовместим с устройством.",
            _ => "Установка не удалась.",
        };
    }

    internal static bool IsSuccess(int status) => status == StatusSuccess;

    internal static bool IsPendingUserAction(int status) => status == StatusPendingUserAction;
}
