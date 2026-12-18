using System.Text.Json;

namespace Yosegaki;

/// <summary>リクエストの JSON の本文 (src/lib/server/http.ts の body と str)</summary>
public static partial class Http
{
    /// <summary>JSON のオブジェクトを読む。Content-Type は見ない (今のサーバと同じ)</summary>
    public static async Task<JsonDocument> ReadObject(HttpRequest request)
    {
        JsonDocument? doc = null;
        try
        {
            doc = await JsonDocument.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted);
            if (doc.RootElement.ValueKind == JsonValueKind.Object) return doc;
        }
        catch (JsonException)
        {
        }
        doc?.Dispose();
        throw new ApiException(400, "bad_request", "JSON のオブジェクトを送る");
    }

    /// <summary>オブジェクトの項目。無ければ null (JS の undefined)。同じ名前が複数あれば後ろのもの (JSON.parse と同じ)</summary>
    public static JsonElement? Field(JsonElement obj, string name)
    {
        JsonElement? found = null;
        foreach (var p in obj.EnumerateObject())
            if (p.NameEquals(name)) found = p.Value;
        return found;
    }

    /// <summary>文字列の項目。無いか null なら ""、文字列でなければ 400</summary>
    public static string Str(JsonElement obj, string field, int max, string name, bool required = false)
    {
        var value = Field(obj, field);
        if (value is null || value.Value.ValueKind == JsonValueKind.Null)
            return required ? throw new ApiException(400, "bad_request", $"{name} は必須") : "";
        if (value.Value.ValueKind != JsonValueKind.String) throw new ApiException(400, "bad_request", $"{name} は文字列");
        string? text;
        // 対にならないサロゲート ("\ud800") は .NET の文字列にできない。今のサーバは受け付けるが、500 にはせず 400 で返す
        try
        {
            text = value.Value.GetString();
        }
        catch (InvalidOperationException)
        {
            throw new ApiException(400, "bad_request", $"{name} を読めない");
        }
        return Str(text, max, name, required);
    }
}
