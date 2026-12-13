using System.Reflection;

namespace FamilyMoney.Updates;

/// <summary>Версия и канал текущей сборки, зашитые при компиляции.</summary>
public sealed record BuildInfo(string Version, string Channel, string? Commit)
{
    public const string DevelopmentVersion = "0.0.0-dev";
    public const string DevelopmentChannel = "dev";

    public bool IsDevelopment =>
        string.Equals(Version, DevelopmentVersion, StringComparison.Ordinal)
        || string.Equals(Channel, DevelopmentChannel, StringComparison.Ordinal);

    public static BuildInfo Current { get; } = Load();

    private static BuildInfo Load()
    {
        var metadata = typeof(BuildInfo).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .ToDictionary(attribute => attribute.Key, attribute => attribute.Value);

        var version = Get(metadata, "FamilyMoney.BuildVersion", DevelopmentVersion);
        var channel = Get(metadata, "FamilyMoney.BuildChannel", DevelopmentChannel);
        var commit = Get(metadata, "FamilyMoney.BuildCommit", null);

        return new BuildInfo(
            string.IsNullOrWhiteSpace(version) ? DevelopmentVersion : version,
            string.IsNullOrWhiteSpace(channel) ? DevelopmentChannel : channel,
            string.IsNullOrWhiteSpace(commit) ? null : commit);
    }

    private static string? Get(
        IReadOnlyDictionary<string, string?> metadata,
        string key,
        string? fallback)
    {
        return metadata.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : fallback;
    }
}
