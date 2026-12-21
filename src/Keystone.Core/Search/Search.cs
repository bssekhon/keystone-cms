using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Keystone.Core.Data;
using Keystone.Core.Domain;
using Keystone.Core.Services;
using Microsoft.Extensions.Logging;

namespace Keystone.Core.Search;

public sealed class SearchDocument
{
    public Guid ItemId { get; set; }
    public string Language { get; set; } = "en";
    public string Name { get; set; } = "";
    public string TemplateName { get; set; } = "";
    public string Path { get; set; } = "";
    public string? Route { get; set; }
    public Guid? ParentId { get; set; }
    public string Title { get; set; } = "";
    public string Content { get; set; } = "";
    public DateTime UpdatedUtc { get; set; }
    public string Id => $"{ItemId:N}|{Language}";
}

public sealed class SearchQuery
{
    public string Database { get; set; } = "web";
    public string? Text { get; set; }
    public string Language { get; set; } = "en";
    public string? Template { get; set; }
    public string? PathPrefix { get; set; }
    public Guid? ParentId { get; set; }
    public bool PagesOnly { get; set; }
    public string Sort { get; set; } = "relevance"; // relevance | updated | name
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 10;
}

public sealed record SearchHit(Guid ItemId, string Language, string Name, string Title, string? Route, string Path, string TemplateName, string Snippet, DateTime UpdatedUtc);
public sealed record SearchResult(long Total, IReadOnlyList<SearchHit> Hits);

/// <summary>Search over master or web content. Use Solr in production; the store-backed index is for development.</summary>
public interface ISearchIndex
{
    Task IndexAsync(string database, IReadOnlyCollection<SearchDocument> docs, CancellationToken ct = default);
    Task DeleteAsync(string database, IReadOnlyCollection<Guid> itemIds, CancellationToken ct = default);
    Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct = default);
    Task ClearAsync(string database, CancellationToken ct = default);
}

/// <summary>Turns items into search documents.</summary>
public sealed class SearchDocumentFactory(TemplateService templates, KeystoneOptions options)
{
    private static readonly string[] TextTypes = [FieldTypes.Text, FieldTypes.MultiLine, FieldTypes.Rich];

    public async Task<SearchDocument> CreateAsync(Guid id, string name, Guid templateId, string path, Guid? parentId, bool isPage,
        string language, IReadOnlyDictionary<string, string> rawFields, DateTime updated, CancellationToken ct = default)
    {
        var fields = await templates.ResolveAsync(templateId, name, rawFields, ct);
        var defs = await templates.FieldsAsync(templateId, ct);
        var text = string.Join("\n", defs.Where(d => TextTypes.Contains(d.Type))
            .Select(d => d.Type == FieldTypes.Rich ? RichText.ToText(fields.GetValueOrDefault(d.Name)) : fields.GetValueOrDefault(d.Name))
            .Where(v => !string.IsNullOrWhiteSpace(v)));
        return new SearchDocument
        {
            ItemId = id, Language = language, Name = name, TemplateName = (await templates.GetAsync(templateId, ct))?.Name ?? "",
            Path = path, Route = isPage ? options.RouteFor(path) : null, ParentId = parentId,
            Title = fields.GetValueOrDefault("Title") is { Length: > 0 } t ? t : fields.GetValueOrDefault("Heading") is { Length: > 0 } h ? h : name,
            Content = text, UpdatedUtc = updated
        };
    }
}

/// <summary>
/// Development index: keeps documents in memory and scores by simple term matching. Rebuilt from the store
/// at startup. Fine for a few thousand items; switch Keystone:Search:Provider to "Solr" for real traffic.
/// </summary>
public sealed class MemorySearchIndex : ISearchIndex
{
    private readonly Dictionary<string, Dictionary<string, SearchDocument>> _dbs = new() { ["master"] = [], ["web"] = [] };
    private readonly object _gate = new();

    private Dictionary<string, SearchDocument> Db(string name) => _dbs.TryGetValue(name, out var d) ? d : _dbs[name] = [];

    public Task IndexAsync(string database, IReadOnlyCollection<SearchDocument> docs, CancellationToken ct = default)
    {
        lock (_gate) foreach (var d in docs) Db(database)[d.Id] = d;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string database, IReadOnlyCollection<Guid> itemIds, CancellationToken ct = default)
    {
        var set = itemIds.ToHashSet();
        lock (_gate)
            foreach (var key in Db(database).Where(kv => set.Contains(kv.Value.ItemId)).Select(kv => kv.Key).ToList()) Db(database).Remove(key);
        return Task.CompletedTask;
    }

    public Task ClearAsync(string database, CancellationToken ct = default)
    {
        lock (_gate) Db(database).Clear();
        return Task.CompletedTask;
    }

    public Task<SearchResult> SearchAsync(SearchQuery q, CancellationToken ct = default)
    {
        List<SearchDocument> docs;
        lock (_gate) docs = Db(q.Database).Values.Where(d => d.Language == q.Language).ToList();
        if (q.Template != null) docs = docs.Where(d => string.Equals(d.TemplateName, q.Template, StringComparison.OrdinalIgnoreCase)).ToList();
        if (q.PathPrefix != null) docs = docs.Where(d => d.Path.StartsWith(q.PathPrefix.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase)).ToList();
        if (q.ParentId != null) docs = docs.Where(d => d.ParentId == q.ParentId).ToList();
        if (q.PagesOnly) docs = docs.Where(d => d.Route != null).ToList();
        var terms = (q.Text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var scored = docs.Select(d => (d, score: terms.Sum(t =>
            (d.Title.Contains(t, StringComparison.OrdinalIgnoreCase) ? 3 : 0) + (d.Name.Contains(t, StringComparison.OrdinalIgnoreCase) ? 2 : 0) +
            (d.Content.Contains(t, StringComparison.OrdinalIgnoreCase) ? 1 : 0))))
            .Where(x => terms.Length == 0 || x.score > 0);
        scored = q.Sort switch
        {
            "updated" => scored.OrderByDescending(x => x.d.UpdatedUtc),
            "name" => scored.OrderBy(x => x.d.Title, StringComparer.OrdinalIgnoreCase),
            _ => scored.OrderByDescending(x => x.score).ThenByDescending(x => x.d.UpdatedUtc)
        };
        var all = scored.ToList();
        var page = all.Skip((Math.Max(1, q.Page) - 1) * q.PageSize).Take(q.PageSize)
            .Select(x => new SearchHit(x.d.ItemId, x.d.Language, x.d.Name, x.d.Title, x.d.Route, x.d.Path, x.d.TemplateName, Snippet(x.d.Content, terms), x.d.UpdatedUtc)).ToList();
        return Task.FromResult(new SearchResult(all.Count, page));
    }

    private static string Snippet(string content, string[] terms)
    {
        if (content.Length <= 160) return content;
        var at = terms.Select(t => content.IndexOf(t, StringComparison.OrdinalIgnoreCase)).Where(i => i >= 0).DefaultIfEmpty(0).Min();
        var start = Math.Max(0, at - 40);
        return (start > 0 ? "…" : "") + content.Substring(start, Math.Min(160, content.Length - start)) + "…";
    }
}

public sealed class SolrOptions
{
    public string BaseUrl { get; set; } = "http://localhost:8983/solr";
    public string MasterCore { get; set; } = "keystone_master";
    public string WebCore { get; set; } = "keystone_web";
    public int CommitWithinMs { get; set; } = 1000;
}

/// <summary>
/// Solr over its JSON HTTP API, using the dynamic fields of Solr's _default configset (*_s, *_t, *_dt),
/// so no custom schema is needed to start. One core per database.
/// </summary>
public sealed class SolrSearchIndex(HttpClient http, SolrOptions options, ILogger<SolrSearchIndex> log) : ISearchIndex
{
    private string Core(string database) => database == "master" ? options.MasterCore : options.WebCore;
    private string Url(string database, string path) => $"{options.BaseUrl.TrimEnd('/')}/{Core(database)}/{path}";

    public async Task IndexAsync(string database, IReadOnlyCollection<SearchDocument> docs, CancellationToken ct = default)
    {
        if (docs.Count == 0) return;
        var payload = docs.Select(d => new Dictionary<string, object?>
        {
            ["id"] = d.Id, ["item_id_s"] = d.ItemId.ToString("N"), ["lang_s"] = d.Language, ["name_s"] = d.Name,
            ["template_s"] = d.TemplateName, ["path_s"] = d.Path.ToLowerInvariant(), ["route_s"] = d.Route,
            ["parent_id_s"] = d.ParentId?.ToString("N"), ["title_t"] = d.Title, ["title_sort_s"] = d.Title.ToLowerInvariant(),
            ["content_t"] = d.Content, ["updated_dt"] = d.UpdatedUtc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            ["is_page_s"] = d.Route != null ? "1" : "0"
        });
        using var res = await http.PostAsJsonAsync(Url(database, $"update?commitWithin={options.CommitWithinMs}"), payload, ct);
        await EnsureAsync(res, "index", ct);
    }

    public async Task DeleteAsync(string database, IReadOnlyCollection<Guid> itemIds, CancellationToken ct = default)
    {
        if (itemIds.Count == 0) return;
        var q = "item_id_s:(" + string.Join(" OR ", itemIds.Select(i => i.ToString("N"))) + ")";
        using var res = await http.PostAsJsonAsync(Url(database, $"update?commitWithin={options.CommitWithinMs}"), new { delete = new { query = q } }, ct);
        await EnsureAsync(res, "delete", ct);
    }

    public async Task ClearAsync(string database, CancellationToken ct = default)
    {
        using var res = await http.PostAsJsonAsync(Url(database, "update?commit=true"), new { delete = new { query = "*:*" } }, ct);
        await EnsureAsync(res, "clear", ct);
    }

    public async Task<SearchResult> SearchAsync(SearchQuery q, CancellationToken ct = default)
    {
        var p = BuildParameters(q);
        var url = Url(q.Database, "select?" + string.Join("&", p.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}")));
        using var res = await http.GetAsync(url, ct);
        await EnsureAsync(res, "search", ct);
        var json = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))!;
        return Parse(json);
    }

    /// <summary>Query parameters for a search; public so it can be unit-tested without a Solr server.</summary>
    public static List<KeyValuePair<string, string>> BuildParameters(SearchQuery q)
    {
        var text = string.IsNullOrWhiteSpace(q.Text) ? null : Escape(q.Text.Trim());
        var p = new List<KeyValuePair<string, string>>
        {
            new("q", text ?? "*:*"), new("defType", "edismax"), new("qf", "title_t^3 name_s^2 content_t"),
            new("fq", $"lang_s:{Quote(q.Language)}"), new("start", ((Math.Max(1, q.Page) - 1) * q.PageSize).ToString(CultureInfo.InvariantCulture)),
            new("rows", Math.Clamp(q.PageSize, 1, 100).ToString(CultureInfo.InvariantCulture)), new("wt", "json"),
            new("hl", "true"), new("hl.fl", "content_t"), new("hl.fragsize", "160"), new("hl.simple.pre", ""), new("hl.simple.post", ""),
            new("fl", "item_id_s,lang_s,name_s,title_t,route_s,path_s,template_s,updated_dt,content_t")
        };
        if (q.Template != null) p.Add(new("fq", $"template_s:{Quote(q.Template)}"));
        if (q.PathPrefix != null) p.Add(new("fq", $"path_s:{Escape(q.PathPrefix.TrimEnd('/').ToLowerInvariant())}\\/*"));
        if (q.ParentId != null) p.Add(new("fq", $"parent_id_s:{q.ParentId:N}"));
        if (q.PagesOnly) p.Add(new("fq", "is_page_s:1"));
        p.Add(new("sort", q.Sort switch { "updated" => "updated_dt desc", "name" => "title_sort_s asc", _ => text == null ? "updated_dt desc" : "score desc" }));
        return p;
    }

    public static SearchResult Parse(JsonNode json)
    {
        var response = json["response"]!;
        var hl = json["highlighting"] as JsonObject;
        var hits = new List<SearchHit>();
        foreach (var d in response["docs"]!.AsArray())
        {
            string S(string k) => d![k] is JsonArray a ? a.FirstOrDefault()?.GetValue<string>() ?? "" : d[k]?.GetValue<string>() ?? "";
            var id = $"{S("item_id_s")}|{S("lang_s")}";
            var snippet = hl?[id]?["content_t"]?.AsArray().FirstOrDefault()?.GetValue<string>() ?? Truncate(S("content_t"));
            hits.Add(new SearchHit(Guid.Parse(S("item_id_s")), S("lang_s"), S("name_s"), S("title_t"), S("route_s") is { Length: > 0 } r ? r : null,
                S("path_s"), S("template_s"), snippet,
                DateTime.TryParse(S("updated_dt"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var u) ? u : default));
        }
        return new SearchResult(response["numFound"]!.GetValue<long>(), hits);
    }

    private static string Truncate(string s) => s.Length <= 160 ? s : s[..160] + "…";
    private static string Quote(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>Escapes Lucene/Solr query syntax so user text is searched literally.</summary>
    public static string Escape(string s)
    {
        var sb = new StringBuilder(s.Length + 8);
        foreach (var c in s)
        {
            if ("\\+-!():^[]\"{}~*?|&/".Contains(c)) sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    private async Task EnsureAsync(HttpResponseMessage res, string what, CancellationToken ct)
    {
        if (res.IsSuccessStatusCode) return;
        var body = await res.Content.ReadAsStringAsync(ct);
        log.LogError("Solr {What} failed with {Status}: {Body}", what, (int)res.StatusCode, body.Length > 500 ? body[..500] : body);
        throw new InvalidOperationException($"Solr {what} failed with status {(int)res.StatusCode}.");
    }
}
