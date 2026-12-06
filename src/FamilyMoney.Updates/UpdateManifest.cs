using System.Text.Json.Serialization;

namespace FamilyMoney.Updates;

public sealed class UpdateManifest
{
    [JsonPropertyName("schema")]
    public int Schema { get; set; }

    [JsonPropertyName("channel")]
    public string Channel { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("tag")]
    public string Tag { get; set; } = string.Empty;

    [JsonPropertyName("platforms")]
    public Dictionary<string, UpdateAsset> Platforms { get; set; } = new(StringComparer.Ordinal);
}

public sealed class UpdateAsset
{
    [JsonPropertyName("asset")]
    public string Asset { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("versionCode")]
    public int? VersionCode { get; set; }

    [JsonPropertyName("minSdk")]
    public int? MinSdk { get; set; }

    [JsonPropertyName("entryPoint")]
    public string? EntryPoint { get; set; }
}

public sealed record UpdateInfo(
    string Version,
    string Tag,
    DateTimeOffset PublishedAt,
    string Notes,
    string ReleaseUrl,
    UpdateAsset Asset,
    string DownloadUrl,
    string PlatformKey,
    bool HasManifest)
{
    public long Size => Asset.Size;
}
