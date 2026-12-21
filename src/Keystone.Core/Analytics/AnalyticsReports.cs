using Keystone.Core.Data;
using Keystone.Core.Services;
using Keystone.Core.Domain;

namespace Keystone.Core.Analytics;

public sealed record AnalyticsTotals(int Visitors, int PageViews, int Goals, int Converted)
{
    public double ViewsPerVisitor => Visitors == 0 ? 0 : Math.Round((double)PageViews / Visitors, 2);
    /// <summary>Share of visitors who completed at least one goal, in percent.</summary>
    public double ConversionRate => Visitors == 0 ? 0 : Math.Round(100.0 * Converted / Visitors, 1);
}
public sealed record DayPoint(DateOnly Day, int Visitors, int PageViews, int Goals);
public sealed record Breakdown(string Key, int Visitors, int Count, Guid? ItemId = null);
/// <summary>One row of the All pages report. Published is false for pages that had visits but are no longer live.</summary>
public sealed record PageStats(Guid? ItemId, string Name, string Route, string? Path, IReadOnlyList<string> Languages, bool Published,
    int Visitors, int PageViews, int PreviousPageViews, int Goals, int Converted)
{
    public double ConversionRate => Visitors == 0 ? 0 : Math.Round(100.0 * Converted / Visitors, 1);
}
public sealed record PagesReport(DateOnly From, DateOnly To, IReadOnlyList<PageStats> Pages);

public sealed record GoalStats(Guid Id, string Name, string? Description, bool Active, int Points, string Triggers,
    int Completions, int Converted, double ConversionRate, int Value);
/// <summary>Goal events recorded with a name no goal definition covers (e.g. a new data-ks-goal on the site).</summary>
public sealed record UndefinedGoal(string Name, int Completions);
public sealed record GoalsReport(DateOnly From, DateOnly To, int Visitors, int Completions, int Converted, double ConversionRate, int Value,
    IReadOnlyList<GoalStats> Goals, IReadOnlyList<UndefinedGoal> Undefined);

public sealed record CampaignStats(Guid Id, string Name, string? Description, string Tag, string? Channel, DateOnly? Start, DateOnly? End, string Status,
    int Visitors, int PageViews, int GoalCompletions, int Converted, double ConversionRate, int Value);
/// <summary>utm_campaign values seen in traffic that no campaign definition matches.</summary>
public sealed record UntrackedCampaign(string Tag, int Visitors, int PageViews);
public sealed record CampaignsReport(DateOnly From, DateOnly To, IReadOnlyList<CampaignStats> Campaigns, IReadOnlyList<UntrackedCampaign> Untracked);

/// <summary>One variant of a personalized rendering: a rule (or the default) and how its visitors converted.</summary>
public sealed record VariantStats(Guid? RuleId, string Name, string Action, bool Current, int Visitors, int Views, int Converted, double ConversionRate,
    double? ChangeVsDefault, bool FewVisitors);
public sealed record PersonalizedRenderingStats(Guid ItemId, string Page, string? Route, Guid RenderingUid, string Rendering, bool Current,
    IReadOnlyList<VariantStats> Variants);
public sealed record PersonalizationReport(DateOnly From, DateOnly To, string Goal, IReadOnlyList<PersonalizedRenderingStats> Renderings);

public sealed record AnalyticsReport(
    DateOnly From, DateOnly To, string? Route, AnalyticsTotals Totals, AnalyticsTotals Previous, IReadOnlyList<DayPoint> Series,
    IReadOnlyList<Breakdown> Pages, IReadOnlyList<Breakdown> Referrers, IReadOnlyList<Breakdown> Campaigns, IReadOnlyList<Breakdown> Goals,
    IReadOnlyList<Breakdown> Devices, IReadOnlyList<Breakdown> Browsers, IReadOnlyList<Breakdown> OperatingSystems,
    IReadOnlyList<Breakdown> Languages, IReadOnlyList<Breakdown> Countries);

/// <summary>
/// Reports over tracked events. Every query is plain LINQ, so SQL Server runs it as GROUP BY / COUNT(DISTINCT) and the file store in memory.
/// Visitors are counted per day (the hash changes daily), so the visitor total for a range is the sum of daily visitors.
/// </summary>
public sealed class AnalyticsReportService(IKeystoneStore store, ItemTree tree, KeystoneOptions options, MarketingDefinitions marketing, TemplateService templates)
{
    public const int MaxDays = 400;

    private static (DateTime Start, DateTime End) Span(ref DateOnly from, ref DateOnly to)
    {
        if (to < from) (from, to) = (to, from);
        if (to.DayNumber - from.DayNumber >= MaxDays) throw KeystoneException.Invalid($"Pick a range of at most {MaxDays} days.");
        return (from.ToDateTime(TimeOnly.MinValue), to.AddDays(1).ToDateTime(TimeOnly.MinValue));
    }

    /// <summary>The site a report is limited to (null = all sites). Unknown ids are a 404.</summary>
    private SiteInfo? SiteOf(string? site) =>
        string.IsNullOrWhiteSpace(site) ? null : options.Sites.ById(site) ?? throw KeystoneException.NotFound($"The site {site}");

    /// <summary>Events on one site: route keys are "/about" on the default site and "globex:/about" on others.</summary>
    private static IQueryable<AnalyticsEvent> OnSite(IQueryable<AnalyticsEvent> q, SiteInfo? site)
    {
        if (site is null) return q;
        if (site.IsDefault) return q.Where(e => e.Route.StartsWith("/"));
        var prefix = site.Id + ":";
        return q.Where(e => e.Route.StartsWith(prefix));
    }

    /// <summary>Events that complete a goal: its goal events (custom name or form) plus views of its pages.</summary>
    private static IQueryable<AnalyticsEvent> Matching(IQueryable<AnalyticsEvent> q, GoalDefinition g)
    {
        var names = g.EventNames.ToList();
        var pages = g.PageIds.Select(p => (Guid?)p).ToList();
        return q.Where(e => (e.Type == AnalyticsTypes.Goal && names.Contains(e.Name!)) || (e.Type == AnalyticsTypes.PageView && pages.Contains(e.ItemId)));
    }

    private static string Triggers(GoalDefinition g) => string.Join(" · ", new[]
    {
        g.EventName is { Length: > 0 } e ? $"Event \"{e}\"" : null,
        g.FormNames.Count > 0 ? "Form " + string.Join(", ", g.FormNames) : null,
        g.PageIds.Count > 0 ? (g.PageIds.Count == 1 ? "1 page visited" : $"{g.PageIds.Count} pages visited") : null,
    }.Where(x => x != null)) is { Length: > 0 } t ? t : "No triggers yet";

    /// <summary>Each goal definition's completions, converted visitors and engagement value (completions × points).</summary>
    public async Task<GoalsReport> GoalsAsync(DateOnly from, DateOnly to, CancellationToken ct = default) => await GoalsAsync(from, to, null, ct);

    public async Task<GoalsReport> GoalsAsync(DateOnly from, DateOnly to, string? site, CancellationToken ct = default)
    {
        var (start, end) = Span(ref from, ref to);
        var on = SiteOf(site);
        var defs = await marketing.GoalsAsync(ct);
        var active = defs.Where(d => d.Active).ToList();
        return await store.QueryAnalyticsAsync(all =>
        {
            var range = OnSite(all, on).Where(e => e.Utc >= start && e.Utc < end);
            var visitors = range.Where(e => e.Type == AnalyticsTypes.PageView).Select(e => e.Visitor).Distinct().Count();
            var rows = defs.Select(d =>
            {
                var m = Matching(range, d);
                var completions = m.Count();
                var converted = m.Select(e => e.Visitor).Distinct().Count();
                return new GoalStats(d.Id, d.Name, d.Description, d.Active, d.Points, Triggers(d), completions, converted,
                    visitors == 0 ? 0 : Math.Round(100.0 * converted / visitors, 1), completions * d.Points);
            }).ToList();
            var known = defs.SelectMany(d => d.EventNames).ToList();
            var undefined = range.Where(e => e.Type == AnalyticsTypes.Goal && !known.Contains(e.Name!)).GroupBy(e => e.Name)
                .Select(g => new { g.Key, Count = g.Count() }).OrderByDescending(x => x.Count).Take(50).ToList()
                .Select(x => new UndefinedGoal(x.Key ?? "", x.Count)).ToList();
            var activeRows = rows.Where(r => r.Active).ToList();
            var anyConverted = active.Count == 0 ? 0 : active.Select(d => Matching(range, d).Select(e => e.Visitor)).Aggregate(Queryable.Union).Distinct().Count();
            return new GoalsReport(from, to, visitors, activeRows.Sum(r => r.Completions), anyConverted,
                visitors == 0 ? 0 : Math.Round(100.0 * anyConverted / visitors, 1), activeRows.Sum(r => r.Value), rows, undefined);
        }, ct);
    }

    /// <summary>
    /// Each campaign's visitors (arrived with its utm_campaign tag), their page views, and the active goals they completed
    /// that day. Visitor IDs change daily, so a goal counts for a campaign when it happens on the same day as the campaign visit.
    /// </summary>
    public async Task<CampaignsReport> CampaignsAsync(DateOnly from, DateOnly to, CancellationToken ct = default) => await CampaignsAsync(from, to, null, ct);

    public async Task<CampaignsReport> CampaignsAsync(DateOnly from, DateOnly to, string? site, CancellationToken ct = default)
    {
        var (start, end) = Span(ref from, ref to);
        var on = SiteOf(site);
        var defs = await marketing.CampaignsAsync(ct);
        var goals = (await marketing.GoalsAsync(ct)).Where(g => g.Active).ToList();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        return await store.QueryAnalyticsAsync(all =>
        {
            var range = OnSite(all, on).Where(e => e.Utc >= start && e.Utc < end);
            var rows = defs.Select(c =>
            {
                var tag = c.Tag;
                var cv = range.Where(e => e.Type == AnalyticsTypes.PageView && e.UtmCampaign != null && e.UtmCampaign.ToLower() == tag).Select(e => e.Visitor).Distinct();
                var visitors = cv.Count();
                var ofVisitors = range.Where(e => cv.Contains(e.Visitor));
                var pageViews = ofVisitors.Count(e => e.Type == AnalyticsTypes.PageView);
                int completions = 0, value = 0;
                foreach (var g in goals) { var n = Matching(ofVisitors, g).Count(); completions += n; value += n * g.Points; }
                var converted = goals.Count == 0 ? 0 : goals.Select(g => Matching(ofVisitors, g).Select(e => e.Visitor)).Aggregate(Queryable.Union).Distinct().Count();
                return new CampaignStats(c.Id, c.Name, c.Description, c.Tag, c.Channel, c.Start, c.End, c.Status(today), visitors, pageViews, completions, converted,
                    visitors == 0 ? 0 : Math.Round(100.0 * converted / visitors, 1), value);
            }).ToList();
            var tags = defs.Select(d => d.Tag).ToList();
            var untracked = range.Where(e => e.Type == AnalyticsTypes.PageView && e.UtmCampaign != null && !tags.Contains(e.UtmCampaign.ToLower()))
                .GroupBy(e => e.UtmCampaign!.ToLower())
                .Select(g => new { g.Key, Visitors = g.Select(x => x.Visitor).Distinct().Count(), Count = g.Count() })
                .OrderByDescending(x => x.Count).Take(50).ToList()
                .Select(x => new UntrackedCampaign(x.Key, x.Visitors, x.Count)).ToList();
            return new CampaignsReport(from, to, rows, untracked);
        }, ct);
    }

    /// <summary>Variants need this many visitors before their conversion rates are worth comparing.</summary>
    public const int MinVisitorsToCompare = 30;

    /// <summary>
    /// For each personalized rendering (rules in the layout now, or exposures in the range): visitors and views per variant,
    /// and how many of them completed a goal afterwards (same day: visitor IDs are daily). goalId picks one goal; default any active goal.
    /// </summary>
    public async Task<PersonalizationReport> PersonalizationAsync(DateOnly from, DateOnly to, Guid? itemId = null, Guid? goalId = null, CancellationToken ct = default)
    {
        var (start, end) = Span(ref from, ref to);
        var goals = (await marketing.GoalsAsync(ct)).Where(g => goalId is Guid gid ? g.Id == gid : g.Active).ToList();
        if (goalId is not null && goals.Count == 0) throw KeystoneException.NotFound("Goal");
        var names = goals.SelectMany(g => g.EventNames).Distinct().ToList();
        var pages = goals.SelectMany(g => g.PageIds).Distinct().Select(p => (Guid?)p).ToList();

        var rows = await store.QueryAnalyticsAsync(all =>
        {
            var exp = all.Where(e => e.Type == AnalyticsTypes.Personalization && e.Utc >= start && e.Utc < end && (itemId == null || e.ItemId == itemId));
            var conv = all.Where(e => (e.Type == AnalyticsTypes.Goal && names.Contains(e.Name!)) || (e.Type == AnalyticsTypes.PageView && pages.Contains(e.ItemId)));
            var totals = exp.GroupBy(e => new { e.ItemId, e.Name })
                .Select(g => new { g.Key.ItemId, g.Key.Name, Visitors = g.Select(x => x.Visitor).Distinct().Count(), Views = g.Count() }).ToList();
            var converted = exp.Where(x => conv.Any(z => z.Visitor == x.Visitor && z.Utc >= x.Utc))
                .GroupBy(e => new { e.ItemId, e.Name })
                .Select(g => new { g.Key.ItemId, g.Key.Name, Converted = g.Select(x => x.Visitor).Distinct().Count() }).ToList();
            return totals.Select(t => (t.ItemId, t.Name, t.Visitors, t.Views,
                Converted: converted.FirstOrDefault(c => c.ItemId == t.ItemId && c.Name == t.Name)?.Converted ?? 0)).ToList();
        }, ct);

        // Renderings with rules now (master), plus any seen in traffic whose rules were since removed.
        var stats = rows.Select(r => (r.ItemId, D: Keystone.Core.Personalization.PersonalizationDecision.Parse(r.Name), r.Visitors, r.Views, r.Converted))
            .Where(r => r.ItemId is not null && r.D is not null).ToList();
        // Rules can be on the shared layout or on a version's final layout: look at both (the latest version per language).
        var keys = new List<(Guid Item, Guid Uid)>();
        var personalized = new Dictionary<(Guid, Guid), RenderingReference>();
        foreach (var item in (await store.GetAllItemsAsync(ct)).Where(i => i.Layout != null && (itemId == null || i.Id == itemId)))
        {
            var finals = (await store.GetVersionsAsync(item.Id, null, ct)).GroupBy(v => v.Language).Select(g => g.MaxBy(v => v.Number)!.FinalLayout).Prepend(null);
            foreach (var final in finals)
                foreach (var r in (await templates.EffectiveLayoutAsync(item.TemplateId, item.Layout, final, ct))?.Renderings ?? [])
                    if (r.Personalization.Count > 0 && personalized.TryAdd((item.Id, r.Uid), r)) keys.Add((item.Id, r.Uid));
        }
        foreach (var s in stats) if (!keys.Contains((s.ItemId!.Value, s.D!.RenderingUid))) keys.Add((s.ItemId!.Value, s.D!.RenderingUid));

        var result = new List<PersonalizedRenderingStats>();
        foreach (var (item, uid) in keys)
        {
            var page = await store.GetItemAsync(item, ct);   // the current item, not a cached tree copy
            var rendering = personalized.GetValueOrDefault((item, uid))
                ?? (page is null ? null : (await templates.EffectiveLayoutAsync(page.TemplateId, page.Layout, null, ct))?.Renderings.FirstOrDefault(r => r.Uid == uid));
            var mine = stats.Where(s => s.ItemId == item && s.D!.RenderingUid == uid).ToList();
            (int V, int W, int C) Of(Guid? rule) { var m = mine.Where(s => s.D!.RuleId == rule).ToList(); return (m.Sum(x => x.Visitors), m.Sum(x => x.Views), m.Sum(x => x.Converted)); }
            static double Rate((int V, int W, int C) x) => x.V == 0 ? 0 : Math.Round(100.0 * x.C / x.V, 1);
            var def = Of(null);
            VariantStats Row(Guid? rule, string name, string action, bool current)
            {
                var x = Of(rule);
                double? change = rule is null || def.V < MinVisitorsToCompare || x.V < MinVisitorsToCompare || Rate(def) == 0 ? null
                    : Math.Round((Rate(x) - Rate(def)) / Rate(def) * 100, 1);
                return new VariantStats(rule, name, action, current, x.V, x.W, x.C, Rate(x), change, x.V < MinVisitorsToCompare);
            }
            var variants = new List<VariantStats>();
            foreach (var rule in rendering?.Personalization ?? [])
            {
                var shows = rule.Action == Keystone.Core.Personalization.RuleActions.Hide ? "Hides the component"
                    : rule.DataSource is Guid ds ? "Shows " + ((await tree.GetAsync(ds, ct))?.Name ?? "missing content") : "Shows other content";
                variants.Add(Row(rule.Id, rule.Name, shows, true));
            }
            variants.Add(Row(null, "Default", rendering?.DataSource is Guid dds ? "Shows " + ((await tree.GetAsync(dds, ct))?.Name ?? "missing content") : "Shows the component", true));
            foreach (var gone in mine.Select(s => s.D!.RuleId).OfType<Guid>().Distinct().Where(r => rendering?.Personalization.All(p => p.Id != r) ?? true))
                variants.Add(Row(gone, "Removed rule", "No longer in the layout", false));
            result.Add(new PersonalizedRenderingStats(item, page?.Name ?? "Deleted page", page is null ? null : options.RouteFor(page.Path), uid,
                rendering?.Rendering ?? "Removed rendering", rendering is { Personalization.Count: > 0 }, variants));
        }
        var goalName = goalId is null ? "any active goal" : goals[0].Name;
        return new PersonalizationReport(from, to, goalName, result.OrderByDescending(r => r.Variants.Sum(v => v.Views)).ThenBy(r => r.Route).ToList());
    }

    /// <summary>Every published page with its figures for the range, including pages nobody visited.</summary>
    public async Task<PagesReport> PagesAsync(DateOnly from, DateOnly to, CancellationToken ct = default) => await PagesAsync(from, to, null, ct);

    public async Task<PagesReport> PagesAsync(DateOnly from, DateOnly to, string? site, CancellationToken ct = default)
    {
        var on = SiteOf(site);
        if (to < from) (from, to) = (to, from);
        if (to.DayNumber - from.DayNumber >= MaxDays) throw KeystoneException.Invalid($"Pick a range of at most {MaxDays} days.");
        var start = from.ToDateTime(TimeOnly.MinValue);
        var end = to.AddDays(1).ToDateTime(TimeOnly.MinValue);
        var prevStart = start.AddDays(-(to.DayNumber - from.DayNumber + 1));

        var stats = await store.QueryAnalyticsAsync(all =>
        {
            all = OnSite(all, on);
            var range = all.Where(e => e.Utc >= start && e.Utc < end);
            var views = range.Where(e => e.Type == AnalyticsTypes.PageView).GroupBy(e => new { e.ItemId, e.Route })
                .Select(g => new { g.Key.ItemId, g.Key.Route, Visitors = g.Select(x => x.Visitor).Distinct().Count(), Count = g.Count() }).ToList();
            var goals = range.Where(e => e.Type == AnalyticsTypes.Goal).GroupBy(e => e.ItemId)
                .Select(g => new { ItemId = g.Key, Count = g.Count(), Converted = g.Select(x => x.Visitor).Distinct().Count() }).ToList();
            var previous = all.Where(e => e.Utc >= prevStart && e.Utc < start && e.Type == AnalyticsTypes.PageView).GroupBy(e => e.ItemId)
                .Select(g => new { ItemId = g.Key, Count = g.Count() }).ToList();
            return (views, goals, previous);
        }, ct);

        // Live pages: items in the web database that have a layout and a route on the site, any language.
        var live = (await store.GetAllPublishedAsync(null, ct))
            .Where(p => p.Layout != null && options.Sites.Resolve(p.Path) is { } r && (on is null || r.Site.Id == on.Id))
            .GroupBy(p => p.ItemId)
            .Select(g => (Id: g.Key, Item: g.OrderBy(p => p.Language == options.DefaultLanguage ? 0 : 1).First(), Langs: g.Select(p => p.Language).OrderBy(l => l).ToList()))
            .ToDictionary(x => x.Id);

        var rows = new List<PageStats>();
        foreach (var (id, (_, item, langs)) in live)
        {
            var v = stats.views.Where(x => x.ItemId == id).ToList();
            var g = stats.goals.FirstOrDefault(x => x.ItemId == id);
            rows.Add(new PageStats(id, item.Name, options.RouteFor(item.Path)!, item.Path, langs, true,
                v.Sum(x => x.Visitors), v.Sum(x => x.Count), stats.previous.FirstOrDefault(x => x.ItemId == id)?.Count ?? 0, g?.Count ?? 0, g?.Converted ?? 0));
        }
        // Pages that were visited in the range but aren't live any more (unpublished or deleted).
        foreach (var gone in stats.views.Where(x => x.ItemId is not Guid i || !live.ContainsKey(i)).GroupBy(x => x.ItemId))
        {
            var g = stats.goals.FirstOrDefault(x => x.ItemId == gone.Key);
            var master = gone.Key is Guid mid ? await tree.GetAsync(mid, ct) : null;
            rows.Add(new PageStats(gone.Key, master?.Name ?? gone.First().Route, gone.First().Route, master?.Path, [], false,
                gone.Sum(x => x.Visitors), gone.Sum(x => x.Count), stats.previous.FirstOrDefault(x => x.ItemId == gone.Key)?.Count ?? 0, g?.Count ?? 0, g?.Converted ?? 0));
        }
        return new PagesReport(from, to, rows.OrderByDescending(r => r.PageViews).ThenBy(r => r.Route, StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <param name="itemId">Limit to one page (the page tab in the admin); goals then mean goals completed on that page.</param>
    public async Task<AnalyticsReport> ReportAsync(DateOnly from, DateOnly to, Guid? itemId = null, int top = 10, CancellationToken ct = default) =>
        await ReportAsync(from, to, itemId, top, null, ct);

    /// <param name="site">Limit to one site's pages (its id); null = all sites.</param>
    public async Task<AnalyticsReport> ReportAsync(DateOnly from, DateOnly to, Guid? itemId, int top, string? site, CancellationToken ct = default)
    {
        var on = SiteOf(site);
        if (to < from) (from, to) = (to, from);
        if (to.DayNumber - from.DayNumber >= MaxDays) throw KeystoneException.Invalid($"Pick a range of at most {MaxDays} days.");
        top = Math.Clamp(top, 1, 100);
        var start = from.ToDateTime(TimeOnly.MinValue);
        var end = to.AddDays(1).ToDateTime(TimeOnly.MinValue);
        var span = to.DayNumber - from.DayNumber + 1;
        var prevStart = start.AddDays(-span);

        string? route = null;
        if (itemId is Guid id && await tree.GetAsync(id, ct) is { } item) route = options.RouteFor(item.Path);

        IQueryable<AnalyticsEvent> Range(IQueryable<AnalyticsEvent> q, DateTime a, DateTime b) =>
            OnSite(q, on).Where(e => e.Utc >= a && e.Utc < b && (itemId == null || e.ItemId == itemId));

        return await store.QueryAnalyticsAsync(all =>
        {
            var q = Range(all, start, end);
            var views = q.Where(e => e.Type == AnalyticsTypes.PageView);
            var goals = q.Where(e => e.Type == AnalyticsTypes.Goal);

            AnalyticsTotals Totals(IQueryable<AnalyticsEvent> r)
            {
                var v = r.Where(e => e.Type == AnalyticsTypes.PageView);
                var g = r.Where(e => e.Type == AnalyticsTypes.Goal);
                return new AnalyticsTotals(v.Select(e => e.Visitor).Distinct().Count(), v.Count(), g.Count(), g.Select(e => e.Visitor).Distinct().Count());
            }

            var daily = views.GroupBy(e => e.Day).Select(g => new { g.Key, Visitors = g.Select(x => x.Visitor).Distinct().Count(), Views = g.Count() }).ToList();
            var dailyGoals = goals.GroupBy(e => e.Day).Select(g => new { g.Key, Count = g.Count() }).ToList();
            var series = Enumerable.Range(0, span).Select(i =>
            {
                var d = start.AddDays(i);
                var p = daily.FirstOrDefault(x => x.Key == d);
                return new DayPoint(DateOnly.FromDateTime(d), p?.Visitors ?? 0, p?.Views ?? 0, dailyGoals.FirstOrDefault(x => x.Key == d)?.Count ?? 0);
            }).ToList();

            List<Breakdown> By(IQueryable<AnalyticsEvent> src, System.Linq.Expressions.Expression<Func<AnalyticsEvent, string?>> key) =>
                src.GroupBy(key).Select(g => new { g.Key, Visitors = g.Select(x => x.Visitor).Distinct().Count(), Count = g.Count() })
                   .OrderByDescending(x => x.Count).ThenBy(x => x.Key).Take(top).ToList()
                   .Select(x => new Breakdown(x.Key ?? "(none)", x.Visitors, x.Count)).ToList();

            var pages = views.GroupBy(e => new { e.Route, e.ItemId })
                .Select(g => new { g.Key.Route, g.Key.ItemId, Visitors = g.Select(x => x.Visitor).Distinct().Count(), Count = g.Count() })
                .OrderByDescending(x => x.Count).ThenBy(x => x.Route).Take(top).ToList()
                .Select(x => new Breakdown(x.Route, x.Visitors, x.Count, x.ItemId)).ToList();

            return new AnalyticsReport(from, to, route, Totals(q), Totals(Range(all, prevStart, start)), series,
                pages,
                By(views.Where(e => e.Referrer != null), e => e.Referrer),
                By(views.Where(e => e.UtmSource != null || e.UtmCampaign != null), e => (e.UtmSource ?? "(none)") + " / " + (e.UtmMedium ?? "(none)") + " / " + (e.UtmCampaign ?? "(none)")),
                By(goals, e => e.Name),
                By(views, e => e.Device), By(views, e => e.Browser), By(views, e => e.Os),
                By(views, e => e.Language), By(views.Where(e => e.Country != null), e => e.Country));
        }, ct);
    }
}
