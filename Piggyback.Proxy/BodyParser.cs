using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Piggyback.Proxy;

/// <summary>Best-effort structured view of a text body. The raw content is always kept.</summary>
public static class BodyParser
{
    private const int MaxItems = 200;
    private const int MaxText = 5000;
    private const RegexOptions Flags = RegexOptions.IgnoreCase | RegexOptions.Singleline;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(2);

    public static object? Parse(string text, string? contentType)
    {
        var type = contentType?.ToLowerInvariant() ?? "";
        try
        {
            if (type.Contains("json"))
            {
                using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 32 });
                return document.RootElement.Clone();
            }
            if (type.Contains("html")) return ParseHtml(text);
            if (type.Contains("xml")) return XDocument.Parse(text).ToString();
            if (type.Contains("x-www-form-urlencoded")) return ParseForm(text);
            return null;
        }
        catch (Exception e) when (e is JsonException or XmlException or RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static List<HeaderEntry> ParseForm(string text) =>
        text.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .Select(p => new HeaderEntry(WebUtility.UrlDecode(p[0]), p.Length > 1 ? WebUtility.UrlDecode(p[1]) : ""))
            .ToList();

    // Pattern matching, not a full HTML parser: unusual markup may be missed.
    private static HtmlSummary ParseHtml(string html)
    {
        html = Replace(html, "<!--.*?-->", " ");

        var title = Matches(html, "<title[^>]*>(.*?)</title>").Select(m => Clean(m.Groups[1].Value)).FirstOrDefault();

        var meta = Matches(html, "<meta\\b[^>]*>")
            .Select(m => (Name: Attribute(m.Value, "name") ?? Attribute(m.Value, "property"),
                          Content: Attribute(m.Value, "content")))
            .Where(m => m.Name is not null && m.Content is not null)
            .Select(m => new HeaderEntry(m.Name!, m.Content!))
            .Take(MaxItems).ToList();

        var links = Values(html, "<a\\b[^>]*>", "href");
        var scripts = Values(html, "<script\\b[^>]*>", "src");

        var forms = Matches(html, "(<form\\b[^>]*>)(.*?)</form>")
            .Take(MaxItems)
            .Select(f => new FormSummary(
                Attribute(f.Groups[1].Value, "action"),
                (Attribute(f.Groups[1].Value, "method") ?? "get").ToUpperInvariant(),
                Values(f.Groups[2].Value, "<(?:input|select|textarea)\\b[^>]*>", "name")))
            .ToList();

        var visible = Replace(html, "<(script|style|noscript|head)\\b[^>]*>.*?</\\1>", " ");
        var plain = Clean(Replace(visible, "<[^>]+>", " "));

        return new HtmlSummary(title, meta, links, scripts, forms,
            plain.Length > MaxText ? plain[..MaxText] : plain);
    }

    private static IEnumerable<Match> Matches(string input, string pattern) =>
        Regex.Matches(input, pattern, Flags, Limit);

    private static string Replace(string input, string pattern, string with) =>
        Regex.Replace(input, pattern, with, Flags, Limit);

    private static List<string> Values(string html, string tagPattern, string attribute) =>
        Matches(html, tagPattern)
            .Select(m => Attribute(m.Value, attribute))
            .OfType<string>()
            .Distinct()
            .Take(MaxItems)
            .ToList();

    private static string? Attribute(string tag, string name)
    {
        var match = Regex.Match(tag, $"\\s{name}\\s*=\\s*(?:\"([^\"]*)\"|'([^']*)'|([^\\s\"'>]+))", Flags, Limit);
        if (!match.Success) return null;
        var value = match.Groups[1].Success ? match.Groups[1].Value
            : match.Groups[2].Success ? match.Groups[2].Value
            : match.Groups[3].Value;
        return WebUtility.HtmlDecode(value);
    }

    private static string Clean(string text) =>
        Replace(WebUtility.HtmlDecode(text), "\\s+", " ").Trim();
}
