using Keystone.Core;
using Keystone.Core.Analytics;
using Keystone.Core.Domain;
using Keystone.Core.Publishing;
using Keystone.Core.Services;
using Xunit;

namespace Keystone.Tests;

public class StructureTests
{
    private static async Task ApproveAsync(TestHost h, Guid id)
    {
        var admin = await h.UserAsync("admin");
        var v = (await h.Store.GetVersionsAsync(id, "en")).MaxBy(x => x.Number)!;
        if (v.State == WorkflowState.Draft) await h.Content.WorkflowAsync(admin, id, "en", v.Number, "submit");
        if (v.State != WorkflowState.Approved && v.State != WorkflowState.None) await h.Content.WorkflowAsync(admin, id, "en", v.Number, "approve");
    }

    /// <summary>Approves the seeded pages still in workflow (Consulting, Spring launch) and publishes the whole site.</summary>
    private static async Task PublishSiteAsync(TestHost h)
    {
        foreach (var p in new[] { "/keystone/content/Home/Services/Consulting", "/keystone/content/Home/News/Spring launch" })
            await ApproveAsync(h, (await h.ItemAsync(p)).Id);
        await h.PublishAsync("/keystone/content/Home", deep: true);
    }

    [Fact]
    public async Task Renaming_a_page_moves_its_branch_on_publish_and_old_urls_redirect()
    {
        using var h = new TestHost();
        var admin = await h.UserAsync("admin");
        var o = h.Get<KeystoneOptions>();
        await PublishSiteAsync(h);
        var services = await h.ItemAsync("/keystone/content/Home/Services");
        var child = (await h.Get<ItemTree>().ChildrenAsync(services.Id)).First(c => c.Layout != null);
        var childRoute = o.RouteFor(child.Path)!;
        var rest = childRoute["/services".Length..];
        Assert.NotNull(await h.Store.GetRouteAsync(childRoute, "en"));

        var r = await h.Get<StructureService>().RenameAsync(admin, services.Id, "Solutions", keepUrls: true);
        Assert.Equal("/keystone/content/Home/Solutions", r.Path);
        Assert.Equal(["/services → /solutions"], r.Redirects);
        Assert.StartsWith("/keystone/content/Home/Solutions/", (await h.Store.GetItemAsync(child.Id))!.Path);
        Assert.Contains(await h.Store.GetWorkflowEventsAsync(services.Id, "en"), e => e.Action.StartsWith("Renamed from Services"));
        Assert.NotNull(await h.Store.GetRouteAsync("/services", "en"));             // the live site is unchanged until published

        await h.PublishAsync("/keystone/content/Home/Solutions");                  // the item only: its published subitems follow
        Assert.Null(await h.Store.GetRouteAsync("/services", "en"));
        Assert.NotNull(await h.Store.GetRouteAsync("/solutions", "en"));
        Assert.Null(await h.Store.GetRouteAsync(childRoute, "en"));
        Assert.NotNull(await h.Store.GetRouteAsync("/solutions" + rest, "en"));
        Assert.StartsWith("/keystone/content/Home/Solutions/", (await h.Store.GetPublishedAsync(child.Id, "en"))!.Path);

        await h.PublishAsync(AliasService.AliasesPath, deep: true);
        var web = await AliasService.LoadAsync(new WebContentSource(h.Store, h.Get<TemplateService>()), o);
        var hit = AliasService.Resolve(web, childRoute)!.Value;                      // a subpage's old URL redirects too
        Assert.Equal("/solutions" + rest, hit.Route);
        Assert.True(hit.Alias.Redirect);
        Assert.NotNull(await h.ItemAsync($"{AliasService.AliasesPath}/{StructureService.RedirectsFolder}/services"));

        // Rules: names, clashes, system items, site definitions.
        var content = h.Content;
        var homeId = (await h.ItemAsync("/keystone/content/Home")).Id;
        var aboutId = (await h.ItemAsync("/keystone/content/Home/About")).Id;
        var dev = await h.UserAsync("dev");
        await Assert.ThrowsAsync<KeystoneException>(() => content.RenameAsync(admin, services.Id, "About"));
        await Assert.ThrowsAsync<KeystoneException>(() => content.RenameAsync(admin, services.Id, "bad/name"));
        await Assert.ThrowsAsync<KeystoneException>(() => content.RenameAsync(admin, homeId, "Start"));
        await Assert.ThrowsAsync<KeystoneException>(() => content.RenameAsync(admin, o.Sites.Default.DefinitionId!.Value, "other"));
        await Assert.ThrowsAsync<KeystoneException>(() => content.RenameAsync(dev, aboutId, "About us"));
    }

    [Fact]
    public async Task Moving_and_sorting_change_master_now_and_web_when_published()
    {
        using var h = new TestHost();
        var admin = await h.UserAsync("admin");
        var tree = h.Get<ItemTree>();
        await PublishSiteAsync(h);
        var home = await h.ItemAsync("/keystone/content/Home");
        var services = await h.ItemAsync("/keystone/content/Home/Services");
        var article = await h.ItemAsync("/keystone/content/Home/News/Spring launch");

        var inside = (await tree.ChildrenAsync(services.Id))[0].Id;
        await Assert.ThrowsAsync<KeystoneException>(() => h.Content.MoveAsync(admin, services.Id, inside, null));   // into itself
        var moved = await h.Content.MoveAsync(admin, article.Id, services.Id, 0);
        Assert.Equal("/keystone/content/Home/Services/Spring launch", moved.Path);
        Assert.Equal(article.Id, (await tree.ChildrenAsync(services.Id))[0].Id);
        await h.PublishAsync("/keystone/content/Home/Services/Spring launch");
        Assert.Null(await h.Store.GetRouteAsync("/news/spring-launch", "en"));
        Assert.NotNull(await h.Store.GetRouteAsync("/services/spring-launch", "en"));
        await h.PublishAsync("/keystone/content/Home/News");                          // the old parent keeps nothing of it
        Assert.DoesNotContain(article.Id, await h.Store.GetPublishedChildIdsAsync((await h.ItemAsync("/keystone/content/Home/News")).Id));

        // Sort: Contact first. Publishing the parent applies the order to web.
        var contact = await h.ItemAsync("/keystone/content/Home/Contact");
        await h.Content.SortAsync(admin, home.Id, [contact.Id]);
        Assert.Equal(contact.Id, (await tree.ChildrenAsync(home.Id))[0].Id);
        var before = (await h.Store.GetPublishedAsync(contact.Id, "en"))!.SortOrder;
        await h.PublishAsync("/keystone/content/Home");
        var webOrder = (await h.Store.GetPublishedChildrenAsync(home.Id, "en")).OrderBy(p => p.SortOrder).Select(p => p.ItemId).ToList();
        Assert.Equal(contact.Id, webOrder[0]);
        Assert.NotEqual(before, (await h.Store.GetPublishedAsync(contact.Id, "en"))!.SortOrder);
    }

    [Fact]
    public async Task Unpublish_takes_a_branch_off_the_site_and_publishing_the_parent_does_not_bring_it_back()
    {
        using var h = new TestHost();
        var admin = await h.UserAsync("admin");
        var publisher = h.Get<PublishService>();
        await PublishSiteAsync(h);
        var news = await h.ItemAsync("/keystone/content/Home/News");
        Assert.NotNull(await h.Store.GetRouteAsync("/news/spring-launch", "en"));

        var dev = await h.UserAsync("dev");
        var homeId = (await h.ItemAsync("/keystone/content/Home")).Id;
        await Assert.ThrowsAsync<KeystoneException>(() => publisher.UnpublishAsync(dev, news.Id));        // Authors can't
        await Assert.ThrowsAsync<KeystoneException>(() => publisher.UnpublishAsync(admin, homeId));       // the site's home
        Assert.True(await publisher.UnpublishAsync(admin, news.Id) >= 2);
        Assert.Null(await h.Store.GetRouteAsync("/news", "en"));
        Assert.Null(await h.Store.GetRouteAsync("/news/spring-launch", "en"));
        Assert.All(await h.Store.GetVersionsAsync(news.Id, "en"), v => Assert.False(v.Publishable));
        await h.PublishAsync("/keystone/content/Home", deep: true);
        Assert.Null(await h.Store.GetRouteAsync("/news", "en"));
        Assert.NotNull(await h.Store.GetRouteAsync("/about", "en"));
    }

    [Fact]
    public async Task Schedules_publish_and_unpublish_when_their_time_comes()
    {
        using var h = new TestHost();
        var admin = await h.UserAsync("admin");
        var schedules = h.Get<ScheduleService>();
        var publisher = h.Get<PublishService>();
        await PublishSiteAsync(h);
        var home = await h.ItemAsync("/keystone/content/Home");
        var contact = await h.ItemAsync("/keystone/content/Home/Contact");

        await Assert.ThrowsAsync<KeystoneException>(() => schedules.CreateAsync(admin, new NewSchedule(contact.Id, "unpublish", DateTime.UtcNow.AddHours(-1), false, null)));
        var dev = await h.UserAsync("dev");
        await Assert.ThrowsAsync<KeystoneException>(() => schedules.CreateAsync(dev, new NewSchedule(contact.Id, "unpublish", DateTime.UtcNow.AddHours(1), false, null)));
        await Assert.ThrowsAsync<KeystoneException>(() => schedules.CreateAsync(admin, new NewSchedule(home.Id, "unpublish", DateTime.UtcNow.AddHours(1), false, null)));

        // A new page, approved now, goes live at its time; Contact comes off.
        var promo = await h.Content.CreateAsync(admin, home.Id, home.TemplateId, "Promo", "en");
        await h.Content.UpdateLayoutAsync(admin, promo.Id, await h.LayoutOf(home));
        await ApproveAsync(h, promo.Id);
        var at = DateTime.UtcNow.AddMinutes(30);
        await schedules.CreateAsync(admin, new NewSchedule(promo.Id, "publish", at, false, ["en"]));
        var off = await schedules.CreateAsync(admin, new NewSchedule(contact.Id, "unpublish", at.AddMinutes(5), false, null));
        Assert.Equal(2, (await schedules.ListAsync(admin)).Count);
        Assert.Single(await schedules.ListAsync(admin, contact.Id));

        Assert.Equal(0, await schedules.RunDueAsync(DateTime.UtcNow));
        Assert.Equal(1, await schedules.RunDueAsync(at.AddMinutes(1)));
        var job = await h.Store.DequeueJobAsync();
        Assert.NotNull(job);
        await publisher.RunAsync(job!);
        Assert.NotNull(await h.Store.GetRouteAsync("/promo", "en"));
        Assert.NotNull(await h.Store.GetRouteAsync("/contact", "en"));

        Assert.Equal(1, await schedules.RunDueAsync(at.AddMinutes(10)));
        Assert.Null(await h.Store.GetRouteAsync("/contact", "en"));
        Assert.Empty(await schedules.ListAsync(admin));
        var history = await schedules.HistoryAsync(admin);
        Assert.Equal(2, history.Count);
        Assert.StartsWith("Unpublished", history.Single(r => r.Id == off.Id).Outcome);

        var later = await schedules.CreateAsync(admin, new NewSchedule(contact.Id, "publish", DateTime.UtcNow.AddDays(1), true, null));
        await schedules.CancelAsync(admin, later.Id);
        Assert.Empty(await schedules.ListAsync(admin));
    }

    [Fact]
    public async Task Sites_have_their_own_languages_and_analytics_can_be_limited_to_a_site()
    {
        using var h = new TestHost();
        var admin = await h.UserAsync("admin");
        var o = h.Get<KeystoneOptions>();
        var sites = h.Get<SiteService>();
        var def = o.Sites.Default.DefinitionId!.Value;
        Assert.Equal(o.Languages, o.Sites.Default.LanguagesIn(o));

        await sites.UpdateAsync(admin, def, [], o.DeliveryBaseUrl, ["fr-CA"], "fr-CA");
        Assert.Equal(["fr-CA"], o.Sites.Default.LanguagesIn(o));
        Assert.Equal("fr-CA", o.Sites.Default.DefaultLanguageIn(o));
        var view = (await sites.ListAsync(admin)).Single(s => s.IsDefault);
        Assert.False(view.AllLanguages);
        await Assert.ThrowsAsync<KeystoneException>(() => sites.UpdateAsync(admin, def, [], "", ["de"], null));
        await Assert.ThrowsAsync<KeystoneException>(() => sites.UpdateAsync(admin, def, [], "", ["en"], "fr-CA"));
        await sites.UpdateAsync(admin, def, [], o.DeliveryBaseUrl, [], null);
        Assert.Equal(o.Languages, o.Sites.Default.LanguagesIn(o));
        Assert.Equal("en", o.Sites.Default.DefaultLanguageIn(o));

        var globex = await sites.CreateAsync(admin, new NewSite("Globex", ["globex.test"], "https://globex.test", ["fr-CA"], null));
        Assert.Equal(["fr-CA"], globex.Languages);
        Assert.NotEmpty(await h.Store.GetVersionsAsync(globex.HomeId!.Value, "fr-CA"));   // content starts in the site's language

        var day = DateTime.UtcNow.Date;
        AnalyticsEvent E(string v, string route) => new() { Utc = day.AddHours(1), Day = day, Visitor = v, Route = route, Language = "en" };
        await h.Store.SaveAnalyticsEventsAsync([E("a", "/about"), E("b", "/"), E("c", "globex:/about")]);
        var reports = h.Get<AnalyticsReportService>();
        var today = DateOnly.FromDateTime(day);
        Assert.Equal(3, (await reports.ReportAsync(today, today, null, 10, null)).Totals.PageViews);
        Assert.Equal(2, (await reports.ReportAsync(today, today, null, 10, o.Sites.Default.Id)).Totals.PageViews);
        Assert.Equal(1, (await reports.ReportAsync(today, today, null, 10, "globex")).Totals.PageViews);
        Assert.Equal(1, (await reports.GoalsAsync(today, today, "globex")).Visitors);
        await Assert.ThrowsAsync<KeystoneException>(() => reports.ReportAsync(today, today, null, 10, "nope"));
    }
}
