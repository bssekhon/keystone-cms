using System.Text.Json.Nodes;
using Keystone.Cd;
using Keystone.Core;
using System.Text.Json;
using System.Threading.RateLimiting;
using Keystone.Core.Data;
using Keystone.Core.Forms;
using Keystone.Core.Analytics;
using Keystone.Core.Personalization;
using Keystone.Core.Domain;
using Keystone.Core.Publishing;
using Keystone.Core.Search;
using Keystone.Core.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Caching.Memory;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

var provider = config["Keystone:Store:Provider"] ?? "File";
if (provider.Equals("SqlServer", StringComparison.OrdinalIgnoreCase))
{
#if KEYSTONE_OFFLINE
    throw new InvalidOperationException("This build leaves out the SQL Server store. Build without KeystoneOffline=true.");
#else
    Keystone.Data.SqlServer.SqlServerStoreExtensions.AddKeystoneSqlServer(builder.Services,
        config.GetConnectionString("Keystone") ?? throw new InvalidOperationException("Set ConnectionStrings:Keystone."));
#endif
}
else builder.Services.AddKeystoneFileStore(Path.GetFullPath(config["Keystone:Store:Folder"] ?? Path.Combine(builder.Environment.ContentRootPath, "..", "..", "data")));

builder.Services.AddKeystoneCore(config);
// Behind a CDN or load balancer: believe X-Forwarded-* only from Keystone:Proxies, so the site (by host), rate limits
// and personalization see the real visitor.
Keystone.Core.Hosting.ProxyHeaders.AddKeystoneProxies(builder.Services, config);
builder.Services.AddMemoryCache(o => o.SizeLimit = config.GetValue("Keystone:Delivery:CacheEntries", 20_000));
builder.Services.AddSingleton<DeliveryCache>();
builder.Services.AddHostedService<GenerationWatcher>();
builder.Services.AddSingleton<SiteRenderer>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddOutputCache(o =>
{
    // Multi-site: one cache entry per host, since the same path is a different page on each site.
    o.AddPolicy("pages", p => p.Expire(TimeSpan.FromMinutes(10)).Tag("pages").SetVaryByQuery("lang").SetVaryByHost(true));
});

var formsOptions = config.GetSection("Keystone:Forms").Get<FormsOptions>() ?? new FormsOptions();
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // Behind a CDN or load balancer, configure forwarded headers so this sees the visitor's address, not the proxy's.
    o.AddPolicy("forms", http => RateLimitPartition.GetFixedWindowLimiter(http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = Math.Max(1, formsOptions.SubmissionsPerMinute), Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});
var analyticsOptions = config.GetSection("Keystone:Analytics").Get<AnalyticsOptions>() ?? new AnalyticsOptions();
builder.Services.Configure<Microsoft.AspNetCore.RateLimiting.RateLimiterOptions>(o =>
    o.AddPolicy("analytics", http => RateLimitPartition.GetFixedWindowLimiter(http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = Math.Max(1, analyticsOptions.EventsPerMinute), Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })));
var semanticOptions = config.GetSection("Keystone:Semantic").Get<Keystone.Core.Integrations.SemanticOptions>() ?? new Keystone.Core.Integrations.SemanticOptions();
builder.Services.Configure<Microsoft.AspNetCore.RateLimiting.RateLimiterOptions>(o =>
    o.AddPolicy("semantic", http => RateLimitPartition.GetFixedWindowLimiter(http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = Math.Max(1, semanticOptions.QueriesPerMinute), Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })));
builder.Services.AddCors(o =>
{
    o.AddPolicy("forms", p => { if (formsOptions.AllowedOrigins.Length > 0) p.WithOrigins(formsOptions.AllowedOrigins).WithMethods("POST").WithHeaders("Content-Type"); });
    o.AddPolicy("analytics", p => { if (analyticsOptions.AllowedOrigins.Length > 0) p.WithOrigins(analyticsOptions.AllowedOrigins).WithMethods("POST").WithHeaders("Content-Type"); });
});
builder.Services.AddHostedService(sp => sp.GetRequiredService<AnalyticsWriter>());

var app = builder.Build();
Keystone.Core.Hosting.ProxyHeaders.UseKeystoneProxies(app);
app.UseCors();
app.UseRateLimiter();
app.UseOutputCache();

app.Use(async (ctx, next) =>
{
    ctx.Response.Headers.XContentTypeOptions = "nosniff";
    ctx.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    await next();
});

var opts = app.Services.GetRequiredService<KeystoneOptions>();
var renderer0 = app.Services.GetRequiredService<SiteRenderer>();
var personalizationOptions = app.Services.GetRequiredService<PersonalizationOptions>();
var personalization = app.Services.GetRequiredService<PersonalizationEngine>();
var histories = app.Services.GetRequiredService<VisitorHistoryService>();
var collector = app.Services.GetRequiredService<AnalyticsCollector>();
{
    var deliveryCache = app.Services.GetRequiredService<DeliveryCache>();
    var accessor = app.Services.GetRequiredService<IHttpContextAccessor>();
    // Page views and goals count for the page on the site the visitor is on (the script posts to the same host).
    collector.FindRoute = async (route, lang, ct) =>
        (await deliveryCache.FindAsync(accessor.HttpContext is { } h ? h.Items["keystone:hit-site"] as SiteInfo ?? SiteFor(h) : opts.Sites.Default, route, lang, ct))?.Route;
}
var personalizedRoutes = new System.Runtime.CompilerServices.ConditionalWeakTable<PublishedRoute, System.Runtime.CompilerServices.StrongBox<bool>>();
var cacheControl = config["Keystone:Delivery:CacheControl"] ?? "public, max-age=60, s-maxage=300, stale-while-revalidate=600";
var allowIndexing = config.GetValue("Keystone:Delivery:AllowIndexing", true);
if (!allowIndexing)
    app.Use(async (ctx, next) => { ctx.Response.Headers["X-Robots-Tag"] = "noindex, nofollow"; await next(); });

// ---- Layout Service: prebuilt JSON straight from the web database
// Optional for personalization: query = the page URL's query string (utm tags etc.), referrer = document.referrer.
// Multi-site: ?site=<id> picks the site (a front end calling from its own server); without it, the request's host does.
app.MapGet("/api/layout/render", async (string? item, [FromQuery(Name = "lang")] string? requestedLang, string? query, string? referrer, string? site,
    DeliveryCache cache, PersonalizationEngine engine, HttpContext http, CancellationToken ct) =>
{
    var s = site is null ? SiteFor(http) : opts.Sites.ById(site);
    if (s is null) return Results.Problem(detail: $"There is no site called {site}.", statusCode: 404);
    var lang = Language(s, requestedLang);
    var found = await cache.FindAsync(s, KeystoneOptions.NormalizeRoute(item), lang, ct);
    if (found is not { Route: var route, Alias: var alias }) return Results.Problem(detail: "Page not found.", statusCode: 404);
    // Reached through an alias: the page's own route, so a front end can redirect (Redirect ticked) or set a canonical link.
    if (alias is not null)
    {
        http.Response.Headers["X-Keystone-Route"] = opts.Sites.ParseKey(route.Route)?.Route ?? route.Route;
        http.Response.Headers["X-Keystone-Alias"] = alias.Redirect ? "redirect" : "serve";
        http.Response.Headers.AccessControlExposeHeaders = "X-Keystone-Route, X-Keystone-Alias";
    }
    if (Personalized(route))
    {
        // The answer depends on the visitor, so no shared cache (CDN, browser) may keep it.
        var node = JsonNode.Parse(route.Json)!;
        await PersonalizeAsync(route, node, http, query, referrer, ct);
        http.Response.Headers.CacheControl = "private, no-store";
        http.Response.Headers.AccessControlAllowOrigin = "*";
        return Results.Text(node.ToJsonString(), "application/json");
    }
    http.Response.Headers.CacheControl = cacheControl;
    http.Response.Headers.ETag = route.ETag;
    http.Response.Headers["Surrogate-Key"] = $"{SurrogateKeys.Route(lang, route.Route)} {SurrogateKeys.Item(route.ItemId)}" + (alias is null ? "" : " " + SurrogateKeys.Item(alias.ItemId));
    http.Response.Headers.AccessControlAllowOrigin = "*";
    if (http.Request.Headers.IfNoneMatch == route.ETag) return Results.StatusCode(304);
    return Results.Text(route.Json, "application/json");
});

// ---- Search over published content
app.MapGet("/api/search", async (string? q, [FromQuery(Name = "lang")] string? requestedLang, string? template, string? path, int? page, int? pageSize, string? sort,
    string? site, ISearchIndex search, HttpContext http, CancellationToken ct) =>
{
    // Only the site's own pages: under its home (a path outside it finds nothing). Routes come back as paths on that site.
    var s = site is null ? SiteFor(http) : opts.Sites.ById(site);
    if (s is null) return Results.Problem(detail: $"There is no site called {site}.", statusCode: 404);
    if (path is { Length: > 0 } && !path.Equals(s.HomePath, StringComparison.OrdinalIgnoreCase) && !path.StartsWith(s.HomePath + "/", StringComparison.OrdinalIgnoreCase))
        return Results.Ok(new SearchResult(0, []));
    var prefix = path is { Length: > 0 } ? path : s.HomePath;
    var res = await search.SearchAsync(new SearchQuery
    {
        Database = "web", Text = q, Language = Language(s, requestedLang), Template = template, PathPrefix = prefix, PagesOnly = true,
        Page = Math.Max(1, page ?? 1), PageSize = Math.Clamp(pageSize ?? 10, 1, 50), Sort = sort ?? "relevance"
    }, ct);
    http.Response.Headers.CacheControl = "public, max-age=30";
    http.Response.Headers.AccessControlAllowOrigin = "*";
    return Results.Ok(res with { Hits = res.Hits.Where(h => h.Route is null || opts.Sites.ParseKey(h.Route)?.Site.Id == s.Id)
        .Select(h => h with { Route = h.Route is null ? null : opts.Sites.ParseKey(h.Route)!.Value.Route }).ToList() });
});

// ---- Media: only items that have been published
app.MapGet("/-/media/{id:guid}", async (Guid id, IKeystoneStore store, HttpContext http, CancellationToken ct) =>
{
    if ((await store.GetPublishedAllLanguagesAsync(id, ct)).Count == 0) return Results.NotFound();
    var blob = await store.GetMediaAsync(id, ct);
    if (blob is null) return Results.NotFound();
    var etag = $"\"{id:N}-{blob.Data.Length}\"";
    http.Response.Headers.ETag = etag;
    http.Response.Headers.CacheControl = "public, max-age=86400";
    http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; sandbox";
    http.Response.Headers["Surrogate-Key"] = SurrogateKeys.Item(id);
    if (http.Request.Headers.IfNoneMatch == etag) return Results.StatusCode(304);
    return Results.File(blob.Data, blob.ContentType);
});

// ---- Forms: validated against the published form, then its actions run (save data, email, webhook, redirect)
app.MapPost("/api/forms/{id:guid}/submit", async (Guid id, HttpContext http, FormService forms, DeliveryCache cache, SiteRenderer renderer, AnalyticsCollector collector, CancellationToken ct) =>
{
    http.Response.Headers.CacheControl = "no-store";
    if (http.Request.HasFormContentType)
    {
        // The reference site posts a plain HTML form (no script), so answer with the page itself.
        var form = await http.Request.ReadFormAsync(ct);
        var site = SiteFor(http);
        var lang = Language(site, form["_lang"]);
        var page = KeystoneOptions.NormalizeRoute(form["_page"].ToString());
        var input = form.Where(k => !k.Key.StartsWith('_') || k.Key == FormService.HoneypotField).ToDictionary(k => k.Key, k => k.Value.Select(v => v ?? "").ToArray());
        FormSubmitResult result;
        try { result = await forms.SubmitAsync(id, lang, input, page, ct); await GoalAsync(result, page, lang); }
        catch (KeystoneException ex) when (ex.Status == 404) { return Results.Content(renderer.NotFound(lang), "text/html; charset=utf-8", statusCode: 404); }
        if (result.Ok && result.RedirectRoute is { } to) return Results.Redirect(Link(site, lang, to));
        var route = await cache.GetRouteAsync(site.Key(page), lang, ct);
        if (route is null) return Results.Content(renderer.NotFound(lang), "text/html; charset=utf-8", statusCode: 404);
        http.Response.Headers.ContentSecurityPolicy = "default-src 'self'; img-src 'self' data:; style-src 'unsafe-inline'; form-action 'self'; frame-ancestors 'none'";
        var posted = JsonNode.Parse(route.Json)!;
        await PersonalizeAsync(route, posted, http, null, null, ct);
        var html = renderer.Render(posted, lang, new FormPostState(id, result.Ok, result.Message, result.Errors, result.Values));
        return Results.Content(html, "text/html; charset=utf-8", statusCode: result.Ok ? 200 : 422);
    }

    // Headless front ends post JSON: { "values": { "Email": "a@b.co", "Topics": ["x", "y"] }, "lang": "en", "page": "/contact" }
    JsonElement body;
    try { body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body, cancellationToken: ct); }
    catch (JsonException) { return Results.BadRequest(new { ok = false, message = "Send JSON or a form post." }); }
    if (body.ValueKind != JsonValueKind.Object) return Results.BadRequest(new { ok = false, message = "Send a JSON object." });
    var values = new Dictionary<string, string[]>(StringComparer.Ordinal);
    if (body.TryGetProperty("values", out var v) && v.ValueKind == JsonValueKind.Object)
        foreach (var p in v.EnumerateObject())
            values[p.Name] = p.Value.ValueKind switch
            {
                JsonValueKind.Array => p.Value.EnumerateArray().Select(Scalar).ToArray(),
                _ => [Scalar(p.Value)]
            };
    try
    {
        var r = await forms.SubmitAsync(id, Prop(body, "lang"), values, Prop(body, "page"), ct);
        await GoalAsync(r, Prop(body, "page"), Prop(body, "lang"));
        var payload = new { ok = r.Ok, message = r.Message, errors = r.Errors, redirectUrl = r.RedirectRoute is { } rr ? Link(SiteFor(http), Language(SiteFor(http), Prop(body, "lang")), rr) : null };
        return r.Ok ? Results.Ok(payload) : Results.Json(payload, statusCode: 422);
    }
    catch (KeystoneException ex) when (ex.Status == 404) { return Results.NotFound(new { ok = false, message = "This form isn't published." }); }

    static string Scalar(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString() ?? "",
        JsonValueKind.True => "true",
        JsonValueKind.False or JsonValueKind.Null => "",
        _ => e.GetRawText()
    };
    static string? Prop(JsonElement e, string name) => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    // A successful submission counts as the goal "Form: <name>" on the page it was sent from.
    async Task GoalAsync(FormSubmitResult r, string? page, string? lang)
    {
        if (r.Ok && !r.Dropped && r.FormName != null) await collector.TrackGoalAsync("Form: " + r.FormName, page, lang, Client(http), ct);
    }
})
.RequireRateLimiting("forms")
.RequireCors("forms")
.WithMetadata(new RequestSizeLimitAttribute(64 * 1024));

// ---- Analytics: cookie-free page views and goals (see AnalyticsCollector for the privacy rules)
app.MapPost("/api/analytics/collect", async (HttpContext http, AnalyticsCollector collector, CancellationToken ct) =>
{
    // sendBeacon posts text/plain (no CORS preflight); the body is JSON either way:
    // { "type": "pageview" | "goal", "url": "/about?utm_source=x", "lang": "en", "referrer": "https://…", "name": "Goal name" }
    http.Response.Headers.CacheControl = "no-store";
    if (!collector.Enabled) return Results.StatusCode(202);
    JsonElement b;
    try { b = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body, cancellationToken: ct); }
    catch (JsonException) { return Results.BadRequest(); }
    if (b.ValueKind != JsonValueKind.Object) return Results.BadRequest();
    string? S(string n) => b.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    // A headless front end on its own host names the site (only that site's published pages count, so this can't add junk).
    if (S("site") is { Length: > 0 } siteId) http.Items["keystone:hit-site"] = opts.Sites.ById(siteId) ?? (object)SiteFor(http);
    var origin = Uri.TryCreate(http.Request.Headers.Origin.ToString(), UriKind.Absolute, out var o) ? o.Authority : http.Request.Host.Value;
    await collector.TrackAsync(new AnalyticsHit(S("type") ?? AnalyticsTypes.PageView, S("url"), S("lang"), S("referrer"), S("name"), origin), Client(http), ct);
    return Results.StatusCode(202);
})
.RequireRateLimiting("analytics")
.RequireCors("analytics")
.WithMetadata(new RequestSizeLimitAttribute(4 * 1024));

app.MapGet("/-/analytics.js", (HttpContext http) =>
{
    http.Response.Headers.CacheControl = "public, max-age=3600";
    return Results.Text(SiteRenderer.TrackingScript, "text/javascript; charset=utf-8");
});

// ---- Dictionary: translatable phrases for front ends (key → phrase), with fallback to the site's and global default language.
app.MapGet("/api/dictionary", async ([FromQuery(Name = "lang")] string? requestedLang, string? site, DeliveryCache cache, HttpContext http, CancellationToken ct) =>
{
    var s = site is null ? SiteFor(http) : opts.Sites.ById(site);
    if (s is null) return Results.Problem(detail: $"There is no site called {site}.", statusCode: 404);
    var lang = Language(s, requestedLang);
    var etag = $"\"dict-{cache.Generation}-{s.Id}-{lang}\"";
    http.Response.Headers.CacheControl = cacheControl;
    http.Response.Headers.ETag = etag;
    http.Response.Headers["Surrogate-Key"] = SurrogateKeys.Dictionary;
    http.Response.Headers.AccessControlAllowOrigin = "*";
    if (http.Request.Headers.IfNoneMatch == etag) return Results.StatusCode(304);
    var d = await cache.DictionaryAsync(s, lang, ct);
    return Results.Ok(new { language = d.Language, site = d.Site, phrases = d.Phrases });
});

// ---- Site details for headless front ends: which language prefixes exist and which one URLs without a prefix use.
app.MapGet("/api/site", (string? site, HttpContext http) =>
{
    var s = site is null ? SiteFor(http) : opts.Sites.ById(site);
    if (s is null) return Results.Problem(detail: $"There is no site called {site}.", statusCode: 404);
    http.Response.Headers.CacheControl = "public, max-age=60";
    http.Response.Headers.AccessControlAllowOrigin = "*";
    return Results.Ok(new { id = s.Id, name = s.Name, isDefault = s.IsDefault, url = BaseUrl(http), languages = s.LanguagesIn(opts), defaultLanguage = s.DefaultLanguageIn(opts) });
});

app.MapGet("/healthz", async (IKeystoneStore store, CancellationToken ct) =>
    Results.Ok(new { status = "ok", generation = await store.GetSettingAsync(PublishService.GenerationKey, ct) ?? "0" }));

// ---- A server-rendered reference site built from the same JSON (a JSS / Next.js front end would replace this)
app.MapGet("/{**path}", async (string? path, [FromQuery(Name = "lang")] string? requestedLang, DeliveryCache cache, SiteRenderer renderer,
    PersonalizationEngine engine, HttpContext http, CancellationToken ct) =>
{
    var site = SiteFor(http);
    // A site's other host names (example.com, old domains) send visitors to its main address.
    if (PrimaryHostRedirect(http, site) is { } primary) return primary;
    if (path is not null && path.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) return await MarkdownAsync(path, requestedLang, cache, renderer, http, ct);
    var (lang, route) = SplitLanguage(site, path, requestedLang);
    var found = await cache.FindAsync(site, route, lang, ct);
    http.Response.Headers.ContentSecurityPolicy = "default-src 'self'; img-src 'self' data:; style-src 'unsafe-inline'; form-action 'self'; frame-ancestors 'none'";
    if (found is not { Route: var r, Alias: var alias }) return Results.Content(renderer.NotFound(lang), "text/html; charset=utf-8", statusCode: 404);
    // Aliases: a 301 to the page (Redirect ticked; browsers may keep it an hour), or the page shown here with a canonical link.
    if (alias is { Redirect: true })
    {
        http.Response.Headers.CacheControl = "public, max-age=3600";
        http.Response.Headers["Surrogate-Key"] = $"{SurrogateKeys.Item(alias.ItemId)} {SurrogateKeys.Route(lang, r.Route)}";
        return Results.Redirect(Link(site, lang, r.Route) + http.Request.QueryString.Value, permanent: true);
    }
    var canonical = alias is null ? null : BaseUrl(http) + renderer.Url(lang, route: opts.Sites.ParseKey(r.Route)?.Route);
    if (Personalized(r))
    {
        if (http.Features.Get<IOutputCacheFeature>() is { } oc) oc.Context.AllowCacheStorage = false;
        var node = JsonNode.Parse(r.Json)!;
        await PersonalizeAsync(r, node, http, http.Request.QueryString.Value, http.Request.Headers.Referer.ToString(), ct);
        http.Response.Headers.CacheControl = "private, no-store";
        return Results.Content(renderer.Render(node, lang, null, BaseUrl(http), canonical), "text/html; charset=utf-8");
    }
    http.Response.Headers.CacheControl = cacheControl;
    http.Response.Headers.ETag = r.ETag;
    http.Response.Headers["Surrogate-Key"] = $"{SurrogateKeys.Route(lang, r.Route)} {SurrogateKeys.Item(r.ItemId)}" + (alias is null ? "" : " " + SurrogateKeys.Item(alias.ItemId));
    if (http.Request.Headers.IfNoneMatch == r.ETag) return Results.StatusCode(304);
    return Results.Content(renderer.Render(JsonNode.Parse(r.Json)!, lang, null, BaseUrl(http), canonical), "text/html; charset=utf-8");
}).CacheOutput("pages");

// ---- search by meaning (needs Keystone:Semantic:ApiKey); best passage per page
app.MapGet("/api/search/semantic", async (string? q, [FromQuery(Name = "lang")] string? requestedLang, int? top,
    Keystone.Core.Integrations.SemanticSearch semantic, Keystone.Core.Integrations.SemanticOptions so, DeliveryCache cache, SiteRenderer renderer, HttpContext http, CancellationToken ct) =>
{
    if (!so.Enabled) return Results.Problem(detail: "Semantic search isn't set up on this site.", statusCode: 404);
    q = q?.Trim();
    if (string.IsNullOrEmpty(q) || q.Length > 500) return Results.Problem(detail: "Send a question or phrase of up to 500 characters in q.", statusCode: 400);
    var lang = Language(SiteFor(http), requestedLang);
    http.Response.Headers.AccessControlAllowOrigin = "*";
    http.Response.Headers.CacheControl = "public, max-age=60";
    try
    {
        var hits = await semantic.SearchAsync(q, lang, top ?? 5, cache.Generation, ct);
        var baseUrl = BaseUrl(http);
        var s = SiteFor(http);
        return Results.Ok(new { query = q, language = lang, hits = hits.Where(h => opts.Sites.ParseKey(h.Route)?.Site.Id == s.Id)
            .Select(h => new { Route = opts.Sites.ParseKey(h.Route)!.Value.Route, h.Title, h.Text, h.Score })
            .Select(h => new { h.Route, url = baseUrl + renderer.Url(lang, h.Route), h.Title, h.Text, h.Score }) });
    }
    catch (HttpRequestException) { return Results.Problem(detail: "Search by meaning is unavailable right now.", statusCode: 503); }
}).RequireRateLimiting("semantic");

// ---- for AI tools: llms.txt lists every page with a link to its Markdown
app.MapGet("/llms.txt", async (IKeystoneStore store, DeliveryCache cache, SiteRenderer renderer, IMemoryCache memory, HttpContext http, CancellationToken ct) =>
{
    var baseUrl = BaseUrl(http);
    var site = SiteFor(http);
    var key = $"llms|{cache.Generation}|{site.Id}|{baseUrl}";
    if (!memory.TryGetValue(key, out string? text))
    {
        var sb = new System.Text.StringBuilder();
        var all = await store.GetAllPublishedAsync(null, ct);
        string F(PublishedItem p, string n) => (p.Fields.GetValueOrDefault(n) ?? "").ReplaceLineEndings(" ").Trim();
        string? On(PublishedItem p) => opts.Sites.Resolve(p.Path) is { } r && r.Site.Id == site.Id ? r.Route : null;
        var siteLang = site.DefaultLanguageIn(opts);
        var home = all.FirstOrDefault(p => p.Language == siteLang && On(p) == "/");
        sb.Append("# ").Append(home is null ? site.Name : F(home, "Title") is { Length: > 0 } ht ? $"{site.Name}: {ht}" : site.Name).Append("\n\n");
        if (home is not null && F(home, "MetaDescription") is { Length: > 0 } hd) sb.Append("> ").Append(hd).Append("\n\n");
        sb.Append("Every page is also available as Markdown: add .md to its address (the home page is /index.md). ")
          .Append($"Page data as JSON: {baseUrl}/api/layout/render?item=/about&lang=en. Search: {baseUrl}/api/search?q=words.\n\n");
        foreach (var lang in site.LanguagesIn(opts).OrderBy(l => l == siteLang ? 0 : 1))
        {
            var pages = all.Where(p => p.Language == lang && p.Layout != null && On(p) is not null)
                .OrderBy(p => On(p) == "/" ? "" : p.Path, StringComparer.OrdinalIgnoreCase).ToList();
            if (pages.Count == 0) continue;
            sb.Append(lang == siteLang ? "## Pages\n\n" : $"## Pages in {lang}\n\n");
            foreach (var p in pages)
            {
                var title = F(p, "Title") is { Length: > 0 } t ? t : p.Name;
                var desc = F(p, "MetaDescription");
                sb.Append($"- [{title.Replace("[", "\\[").Replace("]", "\\]")}]({baseUrl}{renderer.MarkdownUrl(lang, On(p))})")
                  .Append(desc.Length > 0 ? ": " + desc : "").Append('\n');
            }
            sb.Append('\n');
        }
        text = sb.ToString();
        memory.Set(key, text, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10) });
    }
    http.Response.Headers.CacheControl = cacheControl;
    return Results.Text(text!, "text/plain; charset=utf-8");
});

// ---- for search engines: robots.txt and sitemap.xml, per site (the request's host). Keystone:Delivery:AllowIndexing=false
// (staging, test) asks every crawler to stay out and adds X-Robots-Tag: noindex to every response.
app.MapGet("/robots.txt", (HttpContext http) =>
{
    http.Response.Headers.CacheControl = cacheControl;
    var text = allowIndexing
        ? $"User-agent: *\nDisallow: /api/\n\nSitemap: {BaseUrl(http)}/sitemap.xml\n"
        : "# Not a public environment (Keystone:Delivery:AllowIndexing is false).\nUser-agent: *\nDisallow: /\n";
    return Results.Text(text, "text/plain; charset=utf-8");
});

app.MapGet("/sitemap.xml", async (IKeystoneStore store, DeliveryCache cache, SiteRenderer renderer, IMemoryCache memory, HttpContext http, CancellationToken ct) =>
{
    if (!allowIndexing) return Results.NotFound();
    var baseUrl = BaseUrl(http);
    var site = SiteFor(http);
    var key = $"sitemap|{cache.Generation}|{site.Id}|{baseUrl}";
    if (!memory.TryGetValue(key, out string? xml))
    {
        // Each language version is its own <url>, listing every language of the page as alternates (hreflang).
        var pages = (await store.GetAllPublishedAsync(null, ct))
            .Where(p => p.Layout != null)
            .Select(p => (Item: p, Where: opts.Sites.Resolve(p.Path)))
            .Where(x => x.Where is { } w && w.Site.Id == site.Id && site.LanguagesIn(opts).Contains(x.Item.Language))
            .GroupBy(x => x.Item.ItemId)
            .OrderBy(g => g.First().Where!.Value.Route == "/" ? "" : g.First().Item.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        static string X(string s) => System.Security.SecurityElement.Escape(s);
        var sb = new System.Text.StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n")
            .Append("<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\" xmlns:xhtml=\"http://www.w3.org/1999/xhtml\">\n");
        var count = 0;
        foreach (var g in pages)
        {
            var versions = g.OrderBy(x => x.Item.Language == site.DefaultLanguageIn(opts) ? 0 : 1).ToList();
            foreach (var (item, where) in versions)
            {
                if (++count > 50_000) break;   // the sitemap limit; a sitemap index would be the next step
                sb.Append("  <url><loc>").Append(X(baseUrl + renderer.Url(item.Language, where!.Value.Route))).Append("</loc>")
                  .Append("<lastmod>").Append(item.PublishedUtc.ToString("yyyy-MM-dd")).Append("</lastmod>");
                if (versions.Count > 1)
                    foreach (var (alt, altWhere) in versions)
                        sb.Append("<xhtml:link rel=\"alternate\" hreflang=\"").Append(X(alt.Language.ToLowerInvariant())).Append("\" href=\"")
                          .Append(X(baseUrl + renderer.Url(alt.Language, altWhere!.Value.Route))).Append("\"/>");
                sb.Append("</url>\n");
            }
        }
        xml = sb.Append("</urlset>\n").ToString();
        memory.Set(key, xml, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10) });
    }
    http.Response.Headers.CacheControl = cacheControl;
    return Results.Text(xml!, "application/xml; charset=utf-8");
});

// ---- development: fill the in-memory search index
var boot = app.Services.GetRequiredService<SearchBootstrapper>();
if (boot.NeedsBootstrap) await boot.RebuildAsync(master: false, web: true);

app.Run();

// Markdown of a published page. Personalized components show their default content, so it's the same for everyone.
async Task<IResult> MarkdownAsync(string path, string? requestedLang, DeliveryCache cache, SiteRenderer renderer, HttpContext http, CancellationToken ct)
{
    var page = path[..^3];
    if (page.Equals("index", StringComparison.OrdinalIgnoreCase)) page = "";
    else if (page.EndsWith("/index", StringComparison.OrdinalIgnoreCase)) page = page[..^6];
    var (lang, route) = SplitLanguage(SiteFor(http), page, requestedLang);
    if (await cache.FindAsync(SiteFor(http), route, lang, ct) is not { Route: var r }) return Results.Text("# Page not found\n", "text/markdown; charset=utf-8", statusCode: 404);
    var etag = "\"md-" + r.ETag.Trim('"') + "\"";
    http.Response.Headers.CacheControl = cacheControl;
    http.Response.Headers.ETag = etag;
    http.Response.Headers["Surrogate-Key"] = $"{SurrogateKeys.Route(lang, r.Route)} {SurrogateKeys.Item(r.ItemId)}";
    http.Response.Headers["X-Robots-Tag"] = "noindex";
    if (http.Request.Headers.IfNoneMatch == etag) return Results.StatusCode(304);
    var baseUrl = BaseUrl(http);
    var md = Keystone.Core.Integrations.Readable.Markdown(JsonNode.Parse(r.Json)!,
        u => u.StartsWith("http://") || u.StartsWith("https://") ? u : baseUrl + renderer.Url(lang, u));
    return Results.Text(md.Markdown, "text/markdown; charset=utf-8");
}

// Absolute links in llms.txt, Markdown and JSON-LD: the site's URL when set (its public address behind a CDN), else this request's.
string BaseUrl(HttpContext http) => SiteFor(http).Origin is { Length: > 0 } b ? b : $"{http.Request.Scheme}://{http.Request.Host}";

// Multi-site: the site a request is for (its host name; hosts no site claims get the default site). Behind a proxy or CDN,
// set up forwarded headers so the original Host arrives here.
SiteInfo SiteFor(HttpContext http) => opts.Sites.ForHost(http.Request.Host.Host) ?? opts.Sites.Default;

// A route key as a link from a page on `here`: the path when it's on the same site, else the other site's address.
string Link(SiteInfo here, string lang, string key)
{
    if (opts.Sites.ParseKey(key) is not { } k) return renderer0.Url(lang, "/");
    var path = renderer0.Url(lang, k.Route, k.Site);
    return k.Site.Id == here.Id || k.Site.Origin.Length == 0 ? path : k.Site.Origin + path;
}

// 301 from a site's secondary host names to the host of its URL (only for hosts listed on the site).
IResult? PrimaryHostRedirect(HttpContext http, SiteInfo site)
{
    var host = http.Request.Host.Host.ToLowerInvariant();
    if (site.Origin.Length == 0 || !site.Hosts.Contains(host) || !Uri.TryCreate(site.Origin, UriKind.Absolute, out var main)) return null;
    if (string.Equals(main.Host, host, StringComparison.OrdinalIgnoreCase)) return null;
    http.Response.Headers.CacheControl = "public, max-age=3600";
    return Results.Redirect(site.Origin + http.Request.Path + http.Request.QueryString, permanent: true);
}

bool Personalized(PublishedRoute r) => personalizedRoutes.GetValue(r, x => new System.Runtime.CompilerServices.StrongBox<bool>(PersonalizationEngine.MayBePersonalized(x.Json))).Value;

// What personalization may know about the visitor. A trusted server-side front end (shared ContextKey) passes the real
// visitor's details in X-Visitor-* headers; anyone else only gets their own connection's, so nobody can look up another
// visitor's history by sending a made-up IP and user agent.
// Picks the variants for this visitor and records which ones they saw (for the variant report).
async Task PersonalizeAsync(PublishedRoute route, JsonNode node, HttpContext http, string? pageQuery, string? referrer, CancellationToken ct)
{
    var (ctx, client) = Visitor(http, pageQuery, referrer);
    var decisions = await personalization.ApplyAsync(node, ctx, ct);
    if (personalizationOptions.Enabled) await collector.TrackExposuresAsync(route, decisions, client, ct);
}

(VisitorContext Ctx, ClientInfo Client) Visitor(HttpContext http, string? pageQuery, string? referrer)
{
    string? H(string name) => http.Request.Headers[name] is { Count: > 0 } v ? v.ToString() : null;
    var key = personalizationOptions.ContextKey;
    var trusted = key.Length > 0 && H("X-Keystone-Context-Key") is { } given
        && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(given), System.Text.Encoding.UTF8.GetBytes(key));
    ClientInfo client;
    if (trusted)
    {
        client = new ClientInfo(H("X-Visitor-IP"), H("X-Visitor-User-Agent") ?? "", H("X-Visitor-DNT") == "1" || H("X-Visitor-GPC") == "1",
            H("X-Visitor-Country") ?? Client(http).Country);
        referrer = H("X-Visitor-Referrer") ?? referrer;
        if (H("X-Visitor-Url") is { } url && Uri.TryCreate(url, UriKind.Absolute, out var u)) pageQuery = u.Query;
    }
    else client = Client(http);
    string? refHost = null;
    if (Uri.TryCreate(referrer, UriKind.Absolute, out var rr) && rr.Host is { Length: > 0 } host)
    {
        host = host.ToLowerInvariant();
        if (host.StartsWith("www.")) host = host[4..];
        var self = http.Request.Host.Host.ToLowerInvariant();
        if (host != self && host != (self.StartsWith("www.") ? self[4..] : self)) refHost = host;
    }
    var country = client.Country is { Length: 2 } c ? c.ToUpperInvariant() : null;
    return (new VisitorContext(UserAgents.Parse(client.UserAgent).Device, country, refHost, PersonalizationEngine.ParseQuery(pageQuery), DateTime.UtcNow,
        token => histories.ForAsync(client, token)), client);
}

ClientInfo Client(HttpContext http) => new(
    http.Connection.RemoteIpAddress?.ToString(),
    http.Request.Headers.UserAgent.ToString(),
    http.Request.Headers["DNT"] == "1" || http.Request.Headers["Sec-GPC"] == "1",
    analyticsOptions.CountryHeader is { Length: > 0 } h ? http.Request.Headers[h].ToString() : null);

// A site's languages: a language it doesn't offer falls back to its default (and as a URL prefix is just part of the path).
string Language(SiteInfo site, string? requested) =>
    site.LanguagesIn(opts).FirstOrDefault(l => string.Equals(l, requested, StringComparison.OrdinalIgnoreCase)) ?? site.DefaultLanguageIn(opts);

(string Lang, string Route) SplitLanguage(SiteInfo site, string? path, string? query)
{
    var parts = (path ?? "").Split('/', 2, StringSplitOptions.RemoveEmptyEntries);
    var prefixed = parts.Length > 0 ? site.LanguagesIn(opts).FirstOrDefault(l => string.Equals(l, parts[0], StringComparison.OrdinalIgnoreCase)) : null;
    return prefixed != null
        ? (prefixed, KeystoneOptions.NormalizeRoute(parts.Length > 1 ? parts[1] : ""))
        : (Language(site, query), KeystoneOptions.NormalizeRoute(path));
}

public partial class Program;
