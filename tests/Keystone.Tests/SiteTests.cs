using Keystone.Core.Domain;
using Keystone.Core.Publishing;
using Keystone.Core.Services;
using Xunit;

namespace Keystone.Tests;

public class SiteMapTests
{
    private static SiteMap Map() => new([
        new SiteInfo("acme", Guid.NewGuid(), "/keystone/content/Home", null, ["acme.test", "www.acme.test"], "https://www.acme.test", true),
        new SiteInfo("Globex Corp", Guid.NewGuid(), "/keystone/content/Globex Corp/Home", null, ["*.globex.test"], "https://www.globex.test", false),
        new SiteInfo("micro", Guid.NewGuid(), "/keystone/content/Home/Micro", null, ["micro.test"], "", false)
    ]);

    [Fact]
    public void Pages_get_route_keys_per_site_and_hosts_pick_the_site()
    {
        var m = Map();
        Assert.Equal("/about", m.RouteKey("/keystone/content/Home/About"));                       // default site: no prefix
        Assert.Equal("/", m.RouteKey("/keystone/content/Home"));
        Assert.Equal("globex-corp:/", m.RouteKey("/keystone/content/Globex Corp/Home"));
        Assert.Equal("globex-corp:/our-team", m.RouteKey("/keystone/content/Globex Corp/Home/Our Team"));
        Assert.Equal("micro:/offer", m.RouteKey("/keystone/content/Home/Micro/Offer"));           // nearest home wins
        Assert.Null(m.RouteKey("/keystone/content/Globex Corp/Data"));
        Assert.Null(m.RouteKey("/keystone/layout"));

        Assert.Equal(("globex-corp", "/x"), (m.ParseKey("globex-corp:/x")!.Value.Site.Id, m.ParseKey("globex-corp:/x")!.Value.Route));
        Assert.True(m.ParseKey("/x")!.Value.Site.IsDefault);
        Assert.Null(m.ParseKey("nope:/x"));

        Assert.Equal("acme", m.ForHost("WWW.ACME.TEST")!.Id);
        Assert.Equal("globex-corp", m.ForHost("shop.globex.test")!.Id);
        Assert.Null(m.ForHost("globex.test"));                                                    // the wildcard needs a subdomain
        Assert.Null(m.ForHost("other.test"));
        Assert.Equal("globex-corp", m.ById("Globex Corp")!.Id);

        var o = new KeystoneOptions();
        Assert.Equal("globex-corp", m.Owning("/keystone/content/Globex Corp/Data/x", o)!.Id);
        Assert.Equal("globex-corp", m.Owning("/keystone/media library/Globex Corp/logo", o)!.Id);
        Assert.Equal("micro", m.Owning("/keystone/content/Home/Micro/Offer", o)!.Id);
        Assert.Equal("acme", m.Owning("/keystone/content/Home/About", o)!.Id);
        Assert.Null(m.Owning("/keystone/layout/Renderings", o));
    }

    [Theory]
    [InlineData("https://www.Acme.com:443/x", "www.acme.com")]
    [InlineData(" shop.localhost:5080 ", "shop.localhost")]
    [InlineData("*.Example.com", "*.example.com")]
    public void Host_names_are_normalized(string input, string expected) => Assert.Equal(expected, SiteService.NormalizeHost(input));

    [Fact]
    public void Without_definitions_the_configured_site_is_the_only_one()
    {
        var o = new KeystoneOptions { SiteRoot = "/keystone/content/Home" };
        Assert.Equal("/about", o.RouteFor("/keystone/content/Home/About"));
        o.SiteRoot = "/keystone/content/Site";
        Assert.Equal("/", o.RouteFor("/keystone/content/Site"));
        Assert.Null(o.RouteFor("/keystone/content/Home/About"));
    }
}

public class MultiSiteTests
{
    private static async Task<(TestHost H, UserContext Admin, SiteView Globex)> SetupAsync()
    {
        var h = new TestHost();
        var admin = await h.UserAsync("admin");
        var globex = await h.Get<SiteService>().CreateAsync(admin, new NewSite("Globex", ["globex.test", "www.globex.test"], "https://www.globex.test"));
        await ApproveAsync(h, globex.HomeId!.Value);
        return (h, admin, globex);
    }

    private static async Task<Item> PageAsync(TestHost h, UserContext admin, string parentPath, string name)
    {
        var parent = await h.ItemAsync(parentPath);
        var home = await h.ItemAsync("/keystone/content/Home");
        var page = await h.Content.CreateAsync(admin, parent.Id, home.TemplateId, name, "en");
        await h.Content.UpdateLayoutAsync(admin, page.Id, await h.LayoutOf(home));
        await ApproveAsync(h, page.Id);
        return page;
    }

    // Pages use workflow: approve the latest version so publishing sends it.
    private static async Task ApproveAsync(TestHost h, Guid id)
    {
        var admin = await h.UserAsync("admin");
        var v = (await h.Store.GetVersionsAsync(id, "en")).MaxBy(x => x.Number)!;
        if (v.State == WorkflowState.Draft) await h.Content.WorkflowAsync(admin, id, "en", v.Number, "submit");
        if (v.State != WorkflowState.Approved && v.State != WorkflowState.None) await h.Content.WorkflowAsync(admin, id, "en", v.Number, "approve");
    }

    [Fact]
    public async Task A_new_site_gets_its_own_tree_routes_and_layout_json()
    {
        var (h, admin, globex) = await SetupAsync();
        using var _ = h;
        Assert.Equal("globex", globex.SiteId);
        Assert.False(globex.IsDefault);
        foreach (var path in new[] { "/keystone/content/Globex/Home", "/keystone/content/Globex/Home/Data", "/keystone/media library/Globex",
                     "/keystone/forms/Globex", "/keystone/aliases/Globex", "/keystone/sites/Globex", "/keystone/sites/acme" })
            Assert.NotNull(await h.ItemAsync(path));
        await Assert.ThrowsAsync<KeystoneException>(() => h.Get<SiteService>().CreateAsync(admin, new NewSite("Globex", [], null)));        // taken
        await Assert.ThrowsAsync<KeystoneException>(() => h.Get<SiteService>().CreateAsync(admin, new NewSite("Other", ["globex.test"], null))); // host taken
        await Assert.ThrowsAsync<KeystoneException>(() => h.Get<SiteService>().CreateAsync(admin, new NewSite("Bad", ["not a host!"], null)));
        var dev = await h.UserAsync("dev");
        await Assert.ThrowsAsync<KeystoneException>(() => h.Get<SiteService>().CreateAsync(dev, new NewSite("X", [], null)));

        var about = await PageAsync(h, admin, "/keystone/content/Globex/Home", "About");
        Assert.Equal("globex:/about", (await h.Content.DetailAsync(admin, about.Id, "en")).Route);

        // A link from an Acme page to the Globex page becomes Globex's full address.
        var services = await h.ItemAsync("/keystone/content/Home/Services");
        var sv = (await h.Store.GetVersionsAsync(services.Id, "en")).Last();
        await h.Content.UpdateFieldsAsync(admin, services.Id, "en", sv.Number,
            new Dictionary<string, string?> { ["Body"] = $"<p>See <a href=\"item:{about.Id}\">Globex</a>.</p>" });
        await ApproveAsync(h, services.Id);

        await h.PublishAsync("/keystone/content", deep: true);
        await h.PublishAsync("/keystone/sites", deep: true);
        Assert.NotNull(await h.Store.GetRouteAsync("globex:/", "en"));
        Assert.NotNull(await h.Store.GetRouteAsync("globex:/about", "en"));
        Assert.NotNull(await h.Store.GetRouteAsync("/about", "en"));                               // Acme keeps its routes
        Assert.Null(await h.Store.GetRouteAsync("/globex/home", "en"));

        var json = await h.RouteJsonAsync("globex:/about");
        Assert.Equal("Globex", json!["keystone"]!["context"]!["site"]!["name"]!.ToString());
        Assert.Equal("/about", json["keystone"]!["context"]!["itemPath"]!.ToString());
        Assert.Equal("acme", (await h.RouteJsonAsync("/about"))!["keystone"]!["context"]!["site"]!["name"]!.ToString());
        var body = (await h.RouteJsonAsync("/services"))!["keystone"]!["route"]!["fields"]!["Body"]!["value"]!.ToString();
        Assert.Contains("href=\"https://www.globex.test/about\"", body);

        // Delivery reads the published definitions: hosts pick the site.
        var web = await SiteService.LoadAsync(new WebContentSource(h.Store, h.Get<TemplateService>()), h.Get<KeystoneOptions>());
        Assert.Equal("globex", web.ForHost("www.globex.test")!.Id);
        Assert.True(web.Default.IsDefault);
        Assert.Equal("acme", web.Default.Id);
    }

    [Fact]
    public async Task Users_limited_to_a_site_only_see_that_site()
    {
        var (h, admin, _) = await SetupAsync();
        using var __ = h;
        var users = h.Get<UserService>();
        var u = await users.CreateAsync(admin, new UserInput("globex-author", "Globex Author", "ga@example.invalid", Roles.Author, true, "Strong-Pass-123", ["Globex"]));
        Assert.Equal(new[] { "globex" }, u.Sites.ToArray());
        await Assert.ThrowsAsync<KeystoneException>(() => users.UpdateAsync(admin, u.Id, new UserInput(null, null, null, null, null, null, ["nope"])));

        var ctx = new UserContext(u.Id, u.UserName, u.FullName, u.Role, u.Sites);
        var access = h.Get<AccessService>();
        Assert.False(await access.IsVisibleAsync(ctx, (await h.ItemAsync("/keystone/content/Home")).Id));
        Assert.False(await access.IsVisibleAsync(ctx, (await h.ItemAsync("/keystone/content/Home/About")).Id));
        Assert.True(await access.IsVisibleAsync(ctx, (await h.ItemAsync("/keystone/content/Globex/Home")).Id));
        Assert.True(await access.IsVisibleAsync(ctx, (await h.ItemAsync("/keystone/media library/Globex")).Id));
        Assert.True(await access.IsVisibleAsync(ctx, (await h.ItemAsync("/keystone/content")).Id));            // shared
        Assert.True(await access.IsVisibleAsync(ctx, (await h.ItemAsync("/keystone/media library")).Id));
        Assert.False(await access.CanAsync(ctx, Right.Write, (await h.ItemAsync("/keystone/content/Home/About")).Id));
        var acmeAbout = (await h.ItemAsync("/keystone/content/Home/About")).Id;
        await Assert.ThrowsAsync<KeystoneException>(() => h.Content.DetailAsync(ctx, acmeAbout, "en"));

        var everyone = new UserContext(u.Id, u.UserName, u.FullName, u.Role, []);
        Assert.True(await access.IsVisibleAsync(everyone, (await h.ItemAsync("/keystone/content/Home")).Id));
    }

    [Fact]
    public async Task Each_site_can_have_the_same_alias()
    {
        var (h, admin, _) = await SetupAsync();
        using var __ = h;
        var aliases = h.Get<AliasService>();
        var acmeAbout = await h.ItemAsync("/keystone/content/Home/About");
        var globexAbout = await PageAsync(h, admin, "/keystone/content/Globex/Home", "About");
        var a1 = await aliases.CreateAsync(admin, acmeAbout.Id, "team", false);
        var a2 = await aliases.CreateAsync(admin, globexAbout.Id, "team", false);
        Assert.Equal("Globex", a2.Folder);                                                         // in the site's aliases folder
        await Assert.ThrowsAsync<KeystoneException>(() => aliases.CreateAsync(admin, globexAbout.Id, "team", true));
        await Assert.ThrowsAsync<KeystoneException>(() => aliases.CreateAsync(admin, globexAbout.Id, "about", false));   // Globex's own /about

        await h.PublishAsync("/keystone/content", deep: true);
        await h.PublishAsync("/keystone/aliases", deep: true);
        await h.PublishAsync("/keystone/sites", deep: true);
        var o = h.Get<KeystoneOptions>();
        var web = await AliasService.LoadAsync(new WebContentSource(h.Store, h.Get<TemplateService>()), o);
        Assert.Equal(acmeAbout.Id, AliasService.Resolve(web, "/team", "acme")!.Value.Alias.TargetId);
        Assert.Equal(globexAbout.Id, AliasService.Resolve(web, "/team", "globex")!.Value.Alias.TargetId);
        Assert.Equal("/about", AliasService.Resolve(web, "/team", "globex")!.Value.Route);
        Assert.NotEqual(a1.Id, a2.Id);
    }
}
