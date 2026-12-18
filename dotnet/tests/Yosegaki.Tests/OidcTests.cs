using System.Buffers.Text;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;

namespace Yosegaki.Tests;

/// <summary>tests/oidc.test.ts と同じ確かめ方に、ログインの往復 (偽の IdP) を足したもの</summary>
[TestClass]
public sealed class OidcTests
{
    static readonly string[] Groups = ["5847ec59-0f80-4713-89f9-3624cc217468"];
    static readonly string[] Admins = ["ruk@example.com"];

    static bool Allowed(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return Oidc.Allowed(doc.RootElement, Groups, Admins);
    }

    [TestMethod]
    [DataRow("""{"sub":"x","groups":["aaa","5847EC59-0f80-4713-89f9-3624cc217468"]}""", true)]
    [DataRow("""{"sub":"x","roles":["5847ec59-0f80-4713-89f9-3624cc217468"]}""", true)]
    [DataRow("""{"sub":"x","email":"Ruk@example.com"}""", true)]
    [DataRow("""{"sub":"x","preferred_username":"ruk@example.com"}""", true)]
    [DataRow("""{"sub":"x","groups":["other"],"email":"someone@example.com"}""", false)]
    [DataRow("""{"sub":"x"}""", false)]
    [DataRow("""{"sub":"x","groups":"not-an-array-but-string-of-other"}""", false)]
    public void 管理者グループか名指しなら通る(string claims, bool expected) => Assert.AreEqual(expected, Allowed(claims));

    static string B64(string s) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(s));

    static string Jwt(JsonObject claims) => $"{B64("""{"alg":"RS256"}""")}.{B64(claims.ToJsonString())}.signature";

    [TestMethod]
    public void ClaimsOfはpayloadを取り出す()
    {
        using var doc = Oidc.ClaimsOf(Jwt(new JsonObject { ["sub"] = "ruk", ["nonce"] = "n" }));
        Assert.AreEqual("""{"sub":"ruk","nonce":"n"}""", doc.RootElement.GetRawText());
    }

    [TestMethod]
    [DataRow("not-a-jwt")]
    [DataRow("aaa.notbase64json.bbb")]
    public void JWTの形でなければ弾く(string jwt) =>
        Assert.ThrowsExactly<ApiException>(() => Oidc.ClaimsOf(jwt));

    const string Issuer = "https://login.example.com/v2.0";
    const string Client = "client-id";
    const string Nonce = "nonce-value";
    const long Now = 1_700_000_000_000;

    static void Check(string over)
    {
        var claims = new JsonObject { ["iss"] = Issuer, ["aud"] = Client, ["nonce"] = Nonce, ["exp"] = Now / 1000 + 300, ["sub"] = "x" };
        foreach (var (k, v) in JsonNode.Parse(over)!.AsObject())
            if (v is null) claims.Remove(k);
            else claims[k] = v.DeepClone();
        using var doc = JsonDocument.Parse(claims.ToJsonString());
        Oidc.Admit(doc.RootElement, Issuer, Client, Nonce, Now);
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("""{"aud":["client-id"],"azp":"client-id"}""")]
    public void 揃っていれば通る(string over) => Check(over);

    [TestMethod]
    [DataRow("""{"aud":"other-app"}""")]
    [DataRow("""{"aud":["client-id","other"],"azp":"other"}""")]
    [DataRow("""{"iss":"https://evil.example/v2.0"}""")]
    [DataRow("""{"nonce":"別の値"}""")]
    [DataRow("""{"exp":1699999999}""")]
    [DataRow("""{"exp":null}""")]
    public void 合わなければ弾く(string over) =>
        Assert.AreEqual(401, Assert.ThrowsExactly<ApiException>(() => Check(over)).Status);

    /// <summary>discovery と token endpoint だけを持つ偽の IdP</summary>
    sealed class FakeIdp(Func<string, JsonObject> claimsFor) : HttpMessageHandler
    {
        public string? TokenRequest { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/.well-known/openid-configuration", StringComparison.Ordinal))
                return Json(new JsonObject
                {
                    ["issuer"] = Issuer,
                    ["authorization_endpoint"] = "https://login.example.com/authorize",
                    ["token_endpoint"] = "https://login.example.com/token",
                });
            TokenRequest = await request.Content!.ReadAsStringAsync(cancellationToken);
            var verifier = TokenRequest.Split('&').Single(p => p.StartsWith("code_verifier=", StringComparison.Ordinal));
            return Json(new JsonObject { ["id_token"] = Jwt(claimsFor(verifier)) });
        }

        static HttpResponseMessage Json(JsonObject body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
    }

    static DefaultHttpContext Context(string query, string? cookie = null)
    {
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("c.example");
        http.Request.QueryString = new QueryString(query);
        if (cookie is not null) http.Request.Headers.Cookie = cookie;
        return http;
    }

    static (Oidc, FakeIdp) Make(Func<string, JsonObject> claimsFor, string[]? admins = null)
    {
        var settings = new Settings
        {
            DbPath = ":memory:",
            Secret = "s",
            AllowedOrigins = ["https://blog.example"],
            AdminName = "kanri",
            Oidc = new Settings.OidcSettings { Issuer = Issuer, ClientId = Client, ClientSecret = "sec", Admins = admins ?? ["ruk@example.com"] },
        };
        var idp = new FakeIdp(claimsFor);
        return (new Oidc(new HttpClient(idp), settings, new Auth(settings)), idp);
    }

    static async Task<(string Url, string Cookie)> Login(Oidc oidc)
    {
        var http = Context("?origin=https://blog.example");
        var url = await oidc.LoginUrl(http);
        var setCookie = http.Response.Headers.SetCookie.ToString();
        Assert.Contains("path=/admin", setCookie);
        Assert.Contains("httponly", setCookie);
        return (url, setCookie[..setCookie.IndexOf(';', StringComparison.Ordinal)]);
    }

    static string Param(string url, string name) =>
        Uri.UnescapeDataString(url[(url.IndexOf('?', StringComparison.Ordinal) + 1)..].Split('&').Single(p => p.StartsWith($"{name}=", StringComparison.Ordinal))[(name.Length + 1)..]);

    [TestMethod]
    public async Task ログインの往復で管理者のトークンが出る()
    {
        string? nonce = null;
        var (oidc, idp) = Make(_ => new JsonObject { ["iss"] = Issuer, ["aud"] = Client, ["nonce"] = nonce, ["exp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 300, ["email"] = "Ruk@example.com" });
        var (url, cookie) = await Login(oidc);
        Assert.StartsWith("https://login.example.com/authorize?response_type=code&client_id=client-id&redirect_uri=https%3A%2F%2Fc.example%2Fadmin%2Fcallback&scope=openid+profile+email&", url);
        Assert.AreEqual("S256", Param(url, "code_challenge_method"));
        nonce = Param(url, "nonce");

        var result = await oidc.HandleCallback(Context($"?code=c&state={Param(url, "state")}", cookie));
        Assert.AreEqual("kanri", result.Name);
        Assert.AreEqual("https://blog.example", result.Origin);
        Assert.Contains("grant_type=authorization_code&code=c&redirect_uri=https%3A%2F%2Fc.example%2Fadmin%2Fcallback&client_id=client-id&client_secret=sec&code_verifier=", idp.TokenRequest!);
    }

    [TestMethod]
    public async Task 管理者でなければ403()
    {
        string? nonce = null;
        var (oidc, _) = Make(_ => new JsonObject { ["iss"] = Issuer, ["aud"] = Client, ["nonce"] = nonce, ["exp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 300, ["email"] = "someone@example.com" });
        var (url, cookie) = await Login(oidc);
        nonce = Param(url, "nonce");
        var e = await Assert.ThrowsExactlyAsync<ApiException>(() => oidc.HandleCallback(Context($"?code=c&state={Param(url, "state")}", cookie)));
        Assert.AreEqual(403, e.Status);
    }

    [TestMethod]
    public async Task 続きでなければ400()
    {
        var (oidc, _) = Make(_ => []);
        var (url, cookie) = await Login(oidc);
        // state 違い・Cookie 無し・Cookie の改ざん
        foreach (var (query, c) in new[]
        {
            ("?code=c&state=other", cookie),
            ($"?code=c&state={Param(url, "state")}", null),
            ($"?code=c&state={Param(url, "state")}", cookie[..^2] + "xx"),
        })
            Assert.AreEqual(400, (await Assert.ThrowsExactlyAsync<ApiException>(() => oidc.HandleCallback(Context(query, c)))).Status);
    }

    [TestMethod]
    public async Task 許可していないoriginには戻さない()
    {
        var (oidc, _) = Make(_ => []);
        var e = await Assert.ThrowsExactlyAsync<ApiException>(() => oidc.LoginUrl(Context("?origin=https://evil.example")));
        Assert.AreEqual(400, e.Status);
    }
}
