using System.Net;
using System.Text;
using FamilyMoney.Updates;

namespace FamilyMoney.Tests;

internal static class UpdateTestData
{
    public const string ReleaseJson = """
    {
      "tag_name": "v0.261206.3",
      "body": "Что нового",
      "published_at": "2026-12-06T12:00:00Z",
      "html_url": "https://github.com/sndanil/FamilyMoney/releases/tag/v0.261206.3",
      "assets": [
        {
          "name": "update.json",
          "browser_download_url": "https://example.test/update.json",
          "size": 500
        },
        {
          "name": "FamilyMoney.Desktop-win-x64.zip",
          "browser_download_url": "https://example.test/app.zip",
          "size": 123
        }
      ]
    }
    """;

    public const string ManifestJson = """
    {
      "schema": 1,
      "channel": "stable",
      "version": "0.261206.3",
      "tag": "v0.261206.3",
      "platforms": {
        "windows-x64": {
          "asset": "FamilyMoney.Desktop-win-x64.zip",
          "size": 123,
          "sha256": "abc123",
          "entryPoint": "FamilyMoney.Desktop.exe"
        },
        "android": {
          "asset": "FamilyMoney.Android.apk",
          "size": 456,
          "sha256": "def456",
          "versionCode": 218744999,
          "minSdk": 23
        }
      }
    }
    """;

    public const string ReleaseWithoutManifestJson = """
    {
      "tag_name": "v0.261206.3",
      "body": "Без манифеста",
      "published_at": "2026-12-06T12:00:00Z",
      "html_url": "https://github.com/sndanil/FamilyMoney/releases/tag/v0.261206.3",
      "assets": [
        {
          "name": "FamilyMoney.Desktop-win-x64.zip",
          "browser_download_url": "https://example.test/app.zip",
          "size": 123
        }
      ]
    }
    """;

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
    {
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
    }
}

internal sealed class StubHttpMessageHandler(
    Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        return Task.FromResult(handler(request));
    }
}

internal sealed class FakeUpdatePreferences : IUpdatePreferences
{
    public UpdateConfiguration Value { get; set; } = new();

    public UpdateConfiguration Get() => Value;

    public void Save(UpdateConfiguration configuration) => Value = configuration;
}
