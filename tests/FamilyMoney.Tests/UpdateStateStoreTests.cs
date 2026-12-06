using FamilyMoney.Updates;
using Xunit;

namespace FamilyMoney.Tests;

public sealed class UpdateStateStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "FamilyMoneyUpdateStateTests",
        Guid.NewGuid().ToString("N"));

    public UpdateStateStoreTests()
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
    public void SaveAndLoad_RoundTripsState()
    {
        var store = new UpdateStateStore(_root);
        var state = new UpdateState
        {
            ETag = "\"abc\"",
            LastCheckedAt = DateTimeOffset.UtcNow,
            LastAvailableVersion = "0.261206.42",
            CachedRelease = new GitHubRelease
            {
                TagName = "v0.261206.42",
                Body = "notes",
            },
        };

        store.Save(state);
        var loaded = store.Load();

        Assert.Equal("\"abc\"", loaded.ETag);
        Assert.Equal("0.261206.42", loaded.LastAvailableVersion);
        Assert.Equal("v0.261206.42", loaded.CachedRelease?.TagName);
        Assert.Equal("notes", loaded.CachedRelease?.Body);
    }

    [Fact]
    public void Load_ReturnsEmptyStateForCorruptedJson()
    {
        var store = new UpdateStateStore(_root);
        File.WriteAllText(store.StatePath, "{ not json");

        var loaded = store.Load();

        Assert.Null(loaded.ETag);
        Assert.Null(loaded.LastCheckedAt);
        Assert.Null(loaded.CachedRelease);
    }
}
