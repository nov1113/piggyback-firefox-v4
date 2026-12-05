using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Piggyback.Extension;

/// <summary>Builds the JSON export and masks common secrets.</summary>
public static class Exporter
{
    private const string Mask = "";

    private static readonly string[] SecretWords = [];
        //["password", "passwd", "pwd", "secret", "token", "apikey", "api_key", "api-key",
        // "authorization", "cookie", "session"];

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        MaxDepth = 1024,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping // output is a file, not markup
    };

    public static string Build(List<LogEntry> records, bool mask)
    {
        foreach (var record in records)
        {
            if (mask) MaskRecord(record);
            AddJson(record.RequestBody);
            AddJson(record.ResponseBody);
        }

        return JsonSerializer.Serialize(
            new { exportedAt = DateTimeOffset.UtcNow, masked = mask, count = records.Count, records }, Options);
    }

    public static string Pretty(Body? body)
    {
        if (body is null) return "(none)";
        if (body.Encoding == "base64") return $"(binary, {body.Size} bytes)";
        return PrettyText(body.Content ?? "");
    }

    public static string PrettyText(string text) =>
        TryReadable(text)?.ToJsonString(Options) ?? text;

    /// <summary>JSON with any JSON packed inside its string values opened up too.</summary>
    private static JsonNode? TryReadable(string text) =>
        TryJson(Unwrap(text)) is { } node ? Expand(node, 0) : null;

    // Handles a whole body that is a quoted JSON string, and the )]}' safety prefix.
    private static string Unwrap(string text)
    {
        var value = text.TrimStart('\uFEFF').Trim();
        if (value.StartsWith(")]}'")) value = value[4..].TrimStart(',').Trim();
        if (value.Length > 1 && value[0] == '"')
        {
            try { value = JsonSerializer.Deserialize<string>(value) ?? value; }
            catch (JsonException) { }
        }
        return value;
    }

    private static JsonNode Expand(JsonNode node, int depth)
    {
        if (depth > 8) return node;
        if (node is JsonObject obj)
        {
            foreach (var key in obj.Select(p => p.Key).ToList())
            {
                if (obj[key] is not { } child) continue;
                var next = Expand(child, depth + 1);
                if (!ReferenceEquals(next, child)) obj[key] = next;
            }
        }
        else if (node is JsonArray array)
        {
            for (var i = 0; i < array.Count; i++)
            {
                if (array[i] is not { } child) continue;
                var next = Expand(child, depth + 1);
                if (!ReferenceEquals(next, child)) array[i] = next;
            }
        }
        else if (node is JsonValue value && value.TryGetValue<string>(out var text) && TryJson(text) is { } inner)
        {
            return Expand(inner, depth + 1);
        }
        return node;
    }

    /// <summary>Lists every field whose name contains the given text, with its path.</summary>
    public static List<string> FindFields(string text, string name)
    {
        var found = new List<string>();
        if (!string.IsNullOrWhiteSpace(name) && TryReadable(text) is { } root) Walk(root, "$");
        return found;

        void Walk(JsonNode node, string path)
        {
            if (node is JsonObject obj)
                foreach (var (key, child) in obj)
                {
                    if (key.Contains(name.Trim(), StringComparison.OrdinalIgnoreCase))
                        found.Add($"{path}.{key} = {child?.ToJsonString(Options) ?? "null"}");
                    if (child is not null) Walk(child, $"{path}.{key}");
                }
            else if (node is JsonArray array)
                for (var i = 0; i < array.Count; i++)
                    if (array[i] is { } child) Walk(child, $"{path}[{i}]");
        }
    }

    private static void AddJson(Body? body)
    {
        if (body is { Truncated: false } && body.Encoding != "base64")
        {
            body.Json = TryReadable(body.Content ?? "");
            if (body.Json is not null) body.Content = null;
        }
    }

    private static JsonNode? TryJson(string text)
    {
        text = text.TrimStart('\uFEFF'); // some servers send a byte order mark
        var start = text.AsSpan().TrimStart();
        if (start.Length == 0 || (start[0] != '{' && start[0] != '[')) return null;
        try
        {
            var node = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
            _ = node?.ToJsonString(); // forces a check for duplicate keys
            return node;
        }
        catch (Exception e) when (e is JsonException or ArgumentException) { return null; }
    }

    private static bool IsSecret(string name) =>
        SecretWords.Any(w => name.Contains(w, StringComparison.OrdinalIgnoreCase));

    private static void MaskRecord(LogEntry record)
    {
        record.Url = MaskPairs(record.Url);
        if (record.RedirectUrl is not null) record.RedirectUrl = MaskPairs(record.RedirectUrl);

        foreach (var header in record.RequestHeaders.Concat(record.ResponseHeaders))
            header.Value = IsSecret(header.Name) ? Mask : MaskPairs(header.Value);

        MaskBody(record.RequestBody);
        MaskBody(record.ResponseBody);
    }

    // name=value pairs after ?, & or # (URLs, Referer, Location).
    private static string MaskPairs(string text) =>
        Regex.Replace(text, "(?<=[?&#])([^=&#?]+)=([^&#]*)",
            m => IsSecret(m.Groups[1].Value) ? $"{m.Groups[1].Value}={Mask}" : m.Value);

    private static void MaskBody(Body? body)
    {
        if (body is null || string.IsNullOrEmpty(body.Content)) return;

        if (body.Encoding != "base64" && TryReadable(body.Content) is { } node)
        {
            MaskNode(node);
            body.Content = node.ToJsonString();
            return;
        }

        // Cannot inspect binary or cut-off JSON safely, so hide it if it names a secret.
        if (body.Encoding == "base64")
        {
            var decoded = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(body.Content));
            if (IsSecret(decoded)) (body.Content, body.Encoding) = (Mask, "utf8");
            return;
        }
        var first = body.Content.TrimStart().FirstOrDefault();
        if (body.Truncated && first is '{' or '[' && IsSecret(body.Content)) body.Content = Mask;
        else body.Content = MaskPairs("&" + body.Content)[1..];
    }

    private static void MaskNode(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            foreach (var key in obj.Select(p => p.Key).ToList())
            {
                if (IsSecret(key) && obj[key] is not JsonObject) obj[key] = Mask;
                else if (obj[key] is { } child) MaskNode(child);
            }
        }
        else if (node is JsonArray array)
        {
            foreach (var child in array)
                if (child is not null) MaskNode(child);
        }
    }
}
