using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace Yosegaki.Tests;

[TestClass]
public sealed class TurnstileTests
{
    sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return respond(request);
        }
    }

    static (Turnstile, Fake) Make(string response, HttpStatusCode status = HttpStatusCode.OK)
    {
        var fake = new Fake(_ => new HttpResponseMessage(status) { Content = new StringContent(response) });
        var settings = new Settings { DbPath = ":memory:", Secret = "s", TurnstileSiteKey = "site", TurnstileSecret = "sec ret" };
        return (new Turnstile(new HttpClient(fake), settings, NullLogger<Turnstile>.Instance), fake);
    }

    static JsonElement Token(string json) => JsonDocument.Parse(json).RootElement;

    [TestMethod]
    public async Task 通れば例外を出さず秘密とIPを送る()
    {
        var (turnstile, fake) = Make("""{"success":true}""");
        await turnstile.Verify(Token("\"tok\""), "203.0.113.1", CancellationToken.None);
        Assert.AreEqual("secret=sec+ret&response=tok&remoteip=203.0.113.1", fake.Bodies.Single());
    }

    [TestMethod]
    [DataRow("null")]
    [DataRow("\"\"")]
    [DataRow("1")]
    public async Task トークンが無ければ照会せず403(string token)
    {
        var (turnstile, fake) = Make("""{"success":true}""");
        var e = await Assert.ThrowsExactlyAsync<ApiException>(() => turnstile.Verify(Token(token), "", CancellationToken.None));
        Assert.AreEqual("turnstile_required", e.Code);
        Assert.IsEmpty(fake.Bodies);
    }

    [TestMethod]
    [DataRow("""{"success":false,"error-codes":["invalid-input-response"]}""")]
    [DataRow("""{"success":"true"}""")]
    [DataRow("not json")]
    public async Task 通らなければ403(string response)
    {
        var (turnstile, _) = Make(response);
        var e = await Assert.ThrowsExactlyAsync<ApiException>(() => turnstile.Verify(Token("\"tok\""), "", CancellationToken.None));
        Assert.AreEqual(403, e.Status);
        Assert.AreEqual("turnstile_failed", e.Code);
    }
}
