using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace Yosegaki;

public sealed record WebhookComment(long Id, string Name, string Body, string Status, string CreatedAt);
public sealed record WebhookPage(string Key, string Title, string Url);
public sealed record WebhookBody(string Event, WebhookComment Comment, WebhookPage Page);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(WebhookBody))]
public sealed partial class NotifyJson : JsonSerializerContext;

/// <summary>新着の知らせ (src/lib/server/notify.ts)。メール (SMTP_HOST があるとき) と webhook (WEBHOOK_URL があるとき)</summary>
public sealed class Notifier(HttpClient http, Settings settings, Comments comments, ILogger<Notifier> logger)
{
    static readonly NotifyJson Json = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    static string Link(CommentRow row) => row.PageUrl != "" ? $"{row.PageUrl}#ysg-{row.Id}" : row.PageKey;

    static string Excerpt(CommentRow row) => row.BodyMd.Length > 400 ? $"{row.BodyMd[..400]}…" : row.BodyMd;

    async Task Send(string to, string subject, string text)
    {
        if (settings.Smtp.Host == "" || to == "") return;
        try
        {
            var message = new MimeMessage();
            message.From.Add(MailboxAddress.Parse(settings.Smtp.From));
            message.To.Add(MailboxAddress.Parse(to));
            message.Subject = subject;
            message.Body = new TextPart("plain") { Text = text };
            // 相手が黙ったときに裏の送信がいつまでも残らないよう、既定の 2 分より短く切る
            using var smtp = new SmtpClient { Timeout = 30_000 };
            // SMTP_SECURE=true は最初から TLS (465)。それ以外は相手が対応していれば STARTTLS (nodemailer と同じ)
            await smtp.ConnectAsync(settings.Smtp.Host, settings.Smtp.Port,
                settings.Smtp.Secure ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTlsWhenAvailable);
            if (settings.Smtp.User != "") await smtp.AuthenticateAsync(settings.Smtp.User, settings.Smtp.Pass);
            await smtp.SendAsync(message);
            await smtp.DisconnectAsync(true);
        }
        catch (Exception e)
        {
            logger.LogError(e, "mail failed {To}", to);
        }
    }

    async Task Webhook(string name, CommentRow row)
    {
        if (settings.WebhookUrl == "") return;
        try
        {
            var body = new WebhookBody(name,
                new WebhookComment(row.Id, row.Name, row.BodyMd, row.Status, Comments.Iso(row.CreatedAt)),
                new WebhookPage(row.PageKey, row.PageTitle, Link(row)));
            // charset を付けない (今のサーバの fetch と同じ)
            using var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body, Json.WebhookBody));
            content.Headers.ContentType = new("application/json");
            using var res = await http.PostAsync(settings.WebhookUrl, content);
        }
        catch (Exception e)
        {
            logger.LogError(e, "webhook failed");
        }
    }

    /// <summary>親の投稿者に返信を知らせる。通知を希望していて、自分自身への返信でないとき</summary>
    async Task NotifyParent(CommentRow row)
    {
        if (row.ParentId is not { } parentId) return;
        var parent = comments.GetComment(parentId, new Viewer(null, true));
        if (parent is not { Notify: true, Email: { } email }) return;
        if (parent.VisitorHash is not null && parent.VisitorHash == row.VisitorHash) return;
        var title = row.PageTitle != "" ? row.PageTitle : row.PageKey;
        await Send(email,
            $"[{settings.SiteName}] {row.Name} さんから返信があります",
            $"「{title}」へのあなたのコメントに {row.Name} さんが返信しました。\n\n{Excerpt(row)}\n\n{Link(row)}\n");
    }

    void Background(IEnumerable<Task> tasks) =>
        _ = Task.WhenAll(tasks).ContinueWith(t => logger.LogError(t.Exception, "notify failed"), TaskContinuationOptions.OnlyOnFaulted);

    /// <summary>投稿直後。裏で送るので待たない</summary>
    public void OnCreated(CommentRow row)
    {
        var title = row.PageTitle != "" ? row.PageTitle : row.PageKey;
        var tasks = new List<Task> { Webhook("comment.created", row) };
        if (!row.IsAdmin && settings.AdminEmail != "")
        {
            var state = row.Status == "pending" ? "承認待ち" : "公開済み";
            tasks.Add(Send(settings.AdminEmail,
                $"[{settings.SiteName}] 新しいコメント ({state}): {row.Name}",
                $"{title}\n{Link(row)}\n\n{row.Name}{(row.Email is { } e ? $" <{e}>" : "")}\n\n{Excerpt(row)}\n"));
        }
        if (row.Status == "approved") tasks.Add(NotifyParent(row));
        Background(tasks);
    }

    public void OnApproved(CommentRow row) => Background([Webhook("comment.approved", row), NotifyParent(row)]);
}
