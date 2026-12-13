using System.Text.Json;
using FamilyMoney.Updates;
using Xunit;

namespace FamilyMoney.Tests;

public sealed class UpdateManifestTests
{
    [Fact]
    public void Deserializes_PlatformsAndVersionCode()
    {
        const string json = """
        {
          "schema": 1,
          "channel": "stable",
          "version": "0.261206.42",
          "tag": "v0.261206.42",
          "platforms": {
            "windows-x64": {
              "asset": "FamilyMoney.Desktop-win-x64.zip",
              "size": 123,
              "sha256": "abc",
              "entryPoint": "FamilyMoney.Desktop.exe"
            },
            "android": {
              "asset": "FamilyMoney.Android.apk",
              "size": 456,
              "sha256": "def",
              "versionCode": 218744999,
              "minSdk": 23
            }
          }
        }
        """;

        var manifest = JsonSerializer.Deserialize<UpdateManifest>(json);

        Assert.NotNull(manifest);
        Assert.Equal(1, manifest!.Schema);
        Assert.Equal("0.261206.42", manifest.Version);
        Assert.Equal("v0.261206.42", manifest.Tag);
        Assert.Equal(2, manifest.Platforms.Count);
        Assert.Equal("FamilyMoney.Desktop-win-x64.zip", manifest.Platforms["windows-x64"].Asset);
        Assert.Equal(218744999, manifest.Platforms["android"].VersionCode);
        Assert.Equal(23, manifest.Platforms["android"].MinSdk);
    }
}
