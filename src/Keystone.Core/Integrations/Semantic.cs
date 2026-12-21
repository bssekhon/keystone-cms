using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Keystone.Core.Data;
using Keystone.Core.Domain;
using Keystone.Core.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Keystone.Core.Integrations;

/// <summary>
/// Keystone:Semantic. Search by meaning needs an embeddings service; it's off until an API key is set. The default is
/// Voyage AI; any service with the same request shape (POST {input, model} → {data:[{embedding, index}]}), such as
/// OpenAI's, works with Endpoint, Model and SendInputType=false.
/// </summary>
public sealed class SemanticOptions
{
    public string Endpoint { get; set; } = "https://api.voyageai.com/v1/embeddings";
    public string Model { get; set; } = "voyage-3.5";
    public string ApiKey { get; set; } = "";
    /// <summary>Voyage takes input_type "document" or "query", which improves results; other services reject it.</summary>
    public bool SendInputType { get; set; } = true;
    public int QueriesPerMinute { get; set; } = 30;
    public string ResolvedKey => ApiKey is { Length: > 0 } k ? k : Environment.GetEnvironmentVariable("VOYAGE_API_KEY") ?? "";
    public bool Enabled => ResolvedKey.Length > 0;
}

public sealed class EmbeddingClient(IHttpClientFactory http, SemanticOptions options)
{
    public async Task<float[][]> EmbedAsync(IReadOnlyList<string> texts, bool query, CancellationToken ct)
    {
        var result = new float[texts.Count][];
        for (var start = 0; start < texts.Count; start += 64)
        {
            var batch = texts.Skip(start).Take(64).ToList();
            var body = new JsonObject { ["model"] = options.Model, ["input"] = new JsonArray(batch.Select(t => (JsonNode?)JsonValue.Create(t)).ToArray()) };
            if (options.SendInputType) body["input_type"] = query ? "query" : "document";
            using var req = new HttpRequestMessage(HttpMethod.Post, options.Endpoint) { Content = JsonContent.Create(body) };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ResolvedKey);
            var client = http.CreateClient(nameof(EmbeddingClient));
            client.Timeout = TimeSpan.FromSeconds(30);
            using var res = await client.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
                throw new HttpRequestException($"Embeddings service returned {(int)res.StatusCode}: {Trim(await res.Content.ReadAsStringAsync(ct))}");
            var json = await res.Content.ReadFromJsonAsync<JsonObject>(ct);
            foreach (var d in (json?["data"] as JsonArray) ?? [])
                result[start + d!["index"]!.GetValue<int>()] = d["embedding"]!.AsArray().Select(x => x!.GetValue<float>()).ToArray();
        }
        if (result.Any(r => r is null)) throw new HttpRequestException("The embeddings service left out some passages.");
        return result;
    }

    private static string Trim(string s) => s.Length > 300 ? s[..300] : s;

    public static byte[] ToBytes(float[] v) => MemoryMarshal.AsBytes(v.AsSpan()).ToArray();
    public static float[] FromBytes(byte[] b) => MemoryMarshal.Cast<byte, float>(b.AsSpan()).ToArray();
}

/// <summary>
/// Keeps the ContentVectors table in step with the web database on the CM node: after each publish it re-embeds the
/// pages that were published (only passages whose text changed) and drops removed ones; a rebuild redoes every page.
/// </summary>
public sealed class SemanticIndexer(IKeystoneStore store, EmbeddingClient embeddings, SemanticOptions options, KeystoneOptions site,
    ILogger<SemanticIndexer> log) : BackgroundService, IPublishListener
{
    private readonly Channel<PublishEvent> _queue = Channel.CreateUnbounded<PublishEvent>();
    public string? LastError { get; private set; }
    public DateTime? LastRunUtc { get; private set; }

    public void OnPublished(PublishEvent e)
    {
        if (options.Enabled) _queue.Writer.TryWrite(e);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var e in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                if (e.Removed.Count > 0) await store.DeleteContentVectorsAsync(e.Removed, stoppingToken);
                if (e.Rebuild) await IndexAllAsync(stoppingToken);
                else
                {
                    // Rebuilt routes include pages that only show the published item (a card list, say), so re-embed those too.
                    var targets = e.Items.Select(i => (i.Id, i.Language)).ToHashSet();
                    foreach (var r in e.Routes)
                        if (await store.GetRouteAsync(r.Route, r.Language, stoppingToken) is { } route) targets.Add((route.ItemId, r.Language));
                    foreach (var (id, lang) in targets) await IndexItemAsync(id, lang, stoppingToken);
                }
                LastError = null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LastError = ex.Message;
                log.LogWarning(ex, "Updating semantic search failed; the next publish or a rebuild tries again");
            }
            LastRunUtc = DateTime.UtcNow;
        }
    }

    /// <summary>Embeds every published page. Returns the number of passages.</summary>
    public async Task<int> IndexAllAsync(CancellationToken ct)
    {
        var n = 0;
        var known = new Dictionary<string, IReadOnlyList<ContentVector>>();
        foreach (var p in await store.GetAllPublishedAsync(null, ct))
        {
            if (p.Layout == null) continue;
            if (!known.TryGetValue(p.Language, out var rows)) known[p.Language] = rows = await store.GetContentVectorsAsync(p.Language, ct);
            n += await IndexItemAsync(p.ItemId, p.Language, ct, rows);
        }
        return n;
    }

    public async Task<int> IndexItemAsync(Guid itemId, string language, CancellationToken ct, IReadOnlyList<ContentVector>? known = null)
    {
        var published = await store.GetPublishedAsync(itemId, language, ct);
        var routeName = published is null ? null : site.RouteFor(published.Path);
        var route = routeName is null ? null : await store.GetRouteAsync(routeName, language, ct);
        if (route is null) { await store.ReplaceContentVectorsAsync(itemId, language, [], ct); return 0; }

        var page = Readable.Markdown(JsonNode.Parse(route.Json)!, u => u);
        var chunks = Readable.Chunks(page);
        var existing = (known ?? await store.GetContentVectorsAsync(language, ct)).Where(v => v.ItemId == itemId).OrderBy(v => v.Chunk).ToList();
        if (existing.Count == chunks.Count && existing.All(v => v.Model == options.Model && v.Route == route.Route) && existing.Select(v => v.Text).SequenceEqual(chunks))
            return chunks.Count; // nothing changed
        var vectors = chunks.Count == 0 ? [] : await embeddings.EmbedAsync(chunks, query: false, ct);
        await store.ReplaceContentVectorsAsync(itemId, language, chunks.Select((c, i) => new ContentVector
        {
            ItemId = itemId, Language = language, Chunk = i, Route = route.Route, Title = page.Title, Text = c,
            Vector = EmbeddingClient.ToBytes(vectors[i]), Model = options.Model, UpdatedUtc = DateTime.UtcNow
        }).ToList(), ct);
        return chunks.Count;
    }
}

public sealed record SemanticHit(string Route, string Title, string Text, double Score);

/// <summary>Search by meaning on CD: passages are loaded once per publish generation and compared by cosine similarity.</summary>
public sealed class SemanticSearch(IKeystoneStore store, EmbeddingClient embeddings, SemanticOptions options)
{
    private readonly Dictionary<string, (long Generation, List<(ContentVector Row, float[] Unit)> Rows)> _cache = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<IReadOnlyList<SemanticHit>> SearchAsync(string query, string language, int top, long generation, CancellationToken ct)
    {
        if (!options.Enabled) throw KeystoneException.Invalid("Semantic search isn't set up on this site.");
        var rows = await RowsAsync(language, generation, ct);
        if (rows.Count == 0) return [];
        var q = Unit((await embeddings.EmbedAsync([query], query: true, ct))[0]);
        return rows.Select(r => (r.Row, Score: Dot(q, r.Unit)))
            .OrderByDescending(x => x.Score)
            .DistinctBy(x => x.Row.ItemId) // best passage per page
            .Take(Math.Clamp(top, 1, 20))
            .Select(x => new SemanticHit(x.Row.Route, x.Row.Title, x.Row.Text, Math.Round(x.Score, 4))).ToList();
    }

    private async Task<List<(ContentVector Row, float[] Unit)>> RowsAsync(string language, long generation, CancellationToken ct)
    {
        if (_cache.TryGetValue(language, out var c) && c.Generation == generation) return c.Rows;
        await _gate.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(language, out c) && c.Generation == generation) return c.Rows;
            var rows = (await store.GetContentVectorsAsync(language, ct)).Where(v => v.Model == options.Model)
                .Select(v => (v, Unit(EmbeddingClient.FromBytes(v.Vector)))).ToList();
            _cache[language] = (generation, rows);
            return rows;
        }
        finally { _gate.Release(); }
    }

    private static float[] Unit(float[] v)
    {
        var n = Math.Sqrt(v.Sum(x => (double)x * x));
        return n == 0 ? v : v.Select(x => (float)(x / n)).ToArray();
    }

    private static double Dot(float[] a, float[] b)
    {
        double s = 0;
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++) s += a[i] * b[i];
        return s;
    }
}
