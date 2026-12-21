using System.Text.Json.Nodes;
using Keystone.Core;
using Keystone.Core.Data;
using Keystone.Core.Domain;
using Keystone.Core.Publishing;
using Keystone.Core.Search;
using Keystone.Core.Seeding;
using Keystone.Core.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Keystone.Tests;

/// <summary>A seeded Keystone instance on a throwaway file store.</summary>
public sealed class TestHost : IDisposable
{
    public ServiceProvider Services { get; }
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "keystone-tests-" + Guid.NewGuid().ToString("N"));
    public const string Password = "Test-Password-123";

    public TestHost()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Keystone:Seed:AdminPassword"] = Password, ["Keystone:Seed:DemoPassword"] = Password, ["Keystone:DeliveryBaseUrl"] = "https://cd.test"
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddKeystoneFileStore(_folder);
        services.AddKeystoneCore(config);
        Services = services.BuildServiceProvider();
        Get<Seeder>().SeedIfEmptyAsync().GetAwaiter().GetResult();
    }

    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();
    public IKeystoneStore Store => Get<IKeystoneStore>();
    public ContentService Content => Get<ContentService>();

    public async Task<UserContext> UserAsync(string name)
    {
        var u = (await Store.FindUserByNameAsync(UserService.Qualify(name)))!;
        return new UserContext(u.Id, u.UserName, u.FullName, u.Role);
    }

    public async Task<Item> ItemAsync(string path) => (await Get<ItemTree>().FindByPathAsync(path))!;
    /// <summary>An item's shared layout as it is now in master: its template's layout plus the item's own changes.</summary>
    public async Task<LayoutDefinition> LayoutOf(Item item) =>
        LayoutMerge.Apply(await Get<TemplateService>().TemplateLayoutAsync(item.TemplateId), (await Store.GetItemAsync(item.Id))!.Layout);

    public async Task PublishAsync(string path, bool deep = false, params string[] langs)
    {
        var job = await Get<PublishService>().EnqueueAsync(await UserAsync("admin"), (await ItemAsync(path)).Id, deep, true, langs.Length == 0 ? ["en"] : langs);
        await Get<PublishService>().RunAsync(job);
    }

    public async Task<JsonNode?> RouteJsonAsync(string route, string lang = "en") =>
        await Store.GetRouteAsync(route, lang) is { } r ? JsonNode.Parse(r.Json) : null;

    public void Dispose()
    {
        Services.Dispose();
        try { Directory.Delete(_folder, true); } catch (IOException) { }
    }
}

public class SecurityTests
{
    [Fact]
    public async Task Authors_can_view_home_but_not_edit_it_and_can_edit_news()
    {
        using var h = new TestHost();
        var dev = await h.UserAsync("dev");
        var access = h.Get<AccessService>();
        var home = await h.ItemAsync("/keystone/content/Home");
        var news = await h.ItemAsync("/keystone/content/Home/News");
        var article = await h.ItemAsync("/keystone/content/Home/News/Spring launch");
        Assert.True(await access.CanAsync(dev, Right.Read, home.Id));
        Assert.False(await access.CanAsync(dev, Right.Write, home.Id));
        Assert.True(await access.CanAsync(dev, Right.Write, news.Id));
        Assert.True(await access.CanAsync(dev, Right.Write, article.Id), "rights inherit down the tree");
    }

    [Fact]
    public async Task A_hidden_branch_is_hidden_with_all_its_children()
    {
        using var h = new TestHost();
        var dev = await h.UserAsync("dev");
        var renderings = await h.ItemAsync("/keystone/layout/Renderings");
        Assert.False(await h.Get<AccessService>().IsVisibleAsync(dev, renderings.Id));
        var root = await h.ItemAsync("/keystone");
        var names = (await h.Content.ChildrenAsync(dev, root.Id, "en")).Select(n => n.Name).ToList();
        Assert.DoesNotContain("layout", names);
        Assert.Contains("content", names);
        await Assert.ThrowsAsync<KeystoneException>(() => h.Content.DetailAsync(dev, renderings.Id, "en"));
    }

    [Fact]
    public async Task A_user_rule_beats_the_role_rule_on_the_same_item()
    {
        using var h = new TestHost();
        var admin = await h.UserAsync("admin");
        var dev = await h.UserAsync("dev");
        var home = await h.ItemAsync("/keystone/content/Home");
        var access = h.Get<AccessService>();
        var existing = await access.RulesForItemAsync(home.Id);
        await access.ReplaceRulesAsync(admin, home.Id, [.. existing, new AccessRule { Account = "user:" + dev.Id, Write = true }]);
        Assert.True(await access.CanAsync(dev, Right.Write, home.Id));
        var maria = await h.UserAsync("maria");
        Assert.True(await access.CanAsync(maria, Right.Write, home.Id), "Approvers have no rule, so they inherit allow");
    }

    [Fact]
    public async Task Only_admins_can_change_security()
    {
        using var h = new TestHost();
        var maria = await h.UserAsync("maria");
        var home = await h.ItemAsync("/keystone/content/Home");
        var ex = await Assert.ThrowsAsync<KeystoneException>(() => h.Get<AccessService>().ReplaceRulesAsync(maria, home.Id, []));
        Assert.Equal(403, ex.Status);
    }
}

public class WorkflowTests
{
    [Fact]
    public async Task Editing_an_approved_version_creates_a_new_draft()
    {
        using var h = new TestHost();
        var maria = await h.UserAsync("maria");
        var about = await h.ItemAsync("/keystone/content/Home/About");
        var v = await h.Content.UpdateFieldsAsync(maria, about.Id, "en", 1, new Dictionary<string, string?> { ["Title"] = "About us now" });
        Assert.Equal(2, v);
        var versions = await h.Store.GetVersionsAsync(about.Id, "en");
        Assert.Equal(WorkflowState.Approved, versions[0].State);
        Assert.Equal("About Acme", versions[0].Fields["Title"]);
        Assert.Equal(WorkflowState.Draft, versions[1].State);
        Assert.Equal("About us now", versions[1].Fields["Title"]);
    }

    [Fact]
    public async Task Authors_submit_and_approvers_approve()
    {
        using var h = new TestHost();
        var dev = await h.UserAsync("dev");
        var maria = await h.UserAsync("maria");
        var article = await h.ItemAsync("/keystone/content/Home/News/Spring launch");
        var ex = await Assert.ThrowsAsync<KeystoneException>(() => h.Content.WorkflowAsync(dev, article.Id, "en", 1, "approve"));
        Assert.Equal(403, ex.Status);
        Assert.Equal(WorkflowState.Approved, await h.Content.WorkflowAsync(maria, article.Id, "en", 1, "approve"));
    }

    [Fact]
    public async Task Versions_awaiting_approval_are_locked_for_authors()
    {
        using var h = new TestHost();
        var dev = await h.UserAsync("dev");
        var article = await h.ItemAsync("/keystone/content/Home/News/Spring launch");
        var ex = await Assert.ThrowsAsync<KeystoneException>(() =>
            h.Content.UpdateFieldsAsync(dev, article.Id, "en", 1, new Dictionary<string, string?> { ["Title"] = "x" }));
        Assert.Equal(409, ex.Status);
    }

    [Fact]
    public async Task Null_resets_a_field_to_its_standard_value()
    {
        using var h = new TestHost();
        var admin = await h.UserAsync("admin");
        var consulting = await h.ItemAsync("/keystone/content/Home/Services/Consulting");
        await h.Content.UpdateFieldsAsync(admin, consulting.Id, "en", 1, new Dictionary<string, string?> { ["MetaTitle"] = "Custom", ["ShowInNav"] = "0" });
        await h.Content.UpdateFieldsAsync(admin, consulting.Id, "en", 1, new Dictionary<string, string?> { ["MetaTitle"] = null });
        var detail = await h.Content.DetailAsync(admin, consulting.Id, "en");
        var meta = detail.Fields.Single(f => f.Name == "MetaTitle");
        Assert.True(meta.IsStandardValue);
        Assert.Equal("Consulting | Acme", meta.Value);
        Assert.Equal("", detail.Fields.Single(f => f.Name == "ShowInNav").Value);
    }

    [Fact]
    public async Task Creating_items_follows_insert_options_and_names_are_unique()
    {
        using var h = new TestHost();
        var dev = await h.UserAsync("dev");
        var news = await h.ItemAsync("/keystone/content/Home/News");
        var templates = h.Get<TemplateService>();
        var article = (await templates.FindByNameAsync("Article"))!;
        var image = (await templates.FindByNameAsync("Image"))!;
        var item = await h.Content.CreateAsync(dev, news.Id, article.Id, "Winter update", "en");
        Assert.Equal("/keystone/content/Home/News/Winter update", item.Path);
        Assert.NotNull(item.Layout);
        await Assert.ThrowsAsync<KeystoneException>(() => h.Content.CreateAsync(dev, news.Id, article.Id, "winter update", "en"));
        await Assert.ThrowsAsync<KeystoneException>(() => h.Content.CreateAsync(dev, news.Id, image.Id, "Photo", "en"));
        var home = await h.ItemAsync("/keystone/content/Home");
        var denied = await Assert.ThrowsAsync<KeystoneException>(() => h.Content.CreateAsync(dev, home.Id, article.Id, "Nope", "en"));
        Assert.Equal(403, denied.Status);
    }
}

public class LayoutRuleTests
{
    private static async Task<(TestHost h, UserContext admin, Item home)> SetupAsync()
    {
        var h = new TestHost();
        return (h, await h.UserAsync("admin"), await h.ItemAsync("/keystone/content/Home"));
    }

    [Fact]
    public async Task A_rendering_not_allowed_in_a_placeholder_is_rejected()
    {
        var (h, admin, home) = await SetupAsync();
        using var _ = h;
        var layout = await h.LayoutOf(home);
        layout.Renderings.Add(new RenderingReference { Placeholder = "header", Rendering = "Rich Text" });
        var ex = await Assert.ThrowsAsync<KeystoneException>(() => h.Content.UpdateLayoutAsync(admin, home.Id, layout));
        Assert.Contains("isn't allowed in header", ex.Message);
    }

    [Fact]
    public async Task The_maximum_per_placeholder_is_enforced()
    {
        var (h, admin, home) = await SetupAsync();
        using var _ = h;
        var hero = (await h.ItemAsync("/keystone/content/Home/Data/Home Hero")).Id;
        var layout = await h.LayoutOf(home);
        layout.Renderings.Add(new RenderingReference { Placeholder = "header", Rendering = "Hero", DataSource = hero });
        await h.Content.UpdateLayoutAsync(admin, home.Id, layout);
        var full = await h.LayoutOf(home);
        full.Renderings.Add(new RenderingReference { Placeholder = "header", Rendering = "Hero", DataSource = hero });
        var ex = await Assert.ThrowsAsync<KeystoneException>(() => h.Content.UpdateLayoutAsync(admin, home.Id, full));
        Assert.Contains("at most 2", ex.Message);
    }

    [Fact]
    public async Task Datasources_must_match_the_rendering_template()
    {
        var (h, admin, home) = await SetupAsync();
        using var _ = h;
        var layout = await h.LayoutOf(home);
        layout.Renderings.Add(new RenderingReference { Placeholder = "main", Rendering = "Hero", DataSource = home.Id });
        var ex = await Assert.ThrowsAsync<KeystoneException>(() => h.Content.UpdateLayoutAsync(admin, home.Id, layout));
        Assert.Contains("Hero template", ex.Message);
    }

    [Fact]
    public async Task Existing_components_stay_when_rules_tighten()
    {
        var (h, admin, home) = await SetupAsync();
        using var _ = h;
        var header = await h.ItemAsync("/keystone/layout/Placeholder Settings/header");
        await h.Content.UpdateFieldsAsync(admin, header.Id, "en", 1, new Dictionary<string, string?> { ["AllowedRenderings"] = "Hero" });
        var layout = await h.LayoutOf(home);
        layout.Layout = "Landing Layout";
        await h.Content.UpdateLayoutAsync(admin, home.Id, layout); // Navigation is still in header: allowed to stay
        Assert.Equal("Landing Layout", (await h.LayoutOf(home)).Layout);
    }
}

public class PublishingTests
{
    [Fact]
    public async Task Seeding_publishes_approved_content_only()
    {
        using var h = new TestHost();
        var home = await h.ItemAsync("/keystone/content/Home");
        Assert.Equal(1, (await h.Store.GetPublishedAsync(home.Id, "en"))!.Version);
        var consulting = await h.ItemAsync("/keystone/content/Home/Services/Consulting");
        Assert.Null(await h.Store.GetPublishedAsync(consulting.Id, "en"));
        var json = (await h.RouteJsonAsync("/"))!;
        Assert.Equal("Welcome to Acme", json["keystone"]!["route"]!["fields"]!["Title"]!["value"]!.ToString());
        Assert.NotNull(await h.RouteJsonAsync("/", "fr-CA"));
    }

    [Fact]
    public async Task Publishing_a_child_rebuilds_pages_that_list_it()
    {
        using var h = new TestHost();
        var admin = await h.UserAsync("admin");
        var consulting = await h.ItemAsync("/keystone/content/Home/Services/Consulting");
        await h.Content.WorkflowAsync(admin, consulting.Id, "en", 1, "submit");
        await h.Content.WorkflowAsync(admin, consulting.Id, "en", 1, "approve");
        var before = (await h.RouteJsonAsync("/services"))!["keystone"]!["route"]!["placeholders"]!["main"]!.ToJsonString();
        Assert.DoesNotContain("Consulting", before);
        await h.PublishAsync("/keystone/content/Home/Services/Consulting");
        var after = (await h.RouteJsonAsync("/services"))!["keystone"]!["route"]!["placeholders"]!["main"]!.ToJsonString();
        Assert.Contains("Consulting", after);
        Assert.NotNull(await h.RouteJsonAsync("/services/consulting"));
    }

    [Fact]
    public async Task Changing_a_nav_title_updates_navigation_on_every_page()
    {
        using var h = new TestHost();
        var admin = await h.UserAsync("admin");
        var about = await h.ItemAsync("/keystone/content/Home/About");
        var v = await h.Content.UpdateFieldsAsync(admin, about.Id, "en", 1, new Dictionary<string, string?> { ["NavTitle"] = "Our story" });
        await h.Content.WorkflowAsync(admin, about.Id, "en", v, "submit");
        await h.Content.WorkflowAsync(admin, about.Id, "en", v, "approve");
        await h.PublishAsync("/keystone/content/Home/About");
        Assert.Contains("Our story", (await h.RouteJsonAsync("/news"))!.ToJsonString());
        Assert.Contains("Our story", (await h.RouteJsonAsync("/"))!.ToJsonString());
    }

    [Fact]
    public async Task Unpublished_parents_block_children_and_deleted_items_leave_web()
    {
        using var h = new TestHost();
        var admin = await h.UserAsync("admin");
        var news = await h.ItemAsync("/keystone/content/Home/News");
        var templates = h.Get<TemplateService>();
        var folder = await h.Content.CreateAsync(admin, news.Id, (await templates.FindByNameAsync("Page"))!.Id, "Archive", "en");
        var child = await h.Content.CreateAsync(admin, folder.Id, (await templates.FindByNameAsync("Page"))!.Id, "Old post", "en");
        await h.Content.WorkflowAsync(admin, child.Id, "en", 1, "submit");
        await h.Content.WorkflowAsync(admin, child.Id, "en", 1, "approve");
        var job = await h.Get<PublishService>().EnqueueAsync(admin, child.Id, false, false, ["en"]);
        await h.Get<PublishService>().RunAsync(job);
        Assert.Equal("Parent item is not published", job.Results.Single(r => r.ItemId == child.Id).Message);

        var about = await h.ItemAsync("/keystone/content/Home/About");
        Assert.NotNull(await h.RouteJsonAsync("/about"));
        await h.Content.DeleteAsync(admin, about.Id);
        await h.PublishAsync("/keystone/content/Home");
        Assert.Null(await h.Store.GetPublishedAsync(about.Id, "en"));
        Assert.Null(await h.RouteJsonAsync("/about"));
        Assert.DoesNotContain("About us", (await h.RouteJsonAsync("/"))!.ToJsonString());
    }

    [Fact]
    public async Task Authors_cannot_publish()
    {
        using var h = new TestHost();
        var dev = await h.UserAsync("dev");
        var news = await h.ItemAsync("/keystone/content/Home/News");
        var ex = await Assert.ThrowsAsync<KeystoneException>(() => h.Get<PublishService>().EnqueueAsync(dev, news.Id, false, true, ["en"]));
        Assert.Equal(403, ex.Status);
    }

    [Fact]
    public async Task Layout_json_uses_keystone_field_shapes()
    {
        using var h = new TestHost();
        var route = (await h.RouteJsonAsync("/"))!["keystone"]!["route"]!;
        Assert.True(route["fields"]!["ShowInNav"]!["value"]!.GetValue<bool>());
        Assert.Contains("https://cd.test/-/media/", route["fields"]!["HeroImage"]!["value"]!["src"]!.ToString());
        var main = route["placeholders"]!["main"]!.AsArray();
        Assert.Equal("Hero", main[0]!["componentName"]!.ToString());
        Assert.Equal("Content that ships on time", main[0]!["fields"]!["Heading"]!["value"]!.ToString());
        var nav = route["placeholders"]!["header"]![0]!["fields"]!["items"]!.AsArray();
        Assert.True(nav.Count >= 3);
    }

    [Fact]
    public async Task Publishing_updates_the_web_search_index()
    {
        using var h = new TestHost();
        await h.Get<SearchBootstrapper>().RebuildAsync(false, true);
        var search = h.Get<ISearchIndex>();
        var hits = await search.SearchAsync(new SearchQuery { Text = "enterprise", Language = "en", PagesOnly = true });
        Assert.Equal("/about", Assert.Single(hits.Hits).Route);
    }
}

public class UserTests
{
    [Fact]
    public async Task Users_sign_in_with_their_password_and_disabled_users_cannot()
    {
        using var h = new TestHost();
        var users = h.Get<UserService>();
        Assert.NotNull(await users.AuthenticateAsync("dev", TestHost.Password));
        Assert.Null(await users.AuthenticateAsync("dev", "wrong-password-1"));
        var admin = await h.UserAsync("admin");
        var dev = await h.UserAsync("dev");
        await users.UpdateAsync(admin, dev.Id, new UserInput(null, null, null, null, false, null));
        Assert.Null(await users.AuthenticateAsync("dev", TestHost.Password));
    }

    [Fact]
    public async Task The_last_admin_cannot_be_removed_or_demoted()
    {
        using var h = new TestHost();
        var users = h.Get<UserService>();
        var admin = await h.UserAsync("admin");
        var ex = await Assert.ThrowsAsync<KeystoneException>(() => users.UpdateAsync(admin, admin.Id, new UserInput(null, null, null, Roles.Author, null, null)));
        Assert.Contains("at least one enabled Admin", ex.Message);
        await Assert.ThrowsAsync<KeystoneException>(() => users.DeleteAsync(admin, admin.Id));
    }

    [Fact]
    public async Task New_users_need_unique_names_valid_emails_and_long_passwords()
    {
        using var h = new TestHost();
        var users = h.Get<UserService>();
        var admin = await h.UserAsync("admin");
        var created = await users.CreateAsync(admin, new UserInput("jsmith", "Jordan Smith", "jordan@acme.example", Roles.Approver, null, "long-enough-pw"));
        Assert.Equal("keystone\\jsmith", created.UserName);
        await Assert.ThrowsAsync<KeystoneException>(() => users.CreateAsync(admin, new UserInput("jsmith", "J", "j2@acme.example", Roles.Author, null, "long-enough-pw")));
        await Assert.ThrowsAsync<KeystoneException>(() => users.CreateAsync(admin, new UserInput("kim", "Kim", "not-an-email", Roles.Author, null, "long-enough-pw")));
        await Assert.ThrowsAsync<KeystoneException>(() => users.CreateAsync(admin, new UserInput("kim", "Kim", "kim@acme.example", Roles.Author, null, "short")));
        var maria = await h.UserAsync("maria");
        await Assert.ThrowsAsync<KeystoneException>(() => users.CreateAsync(maria, new UserInput("lee", "Lee", "lee@acme.example", Roles.Author, null, "long-enough-pw")));
    }
}

public class SolrTests
{
    [Fact]
    public void User_text_is_escaped_and_filters_are_applied()
    {
        var p = SolrSearchIndex.BuildParameters(new SearchQuery { Text = "c# (beta)", Language = "fr-CA", Template = "Article", PathPrefix = "/keystone/content/Home/News", Page = 2, PageSize = 5 });
        Assert.Equal("c# \\(beta\\)", p.First(x => x.Key == "q").Value);
        var fq = p.Where(x => x.Key == "fq").Select(x => x.Value).ToList();
        Assert.Contains("lang_s:\"fr-CA\"", fq);
        Assert.Contains("template_s:\"Article\"", fq);
        Assert.Contains("path_s:\\/keystone\\/content\\/home\\/news\\/*", fq);
        Assert.Equal("5", p.First(x => x.Key == "start").Value);
    }

    [Fact]
    public void Solr_responses_are_parsed_with_highlights()
    {
        var id = Guid.NewGuid();
        var json = JsonNode.Parse("""
            {"response":{"numFound":1,"docs":[{"item_id_s":"ID","lang_s":"en","name_s":"About","title_t":"About Acme","route_s":"/about",
              "path_s":"/keystone/content/home/about","template_s":"Page","updated_dt":"2026-12-01T10:00:00Z","content_t":"Founded to make content simple."}]},
             "highlighting":{"ID|en":{"content_t":["Founded to make content simple."]}}}
            """.Replace("ID", id.ToString("N")))!;
        var result = SolrSearchIndex.Parse(json);
        Assert.Equal(1L, result.Total);
        var hit = Assert.Single(result.Hits);
        Assert.Equal(id, hit.ItemId);
        Assert.Equal("/about", hit.Route);
        Assert.Equal("Founded to make content simple.", hit.Snippet);
    }
}
