using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Keystone.Core.Domain;

namespace Keystone.Core.Integrations;

/// <summary>A published page as plain Markdown, for AI tools, llms.txt and embeddings.</summary>
public sealed record PageText(string Title, string Description, string Markdown);

/// <summary>
/// Turns Layout JSON into Markdown and schema.org JSON-LD. It works from field names rather than knowing each
/// component: headings from Heading/Title fields, links from Url/Link fields, lists from arrays of {title, url}.
/// Personalized components use their default content, so the output is the same for everyone.
/// </summary>
public static partial class Readable
{
    private static readonly HashSet<string> SkipComponents = new(StringComparer.OrdinalIgnoreCase) { "Navigation", "Footer", "ArticleMeta" };

    public static PageText Markdown(JsonNode layout, Func<string, string> absoluteUrl)
    {
        var route = layout["keystone"]?["route"];
        var f = route?["fields"];
        var title = Text(f, "Title") is { Length: > 0 } t ? t : Text(f, "MetaTitle") is { Length: > 0 } mt ? mt : route?["name"]?.ToString() ?? "";
        var description = Text(f, "MetaDescription");
        var sb = new StringBuilder();
        sb.Append("# ").Append(Line(title)).Append("\n\n");
        if (description.Length > 0) sb.Append("> ").Append(Line(description)).Append("\n\n");
        var by = new List<string>();
        if (Text(f, "Author") is { Length: > 0 } author) by.Add("By " + Line(author));
        if (Text(f, "PublishDate") is { Length: > 0 } date) by.Add(date);
        if (by.Count > 0) sb.Append(string.Join(" · ", by)).Append("\n\n");
        if (Text(f, "Body") is { Length: > 0 } body) sb.Append(Paragraphs(RichText.ToMarkdown(body)));

        foreach (var (name, components) in (route?["placeholders"] as JsonObject) ?? [])
            if (name is not ("header" or "footer")) Components(components as JsonArray, sb, absoluteUrl);
        return new PageText(title, description, Regex.Replace(sb.ToString(), "\n{3,}", "\n\n").TrimEnd() + "\n");
    }

    private static void Components(JsonArray? list, StringBuilder sb, Func<string, string> url)
    {
        foreach (var c in list ?? [])
        {
            var name = c?["componentName"]?.ToString() ?? "";
            if (c is null || SkipComponents.Contains(name)) continue;
            var f = c["fields"] as JsonObject;
            if (name == "Form")
            {
                if (f?["name"]?.ToString() is { Length: > 0 } formName) sb.Append("This page has a form: ").Append(Line(formName)).Append(".\n\n");
            }
            else if (f is not null) Fields(f, sb, url);
            foreach (var (_, inner) in (c["placeholders"] as JsonObject) ?? []) Components(inner as JsonArray, sb, url);
        }
    }

    private static void Fields(JsonObject f, StringBuilder sb, Func<string, string> url)
    {
        string? linkText = null, link = null;
        foreach (var (key, v) in f)
        {
            if (v is JsonObject o && o["value"] is JsonValue jv && jv.GetValueKind() == JsonValueKind.String)
            {
                var s = jv.ToString().Trim();
                if (s.Length == 0) continue;
                if (LinkName().IsMatch(key)) link = s;
                else if (key.EndsWith("Text", StringComparison.OrdinalIgnoreCase) && key.Length <= 12) linkText = s;
                else if (HeadingName().IsMatch(key)) sb.Append("## ").Append(Line(s)).Append("\n\n");
                else sb.Append(Paragraphs(RichText.IsHtml(s) ? RichText.ToMarkdown(s) : s));
            }
            else if (v is JsonArray arr)
            {
                var lines = new List<string>();
                foreach (var e in arr)
                    if (e?["title"]?.ToString() is { Length: > 0 } title)
                    {
                        var u = e["url"]?.ToString();
                        var d = e["description"]?.ToString();
                        lines.Add($"- {(u is { Length: > 0 } ? $"[{LinkText(title)}]({url(u)})" : Line(title))}{(d is { Length: > 0 } ? ": " + Line(d) : "")}");
                    }
                if (lines.Count > 0) sb.Append(string.Join("\n", lines)).Append("\n\n");
            }
        }
        if (linkText is not null && link is not null && SafeLink(link)) sb.Append($"[{LinkText(linkText)}]({url(link)})\n\n");
    }

    /// <summary>schema.org JSON-LD for a page: Article for article templates, otherwise WebPage.</summary>
    public static JsonObject StructuredData(JsonNode layout, string pageUrl, string siteName, Func<string, string> absoluteUrl)
    {
        var route = layout["keystone"]?["route"];
        var f = route?["fields"];
        var template = route?["templateName"]?.ToString() ?? "";
        var article = Regex.IsMatch(template, "article|news|blog|post", RegexOptions.IgnoreCase);
        var title = Text(f, "Title") is { Length: > 0 } t ? t : Text(f, "MetaTitle") is { Length: > 0 } mt ? mt : route?["name"]?.ToString() ?? "";
        var ld = new JsonObject
        {
            ["@context"] = "https://schema.org",
            ["@type"] = article ? "Article" : "WebPage",
            [article ? "headline" : "name"] = title,
            ["url"] = pageUrl,
            ["inLanguage"] = layout["keystone"]?["context"]?["language"]?.ToString(),
            ["isPartOf"] = new JsonObject { ["@type"] = "WebSite", ["name"] = siteName, ["url"] = absoluteUrl("/") }
        };
        if (Text(f, "MetaDescription") is { Length: > 0 } d) ld["description"] = d;
        if (f?["HeroImage"]?["value"]?["src"]?.ToString() is { Length: > 0 } img) ld["image"] = absoluteUrl(img);
        if (article)
        {
            if (Text(f, "Author") is { Length: > 0 } a) ld["author"] = new JsonObject { ["@type"] = "Person", ["name"] = a };
            if (Text(f, "PublishDate") is { Length: > 0 } pd) ld["datePublished"] = pd;
        }
        return ld;
    }

    /// <summary>JSON-LD is placed inside a script element, so "&lt;" must never appear raw.</summary>
    public static string ScriptJson(JsonObject ld) => ld.ToJsonString().Replace("<", "\\u003c");

    /// <summary>Splits Markdown into passages of roughly maxChars, on paragraph boundaries, each prefixed with the page title.</summary>
    public static IReadOnlyList<string> Chunks(PageText page, int maxChars = 1200)
    {
        var parts = page.Markdown.Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var chunks = new List<string>();
        var current = new StringBuilder();
        foreach (var p in parts)
        {
            if (current.Length > 0 && current.Length + p.Length > maxChars) { chunks.Add(current.ToString()); current.Clear(); }
            if (current.Length == 0 && !p.StartsWith("# ")) current.Append("# ").Append(page.Title).Append("\n\n");
            current.Append(p.Length > maxChars * 2 ? p[..(maxChars * 2)] : p).Append("\n\n");
        }
        if (current.Length > 0) chunks.Add(current.ToString());
        return chunks.Select(c => c.Trim()).Where(c => c.Length > 0).ToList();
    }

    private static string Text(JsonNode? fields, string name) =>
        fields?[name]?["value"] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.ToString().Trim() : "";

    private static string Line(string s) => s.ReplaceLineEndings(" ").Trim();
    private static string LinkText(string s) => Line(s).Replace("[", "\\[").Replace("]", "\\]");
    private static string Paragraphs(string s) =>
        string.Join("", s.ReplaceLineEndings("\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(p => p + "\n\n"));
    private static bool SafeLink(string u) => u.StartsWith('/') && !u.StartsWith("//") || u.StartsWith("https://") || u.StartsWith("http://");

    [GeneratedRegex("^(heading|title|headline|subtitle)$", RegexOptions.IgnoreCase)] private static partial Regex HeadingName();
    [GeneratedRegex("(link|url|href)$", RegexOptions.IgnoreCase)] private static partial Regex LinkName();
}
