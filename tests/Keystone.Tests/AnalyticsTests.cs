using System.Text.Json;
using Keystone.Core.Analytics;
using Keystone.Core.Forms;
using Keystone.Core.Services;
using Xunit;

namespace Keystone.Tests;

public class AnalyticsTests
{
    private const string Chrome = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    private const string IPhone = "Mozilla/5.0 (iPhone; CPU iPhone OS 18_1 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.1 Mobile/15E148 Safari/604.1";
    private static ClientInfo Visitor(string ua = Chrome, string ip = "203.0.113.5", bool dnt = false, string? country = null) => new(ip, ua, dnt, country);
    private static AnalyticsHit View(string url, string? referrer = null, string lang = "en") => new(AnalyticsTypes.PageView, url, lang, referrer, null, "cd.test");

    private static async Task<List<AnalyticsEvent>> SavedAsync(TestHost h)
    {
        await h.Get<AnalyticsWriter>().FlushAsync();
        return await h.Store.QueryAnalyticsAsync(q => q.OrderBy(e => e.Utc).ToList());
    }

    [Fact]
    public void User_agents_are_classified_and_bots_skipped()
    {
        Assert.Equal(("Desktop", "Chrome", "Windows"), UserAgents.Parse(Chrome));
        Assert.Equal(("Mobile", "Safari", "iOS"), UserAgents.Parse(IPhone));
        Assert.Equal("Edge", UserAgents.Parse(Chrome + " Edg/131.0").Browser);
        Assert.True(UserAgents.IsBot("Mozilla/5.0 (compatible; Googlebot/2.1; +http://www.google.com/bot.html)"));
        Assert.True(UserAgents.IsBot("curl/8.4.0"));
        Assert.True(UserAgents.IsBot(null));
        Assert.False(UserAgents.IsBot(Chrome));
    }

    [Fact]
    public async Task Collector_records_published_pages_without_personal_data()
    {
        using var h = new TestHost();
        var c = h.Get<AnalyticsCollector>();

        Assert.True(await c.TrackAsync(View("/about?utm_source=newsletter&utm_medium=email&utm_campaign=spring", "https://www.google.com/search?q=acme"), Visitor(country: "ca")));
        Assert.True(await c.TrackAsync(View("/services", "https://cd.test/about"), Visitor()));          // internal referrer → none
        Assert.True(await c.TrackAsync(View("/fr-ca/", null, "en"), Visitor(IPhone)));                 // language from the URL prefix
        Assert.False(await c.TrackAsync(View("/no-such-page"), Visitor()));                            // not published
        Assert.False(await c.TrackAsync(View("/about"), Visitor(dnt: true)));                          // Do Not Track / GPC
        Assert.False(await c.TrackAsync(View("/about"), Visitor("Mozilla/5.0 (compatible; bingbot/2.0)")));
        Assert.False(await c.TrackAsync(new AnalyticsHit("goal", "/about", "en", null, "  ", null), Visitor())); // goal needs a name
        Assert.True(await c.TrackGoalAsync("Form: Contact", "/contact", "en", Visitor()));

        var saved = await SavedAsync(h);
        Assert.Equal(4, saved.Count);
        var about = saved[0];
        Assert.Equal("/about", about.Route);
        Assert.Equal((await h.ItemAsync("/keystone/content/Home/About")).Id, about.ItemId);
        Assert.Equal("google.com", about.Referrer);
        Assert.Equal("newsletter", about.UtmSource);
        Assert.Equal("spring", about.UtmCampaign);
        Assert.Equal("CA", about.Country);
        Assert.Null(saved[1].Referrer);
        Assert.Equal("fr-CA", saved[2].Language);
        Assert.Equal("/", saved[2].Route);
        Assert.Equal("Mobile", saved[2].Device);
        Assert.Equal(AnalyticsTypes.Goal, saved[3].Type);
        Assert.Equal("Form: Contact", saved[3].Name);

        // Same IP and browser on the same day → same visitor; another browser → another visitor. The IP is never kept.
        Assert.Equal(saved[0].Visitor, saved[1].Visitor);
        Assert.NotEqual(saved[0].Visitor, saved[2].Visitor);
        Assert.DoesNotContain("203.0.113.5", JsonSerializer.Serialize(saved));
    }

    [Fact]
    public async Task Report_totals_series_breakdowns_and_page_filter()
    {
        using var h = new TestHost();
        var about = (await h.ItemAsync("/keystone/content/Home/About")).Id;
        var home = (await h.ItemAsync("/keystone/content/Home")).Id;
        var day = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
        AnalyticsEvent E(int d, string visitor, Guid item, string route, string type = AnalyticsTypes.PageView, string? name = null, string? referrer = null) => new()
        {
            Utc = day.AddDays(d).AddHours(10), Day = day.AddDays(d), Visitor = visitor, ItemId = item, Route = route, Type = type, Name = name,
            Referrer = referrer, Language = "en", Device = "Desktop", Browser = "Chrome", Os = "Windows"
        };
        await h.Store.SaveAnalyticsEventsAsync(
        [
            E(0, "a", home, "/", referrer: "google.com"), E(0, "a", about, "/about"), E(0, "b", home, "/"),
            E(1, "c", about, "/about"), E(1, "c", about, "/about"), E(1, "c", about, "/about", AnalyticsTypes.Goal, "Form: Contact"),
            E(-3, "z", home, "/"),                                      // previous period
            E(5, "y", home, "/"),                                       // after the range
        ]);
        var reports = h.Get<AnalyticsReportService>();
        var r = await reports.ReportAsync(new DateOnly(2026, 12, 10), new DateOnly(2026, 12, 12));

        Assert.Equal(3, r.Totals.Visitors);
        Assert.Equal(5, r.Totals.PageViews);
        Assert.Equal(1, r.Totals.Goals);
        Assert.Equal(33.3, r.Totals.ConversionRate);
        Assert.Equal(1, r.Previous.PageViews);
        Assert.Equal(3, r.Series.Count);
        Assert.Equal(3, r.Series[0].PageViews);
        Assert.Equal(1, r.Series[1].Visitors);
        Assert.Equal(1, r.Series[1].Goals);
        Assert.Equal(0, r.Series[2].PageViews);
        Assert.Equal("/about", r.Pages[0].Key);
        Assert.Equal(about, r.Pages[0].ItemId);
        Assert.Equal(3, r.Pages[0].Count);
        Assert.Equal("google.com", Assert.Single(r.Referrers).Key);
        Assert.Equal("Form: Contact", Assert.Single(r.Goals).Key);

        var page = await reports.ReportAsync(new DateOnly(2026, 12, 10), new DateOnly(2026, 12, 12), about);
        Assert.Equal("/about", page.Route);
        Assert.Equal(3, page.Totals.PageViews);
        Assert.Equal(2, page.Totals.Visitors);

        await Assert.ThrowsAsync<KeystoneException>(() => reports.ReportAsync(new DateOnly(2025, 1, 1), new DateOnly(2026, 12, 12)));
    }

    [Fact]
    public async Task Retention_purge_removes_old_events_and_salts()
    {
        using var h = new TestHost();
        var now = DateTime.UtcNow;
        await h.Store.SaveAnalyticsEventsAsync(
        [
            new AnalyticsEvent { Utc = now.AddDays(-500), Day = now.AddDays(-500).Date, Visitor = "old", Route = "/" },
            new AnalyticsEvent { Utc = now.AddDays(-1), Day = now.AddDays(-1).Date, Visitor = "new", Route = "/" },
        ]);
        var oldSalt = AnalyticsCollector.SaltPrefix + now.Date.AddDays(-3).ToString("yyyy-MM-dd");
        await h.Store.SetSettingAsync(oldSalt, "x");
        await h.Get<AnalyticsWriter>().PurgeAsync();
        Assert.Equal("new", Assert.Single(await h.Store.QueryAnalyticsAsync(q => q.ToList())).Visitor);
        Assert.Null(await h.Store.GetSettingAsync(oldSalt));
    }

    [Fact]
    public async Task Honeypot_submissions_are_marked_so_they_are_not_counted_as_goals()
    {
        using var h = new TestHost();
        var contact = await h.ItemAsync("/keystone/forms/Contact");
        var spam = await h.Get<FormService>().SubmitAsync(contact.Id, "en", new Dictionary<string, string[]> { [FormService.HoneypotField] = ["x"] }, "/contact");
        Assert.True(spam.Ok);
        Assert.True(spam.Dropped);
        Assert.Equal("Contact", spam.FormName);
    }
}

public class AnalyticsPagesTests
{
    [Fact]
    public async Task All_pages_report_lists_every_live_page_with_its_figures()
    {
        using var h = new TestHost();
        var about = (await h.ItemAsync("/keystone/content/Home/About")).Id;
        var day = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        AnalyticsEvent E(DateTime utc, string visitor, Guid? item, string route, string type = AnalyticsTypes.PageView) =>
            new() { Utc = utc, Day = utc.Date, Visitor = visitor, ItemId = item, Route = route, Type = type, Name = type == AnalyticsTypes.Goal ? "g" : null };
        await h.Store.SaveAnalyticsEventsAsync(
        [
            E(day, "a", about, "/about"), E(day, "a", about, "/about"), E(day, "b", about, "/about"),
            E(day, "b", about, "/about", AnalyticsTypes.Goal),
            E(day.AddDays(-2), "z", about, "/about"),
            E(day, "c", Guid.NewGuid(), "/old-page"),
        ]);

        var r = await h.Get<AnalyticsReportService>().PagesAsync(new DateOnly(2026, 12, 10), new DateOnly(2026, 12, 11));
        var row = r.Pages[0];
        Assert.Equal("/about", row.Route);
        Assert.Equal(3, row.PageViews);
        Assert.Equal(2, row.Visitors);
        Assert.Equal(1, row.PreviousPageViews);
        Assert.Equal(1, row.Goals);
        Assert.Equal(50.0, row.ConversionRate);
        Assert.True(row.Published);

        // Pages nobody visited are listed too, and visited pages that aren't live any more are flagged.
        Assert.True(r.Pages.Any(p => p.Route == "/services" && p.PageViews == 0 && p.Published));
        Assert.True(r.Pages.Any(p => p.Route == "/contact"));
        var gone = Assert.Single(r.Pages.Where(p => !p.Published));
        Assert.Equal("/old-page", gone.Route);
        Assert.Equal(1, gone.PageViews);
    }
}

public class MarketingTests
{
    [Fact]
    public async Task Seed_adds_goal_and_campaign_definitions()
    {
        using var h = new TestHost();
        var goals = await h.Get<MarketingDefinitions>().GoalsAsync();
        var contact = Assert.Single(goals.Where(g => g.Name == "Contact enquiry"));
        Assert.Equal(50, contact.Points);
        Assert.Contains("Form: Contact", contact.EventNames);
        Assert.True(goals.Any(g => g.PageIds.Count == 1));
        var winter = Assert.Single(await h.Get<MarketingDefinitions>().CampaignsAsync());
        Assert.Equal("winter", winter.Tag);
        Assert.Equal("Running", winter.Status(new DateOnly(2026, 12, 20)));
        Assert.Equal("Ended", winter.Status(new DateOnly(2027, 2, 1)));
        Assert.False(await h.Get<MarketingSetup>().EnsureAsync()); // already done during seeding
    }

    [Fact]
    public async Task Goal_and_campaign_reports_apply_definitions_to_events()
    {
        using var h = new TestHost();
        var contactPage = (await h.ItemAsync("/keystone/content/Home/Contact")).Id;
        var about = (await h.ItemAsync("/keystone/content/Home/About")).Id;
        var t = new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);
        AnalyticsEvent V(string v, Guid item, string route, string? utm = null) => new() { Utc = t, Day = t.Date, Visitor = v, ItemId = item, Route = route, Type = AnalyticsTypes.PageView, UtmCampaign = utm };
        AnalyticsEvent G(string v, string name) => new() { Utc = t, Day = t.Date, Visitor = v, ItemId = contactPage, Route = "/contact", Type = AnalyticsTypes.Goal, Name = name };
        await h.Store.SaveAnalyticsEventsAsync(
        [
            V("a", about, "/about", "Winter"), V("a", contactPage, "/contact"), G("a", "Form: Contact"),   // campaign visitor who enquired
            V("b", about, "/about", "winter"),                                                          // campaign visitor, no goal
            V("c", contactPage, "/contact"), G("c", "Download brochure"), G("c", "Newsletter signup"),   // no campaign; one undefined goal
            V("d", about, "/about", "spring"),                                                          // untracked tag
        ]);
        var reports = h.Get<AnalyticsReportService>();
        var day = new DateOnly(2026, 12, 10);

        var g = await reports.GoalsAsync(day, day);
        Assert.Equal(4, g.Visitors);
        var enquiry = g.Goals.Single(x => x.Name == "Contact enquiry");
        Assert.Equal(1, enquiry.Completions);
        Assert.Equal(50, enquiry.Value);
        Assert.Equal(2, g.Goals.Single(x => x.Name == "Visited contact page").Completions);
        Assert.Equal(1, g.Goals.Single(x => x.Name == "Download brochure").Completions);
        Assert.Equal(2, g.Converted);                       // a and c
        Assert.Equal(50.0, g.ConversionRate);
        Assert.Equal(50 + 5 * 2 + 20, g.Value);
        Assert.Equal("Newsletter signup", Assert.Single(g.Undefined).Name);

        var c = await reports.CampaignsAsync(day, day);
        var winter = Assert.Single(c.Campaigns);
        Assert.Equal(2, winter.Visitors);                   // tag match ignores case
        Assert.Equal(3, winter.PageViews);
        Assert.Equal(2, winter.GoalCompletions);            // a: enquiry + visited contact page
        Assert.Equal(55, winter.Value);
        Assert.Equal(1, winter.Converted);
        Assert.Equal(50.0, winter.ConversionRate);
        Assert.Equal("spring", Assert.Single(c.Untracked).Tag);
    }
}
