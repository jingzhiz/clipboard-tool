using System.Text;
using System.Text.Json;
using ClipboardBridge.Core;

namespace ClipboardBridge.Golden;

public sealed class VerifyReport
{
    public int Total { get; set; }
    public int Passed { get; set; }
    public List<string> Errors { get; } = new();
    public bool Ok => Errors.Count == 0;
}

/// <summary>
/// Cross-language verifier: takes ONLY serialized values produced by Rust,
/// reconstructs the wire format with the OLD C# EnvelopeCodec, and checks the
/// assembled bytes with the OLD EnvelopeAssembler. It does not call the C#
/// encoder to make an expected envelope.
/// </summary>
public static class GoldenVerifier
{
    private static readonly UTF8Encoding Utf8 = new(false);

    public static VerifyReport VerifyParts(string kindText, string name, byte[] expectedPayload,
        IEnumerable<string> partsText)
    {
        var report = new VerifyReport { Total = 1 };
        var error = VerifyPartsOne(kindText, name, expectedPayload, partsText);
        if (error == null)
        {
            report.Passed = 1;
        }
        else
        {
            report.Errors.Add(error);
        }
        return report;
    }

    private static string VerifyPartsOne(string kindText, string name, byte[] expectedPayload,
        IEnumerable<string> partsText)
    {
        TransferKind? expectedKind = ParseKind(kindText);
        if (expectedKind == null) return $"kind 必须是 F/I/T：{kindText ?? "<null>"}";
        if (name == null) return "name 不能为 null（纯文本可用空串）";

        var parts = partsText.ToList();
        if (parts.Count == 0) return "没有信封块";
        if (parts.Count > 128) return $"块数 {parts.Count} 超过 128";
        var assembler = new EnvelopeAssembler();
        AssemblyResult last = null;
        EnvelopePart parsed;
        for (var i = 0; i < parts.Count; i++)
        {
            if (!EnvelopeCodec.TryParse(parts[i], out parsed, out var parseError))
                return $"第 {i + 1} 块 C# TryParse 失败：{parseError}";
            try
            {
                last = assembler.AddPart(parsed);
            }
            catch (Exception ex)
            {
                return $"第 {i + 1} 块 C# AddPart 抛 {ex.GetType().Name}：{ex.Message}";
            }
        }
        if (last == null || !last.Complete || last.Package == null)
            return $"组装未完成：received={last?.ReceivedParts}/{last?.TotalParts}";
        if (last.Package.Kind != expectedKind.Value)
            return $"kind 不符：期望 {KindChar(expectedKind.Value)}，实际 {KindChar(last.Package.Kind)}";
        if (!string.Equals(last.Package.Name, name, StringComparison.Ordinal))
            return $"name 不符：期望 {Quote(name)}，实际 {Quote(last.Package.Name)}";
        if (expectedPayload != null)
        {
            if (last.Package.Payload == null) return "C# 组装返回 payload=null";
            if (!last.Package.Payload.AsSpan().SequenceEqual(expectedPayload))
                return $"payload 不符：期望 {expectedPayload.Length} B / SHA256 {Sha256Hex(expectedPayload)}，"
                    + $"实际 {last.Package.Payload.Length} B / SHA256 {Sha256Hex(last.Package.Payload)}";
        }
        if (assembler.SessionCount != 0) return $"完成后仍残留 {assembler.SessionCount} 个会话";
        return null;
    }

    /// <summary>
    /// Input JSON: {"exports":[{id?,kind,name?,payloadBase64|payloadText,parts:[...]}]}
    /// Also accepts a top-level array, {"cases":[...]}, or one standalone export object.
    /// </summary>
    public static VerifyReport VerifyManifestText(string json, JsonSerializerOptions jsonOptions = null)
    {
        var report = new VerifyReport();
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        }
        catch (JsonException ex)
        {
            report.Errors.Add("输入不是合法 JSON：" + ex.Message);
            return report;
        }

        using (doc)
        {
            var root = doc.RootElement;
            JsonElement items;
            if (root.ValueKind == JsonValueKind.Array)
            {
                items = root;
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if (TryGetArray(root, out items, "exports", "cases", "items")) { }
                else if (root.TryGetProperty("parts", out _))
                {
                    // A standalone object: wrap by evaluating it directly.
                    VerifyElement(root, "standalone", report);
                    return report;
                }
                else
                {
                    report.Errors.Add("JSON 对象需包含 exports/cases/items 数组，或本身是一条含 parts 的输出。");
                    return report;
                }
            }
            else
            {
                report.Errors.Add("JSON 顶层必须是对象或数组。");
                return report;
            }

            var index = 0;
            foreach (var item in items.EnumerateArray())
            {
                VerifyElement(item, $"#{index}", report);
                index++;
            }
        }
        return report;
    }

    private static void VerifyElement(JsonElement el, string fallbackId, VerifyReport report)
    {
        report.Total++;
        var label = fallbackId;
        try
        {
            if (el.ValueKind != JsonValueKind.Object)
            {
                report.Errors.Add($"[{label}] 输出项必须是 JSON 对象");
                return;
            }
            if (el.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                label = idEl.GetString();

            if (!TryGetString(el, out var kind, "kind"))
            {
                report.Errors.Add($"[{label}] 缺少 kind（F/I/T）");
                return;
            }
            var name = TryGetString(el, out var n, "name") ? n : "";
            if (!el.TryGetProperty("parts", out var partsEl) || partsEl.ValueKind != JsonValueKind.Array)
            {
                report.Errors.Add($"[{label}] 缺少 parts 字符串数组");
                return;
            }
            var parts = new List<string>();
            foreach (var p in partsEl.EnumerateArray())
            {
                if (p.ValueKind != JsonValueKind.String)
                {
                    report.Errors.Add($"[{label}] parts 内有非字符串");
                    return;
                }
                parts.Add(p.GetString());
            }

            byte[] payload;
            if (TryGetString(el, out var payloadBase64, "payloadBase64"))
            {
                try { payload = Convert.FromBase64String(payloadBase64); }
                catch (FormatException ex)
                {
                    report.Errors.Add($"[{label}] payloadBase64 不是标准 base64：{ex.Message}");
                    return;
                }
            }
            else if (TryGetString(el, out var payloadText, "payloadText"))
            {
                payload = Utf8.GetBytes(payloadText);
            }
            else
            {
                report.Errors.Add($"[{label}] 缺少 payloadBase64（推荐，任意字节）或 payloadText（UTF-8 文本）");
                return;
            }

            var error = VerifyPartsOne(kind, name, payload, parts);
            if (error != null)
            {
                report.Errors.Add($"[{label}] {error}");
                return;
            }
            report.Passed++;
        }
        catch (Exception ex)
        {
            report.Errors.Add($"[{label}] 校验器内部异常：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static bool TryGetArray(JsonElement obj, out JsonElement array, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Array)
            {
                array = el;
                return true;
            }
        }
        array = default;
        return false;
    }

    private static bool TryGetString(JsonElement obj, out string value, string name)
    {
        if (obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String)
        {
            value = el.GetString();
            return true;
        }
        value = null;
        return false;
    }

    private static TransferKind? ParseKind(string text) => text?.Trim() switch
    {
        "F" or "f" or "Files" or "files" or "FILE" => TransferKind.Files,
        "I" or "i" or "Image" or "image" or "IMG" => TransferKind.Image,
        "T" or "t" or "Text" or "text" => TransferKind.Text,
        _ => null,
    };

    private static char KindChar(TransferKind k) => k == TransferKind.Files ? 'F' : k == TransferKind.Image ? 'I' : 'T';
    private static string Sha256Hex(byte[] bytes) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
    private static string Quote(string s) => JsonSerializer.Serialize(s);
}
