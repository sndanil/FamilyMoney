using FamilyMoney.Updates;
using Xunit;

namespace FamilyMoney.Tests;

public sealed class ReleaseManifestBuilderTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "FamilyMoneyReleaseManifestTests",
        Guid.NewGuid().ToString("N"));

    public ReleaseManifestBuilderTests()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, ReleaseManifestBuilder.WindowsAsset), "windows");
        File.WriteAllText(Path.Combine(_root, ReleaseManifestBuilder.AndroidAsset), "android");
        File.WriteAllText(Path.Combine(_root, ReleaseManifestBuilder.LinuxAsset), "linux");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void Build_ComputesHashesAndPlatforms()
    {
        var manifest = Build();

        Assert.Equal(1, manifest.Schema);
        Assert.Equal("0.261206.42", manifest.Version);
        Assert.Equal(3, manifest.Platforms.Count);
        Assert.Equal(7, manifest.Platforms["windows-x64"].Size);
        Assert.Equal(64, manifest.Platforms["windows-x64"].Sha256.Length);
        Assert.Equal(218749979, manifest.Platforms["android"].VersionCode);
        Assert.Equal(23, manifest.Platforms["android"].MinSdk);
    }

    [Fact]
    public void Verify_AcceptsGeneratedManifest()
    {
        var manifest = Build();
        var path = Path.Combine(_root, "update.json");
        ReleaseManifestBuilder.Write(path, manifest);

        var error = Verify(path);

        Assert.Null(error);
    }

    [Fact]
    public void Verify_RejectsWrongVersionCode()
    {
        var path = Path.Combine(_root, "update.json");
        ReleaseManifestBuilder.Write(path, Build());

        var error = Verify(path, versionCode: 218749978);

        Assert.Contains("android", error);
    }

    private UpdateManifest Build()
    {
        return ReleaseManifestBuilder.Build(
            "0.261206.42",
            "v0.261206.42",
            218749979,
            "stable",
            23,
            Path.Combine(_root, ReleaseManifestBuilder.WindowsAsset),
            Path.Combine(_root, ReleaseManifestBuilder.AndroidAsset),
            Path.Combine(_root, ReleaseManifestBuilder.LinuxAsset));
    }

    private string? Verify(string path, int versionCode = 218749979)
    {
        return ReleaseManifestBuilder.Verify(
            path,
            "0.261206.42",
            "v0.261206.42",
            versionCode,
            "stable",
            23,
            Path.Combine(_root, ReleaseManifestBuilder.WindowsAsset),
            Path.Combine(_root, ReleaseManifestBuilder.AndroidAsset),
            Path.Combine(_root, ReleaseManifestBuilder.LinuxAsset));
    }
}
