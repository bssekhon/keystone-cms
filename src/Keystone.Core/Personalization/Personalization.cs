using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Keystone.Core.Analytics;
using Keystone.Core.Data;
using Keystone.Core.Domain;
using Keystone.Core.Services;

namespace Keystone.Core.Personalization;

/// <summary>
/// One personalization rule on a rendering (like a Sitecore personalization rule): when its conditions match, the
/// component shows other content or is hidden. Rules are tried in order; the first match wins, else the default shows.
/// </summary>
public class PersonalizationRule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    /// <summary>"all" (every condition) or "any" (at least one).</summary>
    public string Match { get; set; } = "all";
    public List<RuleCondition> Conditions { get; set; } = [];
    /// <summary>"datasource" (show <see cref="DataSource"/>) or "hide".</summary>
    public string Action { get; set; } = RuleActions.DataSource;
    public Guid? DataSource { get; set; }
}

public class RuleCondition
{
    public string Type { get; set; } = "";
    /// <summary>Depends on the type: "Mobile,Tablet", "CA,US", an item id, "google.com", "name=value", "2026-12-01..2026-12-24", "Sat,Sun", "09:00-17:00".</summary>
    public string Value { get; set; } = "";
    /// <summary>Negates the condition ("is not").</summary>
    public bool Not { get; set; }
}

public static class RuleActions { public const string DataSource = "datasource", Hide = "hide"; }

public static class ConditionTypes
{
    public const string Device = "device", Country = "country", Campaign = "campaign", Referrer = "referrer", Goal = "goal",
        PageVisited = "pageVisited", QueryString = "queryString", DateRange = "dateRange", DayOfWeek = "dayOfWeek", TimeOfDay = "timeOfDay";
    public static readonly string[] All = [Device, Country, Campaign, Referrer, Goal, PageVisited, QueryString, DateRange, DayOfWeek, TimeOfDay];
    /// <summary>Conditions that look at what this (anonymous, per-day) visitor did earlier today.</summary>
    public static readonly string[] History = [Campaign, Goal, PageVisited];
}

public sealed class PersonalizationOptions
{
    public bool Enabled { get; set; } = true;
    /// <summary>Time zone for date, day and time conditions (Windows or IANA id).</summary>
    public string TimeZone { get; set; } = "UTC";
    /// <summary>
    /// Shared secret for a server-side front end (e.g. Next.js) that calls the Layout API on a visitor's behalf. With it in
    /// X-Keystone-Context-Key, CD takes the visitor's IP, user agent, referrer and page URL from X-Visitor-* headers.
    /// Empty: CD only uses the caller's own connection, so nobody can look up another visitor's history.
    /// </summary>
    public string ContextKey { get; set; } = "";
}

/// <summary>Validates rules when a layout is saved.</summary>
public static partial class PersonalizationValidator
{
    public const int MaxRules = 20, MaxConditions = 10;
    public static readonly string[] Devices = ["Desktop", "Mobile", "Tablet"];
    public static readonly string[] Days = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"];
    [GeneratedRegex(@"^[a-z0-9.-]{1,100}$")] private static partial Regex HostRule();
    [GeneratedRegex(@"^[A-Za-z0-9_.\-]{1,60}(=[^&]{0,200})?$")] private static partial Regex QueryRule();
    [GeneratedRegex(@"^([01]\d|2[0-3]):[0-5]\d-([01]\d|2[0-3]):[0-5]\d$")] private static partial Regex TimeRule();

    public static IEnumerable<string> List(string v) => v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static (DateOnly? From, DateOnly? To) DateRange(string v)
    {
        var parts = v.Split("..");
        if (parts.Length != 2) throw KeystoneException.Invalid("A date range looks like 2026-12-01..2026-12-24 (either side may be empty).");
        static DateOnly? D(string s) => s.Trim() is { Length: > 0 } t
            ? DateOnly.TryParseExact(t, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : throw KeystoneException.Invalid($"'{t}' isn't a date (yyyy-MM-dd).")
            : null;
        var (from, to) = (D(parts[0]), D(parts[1]));
        if (from is null && to is null) throw KeystoneException.Invalid("A date range needs a start or an end date.");
        if (from > to) throw KeystoneException.Invalid("The date range ends before it starts.");
        return (from, to);
    }

    /// <summary>Normalizes and checks rules; itemTemplate(id) gives an item's template name, or null if it doesn't exist.</summary>
    public static async Task ValidateAsync(List<PersonalizationRule> rules, string renderingName, string? datasourceTemplate,
        Func<Guid, Task<string?>> itemTemplate, CancellationToken ct = default)
    {
        if (rules.Count > MaxRules) throw KeystoneException.Invalid($"{renderingName}: at most {MaxRules} personalization rules.");
        var n = 0;
        foreach (var rule in rules)
        {
            n++;
            if (rule.Id == Guid.Empty) rule.Id = Guid.NewGuid();
            rule.Name = (rule.Name ?? "").Trim();
            if (rule.Name.Length == 0) rule.Name = $"Rule {n}";
            if (rule.Name.Length > 100) throw KeystoneException.Invalid("Rule names are at most 100 characters.");
            var label = $"{renderingName}, rule \"{rule.Name}\"";
            rule.Match = string.Equals(rule.Match, "any", StringComparison.OrdinalIgnoreCase) ? "any" : "all";
            if (rule.Conditions.Count == 0) throw KeystoneException.Invalid($"{label}: add at least one condition.");
            if (rule.Conditions.Count > MaxConditions) throw KeystoneException.Invalid($"{label}: at most {MaxConditions} conditions.");
            foreach (var c in rule.Conditions) await ConditionAsync(c, label, itemTemplate);

            rule.Action = string.Equals(rule.Action, RuleActions.Hide, StringComparison.OrdinalIgnoreCase) ? RuleActions.Hide : RuleActions.DataSource;
            if (rule.Action == RuleActions.Hide) { rule.DataSource = null; continue; }
            if (datasourceTemplate is null) throw KeystoneException.Invalid($"{label}: {renderingName} has no content to swap; choose Hide instead.");
            if (rule.DataSource is not Guid ds) throw KeystoneException.Invalid($"{label}: pick the content to show.");
            var tpl = await itemTemplate(ds) ?? throw KeystoneException.Invalid($"{label}: the chosen content no longer exists.");
            if (!string.Equals(tpl, datasourceTemplate, StringComparison.OrdinalIgnoreCase))
                throw KeystoneException.Invalid($"{label}: {renderingName} needs content based on the {datasourceTemplate} template.");
        }
    }

    private static async Task ConditionAsync(RuleCondition c, string label, Func<Guid, Task<string?>> itemTemplate)
    {
        c.Type = ConditionTypes.All.FirstOrDefault(t => string.Equals(t, c.Type, StringComparison.OrdinalIgnoreCase))
            ?? throw KeystoneException.Invalid($"{label}: unknown condition '{c.Type}'.");
        var v = (c.Value ?? "").Trim();
        async Task Item(string template, string what)
        {
            if (!Guid.TryParse(v, out var id) || await itemTemplate(id) is not { } t) throw KeystoneException.Invalid($"{label}: pick a {what}.");
            if (template != "*" && !string.Equals(t, template, StringComparison.OrdinalIgnoreCase)) throw KeystoneException.Invalid($"{label}: that isn't a {what}.");
            v = id.ToString();
        }
        switch (c.Type)
        {
            case ConditionTypes.Device:
                var devices = List(v).Select(d => Devices.FirstOrDefault(x => string.Equals(x, d, StringComparison.OrdinalIgnoreCase))
                    ?? throw KeystoneException.Invalid($"{label}: devices are Desktop, Mobile and Tablet.")).Distinct().ToList();
                if (devices.Count == 0) throw KeystoneException.Invalid($"{label}: pick at least one device.");
                v = string.Join(",", devices); break;
            case ConditionTypes.Country:
                var countries = List(v).Select(x => x.ToUpperInvariant()).Distinct().ToList();
                if (countries.Count == 0 || countries.Any(x => x.Length != 2 || !x.All(char.IsAsciiLetter)))
                    throw KeystoneException.Invalid($"{label}: countries are two-letter codes such as CA, US, GB.");
                v = string.Join(",", countries); break;
            case ConditionTypes.Campaign: await Item(MarketingSetup.CampaignTemplate, "campaign"); break;
            case ConditionTypes.Goal: await Item(MarketingSetup.GoalTemplate, "goal"); break;
            case ConditionTypes.PageVisited: await Item("*", "page"); break;
            case ConditionTypes.Referrer:
                var hosts = List(v.ToLowerInvariant()).Select(h => h.StartsWith("www.") ? h[4..] : h).Distinct().ToList();
                if (hosts.Count == 0 || hosts.Any(h => !HostRule().IsMatch(h))) throw KeystoneException.Invalid($"{label}: referrers are site names such as google.com.");
                v = string.Join(",", hosts); break;
            case ConditionTypes.QueryString:
                if (!QueryRule().IsMatch(v)) throw KeystoneException.Invalid($"{label}: a query condition looks like name or name=value.");
                break;
            case ConditionTypes.DateRange: DateRange(v); break;
            case ConditionTypes.DayOfWeek:
                var days = List(v).Select(d => Days.FirstOrDefault(x => string.Equals(x, d.Length >= 3 ? d[..3] : d, StringComparison.OrdinalIgnoreCase))
                    ?? throw KeystoneException.Invalid($"{label}: days are Mon, Tue, Wed, Thu, Fri, Sat, Sun.")).Distinct().ToList();
                if (days.Count == 0) throw KeystoneException.Invalid($"{label}: pick at least one day.");
                v = string.Join(",", Days.Where(days.Contains)); break;
            case ConditionTypes.TimeOfDay:
                if (!TimeRule().IsMatch(v)) throw KeystoneException.Invalid($"{label}: a time range looks like 09:00-17:00.");
                break;
        }
        c.Value = v;
    }
}

/// <summary>
/// Turns rules into the "personalization" block published inside a component. Item references become what CD needs
/// (goal → event names and page ids, campaign → its utm tag), so CD never reads marketing definitions.
/// </summary>
public sealed class PersonalizationCompiler(MarketingDefinitions marketing)
{
    public async Task<JsonArray> ConditionsAsync(IEnumerable<RuleCondition> conditions, CancellationToken ct)
    {
        var list = new JsonArray();
        IReadOnlyList<GoalDefinition>? goals = null;
        IReadOnlyList<CampaignDefinition>? campaigns = null;
        foreach (var c in conditions)
        {
            var o = new JsonObject { ["type"] = c.Type, ["not"] = c.Not };
            switch (c.Type)
            {
                case ConditionTypes.Goal:
                    goals ??= await marketing.GoalsAsync(ct);
                    var g = goals.FirstOrDefault(x => Guid.TryParse(c.Value, out var id) && x.Id == id);
                    o["values"] = Arr(g?.EventNames ?? []);
                    o["pages"] = Arr((g?.PageIds ?? []).Select(p => p.ToString()));
                    break;
                case ConditionTypes.Campaign:
                    campaigns ??= await marketing.CampaignsAsync(ct);
                    var camp = campaigns.FirstOrDefault(x => Guid.TryParse(c.Value, out var id) && x.Id == id);
                    o["values"] = Arr(camp is null ? [] : [camp.Tag]);
                    break;
                case ConditionTypes.PageVisited:
                    o["pages"] = Arr([c.Value]); break;
                default:
                    o["values"] = Arr(c.Type is ConditionTypes.DateRange or ConditionTypes.TimeOfDay or ConditionTypes.QueryString
                        ? [c.Value] : PersonalizationValidator.List(c.Value)); break;
            }
            list.Add(o);
        }
        return list;
    }

    private static JsonArray Arr(IEnumerable<string> values) => new(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());
}

/// <summary>Which variant a personalized component showed: a rule's id, or null for the default.</summary>
public sealed record PersonalizationDecision(Guid RenderingUid, Guid? RuleId)
{
    /// <summary>Stored as the analytics event's Name: "{uid:N}:{ruleId:N}" or "{uid:N}:default".</summary>
    public string EventName => $"{RenderingUid:N}:{(RuleId is Guid r ? r.ToString("N") : "default")}";
    public static PersonalizationDecision? Parse(string? name)
    {
        var parts = (name ?? "").Split(':');
        if (parts.Length != 2 || !Guid.TryParseExact(parts[0], "N", out var uid)) return null;
        return new PersonalizationDecision(uid, Guid.TryParseExact(parts[1], "N", out var rid) ? rid : null);
    }
}

/// <summary>What CD knows about the request (no cookies, nothing stored).</summary>
public sealed record VisitorContext(string Device, string? Country, string? ReferrerHost, IReadOnlyDictionary<string, string> Query, DateTime UtcNow,
    Func<CancellationToken, Task<VisitorHistory>>? History = null)
{
    public static VisitorContext Empty(DateTime utcNow) => new("Desktop", null, null, new Dictionary<string, string>(), utcNow);
}

/// <summary>What this anonymous visitor did earlier today, from analytics (empty for Do Not Track visitors).</summary>
public sealed record VisitorHistory(IReadOnlySet<string> Goals, IReadOnlySet<Guid> Pages, IReadOnlySet<string> Campaigns)
{
    public static readonly VisitorHistory None = new(new HashSet<string>(), new HashSet<Guid>(), new HashSet<string>());
}

/// <summary>Picks each personalized component's variant on CD and removes the rules from the output.</summary>
public sealed class PersonalizationEngine(PersonalizationOptions options)
{
    private readonly TimeZoneInfo _zone = Zone(options.TimeZone);
    private static TimeZoneInfo Zone(string id) { try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch (Exception) { return TimeZoneInfo.Utc; } }

    public const string Key = "personalization";

    /// <summary>Quick test on the stored JSON text before parsing it.</summary>
    public static bool MayBePersonalized(string json) => json.Contains("\"" + Key + "\":", StringComparison.Ordinal);

    /// <summary>
    /// Applies rules in place and returns what was decided for each personalized component (RuleId null = default).
    /// A null context shows every default.
    /// </summary>
    public async Task<IReadOnlyList<PersonalizationDecision>> ApplyAsync(JsonNode root, VisitorContext? ctx, CancellationToken ct = default)
    {
        var decisions = new List<PersonalizationDecision>();
        VisitorHistory? history = null;
        async Task Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonArray arr:
                    for (var i = 0; i < arr.Count; i++)
                    {
                        if (arr[i] is JsonObject comp && comp[Key] is JsonObject p)
                        {
                            comp.Remove(Key);
                            var winner = ctx is null || !options.Enabled ? null : await WinnerAsync(p["variants"] as JsonArray, ctx, h => history = h, () => history, ct);
                            decisions.Add(new PersonalizationDecision(Guid.TryParse((string?)comp["uid"], out var uid) ? uid : Guid.Empty,
                                Guid.TryParse((string?)winner?["id"], out var rid) ? rid : null));
                            if (winner is not null)
                            {
                                if ((string?)winner["action"] == RuleActions.Hide) { arr.RemoveAt(i--); continue; }
                                comp["dataSource"] = winner["dataSource"]?.DeepClone();
                                comp.Remove("fields");
                                if (winner["fields"] is JsonNode f) comp["fields"] = f.DeepClone();
                            }
                        }
                        await Walk(arr[i]);
                    }
                    break;
                case JsonObject obj:
                    foreach (var (_, v) in obj.ToList()) await Walk(v);
                    break;
            }
        }
        await Walk(root);
        return decisions;
    }

    private async Task<JsonObject?> WinnerAsync(JsonArray? variants, VisitorContext ctx, Action<VisitorHistory> keep, Func<VisitorHistory?> cached, CancellationToken ct)
    {
        foreach (var v in variants?.OfType<JsonObject>() ?? [])
        {
            var results = new List<bool>();
            foreach (var c in (v["conditions"] as JsonArray)?.OfType<JsonObject>() ?? [])
                results.Add(await EvaluateAsync(c, ctx, keep, cached, ct));
            if (results.Count > 0 && ((string?)v["match"] == "any" ? results.Any(x => x) : results.All(x => x))) return v;
        }
        return null;
    }

    /// <summary>Evaluates every rule (for the admin's "Try it"): which conditions matched and which rule wins.</summary>
    public async Task<(int? Winner, List<(bool Matched, List<bool> Conditions)> Rules)> ExplainAsync(JsonArray variants, VisitorContext ctx, CancellationToken ct = default)
    {
        VisitorHistory? history = null;
        var rules = new List<(bool, List<bool>)>();
        int? winner = null;
        var i = 0;
        foreach (var v in variants.OfType<JsonObject>())
        {
            var results = new List<bool>();
            foreach (var c in (v["conditions"] as JsonArray)?.OfType<JsonObject>() ?? [])
                results.Add(await EvaluateAsync(c, ctx, h => history = h, () => history, ct));
            var matched = results.Count > 0 && ((string?)v["match"] == "any" ? results.Any(x => x) : results.All(x => x));
            if (matched && winner is null) winner = i;
            rules.Add((matched, results));
            i++;
        }
        return (winner, rules);
    }

    private async Task<bool> EvaluateAsync(JsonObject c, VisitorContext ctx, Action<VisitorHistory> keep, Func<VisitorHistory?> cached, CancellationToken ct)
    {
        var values = (c["values"] as JsonArray)?.Select(x => (string?)x ?? "").ToList() ?? [];
        var pages = (c["pages"] as JsonArray)?.Select(x => Guid.TryParse((string?)x, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToList() ?? [];
        async Task<VisitorHistory> History()
        {
            if (cached() is { } h) return h;
            var loaded = ctx.History is null ? VisitorHistory.None : await ctx.History(ct);
            keep(loaded);
            return loaded;
        }
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(ctx.UtcNow, DateTimeKind.Utc), _zone);
        bool result = (string?)c["type"] switch
        {
            ConditionTypes.Device => values.Contains(ctx.Device, StringComparer.OrdinalIgnoreCase),
            ConditionTypes.Country => ctx.Country is { } cc && values.Contains(cc, StringComparer.OrdinalIgnoreCase),
            ConditionTypes.Referrer => ctx.ReferrerHost is { } r && values.Any(v => r == v || r.EndsWith("." + v, StringComparison.Ordinal)),
            ConditionTypes.QueryString => values.FirstOrDefault() is { } q && QueryMatches(q, ctx.Query),
            ConditionTypes.DateRange => values.FirstOrDefault() is { } d && InRange(d, DateOnly.FromDateTime(local)),
            ConditionTypes.DayOfWeek => values.Contains(PersonalizationValidator.Days[((int)local.DayOfWeek + 6) % 7]),
            ConditionTypes.TimeOfDay => values.FirstOrDefault() is { } t && InTime(t, TimeOnly.FromDateTime(local)),
            ConditionTypes.Campaign => values.Count > 0 && (ctx.Query.TryGetValue("utm_campaign", out var tag) && values.Contains(tag.ToLowerInvariant())
                || (await History()).Campaigns.Overlaps(values)),
            ConditionTypes.Goal => (values.Count > 0 || pages.Count > 0) && await GoalAsync(values, pages, History),
            ConditionTypes.PageVisited => pages.Count > 0 && (await History()).Pages.Overlaps(pages),
            _ => false
        };
        return (bool?)c["not"] == true ? !result : result;
    }

    private static async Task<bool> GoalAsync(List<string> names, List<Guid> pages, Func<Task<VisitorHistory>> history)
    {
        var h = await history();
        return h.Goals.Overlaps(names) || h.Pages.Overlaps(pages);
    }

    private static bool QueryMatches(string q, IReadOnlyDictionary<string, string> query)
    {
        var eq = q.IndexOf('=');
        if (eq < 0) return query.ContainsKey(q);
        return query.TryGetValue(q[..eq], out var v) && string.Equals(v, q[(eq + 1)..], StringComparison.OrdinalIgnoreCase);
    }

    private static bool InRange(string range, DateOnly day)
    {
        try { var (from, to) = PersonalizationValidator.DateRange(range); return (from is null || day >= from) && (to is null || day <= to); }
        catch (KeystoneException) { return false; }
    }

    private static bool InTime(string range, TimeOnly now)
    {
        var parts = range.Split('-');
        if (parts.Length != 2 || !TimeOnly.TryParse(parts[0], CultureInfo.InvariantCulture, out var a) || !TimeOnly.TryParse(parts[1], CultureInfo.InvariantCulture, out var b)) return false;
        return a <= b ? now >= a && now < b : now >= a || now < b; // 22:00-06:00 spans midnight
    }

    /// <summary>Parses a query string the way the analytics collector does (first value wins, case-insensitive names).</summary>
    public static Dictionary<string, string> ParseQuery(string? query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in (query ?? "").TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Take(50))
        {
            var eq = pair.IndexOf('=');
            var name = Uri.UnescapeDataString((eq < 0 ? pair : pair[..eq]).Replace('+', ' '));
            var value = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
            if (name.Length > 0 && name.Length <= 60 && value.Length <= 200) result.TryAdd(name, value);
        }
        return result;
    }
}

/// <summary>Looks up today's events for the visitor's anonymous daily ID. Cached briefly so a burst of requests costs one query.</summary>
public sealed class VisitorHistoryService(IKeystoneStore store, AnalyticsCollector collector, TimeProvider clock)
{
    private readonly ConcurrentDictionary<string, (VisitorHistory History, DateTime Until)> _cache = new();

    public async Task<VisitorHistory> ForAsync(ClientInfo client, CancellationToken ct = default)
    {
        var visitor = await collector.VisitorIdAsync(client, ct);
        if (visitor is null) return VisitorHistory.None;
        var now = clock.GetUtcNow().UtcDateTime;
        if (_cache.TryGetValue(visitor, out var hit) && hit.Until > now) return hit.History;
        var today = now.Date;
        var rows = await store.QueryAnalyticsAsync(q => q.Where(e => e.Day == today && e.Visitor == visitor)
            .OrderByDescending(e => e.Utc).Take(1000).Select(e => new { e.Type, e.Name, e.ItemId, e.UtmCampaign }).ToList(), ct);
        var history = new VisitorHistory(
            rows.Where(r => r.Type == AnalyticsTypes.Goal && r.Name != null).Select(r => r.Name!).ToHashSet(StringComparer.Ordinal),
            rows.Where(r => r.Type == AnalyticsTypes.PageView && r.ItemId != null).Select(r => r.ItemId!.Value).ToHashSet(),
            rows.Where(r => r.UtmCampaign != null).Select(r => r.UtmCampaign!.ToLowerInvariant()).ToHashSet());
        if (_cache.Count > 50_000) _cache.Clear();
        _cache[visitor] = (history, now.AddSeconds(5));
        return history;
    }
}
