using System.Text.Json.Nodes;
using Keystone.Core.Analytics;
using Keystone.Core.Domain;
using Keystone.Core.Personalization;
using Keystone.Core.Services;
using Xunit;

namespace Keystone.Tests;

public class PersonalizationTests
{
    private static VisitorContext Ctx(string device = "Desktop", string? query = null, string? referrer = null, DateTime? utc = null, VisitorHistory? history = null) =>
        new(device, null, referrer, PersonalizationEngine.ParseQuery(query), utc ?? new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc),
            _ => Task.FromResult(history ?? VisitorHistory.None));

    private static async Task<(TestHost H, Item Home, RenderingReference Hero, Item MobileHero)> SetupAsync()
    {
        var h = new TestHost();
        var admin = await h.UserAsync("admin");
        var home = await h.ItemAsync("/keystone/content/Home");
        var data = await h.ItemAsync("/keystone/content/Home/Data");
        var heroTemplate = StableId.ForTemplate("Hero");
        var mobile = new Item { Name = "Mobile Hero", ParentId = data.Id, TemplateId = heroTemplate, Path = data.Path + "/Mobile Hero", CreatedBy = "test" };
        await h.Store.SaveItemAsync(mobile);
        await h.Store.SaveVersionAsync(new ItemVersion { ItemId = mobile.Id, Language = "en", Number = 1, State = WorkflowState.Approved, UpdatedBy = "test",
            Fields = new(StringComparer.OrdinalIgnoreCase) { ["Heading"] = "On the go?" } });
        h.Get<ItemTree>().Invalidate();
        var hero = home.Layout!.Renderings.Single(r => r.Rendering == "Hero");
        return (h, home, hero, mobile);
    }

    [Fact]
    public async Task Rules_are_validated_when_the_layout_is_saved()
    {
        var (h, home, hero, mobile) = await SetupAsync();
        using var _ = h;
        var admin = await h.UserAsync("admin");
        async Task Save(params PersonalizationRule[] rules)
        {
            var layout = home.Layout!.Clone();
            layout.Renderings.Single(r => r.Uid == hero.Uid).Personalization = rules.ToList();
            await h.Content.UpdateLayoutAsync(admin, home.Id, layout);
        }
        var about = await h.ItemAsync("/keystone/content/Home/About");
        await Assert.ThrowsAsync<KeystoneException>(() => Save(new PersonalizationRule { Conditions = [] }));                                  // no condition
        await Assert.ThrowsAsync<KeystoneException>(() => Save(new PersonalizationRule { Conditions = [new() { Type = "weather", Value = "x" }] }));
        await Assert.ThrowsAsync<KeystoneException>(() => Save(new PersonalizationRule { Conditions = [new() { Type = "device", Value = "Watch" }] }));
        await Assert.ThrowsAsync<KeystoneException>(() => Save(new PersonalizationRule { Conditions = [new() { Type = "device", Value = "Mobile" }], DataSource = about.Id })); // wrong template
        await Assert.ThrowsAsync<KeystoneException>(() => Save(new PersonalizationRule { Conditions = [new() { Type = "dateRange", Value = "2026-12-24..2026-12-01" }], Action = "hide" }));
        await Assert.ThrowsAsync<KeystoneException>(() => Save(new PersonalizationRule { Conditions = [new() { Type = "goal", Value = about.Id.ToString() }], Action = "hide" })); // not a goal

        await Save(new PersonalizationRule { Name = " ", Conditions = [new() { Type = "device", Value = "mobile, tablet" }, new() { Type = "country", Value = "ca" }], DataSource = mobile.Id });
        var saved = (await h.Store.GetItemAsync(home.Id))!.Layout!.Renderings.Single(r => r.Uid == hero.Uid).Personalization.Single();
        Assert.Equal("Rule 1", saved.Name);
        Assert.Equal("Mobile,Tablet", saved.Conditions[0].Value);
        Assert.Equal("CA", saved.Conditions[1].Value);
    }

    [Fact]
    public async Task Published_route_carries_variants_and_CD_picks_one_per_visitor()
    {
        var (h, home, hero, mobile) = await SetupAsync();
        using var _ = h;
        var admin = await h.UserAsync("admin");
        var goal = (await h.Get<MarketingDefinitions>().GoalsAsync()).Single(g => g.Name == "Contact enquiry");
        var winter = (await h.Get<MarketingDefinitions>().CampaignsAsync()).Single();
        var layout = home.Layout!.Clone();
        layout.Renderings.Single(r => r.Uid == hero.Uid).Personalization =
        [
            new() { Name = "Enquired", Conditions = [new() { Type = "goal", Value = goal.Id.ToString() }], Action = "hide" },
            new() { Name = "Winter", Conditions = [new() { Type = "campaign", Value = winter.Id.ToString() }], Action = "hide" },
            new() { Name = "Phones", Match = "any", Conditions = [new() { Type = "device", Value = "Mobile" }, new() { Type = "queryString", Value = "promo=mobile" }], DataSource = mobile.Id },
        ];
        await h.Content.UpdateLayoutAsync(admin, home.Id, layout);
        await h.PublishAsync("/keystone/content/Home", deep: true);

        var json = (await h.Store.GetRouteAsync("/", "en"))!.Json;
        Assert.True(PersonalizationEngine.MayBePersonalized(json));
        Assert.False(PersonalizationEngine.MayBePersonalized((await h.Store.GetRouteAsync("/about", "en"))!.Json));
        var engine = h.Get<PersonalizationEngine>();

        async Task<JsonObject?> HeroFor(VisitorContext? ctx)
        {
            var node = JsonNode.Parse(json)!;
            Assert.Single(await engine.ApplyAsync(node, ctx));
            Assert.DoesNotContain("\"personalization\"", node.ToJsonString());   // rules never reach visitors
            return node["keystone"]!["route"]!["placeholders"]!["main"]!.AsArray().OfType<JsonObject>().FirstOrDefault(c => (string?)c["componentName"] == "Hero");
        }
        Assert.NotEqual("On the go?", (string?)(await HeroFor(Ctx()))!["fields"]!["Heading"]!["value"]);       // default
        Assert.NotEqual("On the go?", (string?)(await HeroFor(null))!["fields"]!["Heading"]!["value"]);        // no context = default
        var phone = (await HeroFor(Ctx("Mobile")))!;
        Assert.Equal("On the go?", (string?)phone["fields"]!["Heading"]!["value"]);
        Assert.Equal(mobile.Id.ToString("B").ToUpperInvariant(), (string?)phone["dataSource"]);
        Assert.Equal("On the go?", (string?)(await HeroFor(Ctx(query: "promo=MOBILE")))!["fields"]!["Heading"]!["value"]); // "any"
        Assert.Null(await HeroFor(Ctx("Mobile", query: "utm_campaign=Winter")));                               // campaign on this visit, earlier rule wins
        Assert.Null(await HeroFor(Ctx(history: new VisitorHistory(new HashSet<string>(), new HashSet<Guid>(), new HashSet<string> { "winter" }))));
        Assert.Null(await HeroFor(Ctx(history: new VisitorHistory(new HashSet<string> { "Form: Contact" }, new HashSet<Guid>(), new HashSet<string>()))));

        // Publishing the variant's content rebuilds the route (it's a recorded dependency).
        await h.Store.SaveVersionAsync(new ItemVersion { ItemId = mobile.Id, Language = "en", Number = 2, State = WorkflowState.Approved, UpdatedBy = "test",
            Fields = new(StringComparer.OrdinalIgnoreCase) { ["Heading"] = "Still on the go?" } });
        await h.PublishAsync("/keystone/content/Home/Data/Mobile Hero");
        json = (await h.Store.GetRouteAsync("/", "en"))!.Json;
        Assert.Equal("Still on the go?", (string?)(await HeroFor(Ctx("Mobile")))!["fields"]!["Heading"]!["value"]);
    }

    [Fact]
    public async Task Exposures_are_recorded_and_reported_per_variant_with_conversions()
    {
        var (h, home, hero, mobile) = await SetupAsync();
        using var _ = h;
        var admin = await h.UserAsync("admin");
        var layout = home.Layout!.Clone();
        var phones = new PersonalizationRule { Name = "Phones", Conditions = [new() { Type = "device", Value = "Mobile" }], DataSource = mobile.Id };
        layout.Renderings.Single(r => r.Uid == hero.Uid).Personalization = [phones];
        await h.Content.UpdateLayoutAsync(admin, home.Id, layout);
        await h.PublishAsync("/keystone/content/Home", deep: true);
        var route = (await h.Store.GetRouteAsync("/", "en"))!;
        var engine = h.Get<PersonalizationEngine>();
        var collector = h.Get<AnalyticsCollector>();
        const string Win = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36";
        const string Phone = "Mozilla/5.0 (iPhone; CPU iPhone OS 18_1 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.1 Mobile/15E148 Safari/604.1";

        async Task Visit(string ip, string ua, bool dnt = false)
        {
            var client = new ClientInfo(ip, ua, dnt, null);
            var decisions = await engine.ApplyAsync(JsonNode.Parse(route.Json)!, Ctx(ua == Phone ? "Mobile" : "Desktop"));
            await collector.TrackExposuresAsync(route, decisions, client);
        }
        await Visit("10.0.0.1", Win); await Visit("10.0.0.1", Win);   // one visitor, two views
        await Visit("10.0.0.2", Win);
        await Visit("10.0.0.3", Phone);
        await Visit("10.0.0.4", Phone, dnt: true);                    // opted out: not recorded
        await Visit("10.0.0.5", "Googlebot/2.1 (+http://www.google.com/bot.html)");
        // The phone visitor and one desktop visitor then send the contact form.
        await collector.TrackGoalAsync("Form: Contact", "/contact", "en", new ClientInfo("10.0.0.3", Phone, false, null));
        await collector.TrackGoalAsync("Form: Contact", "/contact", "en", new ClientInfo("10.0.0.2", Win, false, null));
        await h.Get<AnalyticsWriter>().FlushAsync();

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var report = await h.Get<AnalyticsReportService>().PersonalizationAsync(today, today);
        var r = Assert.Single(report.Renderings);
        Assert.Equal("Hero", r.Rendering);
        Assert.Equal("/", r.Route);
        var rule = r.Variants.Single(v => v.RuleId == phones.Id);
        Assert.Equal("Phones", rule.Name);
        Assert.Equal("Shows Mobile Hero", rule.Action);
        Assert.Equal(1, rule.Visitors);
        Assert.Equal(1, rule.Converted);
        Assert.True(rule.FewVisitors);
        Assert.Null(rule.ChangeVsDefault);
        var def = r.Variants.Single(v => v.RuleId == null);
        Assert.Equal(2, def.Visitors);
        Assert.Equal(3, def.Views);
        Assert.Equal(1, def.Converted);
        Assert.Equal(50.0, def.ConversionRate);

        // Measuring one goal; and the page filter.
        var downloads = (await h.Get<MarketingDefinitions>().GoalsAsync()).Single(g => g.Name == "Download brochure");
        Assert.Equal(0, (await h.Get<AnalyticsReportService>().PersonalizationAsync(today, today, goalId: downloads.Id)).Renderings[0].Variants.Sum(v => v.Converted));
        Assert.Empty((await h.Get<AnalyticsReportService>().PersonalizationAsync(today, today, itemId: (await h.ItemAsync("/keystone/content/Home/About")).Id)).Renderings);

        // Exposures don't leak into the other reports.
        var site = await h.Get<AnalyticsReportService>().ReportAsync(today, today, null, 10);
        Assert.Equal(0, site.Totals.PageViews);
    }

    [Fact]
    public async Task Time_conditions_use_the_site_time_zone_and_not_inverts()
    {
        var engine = new PersonalizationEngine(new PersonalizationOptions { TimeZone = "America/Toronto" });
        JsonArray V(string type, string value, bool not = false) =>
            [new JsonObject { ["match"] = "all", ["conditions"] = new JsonArray(new JsonObject { ["type"] = type, ["not"] = not, ["values"] = new JsonArray(value) }) }];
        async Task<bool> Hit(JsonArray v, DateTime utc) => (await engine.ExplainAsync(v, Ctx(utc: utc))).Winner == 0;
        var satNightUtc = new DateTime(2026, 12, 20, 3, 0, 0, DateTimeKind.Utc);              // Sat 22:00 in Toronto
        Assert.True(await Hit(V("dayOfWeek", "Sat"), satNightUtc));
        Assert.False(await Hit(V("dayOfWeek", "Sun"), satNightUtc));
        Assert.True(await Hit(V("timeOfDay", "21:00-06:00"), satNightUtc));                    // spans midnight
        Assert.False(await Hit(V("timeOfDay", "09:00-17:00"), satNightUtc));
        Assert.True(await Hit(V("dateRange", "2026-12-19..2026-12-19"), satNightUtc));        // the 19th locally, the 20th in UTC
        Assert.True(await Hit(V("dateRange", "..2026-12-24"), satNightUtc));
        Assert.True(await Hit(V("dayOfWeek", "Sun", not: true), satNightUtc));
        Assert.True((await engine.ExplainAsync(V("referrer", "google.com"), Ctx(referrer: "news.google.com"))).Winner == 0);
        Assert.False((await engine.ExplainAsync(V("referrer", "google.com"), Ctx(referrer: "notgoogle.com"))).Winner == 0);
    }

    [Fact]
    public async Task Visitor_history_comes_from_todays_analytics_and_respects_do_not_track()
    {
        using var h = new TestHost();
        var collector = h.Get<AnalyticsCollector>();
        var client = new ClientInfo("203.0.113.9", "Mozilla/5.0 (Windows NT 10.0) Chrome/131.0 Safari/537.36", false, null);
        var visitor = (await collector.VisitorIdAsync(client))!;
        var about = (await h.ItemAsync("/keystone/content/Home/About")).Id;
        var now = DateTime.UtcNow;
        await h.Store.SaveAnalyticsEventsAsync(
        [
            new() { Utc = now, Day = now.Date, Visitor = visitor, Type = AnalyticsTypes.PageView, Route = "/about", ItemId = about, UtmCampaign = "Winter" },
            new() { Utc = now, Day = now.Date, Visitor = visitor, Type = AnalyticsTypes.Goal, Route = "/contact", Name = "Form: Contact" },
            new() { Utc = now.AddDays(-1), Day = now.Date.AddDays(-1), Visitor = visitor, Type = AnalyticsTypes.Goal, Route = "/", Name = "Yesterday" },
        ]);
        var history = await h.Get<VisitorHistoryService>().ForAsync(client);
        Assert.Contains("Form: Contact", history.Goals);
        Assert.DoesNotContain("Yesterday", history.Goals);
        Assert.Contains(about, history.Pages);
        Assert.Contains("winter", history.Campaigns);
        Assert.Empty((await h.Get<VisitorHistoryService>().ForAsync(client with { DoNotTrack = true })).Goals);
    }
}
