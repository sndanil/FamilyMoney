using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace FamilyMoney.Updates;

/// <summary>
/// Сборка и проверка update.json. Живёт в общем проекте, чтобы release-инструмент
/// и тесты использовали один и тот же код; Python в пайплайне не нужен.
/// </summary>
public static partial class ReleaseManifestBuilder
{
    public const string WindowsAsset = "FamilyMoney.Desktop-win-x64.zip";
    public const string AndroidAsset = "FamilyMoney.Android.apk";
    public const string LinuxAsset = "FamilyMoney.Desktop-linux-x64.tar.gz";
    public const int MaxVersionCode = 2_100_000_000;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static UpdateManifest Build(
        string version,
        string tag,
        int versionCode,
        string channel,
        int minSdk,
        string windowsPath,
        string androidPath,
        string? linuxPath)
    {
        ValidateVersion(version, tag);
        ValidateCommon(versionCode, channel, minSdk);

        var platforms = new Dictionary<string, UpdateAsset>(StringComparer.Ordinal)
        {
            ["windows-x64"] = BuildAsset(windowsPath, WindowsAsset, entryPoint: "FamilyMoney.Desktop.exe"),
            ["android"] = BuildAndroidAsset(androidPath, versionCode, minSdk),
        };

        if (!string.IsNullOrWhiteSpace(linuxPath))
        {
            platforms["linux-x64"] = BuildAsset(linuxPath, LinuxAsset);
        }

        return new UpdateManifest
        {
            Schema = 1,
            Channel = channel,
            Version = version,
            Tag = tag,
            Platforms = platforms,
        };
    }

    public static void Write(string outputPath, UpdateManifest manifest)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var json = JsonSerializer.Serialize(manifest, JsonOptions) + Environment.NewLine;
        File.WriteAllText(outputPath, json, new System.Text.UTF8Encoding(false));
    }

    public static string? Verify(
        string manifestPath,
        string version,
        string tag,
        int versionCode,
        string channel,
        int minSdk,
        string windowsPath,
        string androidPath,
        string? linuxPath)
    {
        if (!File.Exists(manifestPath))
        {
            return $"Нет файла {manifestPath}";
        }

        UpdateManifest? actual;
        try
        {
            actual = JsonSerializer.Deserialize<UpdateManifest>(
                File.ReadAllText(manifestPath),
                new JsonSerializerOptions(JsonSerializerDefaults.Web)
                {
                    PropertyNameCaseInsensitive = true,
                });
        }
        catch (JsonException ex)
        {
            return $"update.json не разбирается: {ex.Message}";
        }

        if (actual == null)
        {
            return "update.json пуст.";
        }

        var expected = Build(
            version,
            tag,
            versionCode,
            channel,
            minSdk,
            windowsPath,
            androidPath,
            linuxPath);

        if (actual.Schema != expected.Schema)
        {
            return $"schema={actual.Schema}, ожидалось {expected.Schema}.";
        }

        if (actual.Version != expected.Version || actual.Tag != expected.Tag)
        {
            return "version/tag в update.json не совпадают с ожидаемыми.";
        }

        if (actual.Channel != expected.Channel)
        {
            return "Канал в update.json не совпадает.";
        }

        if (actual.Platforms == null)
        {
            return "В update.json нет platforms.";
        }

        foreach (var (name, expectedAsset) in expected.Platforms)
        {
            if (!actual.Platforms.TryGetValue(name, out var actualAsset))
            {
                return $"В update.json нет платформы {name}.";
            }

            if (actualAsset.Asset != expectedAsset.Asset
                || actualAsset.Size != expectedAsset.Size
                || !string.Equals(actualAsset.Sha256, expectedAsset.Sha256, StringComparison.OrdinalIgnoreCase)
                || actualAsset.VersionCode != expectedAsset.VersionCode
                || actualAsset.MinSdk != expectedAsset.MinSdk
                || actualAsset.EntryPoint != expectedAsset.EntryPoint)
            {
                return $"Данные платформы {name} не совпадают с фактическими файлами.";
            }
        }

        if (actual.Platforms.Count != expected.Platforms.Count)
        {
            return "В update.json лишние платформы.";
        }

        return null;
    }

    private static UpdateAsset BuildAndroidAsset(string path, int versionCode, int minSdk)
    {
        var asset = BuildAsset(path, AndroidAsset);
        asset.VersionCode = versionCode;
        asset.MinSdk = minSdk;
        return asset;
    }

    private static UpdateAsset BuildAsset(string path, string expectedName, string? entryPoint = null)
    {
        if (!File.Exists(path))
        {
            throw new ArgumentException($"Нет файла {path}");
        }

        if (!string.Equals(Path.GetFileName(path), expectedName, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Неверное имя ассета: {Path.GetFileName(path)}, ожидалось {expectedName}");
        }

        return new UpdateAsset
        {
            Asset = expectedName,
            Size = new FileInfo(path).Length,
            Sha256 = ComputeSha256(path),
            EntryPoint = entryPoint,
        };
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static void ValidateVersion(string version, string tag)
    {
        if (!VersionPattern().IsMatch(version))
        {
            throw new ArgumentException($"Неверная версия: {version}");
        }

        var datePart = version.Substring(2, 6);
        if (!int.TryParse(datePart, NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            throw new ArgumentException($"Неверная дата в версии: {version}");
        }

        var year = 2000 + int.Parse(datePart[..2], CultureInfo.InvariantCulture);
        var month = int.Parse(datePart.Substring(2, 2), CultureInfo.InvariantCulture);
        var day = int.Parse(datePart.Substring(4, 2), CultureInfo.InvariantCulture);
        try
        {
            _ = new DateOnly(year, month, day);
        }
        catch (ArgumentOutOfRangeException)
        {
            throw new ArgumentException($"Неверная дата в версии: {version}");
        }

        if (tag != "v" + version)
        {
            throw new ArgumentException($"Тег {tag} не соответствует версии {version}");
        }
    }

    private static void ValidateCommon(int versionCode, string channel, int minSdk)
    {
        if (versionCode <= 0 || versionCode > MaxVersionCode)
        {
            throw new ArgumentException(
                $"versionCode {versionCode} вне диапазона 1..{MaxVersionCode}");
        }

        if (!ChannelPattern().IsMatch(channel))
        {
            throw new ArgumentException($"Неверный канал: {channel}");
        }

        if (minSdk <= 0)
        {
            throw new ArgumentException("minSdk должен быть положительным.");
        }
    }

    [GeneratedRegex(@"^0\.\d{6}\.\d+$")]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^[a-z][a-z0-9-]*$")]
    private static partial Regex ChannelPattern();
}
