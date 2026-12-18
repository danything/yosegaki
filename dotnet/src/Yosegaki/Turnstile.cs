using System.Text.Json;

namespace Yosegaki;

/// <summary>Cloudflare Turnstile にトークンを照会する (src/lib/server/turnstile.ts)。通らなければ 403</summary>
public sealed class Turnstile(HttpClient http, Settings settings, ILogger<Turnstile> logger)
{
    public const string Endpoint = "https://challenges.cloudflare.com/turnstile/v0/siteverify";

    public async Task Verify(JsonElement? token, string ip, CancellationToken cancel)
    {
        if (token is not { ValueKind: JsonValueKind.String } t || t.GetString() is not { Length: > 0 and <= 2048 } value)
            throw new ApiException(403, "turnstile_required", "人間であることの確認が必要");
        var form = new List<KeyValuePair<string, string>> { new("secret", settings.TurnstileSecret), new("response", value) };
        if (ip != "") form.Add(new("remoteip", ip));
        var ok = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var res = await http.PostAsync(Endpoint, new FormUrlEncodedContent(form), timeout.Token);
            using var doc = await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(timeout.Token), cancellationToken: timeout.Token);
            ok = doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.True;
            if (!ok)
                logger.LogWarning("turnstile rejected {Codes}",
                    doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error-codes", out var codes) ? codes.GetRawText() : "");
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or OperationCanceledException)
        {
            logger.LogError(e, "turnstile verify failed");
        }
        if (!ok) throw new ApiException(403, "turnstile_failed", "確認に失敗した。もう一度送る");
    }
}
