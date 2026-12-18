namespace Yosegaki.Tests;

[TestClass]
public sealed class HttpTests
{
    const string Self = "https://c.example";
    static bool Allow(string origin) => origin == "https://blog.example";

    [TestMethod]
    [DataRow("https://blog.example/posts/a?utm=1#x", "https://blog.example/posts/a")]
    [DataRow("  https://blog.example  ", "https://blog.example/")]
    [DataRow("https://BLOG.example:443/a", "https://blog.example/a")]
    [DataRow("https://c.example/demo", "https://c.example/demo")]
    // 以下は今のサーバ (JS の URL#href) が返した鍵そのもの
    [DataRow("https://blog.example/posts/日本語?x=1", "https://blog.example/posts/%E6%97%A5%E6%9C%AC%E8%AA%9E")]
    [DataRow("https://blog.example/%e6%97%a5", "https://blog.example/%e6%97%a5")]
    [DataRow("https://blog.example/%7Euser", "https://blog.example/%7Euser")]
    [DataRow("https://blog.example/a%41", "https://blog.example/a%41")]
    [DataRow("https://blog.example/a|b\"c", "https://blog.example/a|b%22c")]
    [DataRow("https://blog.example/a b", "https://blog.example/a%20b")]
    [DataRow("https://blog.example/a%20b/../c", "https://blog.example/c")]
    [DataRow("https://blog.example:443/A//B/./c", "https://blog.example/A//B/c")]
    [DataRow("https://user@blog.example/x", "https://user@blog.example/x")]
    [DataRow("https://blog.example/a/%2e%2e/b", "https://blog.example/b")]
    [DataRow("https://blog.example\\a\\b", "https://blog.example/a/b")]
    [DataRow("https://blog.example/a^b`c{d}", "https://blog.example/a%5Eb%60c%7Bd%7D")]
    public void ページの鍵はクエリとhashを落とす(string raw, string expected) =>
        Assert.AreEqual(expected, Http.PageKey(raw, Self, Allow));

    [TestMethod]
    [DataRow("https://evil.example/a")]
    [DataRow("ftp://blog.example/a")]
    [DataRow("/posts/a")]
    [DataRow("")]
    public void 許可していないオリジンやhttp以外は断る(string raw)
    {
        var e = Assert.ThrowsExactly<ApiException>(() => Http.PageKey(raw, Self, Allow));
        Assert.AreEqual(400, e.Status);
    }

    [TestMethod]
    public void 数の引数は範囲に丸める()
    {
        Assert.AreEqual(50, Http.IntParam(null, 50, 1, 200));
        Assert.AreEqual(200, Http.IntParam("999", 50, 1, 200));
        Assert.AreEqual(1, Http.IntParam("-3", 50, 1, 200));
        Assert.ThrowsExactly<ApiException>(() => Http.IntParam("1.5", 50, 1, 200));
        Assert.ThrowsExactly<ApiException>(() => Http.IntParam("abc", 50, 1, 200));
    }

    [TestMethod]
    [DataRow("0x10", 16d)]
    [DataRow(" 12 ", 12d)]
    [DataRow("1e2", 100d)]
    [DataRow("", 0d)]
    [DataRow("0b101", 5d)]
    public void 数はJSのNumberと同じに読む(string raw, double expected) =>
        Assert.AreEqual(expected, Http.JsNumber(raw));

    [TestMethod]
    [DataRow("NaN")]
    [DataRow("1,000")]
    [DataRow("0x1g")]
    [DataRow("∞")]
    public void JSのNumberが読めないものはNaN(string raw) => Assert.IsTrue(double.IsNaN(Http.JsNumber(raw)));

    [TestMethod]
    public void idは正の整数だけ()
    {
        Assert.AreEqual(5L, Http.IdParam("5"));
        Assert.AreEqual(404, Assert.ThrowsExactly<ApiException>(() => Http.IdParam("0")).Status);
        Assert.AreEqual(404, Assert.ThrowsExactly<ApiException>(() => Http.IdParam("abc")).Status);
        Assert.AreEqual(404, Assert.ThrowsExactly<ApiException>(() => Http.IdParam("1.5")).Status);
    }

    [TestMethod]
    public void trimはJSと同じ空白を落とす()
    {
        Assert.AreEqual("a", Http.JsTrim("﻿　 a \n"));
        Assert.AreEqual("\u0085a", Http.JsTrim("\u0085a"));
    }

    [TestMethod]
    [DataRow("gzip, deflate, br", "br")]
    [DataRow("gzip;q=1, br;q=0", "gzip")]
    [DataRow("identity", null)]
    [DataRow(null, null)]
    public void 圧縮はbrを優先しq0は断られたものとみなす(string? header, string? expected) =>
        Assert.AreEqual(expected, Asset.PickEncoding(header));

    [TestMethod]
    public void 対にならないサロゲートは400()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("""{"name":"\ud800"}""");
        var e = Assert.ThrowsExactly<ApiException>(() => Http.Str(doc.RootElement, "name", 50, "name"));
        Assert.AreEqual(400, e.Status);
    }
}
