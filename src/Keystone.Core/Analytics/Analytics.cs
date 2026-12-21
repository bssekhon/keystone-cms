using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Keystone.Core.Data;
using Keystone.Core.Domain;
using Keystone.Core.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Keystone.Core.Analytics;

/// <summary>
/// One tracked event. No cookies and no IP addresses: <see cref="Visitor"/> is a hash of IP + user agent with a salt that
/// changes every day and is then deleted, so a visitor can't be followed across days or traced back to an address.
/// </summary>
public sealed class AnalyticsEvent
{
    public long Id { get; set; }
    public DateTime Utc { get; set; }
    /// <summary>UTC date (time part zero): reports group by it.</summary>
    public DateTime Day { get; set; }
    /// <summary><see cref="AnalyticsTypes"/>.</summary>
    public string Type { get; set; } = AnalyticsTypes.PageView;
    /// <summary>Goal name, e.g. "Form: Contact" or a custom goal. Null for page views.</summary>
    public string? Name { get; set; }
    public string Route { get; set; } = "/";
    public Guid? ItemId { get; set; }
    public string Language { get; set; } = "en";
    public string Visitor { get; set; } = "";
    /// <summary>Referring site's host only (no path or query), null for direct and internal traffic.</summary>
    public string? Referrer { get; set; }
    public string? UtmSource { get; set; }
    public string? UtmMedium { get; set; }
    public string? UtmCampaign { get; set; }
    public string Device { get; set; } = "Desktop";
    public string Browser { get; set; } = "Other";
    public string Os { get; set; } = "Other";
    public string? Country { get; set; }
}

public static class AnalyticsTypes
{
    public const string PageView = "pageview", Goal = "goal";
    /// <summary>A personalized component was shown; Name says which rendering and variant (see PersonalizationDecision).</summary>
    public const string Personalization = "personalization";
}

/// <summary>Settings under Keystone:Analytics.</summary>
public sealed class AnalyticsOptions
{
    public bool Enabled { get; set; } = true;
    /// <summary>Skip visitors who send DNT: 1 or Sec-GPC: 1.</summary>
    public bool RespectDoNotTrack { get; set; } = true;
    /// <summary>Events older than this are deleted (13 months by default).</summary>
    public int RetentionDays { get; set; } = 395;
    /// <summary>A header your CDN sets with the visitor's country code, e.g. CF-IPCountry (Cloudflare) or CloudFront-Viewer-Country.</summary>
    public string? CountryHeader { get; set; }
    /// <summary>Tracking calls accepted per client IP per minute (CD).</summary>
    public int EventsPerMinute { get; set; } = 120;
    /// <summary>Origins of headless front ends allowed to call the collect endpoint from the browser.</summary>
    public string[] AllowedOrigins { get; set; } = [];
}

/// <summary>What the CD endpoint knows about the request. The IP is only used for the visitor hash and is never stored.</summary>
public sealed record ClientInfo(string? Ip, string? UserAgent, bool DoNotTrack, string? Country);

/// <summary>A tracking call: a page view (url is the page's path and query) or a goal.</summary>
public sealed record AnalyticsHit(string Type, string? Url, string? Language, string? Referrer, string? Name, string? Host);

public static class UserAgents
{
    private static readonly string[] BotMarkers =
        ["bot", "crawl", "spider", "slurp", "headless", "lighthouse", "pingdom", "uptime", "monitor", "curl/", "wget/", "python-", "java/",
         "go-http-client", "okhttp", "axios/", "node-fetch", "postman", "facebookexternalhit", "preview", "scrapy", "httpclient"];

    public static bool IsBot(string? ua) =>
        string.IsNullOrWhiteSpace(ua) || ua.Length < 20 || BotMarkers.Any(m => ua.Contains(m, StringComparison.OrdinalIgnoreCase));

    public static (string Device, string Browser, string Os) Parse(string? ua)
    {
        ua ??= "";
        bool Has(string s) => ua.Contains(s, StringComparison.OrdinalIgnoreCase);
        var device = Has("iPad") || Has("Tablet") || (Has("Android") && !Has("Mobile")) ? "Tablet"
                   : Has("Mobi") || Has("iPhone") || Has("Android") ? "Mobile" : "Desktop";
        var browser = Has("Edg/") || Has("EdgA/") || Has("EdgiOS/") ? "Edge"
                    : Has("OPR/") || Has("Opera") ? "Opera"
                    : Has("SamsungBrowser") ? "Samsung Internet"
                    : Has("Firefox/") || Has("FxiOS/") ? "Firefox"
                    : Has("Chrome/") || Has("CriOS/") ? "Chrome"
                    : Has("Safari/") ? "Safari" : "Other";
        var os = Has("Windows") ? "Windows"
               : Has("iPhone") || Has("iPad") || Has("iPod") ? "iOS"
               : Has("Mac OS X") || Has("Macintosh") ? "macOS"
               : Has("Android") ? "Android"
               : Has("CrOS") ? "ChromeOS"
               : Has("Linux") ? "Linux" : "Other";
        return (device, browser, os);
    }
}

/// <summary>Buffers events in memory so tracking never waits on the database; <see cref="AnalyticsWriter"/> saves them in batches.</summary>
public sealed class AnalyticsQueue
{
    private readonly Channel<AnalyticsEvent> _channel = Channel.CreateBounded<AnalyticsEvent>(new BoundedChannelOptions(50_000)
    {
        FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true
    });
    public bool Enqueue(AnalyticsEvent e) => _channel.Writer.TryWrite(e);
    public ChannelReader<AnalyticsEvent> Reader => _channel.Reader;
}

/// <summary>Turns tracking calls into events: applies privacy rules, filters bots and unknown pages, and hashes the visitor.</summary>
public sealed class AnalyticsCollector(IKeystoneStore store, AnalyticsOptions analytics, KeystoneOptions options, AnalyticsQueue queue, TimeProvider clock)
{
    public const string SaltPrefix = "analytics:salt:";
    private readonly ConcurrentDictionary<string, (Guid? ItemId, string Route, DateTime Until)> _routes = new();

    /// <summary>Set by delivery so a visit through an alias counts for the page it shows (and under that page's route).</summary>
    public Func<string, string, CancellationToken, Task<PublishedRoute?>>? FindRoute { get; set; }
    private (string Day, byte[] Salt, DateTime CheckedUtc)? _salt;
    private readonly SemaphoreSlim _saltGate = new(1, 1);

    public bool Enabled => analytics.Enabled;

    /// <summary>Records a page view. Returns false when the hit was ignored (disabled, opted out, bot, or not a published page).</summary>
    public async Task<bool> TrackAsync(AnalyticsHit hit, ClientInfo client, CancellationToken ct = default)
    {
        if (!analytics.Enabled || (analytics.RespectDoNotTrack && client.DoNotTrack) || UserAgents.IsBot(client.UserAgent)) return false;
        var isGoal = string.Equals(hit.Type, AnalyticsTypes.Goal, StringComparison.OrdinalIgnoreCase);
        if (!isGoal && !string.Equals(hit.Type, AnalyticsTypes.PageView, StringComparison.OrdinalIgnoreCase)) return false;
        var name = isGoal ? Clip(hit.Name?.Trim(), 100) : null;
        if (isGoal && string.IsNullOrEmpty(name)) return false;

        // The url is the page's own path and query; the language comes from a /fr-ca/ style prefix or the hit.
        var raw = hit.Url ?? "/";
        if (Uri.TryCreate(raw, UriKind.Absolute, out var abs)) raw = abs.PathAndQuery;
        var q = raw.IndexOf('?');
        var path = q >= 0 ? raw[..q] : raw;
        var query = q >= 0 ? raw[(q + 1)..] : "";
        var parts = path.Split('/', 2, StringSplitOptions.RemoveEmptyEntries);
        var prefixed = parts.Length > 0 ? options.Languages.FirstOrDefault(l => string.Equals(l, parts[0], StringComparison.OrdinalIgnoreCase)) : null;
        var lang = prefixed ?? options.Languages.FirstOrDefault(l => string.Equals(l, hit.Language, StringComparison.OrdinalIgnoreCase)) ?? options.DefaultLanguage;
        var route = KeystoneOptions.NormalizeRoute(prefixed != null ? (parts.Length > 1 ? parts[1] : "") : path);

        // Only published pages count, so junk URLs can't fill the reports.
        (var itemId, route) = await ItemForRouteAsync(route, lang, ct);
        if (itemId is null) return false;

        var now = clock.GetUtcNow().UtcDateTime;
        var (device, browser, os) = UserAgents.Parse(client.UserAgent);
        var utm = ParseQuery(query);
        queue.Enqueue(new AnalyticsEvent
        {
            Utc = now, Day = now.Date, Type = isGoal ? AnalyticsTypes.Goal : AnalyticsTypes.PageView, Name = name,
            Route = route, ItemId = itemId, Language = lang,
            Visitor = await VisitorAsync(client, now, ct),
            Referrer = isGoal ? null : ReferrerHost(hit.Referrer, hit.Host),
            UtmSource = Clip(utm.GetValueOrDefault("utm_source"), 100), UtmMedium = Clip(utm.GetValueOrDefault("utm_medium"), 100),
            UtmCampaign = Clip(utm.GetValueOrDefault("utm_campaign"), 100),
            Device = device, Browser = browser, Os = os,
            Country = client.Country is { Length: 2 } c && char.IsLetter(c[0]) && char.IsLetter(c[1]) ? c.ToUpperInvariant() : null,
        });
        return true;
    }

    /// <summary>
    /// Records which variant each personalized component showed (CD decides, so CD records it). Same privacy rules as
    /// page views: nothing for DNT/GPC visitors or bots.
    /// </summary>
    public async Task<bool> TrackExposuresAsync(PublishedRoute route, IReadOnlyList<Keystone.Core.Personalization.PersonalizationDecision> decisions, ClientInfo client, CancellationToken ct = default)
    {
        if (decisions.Count == 0 || !analytics.Enabled || (analytics.RespectDoNotTrack && client.DoNotTrack) || UserAgents.IsBot(client.UserAgent)) return false;
        var now = clock.GetUtcNow().UtcDateTime;
        var visitor = await VisitorAsync(client, now, ct);
        var (device, browser, os) = UserAgents.Parse(client.UserAgent);
        foreach (var d in decisions.DistinctBy(d => d.RenderingUid))
            queue.Enqueue(new AnalyticsEvent
            {
                Utc = now, Day = now.Date, Type = AnalyticsTypes.Personalization, Name = d.EventName, Route = route.Route, ItemId = route.ItemId,
                Language = route.Language, Visitor = visitor, Device = device, Browser = browser, Os = os,
                Country = client.Country is { Length: 2 } c && char.IsLetter(c[0]) && char.IsLetter(c[1]) ? c.ToUpperInvariant() : null,
            });
        return true;
    }

    /// <summary>Records a goal that the server itself saw happen (a form submission).</summary>
    public Task<bool> TrackGoalAsync(string name, string? pageRoute, string? language, ClientInfo client, CancellationToken ct = default) =>
        TrackAsync(new AnalyticsHit(AnalyticsTypes.Goal, pageRoute ?? "/", language, null, name, null), client, ct);

    private async Task<(Guid? ItemId, string Route)> ItemForRouteAsync(string route, string lang, CancellationToken ct)
    {
        var key = lang + "|" + route;
        var now = DateTime.UtcNow;
        if (_routes.TryGetValue(key, out var hit) && hit.Until > now) return (hit.ItemId, hit.Route);
        var r = FindRoute is { } find ? await find(route, lang, ct) : await store.GetRouteAsync(route, lang, ct);
        if (_routes.Count > 10_000) _routes.Clear();
        _routes[key] = (r?.ItemId, r?.Route ?? route, now.AddMinutes(1));
        return (r?.ItemId, r?.Route ?? route);
    }

    /// <summary>The visitor's anonymous ID for today, or null when they opted out (DNT/GPC), analytics is off, or it's a bot.</summary>
    public async Task<string?> VisitorIdAsync(ClientInfo client, CancellationToken ct = default)
    {
        if (!analytics.Enabled || (analytics.RespectDoNotTrack && client.DoNotTrack) || UserAgents.IsBot(client.UserAgent)) return null;
        return await VisitorAsync(client, clock.GetUtcNow().UtcDateTime, ct);
    }

    private async Task<string> VisitorAsync(ClientInfo client, DateTime now, CancellationToken ct)
    {
        var salt = await SaltAsync(now, ct);
        var data = Encoding.UTF8.GetBytes((client.Ip ?? "") + "|" + (client.UserAgent ?? ""));
        var hash = HMACSHA256.HashData(salt, data);
        return Convert.ToBase64String(hash, 0, 16).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>
    /// One random salt per UTC day, shared by every CD node through a setting and deleted after two days by
    /// <see cref="AnalyticsWriter"/>. Re-read every few minutes so nodes converge if two created one at once.
    /// </summary>
    private async Task<byte[]> SaltAsync(DateTime now, CancellationToken ct)
    {
        var day = now.ToString("yyyy-MM-dd");
        if (_salt is { } s && s.Day == day && now - s.CheckedUtc < TimeSpan.FromMinutes(5)) return s.Salt;
        await _saltGate.WaitAsync(ct);
        try
        {
            var stored = await store.GetSettingAsync(SaltPrefix + day, ct);
            if (stored is null)
            {
                // Another CD node may create it at the same moment; whichever lands is read back and used by all.
                try { await store.SetSettingAsync(SaltPrefix + day, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), ct); }
                catch (Exception) when (!ct.IsCancellationRequested) { }
                stored = await store.GetSettingAsync(SaltPrefix + day, ct);
            }
            var salt = Convert.FromBase64String(stored!);
            _salt = (day, salt, now);
            return salt;
        }
        finally { _saltGate.Release(); }
    }

    private static string? ReferrerHost(string? referrer, string? ownHost)
    {
        if (!Uri.TryCreate(referrer, UriKind.Absolute, out var u) || (u.Scheme != "http" && u.Scheme != "https")) return null;
        var host = u.Host.ToLowerInvariant();
        if (host.StartsWith("www.")) host = host[4..];
        var own = (ownHost ?? "").Split(':')[0].ToLowerInvariant();
        if (own.StartsWith("www.")) own = own[4..];
        return host.Length == 0 || host == own ? null : Clip(host, 100);
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var i = pair.IndexOf('=');
            if (i <= 0) continue;
            try { d.TryAdd(Uri.UnescapeDataString(pair[..i].Replace('+', ' ')), Uri.UnescapeDataString(pair[(i + 1)..].Replace('+', ' ')).Trim()); }
            catch (UriFormatException) { }
        }
        return d;
    }

    private static string? Clip(string? s, int max) => string.IsNullOrWhiteSpace(s) ? null : s.Length <= max ? s : s[..max];
}

/// <summary>CD background job: saves queued events in batches, deletes events past retention and old daily salts.</summary>
public sealed class AnalyticsWriter(AnalyticsQueue queue, IKeystoneStore store, AnalyticsOptions analytics, TimeProvider clock, ILogger<AnalyticsWriter> log) : BackgroundService
{
    private DateTime _lastPurge = DateTime.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var batch = new List<AnalyticsEvent>();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                wait.CancelAfter(TimeSpan.FromSeconds(2));
                try { await queue.Reader.WaitToReadAsync(wait.Token); } catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { }
                await FlushAsync(batch, stoppingToken);
                if (clock.GetUtcNow().UtcDateTime - _lastPurge > TimeSpan.FromHours(6)) await PurgeAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogWarning(ex, "Saving analytics events failed; retrying."); await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
        }
        await FlushAsync(batch, CancellationToken.None);
    }

    /// <summary>Saves everything queued, 1000 at a time. Public so tests can drain the queue.</summary>
    public async Task FlushAsync(List<AnalyticsEvent>? batch = null, CancellationToken ct = default)
    {
        batch ??= [];
        while (true)
        {
            while (batch.Count < 1000 && queue.Reader.TryRead(out var e)) batch.Add(e);
            if (batch.Count == 0) return;
            await store.SaveAnalyticsEventsAsync(batch, ct);
            batch.Clear();
        }
    }

    public async Task PurgeAsync(CancellationToken ct = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        _lastPurge = now;
        var removed = await store.DeleteAnalyticsBeforeAsync(now.Date.AddDays(-Math.Max(1, analytics.RetentionDays)), ct);
        if (removed > 0) log.LogInformation("Deleted {Count} analytics events past retention.", removed);
        // Old salts go, so past visitor hashes can never be recomputed.
        for (var d = 2; d <= 9; d++) await store.DeleteSettingAsync(AnalyticsCollector.SaltPrefix + now.Date.AddDays(-d).ToString("yyyy-MM-dd"), ct);
    }
}
