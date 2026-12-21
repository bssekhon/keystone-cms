using System.Text.RegularExpressions;
using Keystone.Core.Data;
using Keystone.Core.Domain;
using Keystone.Core.Publishing;
using Microsoft.Extensions.Logging;

namespace Keystone.Core.Services;

/// <summary>A dictionary entry as the admin edits it: its key (the item name), phrase per language and where it lives.</summary>
public sealed record DictionaryEntryView(Guid Id, string Key, string Folder, IReadOnlyDictionary<string, string> Phrases, bool Live);

/// <summary>One dictionary (the global one or a site's) for the admin's Dictionary page.</summary>
public sealed record DictionaryView(string Site, Guid? RootId, IReadOnlyList<string> Languages, IReadOnlyList<DictionaryEntryView> Entries);

/// <summary>What a front end gets: every key with its phrase in one language (after fallback).</summary>
public sealed record DictionaryPhrases(string Language, string Site, IReadOnlyDictionary<string, string> Phrases);

/// <summary>
/// Translatable phrases for front ends ("Search", "Read more", form button texts), like a Sitecore dictionary.
/// Entries are items under /keystone/dictionary with template Dictionary Entry: the item name is the key (one name for every
/// language, like a shared field) and each language version holds the Phrase. Dictionary Folders and Folders organize them.
/// A top-level folder named after a site ("/keystone/dictionary/globex") is that site's dictionary: its keys override the
/// global ones on that site. Keys are unique within a dictionary. Entries are published like other items.
/// </summary>
public sealed partial class DictionaryService(IKeystoneStore store, ItemTree tree, TemplateService templates, ContentService content, AccessService access, KeystoneOptions options)
{
    public const string DictionaryPath = "/keystone/dictionary";
    public const string EntryTemplate = "Dictionary Entry", FolderTemplate = "Dictionary Folder", PhraseField = "Phrase";
    public static readonly Guid RootId = StableId.ForItemPath(DictionaryPath);
    public static readonly Guid EntryTemplateId = StableId.ForTemplate(EntryTemplate);
    public static readonly Guid FolderTemplateId = StableId.ForTemplate(FolderTemplate);

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_\-\.]{0,99}$")]
    private static partial Regex KeyRule();

    /// <summary>Checks a key's form: letters, digits, dots, dashes and underscores (no spaces), as in "Search.Button".</summary>
    public static string CheckKey(string? key)
    {
        var k = (key ?? "").Trim();
        if (!KeyRule().IsMatch(k)) throw KeystoneException.Invalid("Use 1–100 letters, digits, dots, dashes or underscores for the key, starting with a letter or digit (e.g. Search.Button).");
        return k;
    }

    /// <summary>
    /// The site whose dictionary a path is in ("" = the global dictionary), or null when it isn't under the dictionary.
    /// A top-level entry is always global, even when its key happens to be a site's name; a top-level folder isn't.
    /// </summary>
    public static string? ScopeOf(string path, KeystoneOptions o, bool isEntry = true)
    {
        if (!path.StartsWith(DictionaryPath + "/", StringComparison.OrdinalIgnoreCase)) return null;
        var segments = path[(DictionaryPath.Length + 1)..].Split('/');
        if (isEntry && segments.Length == 1) return "";
        var first = segments[0];
        return o.Sites.Sites.FirstOrDefault(s => string.Equals(s.Name, first, StringComparison.OrdinalIgnoreCase))?.Id ?? "";
    }

    /// <summary>
    /// Refuses dictionary entries that would share a key with another entry in the same dictionary. Each entry is given with
    /// the path it will have; <paramref name="ignore"/> are the items being changed (their old places don't count).
    /// </summary>
    public static async Task CheckUniqueAsync(ItemTree tree, KeystoneOptions o, IReadOnlyList<(string Key, string Path)> entries, IReadOnlySet<Guid> ignore, CancellationToken ct)
    {
        if (entries.Count == 0) return;
        var existing = (await tree.SelfAndDescendantsAsync(RootId, ct))
            .Where(i => i.TemplateId == EntryTemplateId && !ignore.Contains(i.Id))
            .Select(i => (Key: i.Name, Scope: ScopeOf(i.Path, o))).ToList();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, path) in entries)
        {
            var scope = ScopeOf(path, o) ?? "";
            if (!seen.Add(scope + "|" + key) || existing.Any(e => e.Scope == scope && string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase)))
                throw KeystoneException.Conflict($"The {(scope.Length == 0 ? "global" : scope)} dictionary already has the key {key}.");
        }
    }

    // ---------------------------------------------------------------- delivery
    /// <summary>
    /// A site's phrases in one language from <paramref name="source"/> (web on CD). For each key the first phrase found wins,
    /// language by language (the requested one, then the site's default, then the global default) and, in each language,
    /// the site's dictionary before the global one.
    /// </summary>
    public static async Task<DictionaryPhrases> LoadAsync(IContentSource source, KeystoneOptions o, SiteInfo site, string language, CancellationToken ct = default)
    {
        var chain = new[] { language, site.DefaultLanguageIn(o), o.DefaultLanguage }.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var lang in chain)
        {
            var (siteEntries, global) = await PhrasesAsync(source, o, site, lang, ct);
            foreach (var set in new[] { siteEntries, global })
                foreach (var (k, v) in set)
                    if (v.Length > 0) result.TryAdd(k, v);
        }
        return new DictionaryPhrases(language, site.Id, new SortedDictionary<string, string>(result, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Entries in one language, split into the site's and the global dictionary. Folders often exist only in the default
    /// language, so the walk follows the structure in both and takes phrases from the language asked for.
    /// </summary>
    private static async Task<(Dictionary<string, string> Site, Dictionary<string, string> Global)> PhrasesAsync(IContentSource source, KeystoneOptions o, SiteInfo site, string lang, CancellationToken ct)
    {
        var siteSet = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var globalSet = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        async Task Walk(Guid parentId, Dictionary<string, string> into, int depth)
        {
            if (depth > 10) return;
            var inLang = await source.ChildrenAsync(parentId, lang, ct);
            var structure = string.Equals(lang, o.DefaultLanguage, StringComparison.OrdinalIgnoreCase) ? inLang : await source.ChildrenAsync(parentId, o.DefaultLanguage, ct);
            foreach (var n in inLang.Concat(structure).DistinctBy(n => n.Id).OrderBy(n => n.SortOrder))
            {
                var target = into;
                if (depth == 0 && n.TemplateId != EntryTemplateId && o.Sites.Sites.FirstOrDefault(s => string.Equals(s.Name, n.Name, StringComparison.OrdinalIgnoreCase)) is { } owner)
                {
                    if (owner.Id != site.Id) continue;   // another site's dictionary
                    target = siteSet;
                }
                if (n.TemplateId == EntryTemplateId)
                {
                    if (inLang.FirstOrDefault(x => x.Id == n.Id) is { } entry) target.TryAdd(n.Name, (entry.Fields.GetValueOrDefault(PhraseField) ?? "").Trim());
                }
                else await Walk(n.Id, target, depth + 1);
            }
        }
        await Walk(RootId, globalSet, 0);
        return (siteSet, globalSet);
    }

    // ---------------------------------------------------------------- managing (master)
    /// <summary>The root of a dictionary: the global root, or the site's folder under it (null when the site has none yet).</summary>
    private async Task<Item?> RootOfAsync(string site, CancellationToken ct)
    {
        if (site.Length == 0) return await tree.FindByPathAsync(DictionaryPath, ct);
        var s = options.Sites.ById(site) ?? throw KeystoneException.NotFound($"Site {site}");
        return await tree.FindByPathAsync($"{DictionaryPath}/{s.Name}", ct);
    }

    /// <summary>Every entry of one dictionary the user can see, with its phrase in each language and whether it's live.</summary>
    public async Task<DictionaryView> ListAsync(UserContext user, string? site, CancellationToken ct = default)
    {
        site = (site ?? "").Trim();
        var root = await RootOfAsync(site, ct);
        var languages = site.Length == 0 ? options.Languages : options.Sites.ById(site)!.LanguagesIn(options);
        if (root is null) return new DictionaryView(site, null, languages, []);
        await access.DemandAsync(user, Right.Read, root.Id, ct);
        var entries = new List<DictionaryEntryView>();
        foreach (var i in (await tree.SelfAndDescendantsAsync(root.Id, ct)).Where(i => i.TemplateId == EntryTemplateId))
        {
            if (ScopeOf(i.Path, options) != site || !await access.IsVisibleAsync(user, i.Id, ct)) continue;
            var phrases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var live = true;
            foreach (var lang in options.Languages)
            {
                var latest = (await store.GetVersionsAsync(i.Id, lang, ct)).LastOrDefault();
                if (latest is null) continue;
                var phrase = latest.Fields.GetValueOrDefault(PhraseField) ?? "";
                phrases[lang] = phrase;
                var web = await store.GetPublishedAsync(i.Id, lang, ct);
                if (web is null || (web.Fields.GetValueOrDefault(PhraseField) ?? "") != phrase || !string.Equals(web.Path, i.Path, StringComparison.OrdinalIgnoreCase)) live = false;
            }
            var folder = i.Path[(root.Path.Length + 1)..];
            folder = folder.Contains('/') ? folder[..folder.LastIndexOf('/')] : "";
            entries.Add(new DictionaryEntryView(i.Id, i.Name, folder, phrases, live));
        }
        return new DictionaryView(site, root.Id, languages, entries.OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <summary>
    /// Adds an entry to a dictionary (the site's folder is created on first use) with its phrases. Empty phrases add no
    /// version in that language. The entry isn't live until it's published.
    /// </summary>
    public async Task<DictionaryEntryView> CreateAsync(UserContext user, string? site, string key, IReadOnlyDictionary<string, string?> phrases, CancellationToken ct = default)
    {
        site = (site ?? "").Trim();
        key = CheckKey(key);
        var root = await RootOfAsync(site, ct);
        if (root is null)
        {
            var top = await tree.FindByPathAsync(DictionaryPath, ct) ?? throw KeystoneException.NotFound(DictionaryPath);
            root = await content.CreateAsync(user, top.Id, FolderTemplateId, options.Sites.ById(site)!.Name, options.DefaultLanguage, ct);
        }
        var filled = phrases.Where(p => !string.IsNullOrWhiteSpace(p.Value)).ToList();
        var first = filled.Select(p => p.Key).FirstOrDefault(l => string.Equals(l, options.DefaultLanguage, StringComparison.OrdinalIgnoreCase))
            ?? filled.Select(p => p.Key).FirstOrDefault() ?? options.DefaultLanguage;
        var item = await content.CreateAsync(user, root.Id, EntryTemplateId, key, first, ct);
        await SetPhrasesAsync(user, item.Id, phrases, ct);
        return (await ListAsync(user, site, ct)).Entries.First(e => e.Id == item.Id);
    }

    /// <summary>Changes an entry's phrases (null = leave that language alone). A new language gets its first version.</summary>
    public async Task<DictionaryEntryView> UpdateAsync(UserContext user, Guid id, IReadOnlyDictionary<string, string?> phrases, CancellationToken ct = default)
    {
        var item = await store.GetItemAsync(id, ct);
        if (item is null || item.TemplateId != EntryTemplateId) throw KeystoneException.NotFound("Dictionary entry");
        await SetPhrasesAsync(user, id, phrases, ct);
        var site = ScopeOf(item.Path, options) ?? "";
        return (await ListAsync(user, site, ct)).Entries.First(e => e.Id == id);
    }

    private async Task SetPhrasesAsync(UserContext user, Guid id, IReadOnlyDictionary<string, string?> phrases, CancellationToken ct)
    {
        foreach (var (lang, phrase) in phrases)
        {
            if (phrase is null) continue;
            var language = options.Languages.FirstOrDefault(l => string.Equals(l, lang, StringComparison.OrdinalIgnoreCase))
                ?? throw KeystoneException.Invalid($"{lang} isn't one of the configured languages.");
            var latest = (await store.GetVersionsAsync(id, language, ct)).LastOrDefault();
            if (latest is null && phrase.Trim().Length == 0) continue;
            var number = latest?.Number ?? await content.AddVersionAsync(user, id, language, empty: true, ct);
            if ((latest?.Fields.GetValueOrDefault(PhraseField) ?? "") == phrase.Trim() && latest is not null) continue;
            await content.UpdateFieldsAsync(user, id, language, number, new Dictionary<string, string?> { [PhraseField] = phrase.Trim() }, ct);
        }
    }
}

/// <summary>Adds the dictionary templates, /keystone/dictionary and starter entries once (setting upgrade:dictionary).</summary>
public sealed class DictionarySetup(IKeystoneStore store, TemplateService templates, ItemTree tree, PublishService publisher, KeystoneOptions options, ILogger<DictionarySetup> log)
{
    public const string UpgradeKey = "upgrade:dictionary";

    /// <summary>Phrases the Next.js starter uses; editors can change them, and front ends fall back to built-in text.</summary>
    internal static readonly (string Key, string En, string Fr)[] Starter =
    [
        ("Nav.Search", "Search", "Recherche"),
        ("Search.Title", "Search", "Recherche"),
        ("Search.Placeholder", "Search the site", "Rechercher dans le site"),
        ("Search.Button", "Search", "Rechercher"),
        ("Search.NoResults", "Nothing found for “{0}”.", "Aucun résultat pour « {0} »."),
        ("Search.Results", "{0} results for “{1}”.", "{0} résultats pour « {1} »."),
        ("Form.Sending", "Sending…", "Envoi en cours…"),
        ("Footer.Languages", "Languages", "Langues"),
    ];

    public async Task<bool> EnsureAsync(CancellationToken ct = default)
    {
        if (await store.GetSettingAsync(UpgradeKey, ct) == "1") return false;
        var added = await AddAsync(ct);
        await store.SetSettingAsync(UpgradeKey, "1", ct);
        if (added.Count > 0) log.LogInformation("Dictionary added: {Items}.", string.Join(", ", added));
        // The starter phrases are what front ends showed before; publish them so the live dictionary isn't empty.
        if (added.Contains(DictionaryService.DictionaryPath))
            await publisher.RunAsync(new PublishJob { RootItemId = DictionaryService.RootId, Deep = true, Related = false, Languages = options.Languages.ToList(), RequestedBy = "Dictionary setup" }, ct);
        return added.Count > 0;
    }

    internal async Task<List<string>> AddAsync(CancellationToken ct)
    {
        var added = new List<string>();
        var all = await store.GetTemplatesAsync(ct);
        async Task<Template> T(string name, Action<TemplateDefinition> build)
        {
            if (all.FirstOrDefault(t => t.Id == StableId.ForTemplate(name)) is { } existing) return existing;
            var t = new Template { Id = StableId.ForTemplate(name), Name = name };
            build(t.Definition);
            await store.SaveTemplateAsync(t, ct);
            added.Add("template " + name);
            return t;
        }
        await T(DictionaryService.EntryTemplate, d => d.Sections.Add(new TemplateSection
        {
            Name = "Dictionary",
            Fields = [new FieldDefinition { Name = DictionaryService.PhraseField, Type = FieldTypes.MultiLine }]
        }));
        await T(DictionaryService.FolderTemplate, d => d.InsertOptions = [DictionaryService.EntryTemplateId, DictionaryService.FolderTemplateId]);
        templates.Invalidate();

        var root = await tree.FindByPathAsync("/keystone", ct);
        if (root is null || await tree.FindByPathAsync(DictionaryService.DictionaryPath, ct) is not null) return added;
        var folder = new Item { Id = DictionaryService.RootId, Name = "dictionary", ParentId = root.Id, TemplateId = DictionaryService.FolderTemplateId, Path = DictionaryService.DictionaryPath, SortOrder = 1300, CreatedBy = "Seeder" };
        await store.SaveItemAsync(folder, ct);
        await store.SaveVersionAsync(new ItemVersion { ItemId = folder.Id, Language = options.DefaultLanguage, Number = 1, State = WorkflowState.None, UpdatedBy = "Seeder" }, ct);
        added.Add(DictionaryService.DictionaryPath);

        var fr = options.Languages.FirstOrDefault(l => l.StartsWith("fr", StringComparison.OrdinalIgnoreCase));
        var order = 0;
        foreach (var (key, en, frText) in Starter)
        {
            var path = $"{DictionaryService.DictionaryPath}/{key}";
            var entry = new Item { Id = StableId.ForItemPath(path), Name = key, ParentId = folder.Id, TemplateId = DictionaryService.EntryTemplateId, Path = path, SortOrder = order += 10, CreatedBy = "Seeder" };
            await store.SaveItemAsync(entry, ct);
            await store.SaveVersionAsync(new ItemVersion { ItemId = entry.Id, Language = options.DefaultLanguage, Number = 1, State = WorkflowState.None, UpdatedBy = "Seeder",
                Fields = new(StringComparer.OrdinalIgnoreCase) { [DictionaryService.PhraseField] = en } }, ct);
            if (fr is not null && !string.Equals(fr, options.DefaultLanguage, StringComparison.OrdinalIgnoreCase))
                await store.SaveVersionAsync(new ItemVersion { ItemId = entry.Id, Language = fr, Number = 1, State = WorkflowState.None, UpdatedBy = "Seeder",
                    Fields = new(StringComparer.OrdinalIgnoreCase) { [DictionaryService.PhraseField] = frText } }, ct);
        }
        tree.Invalidate();
        added.Add($"{Starter.Length} starter entries");
        return added;
    }
}
