using System.Text.Json;
using System.Text.Json.Serialization;

namespace FamilyMoney.Updates;

public sealed class UpdateState
{
    [JsonPropertyName("etag")]
    public string? ETag { get; set; }

    [JsonPropertyName("lastCheckedAt")]
    public DateTimeOffset? LastCheckedAt { get; set; }

    [JsonPropertyName("lastNotifiedVersion")]
    public string? LastNotifiedVersion { get; set; }

    [JsonPropertyName("lastAvailableVersion")]
    public string? LastAvailableVersion { get; set; }

    [JsonPropertyName("cachedRelease")]
    public GitHubRelease? CachedRelease { get; set; }
}

/// <summary>Маленькое состояние обновлений рядом с данными приложения.</summary>
public sealed class UpdateStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _directory;
    private readonly string _path;

    public UpdateStateStore(string directory)
    {
        _directory = directory;
        _path = System.IO.Path.Combine(directory, "state.json");
    }

    public string StatePath => _path;

    public UpdateState Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return new UpdateState();
            }

            var json = File.ReadAllText(_path);
            return JsonSerializer.Deserialize<UpdateState>(json, JsonOptions) ?? new UpdateState();
        }
        catch (Exception)
        {
            // Повреждённое состояние не должно мешать проверке: начинаем заново.
            return new UpdateState();
        }
    }

    public void Save(UpdateState state)
    {
        Directory.CreateDirectory(_directory);
        var temporary = System.IO.Path.Combine(_directory, $"state-{Guid.NewGuid():N}.tmp");
        var json = JsonSerializer.Serialize(state, JsonOptions);
        File.WriteAllText(temporary, json);
        File.Move(temporary, _path, overwrite: true);
    }
}
