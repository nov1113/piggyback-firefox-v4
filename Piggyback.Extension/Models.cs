namespace Piggyback.Extension;

public sealed class Header
{
    public string Name { get; set; } = "";
    public string Value { get; set; } = "";
}

/// <summary>Encoding is "utf8", "base64" or "form" (form fields as JSON text).</summary>
public sealed class Body
{
    public string Encoding { get; set; } = "utf8";
    /// <summary>Left out of the export when the same data is given as Json.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Content { get; set; }
    public long Size { get; set; }
    public bool Truncated { get; set; }
    public System.Text.Json.Nodes.JsonNode? Json { get; set; }
}

public sealed class DnsInfo
{
    public string? Host { get; set; }
    public List<string> Addresses { get; set; } = [];
    public string? CanonicalName { get; set; }
    public bool? IsTrr { get; set; }
    public string? Error { get; set; }
}

public sealed class LogEntry
{
    public long Id { get; set; }
    public int TabId { get; set; }
    public string Type { get; set; } = "";
    public string Method { get; set; } = "";
    public string Url { get; set; } = "";
    public string StartedAt { get; set; } = "";
    public List<Header> RequestHeaders { get; set; } = [];
    public Body? RequestBody { get; set; }
    public int? Status { get; set; }
    public List<Header> ResponseHeaders { get; set; } = [];
    public Body? ResponseBody { get; set; }
    public double? TimeToHeadersMs { get; set; }
    public double? DurationMs { get; set; }
    public bool Complete { get; set; }
    public string? Error { get; set; }
    public string? RedirectUrl { get; set; }
    public string? ServerIp { get; set; }
    public bool FromCache { get; set; }
    public string? Proxy { get; set; }
    public DnsInfo? Dns { get; set; }
}

public sealed record Summary(long Id, int TabId, string Type, string Method, string Url,
    int? Status, double? DurationMs, bool Complete, string? Error);

public sealed record ReplayResult(int? Status, string? Url, string? Body, string? Error);

public sealed class BrowserTab
{
    public int Id { get; set; }
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public bool Selected { get; set; }
}
