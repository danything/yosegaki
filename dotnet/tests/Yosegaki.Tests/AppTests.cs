using System.Net;
using Microsoft.Data.Sqlite;

namespace Yosegaki.Tests;

/// <summary>道の外側の振る舞い (末尾の / と 404)。本物の Kestrel を空いているポートで立てて叩く</summary>
[TestClass]
public sealed class AppTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow("/api/v1/health/", HttpStatusCode.PermanentRedirect, "../health")]
    [DataRow("/api/v1/health/?x=1", HttpStatusCode.PermanentRedirect, "../health?x=1")]
    [DataRow("/nope/", HttpStatusCode.NotFound, null)]
    [DataRow("/nope", HttpStatusCode.NotFound, null)]
    [DataRow("/api/v1/health", HttpStatusCode.OK, null)]
    public async Task 末尾のスラッシュは外した道があるときだけ308(string path, HttpStatusCode status, string? location)
    {
        var dir = Directory.CreateTempSubdirectory("yosegaki-").FullName;
        try
        {
            var settings = new Settings
            {
                DbPath = Path.Combine(dir, "yosegaki.db"),
                Secret = "s",
                AllowAnyOrigin = true,
                Urls = "http://127.0.0.1:0",
                WidgetDir = Path.Combine(dir, "widget"),
            };
            await using var app = App.Build(settings);
            await app.StartAsync(TestContext.CancellationToken);
            var address = app.Urls.First();
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(address) };
            using var res = await http.GetAsync(path, TestContext.CancellationToken);
            Assert.AreEqual(status, res.StatusCode);
            Assert.AreEqual(location, res.Headers.Location is { } l ? l.OriginalString : null);
            await app.StopAsync(TestContext.CancellationToken);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }
}
