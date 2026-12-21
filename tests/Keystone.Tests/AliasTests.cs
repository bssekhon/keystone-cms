using Keystone.Core.Domain;
using Keystone.Core.Publishing;
using Keystone.Core.Services;
using Xunit;

namespace Keystone.Tests;

public class AliasTests
{
    [Fact]
    public void Aliases_cover_the_page_and_everything_below_it()
    {
        var promo = new AliasEntry("/promo", Guid.NewGuid(), Guid.NewGuid(), "/services", false);
        var deep = new AliasEntry("/promo/x", Guid.NewGuid(), Guid.NewGuid(), "/news/spring-launch", true);
        var home = new AliasEntry("/start", Guid.NewGuid(), Guid.NewGuid(), "/", false);
        var all = new[] { promo, deep, home };

        Assert.Equal("/services", AliasService.Resolve(all, "/promo")!.Value.Route);
        Assert.Equal("/services/consulting", AliasService.Resolve(all, "/promo/consulting")!.Value.Route);
        Assert.Equal("/services/a/b", AliasService.Resolve(all, "/promo/a/b")!.Value.Route);
        Assert.Equal("/news/spring-launch", AliasService.Resolve(all, "/promo/x")!.Value.Route);      // the longest alias wins
        Assert.True(AliasService.Resolve(all, "/promo/x")!.Value.Alias.Redirect);
        Assert.Equal("/", AliasService.Resolve(all, "/start")!.Value.Route);
        Assert.Equal("/about", AliasService.Resolve(all, "/start/about")!.Value.Route);
        Assert.Null(AliasService.Resolve(all, "/promotion"));                                          // whole segments only
        Assert.Null(AliasService.Resolve(all, "/about"));
    }

    [Fact]
    public async Task Aliases_are_validated_published_and_removed_like_items()
    {
        using var h = new TestHost();
        var admin = await h.UserAsync("admin");
        var aliases = h.Get<AliasService>();
        var services = await h.ItemAsync("/keystone/content/Home/Services");
        Assert.NotNull(await h.ItemAsync(AliasService.AliasesPath));                          // created by the seeder

        await Assert.ThrowsAsync<KeystoneException>(() => aliases.CreateAsync(admin, services.Id, "about", false));    // a page uses /about
        await Assert.ThrowsAsync<KeystoneException>(() => aliases.CreateAsync(admin, services.Id, "api/x", false));    // delivery's own paths
        await Assert.ThrowsAsync<KeystoneException>(() => aliases.CreateAsync(admin, services.Id, "fr-CA", false));    // a language prefix
        await Assert.ThrowsAsync<KeystoneException>(() => aliases.CreateAsync(admin, services.Id, "bad_name!", false));
        var templates = await h.ItemAsync(AliasService.AliasesPath);
        await Assert.ThrowsAsync<KeystoneException>(() => aliases.CreateAsync(admin, templates.Id, "x", false));       // not a page

        var promo = await aliases.CreateAsync(admin, services.Id, "/Promo/", false);
        Assert.Equal("/promo", promo.Alias);
        var sale = await aliases.CreateAsync(admin, services.Id, "summer/sale", true);
        Assert.Equal("/summer/sale", sale.Alias);
        await Assert.ThrowsAsync<KeystoneException>(() => aliases.CreateAsync(admin, services.Id, "promo", false));    // taken
        var listed = await aliases.ForPageAsync(admin, services.Id);
        Assert.Equal(2, listed.Count);
        Assert.False(listed.Any(a => a.Live));
        Assert.Equal(services.Id.ToString("D"), (await h.Store.GetVersionsAsync(promo.Id, "en")).Single().Fields[AliasService.LinkedItemField]);

        // Live once published (the path segment "summer" is an alias item without a link, so it resolves to nothing by itself).
        await h.PublishAsync("/keystone/content/Home", deep: true);
        await h.PublishAsync(AliasService.AliasesPath, deep: true);
        var web = await AliasService.LoadAsync(new WebContentSource(h.Store, h.Get<TemplateService>()), h.Get<KeystoneOptions>());
        Assert.Equal(new[] { "/promo", "/summer/sale" }, web.Select(a => a.Alias).OrderBy(a => a).ToArray());
        Assert.True(web.Single(a => a.Alias == "/summer/sale").Redirect);
        Assert.Equal("/services/consulting", AliasService.Resolve(web, "/promo/consulting")!.Value.Route);
        Assert.Null(AliasService.Resolve(web, "/summer"));
        Assert.True((await aliases.ForPageAsync(admin, services.Id)).All(a => a.Live));

        // Removing: the item goes (or is only unlinked when longer aliases sit below it); publishing takes it off the site.
        await aliases.RemoveAsync(admin, promo.Id);
        Assert.Null(await h.Store.GetItemAsync(promo.Id));
        Assert.Single(await aliases.ForPageAsync(admin, services.Id));
        await h.PublishAsync(AliasService.AliasesPath, deep: true);
        web = await AliasService.LoadAsync(new WebContentSource(h.Store, h.Get<TemplateService>()), h.Get<KeystoneOptions>());
        Assert.Equal("/summer/sale", web.Single().Alias);
    }

    [Fact]
    public async Task Droplink_fields_store_one_item_id()
    {
        using var h = new TestHost();
        var admin = await h.UserAsync("admin");
        var services = await h.ItemAsync("/keystone/content/Home/Services");
        var alias = await h.Get<AliasService>().CreateAsync(admin, services.Id, "go", false);
        var v = await h.Content.UpdateFieldsAsync(admin, alias.Id, "en", 1, new Dictionary<string, string?> { [AliasService.LinkedItemField] = "not an id" });
        Assert.Equal("", (await h.Store.GetVersionsAsync(alias.Id, "en")).Single(x => x.Number == v).Fields[AliasService.LinkedItemField]);
        Assert.Contains(FieldTypes.Droplink, FieldTypes.All);
    }

    [Fact]
    public async Task Folders_can_be_created_anywhere_and_hold_what_their_parent_allows()
    {
        using var h = new TestHost();
        var admin = await h.UserAsync("admin");
        var news = await h.ItemAsync("/keystone/content/Home/News");
        var newsDetail = await h.Content.DetailAsync(admin, news.Id, "en");
        Assert.Contains(newsDetail.InsertOptions, o => o.Id == FolderSetup.FolderTemplateId);
        var media = await h.ItemAsync("/keystone/media library");
        Assert.Contains((await h.Content.DetailAsync(admin, media.Id, "en")).InsertOptions, o => o.Id == FolderSetup.FolderTemplateId);

        var archive = await h.Content.CreateAsync(admin, news.Id, FolderSetup.FolderTemplateId, "Archive", "en");
        var inFolder = (await h.Content.DetailAsync(admin, archive.Id, "en")).InsertOptions.Select(o => o.Id).ToList();
        foreach (var o in newsDetail.InsertOptions) Assert.Contains(o.Id, inFolder);       // same as News
        var nested = await h.Content.CreateAsync(admin, archive.Id, FolderSetup.FolderTemplateId, "2025", "en");
        var article = newsDetail.InsertOptions.First(o => o.Id != FolderSetup.FolderTemplateId);
        await h.Content.CreateAsync(admin, nested.Id, article.Id, "Old story", "en");          // two folders down still allowed
    }

    [Fact]
    public async Task Alias_folders_organize_without_changing_urls()
    {
        using var h = new TestHost();
        var admin = await h.UserAsync("admin");
        var aliases = h.Get<AliasService>();
        var services = await h.ItemAsync("/keystone/content/Home/Services");
        var root = await h.ItemAsync(AliasService.AliasesPath);
        var campaigns = await h.Content.CreateAsync(admin, root.Id, FolderSetup.FolderTemplateId, "Campaigns", "en");
        var year = await h.Content.CreateAsync(admin, campaigns.Id, FolderSetup.FolderTemplateId, "2026", "en");
        Assert.Equal(new[] { "Campaigns", "Campaigns/2026" }, (await aliases.FoldersAsync(admin)).Select(f => f.Path).ToArray());

        var a = await aliases.CreateAsync(admin, services.Id, "spring", false, year.Id);
        Assert.Equal("/spring", a.Alias);
        Assert.Equal("Campaigns/2026", a.Folder);
        await Assert.ThrowsAsync<KeystoneException>(() => aliases.CreateAsync(admin, services.Id, "spring", false));       // taken, folder or not
        await Assert.ThrowsAsync<KeystoneException>(() => aliases.CreateAsync(admin, services.Id, "x", false, services.Id)); // not an alias folder

        await h.PublishAsync("/keystone/content/Home", deep: true);
        await h.PublishAsync(AliasService.AliasesPath, deep: true);
        var web = await AliasService.LoadAsync(new WebContentSource(h.Store, h.Get<TemplateService>()), h.Get<KeystoneOptions>());
        Assert.Equal("/services/consulting", AliasService.Resolve(web, "/spring/consulting")!.Value.Route);
        Assert.Null(AliasService.Resolve(web, "/campaigns"));
    }
}
