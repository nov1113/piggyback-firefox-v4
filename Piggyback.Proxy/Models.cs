namespace Piggyback.Proxy;

public sealed record ProxyOptions
{
    public int ProxyPort { get; init; } = 8899;
    public int ApiPort { get; init; } = 8877;
    public int TestPort { get; init; } = 8878;
    public int MaxCaptureBytes { get; init; } = 5 * 1024 * 1024;
    public int MaxForwardBytes { get; init; } = 100 * 1024 * 1024;
}

public sealed record HeaderEntry(string Name, string Value);

/// <summary>Encoding is "utf8" or "base64". Size is the byte count seen on the wire.</summary>
public sealed record CapturedBody(string Encoding, string Content, long Size, bool Truncated)
{
    /// <summary>Structured view of JSON, XML, HTML or form data, when it can be read.</summary>
    public object? Parsed { get; init; }
}

public sealed record FetchRequest(string Url, string? Method, Dictionary<string, string>? Headers, string? Body);
public sealed record FormSummary(string? Action, string Method, IReadOnlyList<string> Fields);
public sealed record HtmlSummary(
    string? Title,
    IReadOnlyList<HeaderEntry> Meta,
    IReadOnlyList<string> Links,
    IReadOnlyList<string> Scripts,
    IReadOnlyList<FormSummary> Forms,
    string Text);

public sealed class TrafficRecord
{
    public long Sequence { get; set; }
    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.UtcNow;
    public string? TabId { get; set; }
    public string Method { get; set; } = "";
    public string Url { get; set; } = "";
    public List<HeaderEntry> RequestHeaders { get; set; } = [];
    public CapturedBody? RequestBody { get; set; }
    public int? Status { get; set; }
    public List<HeaderEntry> ResponseHeaders { get; set; } = [];
    public CapturedBody? ResponseBody { get; set; }
    public double? TimeToHeadersMs { get; set; }
    public double DurationMs { get; set; }
    public bool Complete { get; set; }
    public string? Error { get; set; }
}

public sealed record RecordQuery(long? After, int? Limit, string? TabId);
public sealed record RecordPage(IReadOnlyList<TrafficRecord> Records, long NextAfter);
public sealed record HealthResponse(string Status, int ProxyPort, int StoredRecords);
public sealed record ErrorResponse(string Code, string Message);
