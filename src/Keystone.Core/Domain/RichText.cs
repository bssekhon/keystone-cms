using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Keystone.Core.Domain;

/// <summary>
/// Rich text fields hold a small, safe subset of HTML. <see cref="Sanitize"/> keeps only allowlisted tags (no attributes
/// except a safe <c>href</c> on links), drops script-like elements with their content, and re-encodes all text, so the
/// result can be written into a page as is. Values saved before rich text existed are plain text (paragraphs split by a
/// blank line); <see cref="ToHtml"/> turns those into paragraphs, so old and new values render the same way.
/// </summary>
public static partial class RichText
{
    private static readonly Dictionary<string, string> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        ["p"] = "p", ["br"] = "br", ["strong"] = "strong", ["b"] = "strong", ["em"] = "em", ["i"] = "em", ["u"] = "u",
        ["s"] = "s", ["strike"] = "s", ["h2"] = "h2", ["h3"] = "h3", ["h4"] = "h4", ["ul"] = "ul", ["ol"] = "ol", ["li"] = "li",
        ["a"] = "a", ["blockquote"] = "blockquote", ["code"] = "code", ["pre"] = "pre",
        // Editors may produce these; they become paragraphs.
        ["div"] = "p", ["h1"] = "h2", ["h5"] = "h4", ["h6"] = "h4",
    };
    /// <summary>Elements removed together with everything inside them.</summary>
    private static readonly HashSet<string> Dropped = new(StringComparer.OrdinalIgnoreCase)
        { "script", "style", "iframe", "object", "embed", "noscript", "template", "svg", "math", "head", "title", "textarea", "select", "button", "form" };
    private static readonly HashSet<string> Void = new(StringComparer.OrdinalIgnoreCase) { "br" };

    [GeneratedRegex(@"<(/?)([a-zA-Z][a-zA-Z0-9]*)([^>]*)>|<!--.*?-->|<![^>]*>|<\?[^>]*>", RegexOptions.Singleline)]
    private static partial Regex Tag();
    [GeneratedRegex(@"\bhref\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))", RegexOptions.IgnoreCase)]
    private static partial Regex Href();
    [GeneratedRegex(@"<\s*/?\s*(p|br|strong|b|em|i|u|s|h[1-6]|ul|ol|li|a|blockquote|code|pre|div|span)\b", RegexOptions.IgnoreCase)]
    private static partial Regex KnownTag();

    /// <summary>True when the value is HTML (from the rich text editor), false for legacy plain text.</summary>
    public static bool IsHtml(string? value) => !string.IsNullOrEmpty(value) && KnownTag().IsMatch(value);

    /// <summary>Allowlist sanitizer. Unknown tags are removed but their text is kept; dropped elements lose their content too.</summary>
    public static string Sanitize(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var sb = new StringBuilder(html.Length);
        var open = new List<string>();
        var dropDepth = 0;
        string? dropping = null;
        var pos = 0;
        foreach (Match m in Tag().Matches(html))
        {
            if (dropping == null) Text(sb, html[pos..m.Index]);
            pos = m.Index + m.Length;
            if (!m.Groups[2].Success) continue;                       // comment, doctype, processing instruction
            var closing = m.Groups[1].Value == "/";
            var name = m.Groups[2].Value;
            if (dropping != null)
            {
                if (name.Equals(dropping, StringComparison.OrdinalIgnoreCase)) dropDepth += closing ? -1 : 1;
                if (dropDepth == 0) dropping = null;
                continue;
            }
            if (Dropped.Contains(name)) { if (!closing && !m.Groups[3].Value.TrimEnd().EndsWith('/')) { dropping = name; dropDepth = 1; } continue; }
            if (!Allowed.TryGetValue(name, out var tag)) continue;
            if (Void.Contains(tag)) { sb.Append("<br>"); continue; }
            if (closing)
            {
                var at = open.LastIndexOf(tag);
                if (at < 0) continue;
                for (var i = open.Count - 1; i >= at; i--) sb.Append("</").Append(open[i]).Append('>');
                open.RemoveRange(at, open.Count - at);
                continue;
            }
            if (tag == "a")
            {
                var href = SafeHref(Href().Match(m.Groups[3].Value) is { Success: true } h ? WebUtility.HtmlDecode(h.Groups[1].Success ? h.Groups[1].Value : h.Groups[2].Success ? h.Groups[2].Value : h.Groups[3].Value) : null);
                if (href == null) continue;                            // a link without a safe address keeps just its text
                sb.Append("<a href=\"").Append(WebUtility.HtmlEncode(href)).Append("\">");
            }
            else sb.Append('<').Append(tag).Append('>');
            open.Add(tag);
        }
        if (dropping == null) Text(sb, html[pos..]);
        for (var i = open.Count - 1; i >= 0; i--) sb.Append("</").Append(open[i]).Append('>');
        var result = Regex.Replace(sb.ToString(), @"<(p|h2|h3|h4|strong|em|u|s|code)></\1>", "").Trim();
        // An editor left with nothing but empty paragraphs counts as empty.
        return Regex.IsMatch(result, @"^(?:<p>(?:\s|<br>)*</p>|<br>|\s)*$") ? "" : result;
    }

    private static void Text(StringBuilder sb, string raw)
    {
        if (raw.Length == 0) return;
        sb.Append(WebUtility.HtmlEncode(WebUtility.HtmlDecode(raw)).Replace("&#160;", "&nbsp;"));
    }

    /// <summary>Links to pages on the site are stored by item ID (<c>item:{id}</c>), so they survive URL changes, and turned
    /// into the page's URL when Layout JSON is built (<see cref="ResolveLinksAsync"/>).</summary>
    public const string ItemLinkPrefix = "item:";

    /// <summary>http(s), mailto, tel, site-relative paths, #anchors and item:{id} page links only.</summary>
    public static string? SafeHref(string? href)
    {
        href = href?.Trim();
        if (string.IsNullOrEmpty(href) || href.Any(char.IsControl)) return null;
        if (href.StartsWith(ItemLinkPrefix, StringComparison.OrdinalIgnoreCase))
            return Guid.TryParse(href[ItemLinkPrefix.Length..], out var id) ? ItemLinkPrefix + id.ToString("D") : null;
        if (href.StartsWith('/') && !href.StartsWith("//")) return href;
        if (href.StartsWith('#')) return href;
        return Uri.TryCreate(href, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" or "mailto" or "tel" ? href : null;
    }

    [GeneratedRegex(@"<a href=""item:([0-9a-fA-F-]{36})"">(.*?)</a>", RegexOptions.Singleline)]
    private static partial Regex ItemLink();

    /// <summary>The page IDs that sanitized HTML links to.</summary>
    public static IReadOnlyList<Guid> ItemLinks(string html) =>
        ItemLink().Matches(html).Select(m => Guid.Parse(m.Groups[1].Value)).Distinct().ToList();

    /// <summary>
    /// Replaces item:{id} links in sanitized HTML with page URLs. <paramref name="route"/> returns the page's route, or null when
    /// it isn't available (deleted, not published, not a page): then the link is removed and its text kept.
    /// </summary>
    public static async Task<string> ResolveLinksAsync(string html, Func<Guid, Task<string?>> route)
    {
        var ids = ItemLinks(html);
        if (ids.Count == 0) return html;
        var routes = new Dictionary<Guid, string?>();
        foreach (var id in ids) routes[id] = await route(id);
        return ItemLink().Replace(html, m => routes[Guid.Parse(m.Groups[1].Value)] is { } r
            ? $"<a href=\"{WebUtility.HtmlEncode(r)}\">{m.Groups[2].Value}</a>"
            : m.Groups[2].Value);
    }

    /// <summary>Plain text (paragraphs split by a blank line) to paragraphs of HTML.</summary>
    public static string FromPlain(string? text) =>
        string.Join("", (text ?? "").ReplaceLineEndings("\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => "<p>" + WebUtility.HtmlEncode(p).Replace("\n", "<br>") + "</p>"));

    /// <summary>Safe HTML for any stored value: sanitized HTML, or legacy plain text as paragraphs.</summary>
    public static string ToHtml(string? value) => IsHtml(value) ? Sanitize(value) : FromPlain(value);

    /// <summary>Plain text with blank lines between blocks, for search, AI prompts and summaries.</summary>
    public static string ToText(string? value)
    {
        if (!IsHtml(value)) return (value ?? "").Trim();
        var s = Regex.Replace(value!, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<li[^>]*>", "\n• ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"</(p|h[1-6]|ul|ol|blockquote|pre|div)>", "\n\n", RegexOptions.IgnoreCase);
        s = WebUtility.HtmlDecode(Regex.Replace(s, "<[^>]+>", ""));
        return Regex.Replace(Regex.Replace(s, @"[ \t]+\n", "\n"), @"\n{3,}", "\n\n").Trim();
    }

    /// <summary>Markdown for AI readers (.md pages, llms.txt, semantic passages).</summary>
    public static string ToMarkdown(string? value)
    {
        if (!IsHtml(value)) return (value ?? "").Trim();
        var s = Sanitize(value);
        s = Regex.Replace(s, @"<a href=""([^""]*)"">(.*?)</a>", m => $"[{m.Groups[2].Value}]({WebUtility.HtmlDecode(m.Groups[1].Value)})", RegexOptions.Singleline);
        s = Regex.Replace(s, @"</?(strong)>", "**");
        s = Regex.Replace(s, @"</?(em)>", "*");
        s = Regex.Replace(s, @"</?code>", "`");
        s = Regex.Replace(s, "<h2>", "\n\n## "); s = Regex.Replace(s, "<h3>", "\n\n### "); s = Regex.Replace(s, "<h4>", "\n\n#### ");
        s = Regex.Replace(s, "<blockquote>", "\n\n> ");
        // Numbered lists: number each item of an <ol>.
        s = Regex.Replace(s, @"<ol>(.*?)</ol>", m =>
        {
            var n = 0;
            return "\n\n" + Regex.Replace(m.Groups[1].Value, "<li>", _ => $"\n{++n}. ") + "\n\n";
        }, RegexOptions.Singleline);
        s = Regex.Replace(s, "<li>", "\n- ");
        s = Regex.Replace(s, "<br>", "  \n");
        s = Regex.Replace(s, "</(p|h2|h3|h4|blockquote|ul|pre)>", "\n\n");
        s = WebUtility.HtmlDecode(Regex.Replace(s, "<[^>]+>", ""));
        return Regex.Replace(s, @"\n{3,}", "\n\n").Trim();
    }
}
