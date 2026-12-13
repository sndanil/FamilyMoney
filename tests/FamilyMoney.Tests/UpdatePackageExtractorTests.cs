using System.IO.Compression;
using FamilyMoney.Updates;
using Xunit;

namespace FamilyMoney.Tests;

public sealed class UpdatePackageExtractorTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "FamilyMoneyUpdateExtractorTests",
        Guid.NewGuid().ToString("N"));

    public UpdatePackageExtractorTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void Extract_WritesFilesAndDirectories()
    {
        var zip = Path.Combine(_root, "package.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            var directory = archive.CreateEntry("app/");
            _ = directory;
            var entry = archive.CreateEntry("app/FamilyMoney.Desktop.exe");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("binary");
        }

        var destination = Path.Combine(_root, "staging");
        UpdatePackageExtractor.Extract(zip, destination);

        Assert.True(File.Exists(Path.Combine(destination, "app", "FamilyMoney.Desktop.exe")));
        Assert.Equal(
            "binary",
            File.ReadAllText(Path.Combine(destination, "app", "FamilyMoney.Desktop.exe")));
    }

    [Fact]
    public void Extract_RejectsPathTraversal()
    {
        var zip = Path.Combine(_root, "evil.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("../outside.txt");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("evil");
        }

        var destination = Path.Combine(_root, "staging");
        Assert.Throws<InvalidDataException>(
            () => UpdatePackageExtractor.Extract(zip, destination));
        Assert.False(File.Exists(Path.Combine(_root, "outside.txt")));
    }

    [Fact]
    public void UpdatePlanJson_RoundTrips()
    {
        var path = Path.Combine(_root, "plan.json");
        var plan = new UpdatePlan
        {
            Pid = 123,
            InstallDir = @"C:\Apps\FamilyMoney",
            StagingDir = @"C:\Apps\FamilyMoney.update-1",
            BackupDir = @"C:\Apps\FamilyMoney.old-1",
            EntryPoint = "FamilyMoney.Desktop.exe",
            Arguments = ["--database", "family.db"],
            Version = "0.261206.42",
        };

        UpdatePlanJson.Save(path, plan);
        var loaded = UpdatePlanJson.Load(path);

        Assert.NotNull(loaded);
        Assert.Equal(123, loaded!.Pid);
        Assert.Equal("0.261206.42", loaded.Version);
        Assert.Equal(["--database", "family.db"], loaded.Arguments);
    }
}
