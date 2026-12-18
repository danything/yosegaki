namespace Yosegaki.Tests;

[TestClass]
public sealed class AuthTests
{
    static readonly Auth Auth = new(new Settings { DbPath = ":memory:", Secret = "s3cret" });

    [TestMethod]
    public void 訪問者のハッシュは今のサーバと同じ値になる()
    {
        // printf 'visitor:abcdefgh' | sha256sum
        Assert.AreEqual("f66023838920ef6e0d8fab140bb5710f24dbb7a3b72bd5ea85232c5f51d75b6f", Auth.VisitorHash("abcdefgh"));
        Assert.IsNull(Auth.VisitorHash("short"));
        Assert.IsNull(Auth.VisitorHash("has space in it"));
    }

    [TestMethod]
    public void 管理者トークンは期限と署名を確かめる()
    {
        var token = Auth.IssueAdminToken(2_000);
        Assert.IsTrue(Auth.VerifyAdminToken(token, 1_000));
        Assert.IsFalse(Auth.VerifyAdminToken(token, 3_000));
        Assert.IsFalse(Auth.VerifyAdminToken("9" + token, 1_000));
        Assert.IsFalse(Auth.VerifyAdminToken(token + "x", 1_000));
        Assert.IsFalse(new Auth(new Settings { DbPath = ":memory:", Secret = "other" }).VerifyAdminToken(token, 1_000));
    }
}
