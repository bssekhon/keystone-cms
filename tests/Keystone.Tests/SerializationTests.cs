using Keystone.Core.Domain;
using Keystone.Core.Serialization;
using Keystone.Core.Services;
using Xunit;

namespace Keystone.Tests;

public class SerializationTests
{
    private static string NewFolder() => Path.Combine(Path.GetTempPath(), "keystone-ser-" + Guid.NewGuid().ToString("N"));
    private static string ModuleIn(string folder) => Path.Combine(folder, SerializationModule.DefaultFileName);

    [Fact]
    public async Task Seeded_ids_are_the_same_in_every_environment()
    {
        using var a = new TestHost();
        using var b = new TestHost();
        Assert.Equal((await a.ItemAsync("/keystone/content/Home/About")).Id, (await b.ItemAsync("/keystone/content/Home/About")).Id);
        Assert.Equal(string.Join(",", (await a.Store.GetTemplatesAsync()).Select(t => t.Id).Order()), string.Join(",", (await b.Store.GetTemplatesAsync()).Select(t => t.Id).Order()));
    }

    [Fact]
    public async Task Pull_writes_a_folder_per_include_and_is_stable()
    {
        using var a = new TestHost();
        var folder = NewFolder();
        try
        {
            var first = await a.Get<SerializationService>().PullAsync(ModuleIn(folder));
            Assert.False(first.HasErrors);
            Assert.True(File.Exists(Path.Combine(folder, "items", "content", "content", "Home", "About.json")));
            Assert.True(File.Exists(Path.Combine(folder, "items", "media", "media library", "hero-team.media")));
            Assert.True(File.Exists(Path.Combine(folder, "templates", "Page.json")));
            var json = await File.ReadAllTextAsync(Path.Combine(folder, "items", "content", "content", "Home", "About.json"));
            Assert.Contains("\"Title\": \"About Acme\"", json);
            Assert.DoesNotContain("\r\n", json);

            var second = await a.Get<SerializationService>().PullAsync(ModuleIn(folder));
            Assert.Empty(second.Changes);
            Assert.Equal(first.Changes.Count - 1, second.Unchanged); // everything but the module file it created
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task Push_brings_another_environment_in_line()
    {
        using var dev = new TestHost();
        using var prod = new TestHost();
        var folder = NewFolder();
        try
        {
            var admin = await dev.UserAsync("admin");
            var about = await dev.ItemAsync("/keystone/content/Home/About");
            await dev.Content.UpdateFieldsAsync(admin, about.Id, "en", 1, new Dictionary<string, string?> { ["Title"] = "About us (from dev)" });
            var page = (await dev.Store.GetTemplatesAsync()).Single(t => t.Name == "Page");
            var careers = await dev.Content.CreateAsync(admin, (await dev.ItemAsync("/keystone/content/Home")).Id, page.Id, "Careers", "en");
            await dev.Content.DeleteAsync(admin, (await dev.ItemAsync("/keystone/content/Home/Services/Consulting")).Id);
            var news = await dev.ItemAsync("/keystone/content/Home/News");
            var maria = await dev.UserAsync("maria");
            await dev.Store.ReplaceAccessRulesAsync(news.Id, [new AccessRule { ItemId = news.Id, Account = "user:" + maria.Id, Write = false }]);

            Assert.False((await dev.Get<SerializationService>().PullAsync(ModuleIn(folder))).HasErrors);

            var ser = prod.Get<SerializationService>();
            var preview = await ser.PushAsync(ModuleIn(folder), whatIf: true);
            Assert.False(preview.HasErrors);
            Assert.True(preview.Changes.Any(c => c.Kind == ChangeKind.Create && c.Path == "/keystone/content/Home/Careers"));
            Assert.True(preview.Changes.Any(c => c.Kind == ChangeKind.Delete && c.Path == "/keystone/content/Home/Services/Consulting"));
            Assert.True(preview.Changes.Any(c => c.Kind == ChangeKind.Update && c.Path == "/keystone/content/Home/About" && c.Detail == "versions en"));
            Assert.True((await prod.ItemAsync("/keystone/content/Home/Careers")) is null); // preview wrote nothing

            var push = await ser.PushAsync(ModuleIn(folder), whatIf: false);
            Assert.False(push.HasErrors);
            Assert.Equal(preview.Changes.Count, push.Changes.Count);

            Assert.Equal(careers.Id, (await prod.ItemAsync("/keystone/content/Home/Careers")).Id);
            Assert.True((await prod.ItemAsync("/keystone/content/Home/Services/Consulting")) is null);
            var versions = await prod.Store.GetVersionsAsync(about.Id, "en");
            Assert.Equal("About us (from dev)", versions.Single(v => v.Number == 2).Fields["Title"]);
            Assert.Equal(WorkflowState.Draft, versions.Single(v => v.Number == 2).State);
            var rule = (await prod.Store.GetAccessRulesAsync()).Single(r => r.ItemId == news.Id);
            Assert.Equal("user:" + (await prod.UserAsync("maria")).Id, rule.Account); // matched by user name
            Assert.Equal(false, rule.Write);

            var again = await ser.PushAsync(ModuleIn(folder), whatIf: false);
            Assert.Empty(again.Changes);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task Rename_on_disk_updates_paths_below_it()
    {
        using var dev = new TestHost();
        using var prod = new TestHost();
        var folder = NewFolder();
        try
        {
            // Rename News to Newsroom in dev (store-level, as a rename feature would).
            var news = await dev.ItemAsync("/keystone/content/Home/News");
            foreach (var i in (await dev.Store.GetAllItemsAsync()).Where(i => i.Path.StartsWith(news.Path)))
            {
                if (i.Id == news.Id) i.Name = "Newsroom";
                i.Path = "/keystone/content/Home/Newsroom" + i.Path[news.Path.Length..];
                await dev.Store.SaveItemAsync(i);
            }
            dev.Get<ItemTree>().Invalidate();
            await dev.Get<SerializationService>().PullAsync(ModuleIn(folder));
            var push = await prod.Get<SerializationService>().PushAsync(ModuleIn(folder), whatIf: false);

            Assert.False(push.HasErrors);
            Assert.True(push.Changes.Any(c => c.Path == "/keystone/content/Home/Newsroom" && c.Detail == "renamed"));
            Assert.Equal(news.Id, (await prod.ItemAsync("/keystone/content/Home/Newsroom")).Id);
            Assert.True((await prod.ItemAsync("/keystone/content/Home/Newsroom/Spring launch")) is not null);
            Assert.True((await prod.ItemAsync("/keystone/content/Home/News")) is null);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task Push_writes_nothing_when_any_file_is_wrong()
    {
        using var dev = new TestHost();
        using var prod = new TestHost();
        var folder = NewFolder();
        try
        {
            var admin = await dev.UserAsync("admin");
            var about = await dev.ItemAsync("/keystone/content/Home/About");
            await dev.Content.UpdateFieldsAsync(admin, about.Id, "en", 1, new Dictionary<string, string?> { ["Title"] = "Changed" });
            await dev.Get<SerializationService>().PullAsync(ModuleIn(folder));
            await File.WriteAllTextAsync(Path.Combine(folder, "items", "content", "content", "Home", "News.json"), "{ not json");

            var push = await prod.Get<SerializationService>().PushAsync(ModuleIn(folder), whatIf: false);
            Assert.True(push.HasErrors);
            Assert.Equal(1, (await prod.Store.GetVersionsAsync(about.Id, "en")).Count);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task Push_refuses_an_include_with_no_files()
    {
        using var prod = new TestHost();
        var folder = NewFolder();
        try
        {
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(ModuleIn(folder), SerializationJson.Write(SerializationModule.CreateDefault()));
            var push = await prod.Get<SerializationService>().PushAsync(ModuleIn(folder), whatIf: false);
            Assert.True(push.HasErrors);
            Assert.True((await prod.ItemAsync("/keystone/content/Home")) is not null);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void Item_names_become_portable_file_names()
    {
        Assert.Equal("a_b_c", FileNames.Sanitize("a/b:c"));
        Assert.Equal("_CON", FileNames.Sanitize("CON"));
        Assert.Equal("Trailing", FileNames.Sanitize("Trailing. "));
        var inc = new IncludeRule { Name = "x", Path = "/a/b", Scope = SerializationScope.ItemAndChildren, Exclude = ["/a/b/skip"] };
        Assert.True(inc.Covers("/a/b"));
        Assert.True(inc.Covers("/a/b/c"));
        Assert.False(inc.Covers("/a/b/c/d"));
        Assert.False(inc.Covers("/a/b/skip"));
        Assert.False(inc.Covers("/a/bc"));
    }
}

public class WebDatabaseViewTests
{
    [Fact]
    public async Task Web_view_lists_only_published_items_and_shows_the_published_copy()
    {
        using var h = new TestHost();
        var admin = await h.UserAsync("admin");
        var home = await h.ItemAsync("/keystone/content/Home");
        var page = (await h.Store.GetTemplatesAsync()).Single(t => t.Name == "Page");
        var draft = await h.Content.CreateAsync(admin, home.Id, page.Id, "Unpublished", "en");

        var master = (await h.Content.ChildrenAsync(admin, home.Id, "en")).Select(n => n.Name).ToList();
        var web = (await h.Content.ChildrenAsync(admin, home.Id, "en", web: true)).Select(n => n.Name).ToList();
        Assert.Contains("Unpublished", master);
        Assert.DoesNotContain("Unpublished", web);
        Assert.Contains("About", web);

        var ex = await Assert.ThrowsAsync<KeystoneException>(() => h.Content.DetailAsync(admin, draft.Id, "en", web: true));
        Assert.Equal(404, ex.Status);

        // A master edit (new draft) doesn't show in web until it's approved and published.
        var about = await h.ItemAsync("/keystone/content/Home/About");
        await h.Content.UpdateFieldsAsync(admin, about.Id, "en", 1, new Dictionary<string, string?> { ["Title"] = "Draft title" });
        var live = await h.Content.DetailAsync(admin, about.Id, "en", web: true);
        Assert.Equal("About Acme", live.Fields.Single(f => f.Name == "Title").Value);
        Assert.Equal(1, live.Version);
        Assert.False(live.Rights.Write);
    }
}

public class TemplateAdminTests
{
    [Fact]
    public async Task Admin_creates_a_template_that_inherits_fields_and_can_be_inserted()
    {
        using var h = new TestHost();
        var admin = await h.UserAsync("admin");
        var templates = h.Get<TemplateService>();
        var page = (await templates.FindByNameAsync("Page"))!;
        var t = await h.Get<TemplateAdminService>().CreateAsync(admin, "  Landing   Page ", [page.Id], true, [], [page.Id]);
        Assert.Equal("Landing Page", t.Name);
        Assert.Equal(StableId.ForTemplate("Landing Page"), t.Id);
        Assert.True((await templates.FieldsAsync(t.Id)).Any(f => f.Name == "Title"));     // inherited from Page
        Assert.NotNull(await templates.DefaultLayoutAsync(t.Id));                          // and Page's layout
        Assert.Contains(t.Id, (await templates.GetAsync(page.Id))!.Definition.InsertOptions);

        // An item can now be created from it under a page.
        var home = await h.ItemAsync("/keystone/content/Home");
        var created = await h.Content.CreateAsync(admin, home.Id, t.Id, "Spring Offer", "en");
        Assert.NotNull(created);

        var svc = h.Get<TemplateAdminService>();
        await Assert.ThrowsAsync<KeystoneException>(() => svc.CreateAsync(admin, "landing page", null, false, null, null));   // duplicate
        await Assert.ThrowsAsync<KeystoneException>(() => svc.UpdateSettingsAsync(admin, page.Id, [t.Id], false, []));       // loop
        var author = new UserContext(Guid.NewGuid(), "keystone\\writer", "Writer", "Author");
        await Assert.ThrowsAsync<KeystoneException>(() => svc.CreateAsync(author, "X", null, false, null, null));
    }
}
