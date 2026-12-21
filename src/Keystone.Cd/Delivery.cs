using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using Keystone.Core;
using Keystone.Core.Data;
using Keystone.Core.Domain;
using Keystone.Core.Publishing;
using Keystone.Core.Services;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Caching.Memory;

namespace Keystone.Cd;

/// <summary>
/// In-process cache of prebuilt routes, keyed by the publish generation. When a publish bumps the generation,
/// old entries simply stop being used and age out. Misses (including "not found") are cached too.
/// </summary>
public sealed class DeliveryCache(IKeystoneStore store, IMemoryCache cache, TemplateService templates, KeystoneOptions options)
{
    private long _generation = -1;
    public long Generation => Interlocked.Read(ref _generation);
    public void SetGeneration(long g) => Interlocked.Exchange(ref _generation, g);

    private sealed record Entry(PublishedRoute? Route);

    public async Task<PublishedRoute?> GetRouteAsync(string route, string language, CancellationToken ct)
    {
        var key = $"route|{Generation}|{language}|{route}";
        if (cache.TryGetValue(key, out Entry? hit)) return hit!.Route;
        var r = await store.GetRouteAsync(route, language, ct);
        cache.Set(key, new Entry(r), new MemoryCacheEntryOptions { Size = 1, SlidingExpiration = TimeSpan.FromMinutes(30) });
        return r;
    }

    /// <summary>Published aliases, loaded once per publish generation.</summary>
    public async Task<IReadOnlyList<AliasEntry>> AliasesAsync(CancellationToken ct)
    {
        var key = $"aliases|{Generation}";
        if (cache.TryGetValue(key, out IReadOnlyList<AliasEntry>? hit)) return hit!;
        var list = await AliasService.LoadAsync(new WebContentSource(store, templates), options, ct);
        cache.Set(key, list, new MemoryCacheEntryOptions { Size = 1, SlidingExpiration = TimeSpan.FromMinutes(30) });
        return list;
    }

    /// <summary>A site's published dictionary in one language (with fallback), loaded once per publish generation.</summary>
    public async Task<DictionaryPhrases> DictionaryAsync(SiteInfo site, string language, CancellationToken ct)
    {
        var key = $"dictionary|{Generation}|{site.Id}|{language}";
        if (cache.TryGetValue(key, out DictionaryPhrases? hit)) return hit!;
        var phrases = await DictionaryService.LoadAsync(new WebContentSource(store, templates), options, site, language, ct);
        cache.Set(key, phrases, new MemoryCacheEntryOptions { Size = 1, SlidingExpiration = TimeSpan.FromMinutes(30) });
        return phrases;
    }

    /// <summary>
    /// The page for a URL on a site: its own route, or else the page an alias of that site (or an alias's parent path) points at.
    /// </summary>
    public async Task<(PublishedRoute Route, AliasEntry? Alias)?> FindAsync(SiteInfo site, string route, string language, CancellationToken ct)
    {
        if (await GetRouteAsync(site.Key(route), language, ct) is { } own) return (own, null);
        if (AliasService.Resolve(await AliasesAsync(ct), route, site.Id) is not { } m) return null;
        return await GetRouteAsync(site.Key(m.Route), language, ct) is { } target ? (target, m.Alias) : null;
    }

    /// <summary>The default site's page for a URL (analytics and callers that have no request).</summary>
    public Task<(PublishedRoute Route, AliasEntry? Alias)?> FindAsync(string route, string language, CancellationToken ct) =>
        FindAsync(options.Sites.Default, route, language, ct);
}

/// <summary>
/// Watches the publish generation written by CM. Each CD node polls one tiny row, so delivery scales out
/// with no shared cache server. On change it evicts cached HTML and, in development, reloads the memory search index.
/// </summary>
public sealed class GenerationWatcher(IKeystoneStore store, DeliveryCache cache, IOutputCacheStore output, SearchBootstrapper search, SiteService sites,
    IConfiguration config, ILogger<GenerationWatcher> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, config.GetValue("Keystone:Delivery:PollSeconds", 3)));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var g = long.TryParse(await store.GetSettingAsync(PublishService.GenerationKey, stoppingToken), out var v) ? v : 0;
                if (g != cache.Generation)
                {
                    var first = cache.Generation < 0;
                    // Site definitions (host names, homes) come from web, so a publish can add a site or a host name.
                    await sites.RefreshWebAsync(stoppingToken);
                    cache.SetGeneration(g);
                    await output.EvictByTagAsync("pages", stoppingToken);
                    if (!first)
                    {
                        log.LogInformation("Publish generation {Generation}: delivery caches refreshed", g);
                        if (search.NeedsBootstrap) await search.RebuildAsync(master: false, web: true, stoppingToken);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning(ex, "Generation check failed"); }
            await Task.Delay(interval, stoppingToken);
        }
    }
}

/// <summary>Reference HTML renderer for the five sample components. Every value is HTML-encoded.</summary>
public sealed class SiteRenderer(KeystoneOptions options, Keystone.Core.Analytics.AnalyticsOptions analytics, IHttpContextAccessor? http = null)
{
    /// <summary>The site of the request being rendered (by host), for its languages.</summary>
    private SiteInfo Site => http?.HttpContext?.Request.Host.Host is { } h ? options.Sites.ForHost(h) ?? options.Sites.Default : options.Sites.Default;

    private static readonly HtmlEncoder Enc = HtmlEncoder.Default;
    private static string E(string? s) => Enc.Encode(s ?? "");
    private static string V(JsonNode? fields, string name) => fields?[name]?["value"]?.ToString() ?? "";

    /// <summary>A page's path on the request's site: no prefix in the site's default language, /fr-ca/... in others.</summary>
    public string Url(string lang, string? route) => Url(lang, route, Site);

    public string Url(string lang, string? route, SiteInfo site)
    {
        var r = route ?? "/";
        return lang == site.DefaultLanguageIn(options) ? r : "/" + lang.ToLowerInvariant() + (r == "/" ? "" : r);
    }

    private static bool SafeLink(string url) => url.StartsWith('/') && !url.StartsWith("//") || url.StartsWith("https://") || url.StartsWith("http://");

    /// <summary>Markdown URL of a page: /about.md, /index.md for the home page, /fr-ca/about.md in other languages.</summary>
    public string MarkdownUrl(string lang, string? route)
    {
        var u = Url(lang, route);
        return u == "/" ? "/index.md" : u.EndsWith('/') ? u + "index.md" : (route is null or "/" ? u + "/index.md" : u + ".md");
    }

    /// <param name="baseUrl">The site's origin, such as https://www.example.com. When given, the page carries JSON-LD and a link to its Markdown.</param>
    public string Render(JsonNode json, string lang, FormPostState? form = null, string? baseUrl = null, string? canonical = null)
    {
        var route = json["keystone"]!["route"]!;
        var at = new RenderState(json["keystone"]!["context"]!["itemPath"]?.ToString() ?? "/", form);
        var fields = route["fields"];
        var ph = route["placeholders"];
        var sb = new StringBuilder();
        var title = V(fields, "MetaTitle");
        sb.Append($"<!DOCTYPE html><html lang=\"{E(lang)}\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">")
          .Append($"<title>{E(string.IsNullOrWhiteSpace(title) ? V(fields, "Title") : title)}</title><meta name=\"description\" content=\"{E(V(fields, "MetaDescription"))}\">")
          .Append("<style>").Append(Css).Append("</style>")
          .Append(baseUrl is null ? "" : Head(json, lang, baseUrl))
          .Append(canonical is null ? "" : $"<link rel=\"canonical\" href=\"{E(canonical)}\">")
          .Append(analytics.Enabled ? "<script src=\"/-/analytics.js\" defer></script>" : "")
          .Append("</head><body>");
        foreach (var c in (ph?["header"] as JsonArray) ?? []) sb.Append(Component(c!, fields, lang, at));
        sb.Append("<main>");
        foreach (var c in (ph?["main"] as JsonArray) ?? []) sb.Append(Component(c!, fields, lang, at));
        sb.Append("</main><footer><span>© ").Append(DateTime.UtcNow.Year).Append(' ').Append(E(SiteName(json))).Append("</span><span>");
        foreach (var l in Site.LanguagesIn(options))
            sb.Append($"<a href=\"{E(Url(l, json["keystone"]!["context"]!["itemPath"]?.ToString()))}\"{(l == lang ? " aria-current=\"true\"" : "")}>{E(l)}</a> ");
        sb.Append("</span></footer></body></html>");
        return sb.ToString();
    }

    private string Head(JsonNode json, string lang, string baseUrl)
    {
        var route = json["keystone"]!["context"]!["itemPath"]?.ToString() ?? "/";
        var ld = Keystone.Core.Integrations.Readable.StructuredData(json, baseUrl + Url(lang, route), SiteName(json), p => p.StartsWith("http") ? p : baseUrl + p);
        return $"<link rel=\"alternate\" type=\"text/markdown\" href=\"{E(MarkdownUrl(lang, route))}\">" +
               $"<script type=\"application/ld+json\">{Keystone.Core.Integrations.Readable.ScriptJson(ld)}</script>";
    }

    private sealed record RenderState(string PageRoute, FormPostState? Form);

    private string Component(JsonNode c, JsonNode? page, string lang, RenderState at)
    {
        var f = c["fields"];
        switch (c["componentName"]?.ToString())
        {
            case "Navigation":
                var sb = new StringBuilder("<header class=\"nav\"><a class=\"brand\" href=\"").Append(E(Url(lang, "/"))).Append("\">")
                    .Append(E(f?["siteName"]?.ToString())).Append("</a><nav>");
                foreach (var i in (f?["items"] as JsonArray) ?? [])
                    if (i?["isHome"]?.GetValue<bool>() != true)
                        sb.Append($"<a href=\"{E(Url(lang, i?["url"]?.ToString()))}\"{(i?["active"]?.GetValue<bool>() == true ? " aria-current=\"page\"" : "")}>{E(i?["title"]?.ToString())}</a>");
                return sb.Append("</nav></header>").ToString();
            case "Hero":
                if (f is null) return "";
                var img = page?["HeroImage"]?["value"]?["src"]?.ToString();
                if (img != null && options.DeliveryBaseUrl.Length > 0 && img.StartsWith(options.DeliveryBaseUrl.TrimEnd('/'))) img = img[options.DeliveryBaseUrl.TrimEnd('/').Length..];
                var link = V(f, "CtaLink");
                return $"<section class=\"hero\">{(img != null ? $"<img src=\"{E(img)}\" alt=\"\">" : "")}<div><h1>{E(V(f, "Heading"))}</h1><p>{E(V(f, "Subheading"))}</p>" +
                       (V(f, "CtaText") is { Length: > 0 } cta ? $"<a class=\"cta\" href=\"{E(SafeLink(link) ? (link.StartsWith('/') ? Url(lang, link) : link) : "#")}\">{E(cta)}</a>" : "") + "</div></section>";
            case "RichText":
                var body = RichText.ToHtml(V(page, "Body"));   // sanitized again here, so the page never trusts stored HTML
                // Site links in Layout JSON are routes without the language; add it, as navigation links do.
                if (lang != Site.DefaultLanguageIn(options))
                    body = System.Text.RegularExpressions.Regex.Replace(body, "href=\"(/(?!/)[^\"]*)\"",
                        m => $"href=\"{E(Url(lang, System.Net.WebUtility.HtmlDecode(m.Groups[1].Value)))}\"");
                return $"<article class=\"rt\"><h2>{E(V(page, "Title"))}</h2>{body}</article>";
            case "CardList":
                var cards = (f?["cards"] as JsonArray) ?? [];
                if (cards.Count == 0) return "";
                return "<section class=\"cards\">" + string.Join("", cards.Select(k =>
                    $"<a class=\"card\" href=\"{E(Url(lang, k?["url"]?.ToString()))}\"><h3>{E(k?["title"]?.ToString())}</h3><p>{E(k?["description"]?.ToString())}</p></a>")) + "</section>";
            case "Form":
                return f is null ? "" : FormHtml(f, lang, at.PageRoute, at.Form is { } st && st.FormId.ToString() == f["formId"]?.ToString() ? st : null);
            case "ArticleMeta":
                return $"<p class=\"meta\">By {E(V(page, "Author"))}{(V(page, "PublishDate") is { Length: > 0 } d ? " · " + E(d) : "")}</p>";
            case "TextBlock":
                if (f is null) return "";
                return $"<div class=\"tb\">{(V(f, "Heading") is { Length: > 0 } th ? $"<h3>{E(th)}</h3>" : "")}{RichText.ToHtml(V(f, "Text"))}</div>";
            case "Columns":
                // Container: its own placeholders come inside the component. Split and Stack are typed parameters.
                var split = c["params"]?["Split"]?.ToString() is "33-67" or "67-33" ? c["params"]!["Split"]!.ToString() : "50-50";
                var stack = c["params"]?["Stack"] is JsonValue sv && sv.TryGetValue<bool>(out var stacked) ? stacked : true;
                return $"<div class=\"cols s{split}{(stack ? " stack" : "")}\"><div>{Inner(c, "column-left", page, lang, at)}</div><div>{Inner(c, "column-right", page, lang, at)}</div></div>";
            case "Section":
                var theme = c["params"]?["Theme"]?.ToString() is "dark" or "accent" ? c["params"]!["Theme"]!.ToString() : "light";
                var heading = c["params"]?["Heading"]?.ToString();
                return $"<section class=\"sec {theme}\">{(string.IsNullOrWhiteSpace(heading) ? "" : $"<h2>{E(heading)}</h2>")}{Inner(c, "section-content", page, lang, at)}</section>";
            default:
                return $"<!-- no renderer for {E(c["componentName"]?.ToString())} -->";
        }
    }

    /// <summary>The components in a container's own placeholder.</summary>
    private string Inner(JsonNode c, string placeholder, JsonNode? page, string lang, RenderState at) =>
        string.Concat(((c["placeholders"]?[placeholder] as JsonArray) ?? []).Select(x => x is null ? "" : Component(x, page, lang, at)));

    private static string FormHtml(JsonNode f, string lang, string pageRoute, FormPostState? state)
    {
        var id = Guid.Parse(f["formId"]!.ToString());
        var sb = new StringBuilder($"<section class=\"kform\" id=\"form-{id:N}\">");
        if (state is { Ok: true })
            return sb.Append($"<div class=\"fmsg ok\" role=\"status\">{E(state.Message)}</div></section>").ToString();
        if (state is { Ok: false })
            sb.Append($"<div class=\"fmsg err\" role=\"alert\">{E(state.Message)}</div>");
        sb.Append($"<form method=\"post\" action=\"/api/forms/{id:N}/submit\" accept-charset=\"utf-8\"><div class=\"fgrid\">");
        foreach (var field in (f["fields"] as JsonArray) ?? [])
        {
            if (field is null) continue;
            var type = field["type"]?.ToString() ?? "text";
            var name = field["name"]?.ToString() ?? "";
            var label = field["label"]?.ToString() ?? name;
            if (type == "paragraph") { sb.Append($"<p class=\"fpara\">{E(label)}</p>"); continue; }
            var fid = $"f{id:N}-{name}";
            var required = field["required"]?.GetValue<bool>() == true;
            var error = state?.Errors.GetValueOrDefault(name);
            var value = state?.Values.GetValueOrDefault(name) ?? field["defaultValue"]?.ToString() ?? "";
            var attrs = new StringBuilder($" id=\"{fid}\" name=\"{E(name)}\"");
            if (required) attrs.Append(" required");
            if (error != null) attrs.Append($" aria-invalid=\"true\" aria-describedby=\"{fid}-err\"");
            if (field["maxLength"] is { } max && type is not ("number" or "date" or "select" or "radio" or "checkbox" or "checkboxes")) attrs.Append($" maxlength=\"{E(max.ToString())}\"");
            if (field["minLength"] is { } min && type is "text" or "textarea" or "tel" or "email") attrs.Append($" minlength=\"{E(min.ToString())}\"");
            if (field["placeholder"] is { } ph) attrs.Append($" placeholder=\"{E(ph.ToString())}\"");
            if (type == "number") { if (field["min"] is { } lo) attrs.Append($" min=\"{E(lo.ToString())}\""); if (field["max"] is { } hi) attrs.Append($" max=\"{E(hi.ToString())}\""); }
            var star = required ? " <span class=\"req\" aria-hidden=\"true\">*</span>" : "";
            var options = ((field["options"] as JsonArray) ?? []).Select(o => (V: o?["value"]?.ToString() ?? "", L: o?["label"]?.ToString() ?? "")).ToList();

            sb.Append($"<div class=\"ff {(field["width"]?.ToString() == "half" ? "half" : "full")}{(error != null ? " bad" : "")}\">");
            switch (type)
            {
                case "textarea":
                    sb.Append($"<label for=\"{fid}\">{E(label)}{star}</label><textarea rows=\"5\"{attrs}>{E(value)}</textarea>");
                    break;
                case "select":
                    sb.Append($"<label for=\"{fid}\">{E(label)}{star}</label><select{attrs}><option value=\"\">Choose…</option>");
                    foreach (var o in options) sb.Append($"<option value=\"{E(o.V)}\"{(o.V == value ? " selected" : "")}>{E(o.L)}</option>");
                    sb.Append("</select>");
                    break;
                case "radio" or "checkboxes":
                    var chosen = type == "radio" ? [value] : value.Split(", ");
                    sb.Append($"<fieldset{(error != null ? $" aria-describedby=\"{fid}-err\"" : "")}><legend>{E(label)}{star}</legend>");
                    var i = 0;
                    foreach (var o in options)
                        sb.Append($"<label class=\"opt\"><input type=\"{(type == "radio" ? "radio" : "checkbox")}\" name=\"{E(name)}\" value=\"{E(o.V)}\" id=\"{fid}-{i++}\"{(chosen.Contains(o.V) ? " checked" : "")}{(required && type == "radio" ? " required" : "")}> {E(o.L)}</label>");
                    sb.Append("</fieldset>");
                    break;
                case "checkbox":
                    sb.Append($"<label class=\"opt\"><input type=\"checkbox\" value=\"yes\"{attrs}{(value == "yes" ? " checked" : "")}> {E(label)}{star}</label>");
                    break;
                default:
                    var inputType = type is "email" or "tel" or "number" or "date" ? type : "text";
                    var auto = type switch { "email" => " autocomplete=\"email\"", "tel" => " autocomplete=\"tel\"", _ => "" };
                    sb.Append($"<label for=\"{fid}\">{E(label)}{star}</label><input type=\"{inputType}\" value=\"{E(value)}\"{attrs}{auto}>");
                    break;
            }
            if (field["help"] is { } help) sb.Append($"<small class=\"help\">{E(help.ToString())}</small>");
            if (error != null) sb.Append($"<small class=\"ferr\" id=\"{fid}-err\">{E(error)}</small>");
            sb.Append("</div>");
        }
        sb.Append("</div>")
          .Append($"<input type=\"hidden\" name=\"_lang\" value=\"{E(lang)}\"><input type=\"hidden\" name=\"_page\" value=\"{E(pageRoute)}\">")
          .Append($"<div class=\"hp\" aria-hidden=\"true\"><label>Leave this empty <input type=\"text\" name=\"{E(f["honeypot"]?.ToString() ?? "_kfhp")}\" tabindex=\"-1\" autocomplete=\"off\"></label></div>")
          .Append($"<button class=\"cta\" type=\"submit\">{E(f["submitText"]?.ToString() ?? "Submit")}</button></form></section>");
        return sb.ToString();
    }

    private string SiteName(JsonNode json) => json["keystone"]?["context"]?["site"]?["name"]?.ToString() is { Length: > 0 } n ? n : options.SiteName;

    public string NotFound(string lang) =>
        $"<!DOCTYPE html><html lang=\"{E(lang)}\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>Page not found</title><style>{Css}</style></head>" +
        $"<body><main><article class=\"rt\"><h2>Page not found</h2><p>The page may not be published yet.</p><p><a href=\"{E(Url(lang, "/"))}\">Go to the home page</a></p></article></main></body></html>";

    /// <summary>
    /// The reference site's tracker: one page view per load, goals from elements with data-ks-goal="Name" or
    /// keystone.track("Name"). No cookies or storage; nothing is sent when the browser asks not to be tracked.
    /// </summary>
    public const string TrackingScript = """
        (function () {
          var d = document, n = navigator, url = '/api/analytics/collect';
          if (n.doNotTrack === '1' || window.doNotTrack === '1' || n.globalPrivacyControl === true) { window.keystone = { track: function () {} }; return; }
          function send(type, name) {
            var body = JSON.stringify({ type: type, url: location.pathname + location.search, lang: d.documentElement.lang,
              referrer: type === 'pageview' ? (d.referrer || null) : null, name: name || null });
            if (n.sendBeacon && n.sendBeacon(url, new Blob([body], { type: 'text/plain' }))) return;
            fetch(url, { method: 'POST', body: body, keepalive: true, headers: { 'Content-Type': 'text/plain' } }).catch(function () {});
          }
          send('pageview');
          d.addEventListener('click', function (e) {
            var t = e.target && e.target.closest ? e.target.closest('[data-ks-goal]') : null;
            if (t) send('goal', t.getAttribute('data-ks-goal'));
          }, true);
          window.keystone = { track: function (name) { if (name) send('goal', String(name)); } };
        })();
        """;

    private const string Css = """
        :root{color-scheme:light;--red:#e8251a;--ink:#0b0d0e;--steel:#d5dbe0}
        *{box-sizing:border-box}body{margin:0;font:17px/1.6 system-ui,-apple-system,Segoe UI,sans-serif;color:var(--ink);background:#fff}
        .nav{display:flex;flex-wrap:wrap;gap:12px 24px;align-items:center;padding:16px clamp(16px,4vw,48px);border-bottom:1px solid #e3e7ea}
        .brand{font-weight:800;font-size:20px;color:var(--ink);text-decoration:none;margin-right:auto;text-transform:capitalize}
        .nav nav{display:flex;flex-wrap:wrap;gap:20px}.nav a{color:var(--ink)}.nav a[aria-current]{color:var(--red)}
        .cols{display:grid;gap:24px;max-width:1040px;margin:32px auto;padding:0 24px}.cols.s50-50{grid-template-columns:1fr 1fr}.cols.s33-67{grid-template-columns:1fr 2fr}.cols.s67-33{grid-template-columns:2fr 1fr}
        .cols>div>*{margin-left:0;margin-right:0;padding-left:0;padding-right:0;max-width:none}
        @media(max-width:700px){.cols.stack{grid-template-columns:1fr}}
        .sec{padding:40px 0}.sec>h2{max-width:1040px;margin:0 auto 8px;padding:0 24px}.sec.dark{background:var(--ink);color:#fff}.sec.accent{background:#eef3ff}
        .tb{margin:0 0 16px}.tb h3{margin:0 0 8px}
        .hero{position:relative;background:var(--ink);color:#fff;min-height:360px;display:flex;align-items:flex-end;overflow:hidden}
        .hero img{position:absolute;inset:0;width:100%;height:100%;object-fit:cover;opacity:.55}
        .hero div{position:relative;padding:clamp(24px,6vw,72px) clamp(16px,4vw,48px);max-width:820px}
        .hero h1{font-size:clamp(32px,5vw,56px);line-height:1.05;margin:0 0 12px}.hero p{color:#dfe4e8;margin:0 0 16px}
        .cta{display:inline-block;background:var(--red);color:#fff;padding:12px 18px;border-radius:6px;font-weight:600;text-decoration:none}
        .rt{padding:32px clamp(16px,4vw,48px);max-width:780px}.rt h2{font-size:clamp(28px,4vw,40px);line-height:1.1;margin:0 0 12px}
        .cards{display:grid;grid-template-columns:repeat(auto-fill,minmax(230px,1fr));gap:16px;padding:0 clamp(16px,4vw,48px) 40px}
        .card{display:block;border:1px solid #e1e5e8;border-radius:10px;padding:18px;color:var(--ink);text-decoration:none}.card:hover{border-color:var(--red)}
        .card h3{margin:0 0 6px}.card p{margin:0;color:#555}.meta{padding:0 clamp(16px,4vw,48px);color:#555}
        footer{display:flex;flex-wrap:wrap;justify-content:space-between;gap:12px;padding:20px clamp(16px,4vw,48px);background:var(--steel);font-size:14px;margin-top:24px}
        footer a{color:var(--ink);margin-left:8px}footer a[aria-current]{font-weight:700}
        .kform{padding:0 clamp(16px,4vw,48px) 32px;max-width:780px}.fgrid{display:grid;grid-template-columns:1fr 1fr;gap:16px 20px;margin-bottom:20px}
        .ff{grid-column:1/-1;display:flex;flex-direction:column;gap:6px}.ff.half{grid-column:auto}@media(max-width:600px){.ff.half{grid-column:1/-1}}
        .ff label,.ff legend{font-weight:600;font-size:15px}.ff .opt{font-weight:400;display:flex;gap:8px;align-items:flex-start}
        .ff input:not([type=checkbox]):not([type=radio]),.ff select,.ff textarea{font:inherit;padding:10px 12px;border:1px solid #b9c2c9;border-radius:6px;width:100%}
        .ff input:focus,.ff select:focus,.ff textarea:focus{outline:2px solid var(--red);outline-offset:1px}
        .ff fieldset{border:0;padding:0;margin:0;display:flex;flex-direction:column;gap:6px}.ff .help{color:#555}.req{color:var(--red)}
        .ff.bad input,.ff.bad select,.ff.bad textarea{border-color:var(--red)}.ferr{color:#b3140c;font-weight:600}.fpara{grid-column:1/-1;margin:0}
        .fmsg{padding:14px 16px;border-radius:8px;margin:0 0 20px;font-weight:600}.fmsg.ok{background:#e4f4e8;color:#14532d}.fmsg.err{background:#fde7e5;color:#8a1109}
        .hp{position:absolute;left:-10000px;width:1px;height:1px;overflow:hidden}button.cta{border:0;font:inherit;font-weight:600;cursor:pointer}
        """;
}

/// <summary>What the reference site shows on a page after a form post: the thank-you message, or errors with the visitor's values.</summary>
public sealed record FormPostState(Guid FormId, bool Ok, string? Message, IReadOnlyDictionary<string, string> Errors, IReadOnlyDictionary<string, string> Values);
