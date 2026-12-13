namespace FamilyMoney.Updates;

public sealed class UpdateConfiguration
{
    public bool CheckOnStartup { get; set; } = true;

    public string? SkippedVersion { get; set; }

    public DateTimeOffset? LastPromptedAt { get; set; }

    public string? LastPromptedVersion { get; set; }
}

public interface IUpdatePreferences
{
    UpdateConfiguration Get();

    void Save(UpdateConfiguration configuration);
}

public sealed record UpdateOptions(
    string PlatformKey,
    string Channel = "stable",
    TimeSpan? CheckInterval = null,
    int MaxReleaseBytes = 1024 * 1024,
    int MaxManifestBytes = 64 * 1024)
{
    public TimeSpan EffectiveCheckInterval => CheckInterval ?? TimeSpan.FromHours(12);

    public string ExpectedAssetName => PlatformKey switch
    {
        "windows-x64" => "FamilyMoney.Desktop-win-x64.zip",
        "windows-arm64" => "FamilyMoney.Desktop-win-arm64.zip",
        "linux-x64" => "FamilyMoney.Desktop-linux-x64.tar.gz",
        "linux-arm64" => "FamilyMoney.Desktop-linux-arm64.tar.gz",
        "android" => "FamilyMoney.Android.apk",
        _ => string.Empty,
    };

    public static UpdateOptions Detect()
    {
        var architecture = System.Runtime.InteropServices.RuntimeInformation
            .ProcessArchitecture
            .ToString()
            .ToLowerInvariant();

        if (OperatingSystem.IsAndroid())
        {
            return new UpdateOptions("android");
        }

        if (OperatingSystem.IsWindows())
        {
            return new UpdateOptions($"windows-{architecture}");
        }

        if (OperatingSystem.IsLinux())
        {
            return new UpdateOptions($"linux-{architecture}");
        }

        return new UpdateOptions($"unknown-{architecture}");
    }
}
