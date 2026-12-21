using Keystone.Core;
using Keystone.Core.Domain;
using Keystone.Core.Publishing;
using Keystone.Core.Services;
using Xunit;

namespace Keystone.Tests;

public class DictionaryTests
{
    private static Task<DictionaryPhrases> LiveAsync(TestHost h, SiteInfo site, string lang) =>
        DictionaryService.LoadAsync(new WebContentSource(h.Store, h.Get<TemplateService>()), h.Get<KeystoneOptions>(), site, lang);

    private static Dictionary<string, string?> P(params (string Lang, string? Phrase)[] p) => p.ToDictionary(x => x.Lang, x => x.Phrase);

    [Fact]
    public async Task Seeded_entries_are_live_per_language_and_missing_phrases_fall_back()
    {
        using var h = new TestHost();
        var o = h.Get<KeystoneOptions>();
        var site = o.Sites.Default;
        var en = await LiveAsync(h, site, "en");
        Assert.Equal("Search", en.Phrases["Nav.Search"]);
        Assert.Equal("Recherche", (await LiveAsync(h, site, "fr-CA")).Phrases["Nav.Search"]);

        var admin = await h.UserAsync("admin");
        var entry = await h.Get<DictionaryService>().CreateAsync(admin, null, "Footer.Copyright", P(("en", "© Acme"), ("fr-CA", "")));
        Assert.False(entry.Live);
        Assert.Equal("© Acme", entry.Phrases["en"]);
        Assert.False(entry.Phrases.ContainsKey("fr-CA"));                       // an empty phrase adds no version
        Assert.False((await LiveAsync(h, site, "en")).Phrases.ContainsKey("Footer.Copyright"));   // not live until published

        await h.PublishAsync(DictionaryService.DictionaryPath, deep: true, langs: ["en", "fr-CA"]);
        Assert.Equal("© Acme", (await LiveAsync(h, site, "fr-CA")).Phrases["Footer.Copyright"]);  // falls back to the default language
        Assert.True((await h.Get<DictionaryService>().ListAsync(admin, null)).Entries.Single(e => e.Key == "Footer.Copyright").Live);

        var updated = await h.Get<DictionaryService>().UpdateAsync(admin, entry.Id, P(("fr-CA", "© Acme (FR)"), ("en", null)));
        Assert.Equal("© Acme (FR)", updated.Phrases["fr-CA"]);
        Assert.Equal("© Acme", updated.Phrases["en"]);
        Assert.False(updated.Live);
        await h.PublishAsync(DictionaryService.DictionaryPath, deep: true, langs: ["en", "fr-CA"]);
        Assert.Equal("© Acme (FR)", (await LiveAsync(h, site, "fr-CA")).Phrases["Footer.Copyright"]);
    }

    [Fact]
    public async Task Keys_are_checked_and_unique_within_a_dictionary_however_entries_are_made()
    {
        using var h = new TestHost();
        var admin = await h.UserAsync("admin");
        var dict = h.Get<DictionaryService>();
        await Assert.ThrowsAsync<KeystoneException>(() => dict.CreateAsync(admin, null, "Nav.Search", P(("en", "Again"))));   // seeded key
        await Assert.ThrowsAsync<KeystoneException>(() => dict.CreateAsync(admin, null, "nav.search", P(("en", "Again"))));   // keys ignore case
        await Assert.ThrowsAsync<KeystoneException>(() => dict.CreateAsync(admin, null, "Has space", P(("en", "x"))));
        // The content tree goes through the same rules: a folder doesn't make a duplicate key acceptable.
        var folder = await h.Content.CreateAsync(admin, DictionaryService.RootId, DictionaryService.FolderTemplateId, "Buttons", "en");
        await Assert.ThrowsAsync<KeystoneException>(() => h.Content.CreateAsync(admin, folder.Id, DictionaryService.EntryTemplateId, "Search.Button", "en"));
        var ok = await h.Content.CreateAsync(admin, folder.Id, DictionaryService.EntryTemplateId, "Buttons.Close", "en");
        await Assert.ThrowsAsync<KeystoneException>(() => h.Content.RenameAsync(admin, ok.Id, "Form.Sending"));
        await Assert.ThrowsAsync<KeystoneException>(() => h.Content.RenameAsync(admin, ok.Id, "Two words"));
        await h.Content.RenameAsync(admin, ok.Id, "Buttons.Dismiss");
        Assert.Contains((await dict.ListAsync(admin, null)).Entries, e => e.Key == "Buttons.Dismiss" && e.Folder == "Buttons");
        // An Author can manage phrases too (they're content, not settings).
        var dev = await h.UserAsync("dev");
        await dict.CreateAsync(dev, null, "Author.Made", P(("en", "Hello")));
    }

    [Fact]
    public async Task A_site_dictionary_overrides_the_global_one_on_that_site_only()
    {
        using var h = new TestHost();
        var admin = await h.UserAsync("admin");
        var o = h.Get<KeystoneOptions>();
        await h.Get<SiteService>().CreateAsync(admin, new NewSite("Globex", ["globex.test"], "https://www.globex.test"));
        Assert.NotNull(await h.ItemAsync($"{DictionaryService.DictionaryPath}/Globex"));     // the site's own dictionary folder
        var dict = h.Get<DictionaryService>();

        // The same key in the site's dictionary is fine, and overrides the global phrase there.
        await dict.CreateAsync(admin, "globex", "Nav.Search", P(("en", "Find")));
        await Assert.ThrowsAsync<KeystoneException>(() => dict.CreateAsync(admin, "globex", "Nav.Search", P(("en", "Twice"))));
        // A top-level entry named like a site is still a global entry (a site added later doesn't take it over).
        Assert.Equal("", DictionaryService.ScopeOf($"{DictionaryService.DictionaryPath}/globex", o));
        Assert.Equal("globex", DictionaryService.ScopeOf($"{DictionaryService.DictionaryPath}/globex", o, isEntry: false));
        Assert.Equal("globex", DictionaryService.ScopeOf($"{DictionaryService.DictionaryPath}/Globex/Nav.Search", o));
        Assert.Single((await dict.ListAsync(admin, "globex")).Entries);

        await h.PublishAsync(DictionaryService.DictionaryPath, deep: true, langs: ["en", "fr-CA"]);
        var globex = o.Sites.ById("globex")!;
        var onGlobex = await LiveAsync(h, globex, "en");
        Assert.Equal("Find", onGlobex.Phrases["Nav.Search"]);
        Assert.Equal("Sending…", onGlobex.Phrases["Form.Sending"]);           // global entries still apply
        Assert.Equal("Search", (await LiveAsync(h, o.Sites.Default, "en")).Phrases["Nav.Search"]);
        // Language comes first: the global French phrase beats the site's English one.
        Assert.Equal("Recherche", (await LiveAsync(h, globex, "fr-CA")).Phrases["Nav.Search"]);

        // Moving the site's entry to the global dictionary would duplicate a global key.
        var siteEntry = (await dict.ListAsync(admin, "globex")).Entries.Single();
        await Assert.ThrowsAsync<KeystoneException>(() => h.Content.MoveAsync(admin, siteEntry.Id, DictionaryService.RootId, null));
    }
}
