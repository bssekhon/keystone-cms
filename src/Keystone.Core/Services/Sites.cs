using System.Text.RegularExpressions;
using Keystone.Core.Data;
using Keystone.Core.Domain;
using Keystone.Core.Publishing;
using Microsoft.Extensions.Logging;

namespace Keystone.Core.Services;

/// <summary>
/// One site: a home page, the host names that reach it and its public origin. <see cref="Id"/> (lower case, dashes) is used in
/// route keys and the Layout API's <c>?site=</c>. The default site is the one at <c>Keystone:SiteRoot</c>: its route keys
/// have no prefix (so stores from before multi-site keep working) and it answers hosts no other site claims.
/// </summary>
public sealed record SiteInfo(string Name, Guid? DefinitionId, string HomePath, Guid? HomeId, IReadOnlyList<string> Hosts, string Url, bool IsDefault,
    IReadOnlyList<string>? Languages = null, string? DefaultLanguage = null)
{
    public string Id { get; } = SiteMap.IdOf(Name);

    /// <summary>The languages this site offers: its own list (a subset of Keystone:Languages), or all configured languages.</summary>
    public IReadOnlyList<string> LanguagesIn(KeystoneOptions o) => Languages is { Count: > 0 } l ? l : o.Languages;

    /// <summary>The language of URLs without a language prefix on this site.</summary>
    public string DefaultLanguageIn(KeystoneOptions o) =>
        DefaultLanguage is { } d && LanguagesIn(o).Contains(d) ? d : LanguagesIn(o).Contains(o.DefaultLanguage) ? o.DefaultLanguage : LanguagesIn(o)[0];

    /// <summary>The key a page's prebuilt JSON is stored under: "/about" on the default site, "globex:/about" on others.</summary>
    public string Key(string route) => IsDefault ? route : Id + ":" + route;

    /// <summary>The public origin without a trailing slash, or "" when none is set.</summary>
    public string Origin => Url.TrimEnd('/');

    /// <summary>
    /// The parts of the tree that belong to this site, for site access: its content (the home page, or the folder holding it),
    /// its folders under media library, forms, aliases and dictionary (named after the site), and its definition.
    /// </summary>
    public IReadOnlyList<string> Branches(KeystoneOptions o)
    {
        // The new-site wizard puts the home in a folder named after the site (content/Globex/Home): that folder is the site's.
        var parent = HomePath[..Math.Max(0, HomePath.LastIndexOf('/'))];
        var content = string.Equals(parent, $"{SiteService.ContentPath}/{Name}", StringComparison.OrdinalIgnoreCase) ? parent : HomePath;
        var list = new List<string> { content, $"{o.MediaLibraryPath}/{Name}", $"{o.FormsPath}/{Name}", $"{AliasService.AliasesPath}/{Name}", $"{DictionaryService.DictionaryPath}/{Name}" };
        if (DefinitionId != null) list.Add($"{SiteService.SitesPath}/{Name}");
        return list;
    }
}

/// <summary>The sites known at one moment (from master on CM, from web on CD). Immutable; swapped as a whole on refresh.</summary>
public sealed class SiteMap
{
    public IReadOnlyList<SiteInfo> Sites { get; }
    public SiteInfo Default { get; }
    private readonly List<SiteInfo> _byHomeLength;

    public SiteMap(IEnumerable<SiteInfo> sites)
    {
        Sites = sites.ToList();
        Default = Sites.FirstOrDefault(s => s.IsDefault) ?? throw new ArgumentException("A site map needs a default site.");
        _byHomeLength = Sites.OrderByDescending(s => s.HomePath.Length).ToList();
    }

    /// <summary>Only the configured site (Keystone:SiteRoot, SiteName, DeliveryBaseUrl): what a store without site definitions has.</summary>
    public static SiteMap Single(KeystoneOptions o) => new([new SiteInfo(o.SiteName, null, o.SiteRoot, null, [], o.DeliveryBaseUrl, true)]);

    public static string IdOf(string name) => Regex.Replace(name.Trim().ToLowerInvariant().Replace(' ', '-'), "[^a-z0-9-]", "");

    /// <summary>The site a page belongs to (the nearest home above it) and its route there; null when it is in no site.</summary>
    public (SiteInfo Site, string Route)? Resolve(string itemPath)
    {
        foreach (var s in _byHomeLength)
        {
            if (string.Equals(itemPath, s.HomePath, StringComparison.OrdinalIgnoreCase)) return (s, "/");
            if (itemPath.StartsWith(s.HomePath + "/", StringComparison.OrdinalIgnoreCase))
                return (s, itemPath[s.HomePath.Length..].ToLowerInvariant().Replace(' ', '-'));
        }
        return null;
    }

    public string? RouteKey(string itemPath) => Resolve(itemPath) is { } r ? r.Site.Key(r.Route) : null;

    /// <summary>Splits a route key back into site and route. Null for a key whose site isn't known.</summary>
    public (SiteInfo Site, string Route)? ParseKey(string key)
    {
        if (key.StartsWith('/')) return (Default, key);
        var i = key.IndexOf(':');
        return i > 0 && ById(key[..i]) is { } s && !s.IsDefault ? (s, key[(i + 1)..]) : null;
    }

    public SiteInfo? ById(string? id) => string.IsNullOrWhiteSpace(id) ? null : Sites.FirstOrDefault(s => s.Id == IdOf(id));

    /// <summary>The site for a request's host: an exact host name, then a wildcard (*.example.com); null when none claims it.</summary>
    public SiteInfo? ForHost(string? host)
    {
        var h = (host ?? "").Trim().TrimEnd('.').ToLowerInvariant();
        if (h.Length == 0) return null;
        foreach (var s in Sites)
            if (s.Hosts.Any(x => x == h)) return s;
        foreach (var s in Sites)
            if (s.Hosts.Any(x => x.StartsWith("*.") && h.EndsWith(x[1..]) && h.Length > x.Length - 1)) return s;
        return null;
    }

    /// <summary>The site whose branches hold an item (for site access); null for shared parts of the tree.</summary>
    public SiteInfo? Owning(string itemPath, KeystoneOptions o)
    {
        SiteInfo? best = null;
        var bestLen = -1;
        foreach (var s in Sites)
            foreach (var b in s.Branches(o))
                if ((string.Equals(itemPath, b, StringComparison.OrdinalIgnoreCase) || itemPath.StartsWith(b + "/", StringComparison.OrdinalIgnoreCase)) && b.Length > bestLen)
                    (best, bestLen) = (s, b.Length);
        return best;
    }
}

/// <summary>A site as the admin's Sites page shows it.</summary>
public sealed record SiteView(Guid? Id, string Name, string SiteId, Guid? HomeId, string HomePath, IReadOnlyList<string> Hosts, string Url, bool IsDefault, bool Live,
    IReadOnlyList<string> Languages, string DefaultLanguage, bool AllLanguages);

/// <summary>Input for a new site; Hosts one per entry. No languages = every configured language.</summary>
public sealed record NewSite(string Name, IReadOnlyList<string>? Hosts, string? Url, IReadOnlyList<string>? Languages = null, string? DefaultLanguage = null);

/// <summary>
/// Site definitions: items under /keystone/sites (template Site: Hostnames one per line, SiteUrl, Home). CM keeps
/// <see cref="KeystoneOptions.Sites"/> in step with master (startup, master changes, each publish); CD with web (each publish
/// generation). Route keys depend only on a site's name and home, so CM and CD agree once the definition is published.
/// </summary>
public sealed partial class SiteService(IKeystoneStore store, ItemTree tree, TemplateService templates, ContentService content, KeystoneOptions options,
    ILogger<SiteService> log)
{
    public const string SitesPath = "/keystone/sites", ContentPath = "/keystone/content";
    public const string SiteTemplate = "Site", SitesFolderTemplate = "Sites Folder";
    public const string HostnamesField = "Hostnames", UrlField = "SiteUrl", HomeField = "Home", LanguagesField = "Languages", DefaultLanguageField = "DefaultLanguage";
    public static readonly Guid RootId = StableId.ForItemPath(SitesPath);
    public static readonly Guid SiteTemplateId = StableId.ForTemplate(SiteTemplate);

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9 \-]{0,39}$")]
    private static partial Regex NameRule();
    [GeneratedRegex(@"^(\*\.)?[a-z0-9]([a-z0-9\-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9\-]*[a-z0-9])?)*$")]
    private static partial Regex HostRule();

    public static IReadOnlyList<string> ParseHosts(string? value) =>
        (value ?? "").Split(['\n', '\r', ',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(NormalizeHost).Where(h => h.Length > 0).Distinct().ToList();

    /// <summary>A stored language list ("en, fr-CA" or one per line) as configured language names; unknown ones are dropped.</summary>
    public static IReadOnlyList<string> ParseLanguages(string? value, KeystoneOptions options) =>
        (value ?? "").Split(['\n', '\r', ',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(v => options.Languages.FirstOrDefault(l => string.Equals(l, v, StringComparison.OrdinalIgnoreCase)))
            .OfType<string>().Distinct().ToList();

    /// <summary>Checks a site's languages and default; returns the values to store ("" = every language).</summary>
    private (string Languages, string Default) CheckLanguages(IReadOnlyList<string>? langs, string? defaultLang)
    {
        var list = new List<string>();
        foreach (var l in langs ?? [])
            list.Add(options.Languages.FirstOrDefault(x => string.Equals(x, l?.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw KeystoneException.Invalid($"{l} isn't one of the configured languages ({string.Join(", ", options.Languages)})."));
        list = list.Distinct().ToList();
        var offered = list.Count > 0 ? list : options.Languages.ToList();
        var d = string.IsNullOrWhiteSpace(defaultLang) ? null : options.Languages.FirstOrDefault(x => string.Equals(x, defaultLang.Trim(), StringComparison.OrdinalIgnoreCase));
        if (defaultLang is { Length: > 0 } && (d is null || !offered.Contains(d))) throw KeystoneException.Invalid("The default language must be one of the site's languages.");
        // All languages in configured order = no list, so new languages show up on the site automatically.
        var all = list.Count == options.Languages.Count;
        return (all ? "" : string.Join(", ", options.Languages.Where(list.Contains)), d ?? "");
    }

    /// <summary>"https://www.Acme.com:443/" → "www.acme.com"; ports are ignored when matching.</summary>
    public static string NormalizeHost(string h)
    {
        var s = h.Trim().ToLowerInvariant();
        if (s.Contains("://")) s = s[(s.IndexOf("://") + 3)..];
        s = s.Split('/')[0];
        if (s.LastIndexOf(':') is var c && c > 0) s = s[..c];
        return s.TrimEnd('.');
    }

    /// <summary>The sites in a database: each Site definition whose home exists there, plus the configured site if no definition covers it.</summary>
    public static async Task<SiteMap> LoadAsync(IContentSource source, KeystoneOptions options, CancellationToken ct = default)
    {
        var list = new List<SiteInfo>();
        foreach (var n in await source.ChildrenAsync(RootId, options.DefaultLanguage, ct))
        {
            if (n.TemplateId != SiteTemplateId || !Guid.TryParse(n.Fields.GetValueOrDefault(HomeField), out var homeId)) continue;
            // The home may exist only in the site's own languages (a French-only site).
            ContentNode? home = null;
            foreach (var l in options.Languages.OrderBy(l => l == options.DefaultLanguage ? 0 : 1))
                if ((home = await source.GetAsync(homeId, l, ct)) is not null) break;
            if (home is null) continue;
            var langs = ParseLanguages(n.Fields.GetValueOrDefault(LanguagesField), options);
            var site = new SiteInfo(n.Name, n.Id, home.Path, home.Id, ParseHosts(n.Fields.GetValueOrDefault(HostnamesField)),
                n.Fields.GetValueOrDefault(UrlField)?.Trim() ?? "", string.Equals(home.Path, options.SiteRoot, StringComparison.OrdinalIgnoreCase),
                langs.Count > 0 ? langs : null, n.Fields.GetValueOrDefault(DefaultLanguageField) is { Length: > 0 } dl ? options.Languages.FirstOrDefault(l => string.Equals(l, dl.Trim(), StringComparison.OrdinalIgnoreCase)) : null);
            if (site.Id.Length == 0 || list.Any(s => s.Id == site.Id || string.Equals(s.HomePath, site.HomePath, StringComparison.OrdinalIgnoreCase))) continue;
            if (site.IsDefault && site.Url.Length == 0) site = site with { Url = options.DeliveryBaseUrl };
            list.Add(site);
        }
        if (!list.Any(s => s.IsDefault)) list.Insert(0, SiteMap.Single(options).Default);
        return new SiteMap(list);
    }

    private MasterContentSource Master() => new(store, tree, templates);

    /// <summary>Reloads the sites from master into <see cref="KeystoneOptions.Sites"/> (CM).</summary>
    public async Task<SiteMap> RefreshMasterAsync(CancellationToken ct = default) => options.Sites = await LoadAsync(Master(), options, ct);

    /// <summary>Reloads the sites from web into <see cref="KeystoneOptions.Sites"/> (CD).</summary>
    public async Task<SiteMap> RefreshWebAsync(CancellationToken ct = default) => options.Sites = await LoadAsync(new WebContentSource(store, templates), options, ct);

    public async Task<IReadOnlyList<SiteView>> ListAsync(UserContext user, CancellationToken ct = default)
    {
        var master = await RefreshMasterAsync(ct);
        var web = await LoadAsync(new WebContentSource(store, templates), options, ct);
        var result = new List<SiteView>();
        foreach (var s in master.Sites)
        {
            if (!user.IsAdmin && !user.CanUseSite(s.Id)) continue;
            var live = s.DefinitionId is null || web.Sites.Any(w => w.DefinitionId == s.DefinitionId && w.HomePath == s.HomePath
                && w.Hosts.SequenceEqual(s.Hosts) && w.Url == s.Url && w.Name == s.Name
                && w.LanguagesIn(options).SequenceEqual(s.LanguagesIn(options)) && w.DefaultLanguageIn(options) == s.DefaultLanguageIn(options));
            result.Add(new SiteView(s.DefinitionId, s.Name, s.Id, s.HomeId ?? (await tree.FindByPathAsync(s.HomePath, ct))?.Id, s.HomePath, s.Hosts, s.Url, s.IsDefault, live,
                s.LanguagesIn(options), s.DefaultLanguageIn(options), s.Languages is null));
        }
        return result;
    }

    private static void DemandAdmin(UserContext user)
    {
        if (!user.IsAdmin) throw KeystoneException.Forbidden("Only Admins can manage sites.");
    }

    private async Task CheckHostsAsync(IReadOnlyList<string> hosts, Guid? self, CancellationToken ct)
    {
        foreach (var h in hosts)
            if (!HostRule().IsMatch(h)) throw KeystoneException.Invalid($"\"{h}\" isn't a host name. Use names like www.example.com, example.com or *.example.com.");
        var map = await RefreshMasterAsync(ct);
        foreach (var s in map.Sites.Where(s => s.DefinitionId != self))
            if (s.Hosts.Intersect(hosts).FirstOrDefault() is { } clash) throw KeystoneException.Conflict($"{clash} already belongs to the site {s.Name}.");
    }

    private static string CheckUrl(string? url)
    {
        var u = (url ?? "").Trim().TrimEnd('/');
        if (u.Length == 0) return "";
        if (!Uri.TryCreate(u, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("http" or "https") || parsed.AbsolutePath != "/" || parsed.Query.Length > 0)
            throw KeystoneException.Invalid("The site URL is the address without a path, such as https://www.example.com.");
        return u;
    }

    /// <summary>
    /// Creates a site: its definition, a home page (copying the default site's home layout) with a Data folder, and its own
    /// folders under media library, forms and aliases. Nothing is published.
    /// </summary>
    public async Task<SiteView> CreateAsync(UserContext user, NewSite req, CancellationToken ct = default)
    {
        DemandAdmin(user);
        var name = (req.Name ?? "").Trim();
        if (!NameRule().IsMatch(name)) throw KeystoneException.Invalid("Use letters, digits, spaces and dashes for the site name (up to 40).");
        var hosts = (req.Hosts ?? []).Select(NormalizeHost).Where(h => h.Length > 0).Distinct().ToList();
        await CheckHostsAsync(hosts, null, ct);
        var url = CheckUrl(req.Url);
        var (siteLangs, siteDefault) = CheckLanguages(req.Languages, req.DefaultLanguage);
        var map = options.Sites;
        if (map.ById(name) is not null) throw KeystoneException.Conflict($"There is already a site called {name}.");
        foreach (var path in new[] { $"{SitesPath}/{name}", $"{ContentPath}/{name}", $"{options.MediaLibraryPath}/{name}", $"{options.FormsPath}/{name}", $"{AliasService.AliasesPath}/{name}", $"{DictionaryService.DictionaryPath}/{name}" })
            if (await tree.FindByPathAsync(path, ct) is not null) throw KeystoneException.Conflict($"{path} already exists. Pick another name or move that item first.");

        var defaultHome = await tree.FindByPathAsync(map.Default.HomePath, ct);
        var pageTemplate = defaultHome?.TemplateId ?? (await templates.AllAsync(ct)).FirstOrDefault(t => t.Name == "Page")?.Id
            ?? throw KeystoneException.Invalid("No Page template to create the home page from.");
        // Content starts in the site's default language (it must be one of the site's).
        var lang = siteDefault.Length > 0 ? siteDefault : siteLangs.Length == 0 || ParseLanguages(siteLangs, options).Contains(options.DefaultLanguage)
            ? options.DefaultLanguage : ParseLanguages(siteLangs, options)[0];

        var contentRoot = await tree.FindByPathAsync(ContentPath, ct) ?? throw KeystoneException.NotFound(ContentPath);
        var folder = await content.CreateAsync(user, contentRoot.Id, FolderSetup.FolderTemplateId, name, options.DefaultLanguage, ct);
        var home = await content.CreateAsync(user, folder.Id, pageTemplate, "Home", lang, anyTemplate: true, ct);
        // The new home page starts with the default home page's shared layout (its template's layout plus that page's changes).
        if (defaultHome?.Layout is { } layout)
            await content.UpdateLayoutAsync(user, home.Id, LayoutMerge.Apply(await templates.TemplateLayoutAsync(defaultHome.TemplateId, ct), layout), ct);
        var homeVersion = (await store.GetVersionsAsync(home.Id, lang, ct)).LastOrDefault()?.Number ?? 1;
        await content.UpdateFieldsAsync(user, home.Id, lang, homeVersion, new Dictionary<string, string?> { ["Title"] = name }, ct);
        var dataTemplate = defaultHome is null ? null : (await tree.FindByPathAsync(defaultHome.Path + "/Data", ct))?.TemplateId;
        await content.CreateAsync(user, home.Id, dataTemplate ?? FolderSetup.FolderTemplateId, "Data", lang, anyTemplate: true, ct);

        foreach (var root in new[] { options.MediaLibraryPath, options.FormsPath, AliasService.AliasesPath, DictionaryService.DictionaryPath })
            if (await tree.FindByPathAsync(root, ct) is { } r)
            {
                var opts = await content.InsertOptionsAsync(r, ct);
                // Media and forms folders hold what their root holds: use the root's own folder template when it offers it.
                var folderTemplate = opts.Contains(r.TemplateId) ? r.TemplateId : FolderSetup.FolderTemplateId;
                await content.CreateAsync(user, r.Id, folderTemplate, name, options.DefaultLanguage, ct);
            }

        // The definition is settings, read in the default language like the other definitions.
        var sitesRoot = await tree.FindByPathAsync(SitesPath, ct) ?? throw KeystoneException.NotFound(SitesPath);
        var def = await content.CreateAsync(user, sitesRoot.Id, SiteTemplateId, name, options.DefaultLanguage, anyTemplate: true, ct);
        var defVersion = (await store.GetVersionsAsync(def.Id, options.DefaultLanguage, ct)).LastOrDefault()?.Number ?? 1;
        await content.UpdateFieldsAsync(user, def.Id, options.DefaultLanguage, defVersion, new Dictionary<string, string?>
        {
            [HostnamesField] = string.Join('\n', hosts), [UrlField] = url, [HomeField] = home.Id.ToString("D"),
            [LanguagesField] = siteLangs, [DefaultLanguageField] = siteDefault
        }, ct);
        await RefreshMasterAsync(ct);
        log.LogInformation("Site {Site} created by {User}", name, user.UserName);
        return (await ListAsync(user, ct)).First(s => s.Id == def.Id);
    }

    /// <summary>Changes a site's host names and URL (any site, including the default one once it has a definition).</summary>
    public async Task<SiteView> UpdateAsync(UserContext user, Guid definitionId, IReadOnlyList<string>? hostList, string? url, CancellationToken ct = default) =>
        await UpdateAsync(user, definitionId, hostList, url, null, null, ct);

    /// <param name="languages">The site's languages; null leaves them as they are, empty = every configured language.</param>
    public async Task<SiteView> UpdateAsync(UserContext user, Guid definitionId, IReadOnlyList<string>? hostList, string? url,
        IReadOnlyList<string>? languages, string? defaultLanguage, CancellationToken ct = default)
    {
        DemandAdmin(user);
        var def = await store.GetItemAsync(definitionId, ct);
        if (def is null || def.TemplateId != SiteTemplateId) throw KeystoneException.NotFound("Site");
        var hosts = (hostList ?? []).Select(NormalizeHost).Where(h => h.Length > 0).Distinct().ToList();
        await CheckHostsAsync(hosts, definitionId, ct);
        var lang = options.DefaultLanguage;
        var v = (await store.GetVersionsAsync(def.Id, lang, ct)).LastOrDefault()?.Number ?? 1;
        var changes = new Dictionary<string, string?> { [HostnamesField] = string.Join('\n', hosts), [UrlField] = CheckUrl(url) };
        if (languages is not null)
            (changes[LanguagesField], changes[DefaultLanguageField]) = CheckLanguages(languages, defaultLanguage);
        await content.UpdateFieldsAsync(user, def.Id, lang, v, changes, ct);
        await RefreshMasterAsync(ct);
        return (await ListAsync(user, ct)).First(s => s.Id == def.Id);
    }
}

/// <summary>Adds the Site template, /keystone/sites and a definition for the configured site, once (setting upgrade:sites).</summary>
public sealed class SiteSetup(IKeystoneStore store, TemplateService templates, ItemTree tree, KeystoneOptions options, ILogger<SiteSetup> log)
{
    public const string UpgradeKey = "upgrade:sites";

    public async Task<bool> EnsureAsync(CancellationToken ct = default)
    {
        if (await store.GetSettingAsync(UpgradeKey, ct) == "1")
        {
            // Sites made before per-site languages: add the fields (once; cheap check on each start).
            if ((await store.GetTemplatesAsync(ct)).FirstOrDefault(t => t.Id == SiteService.SiteTemplateId) is { } t) await EnsureLanguageFieldsAsync(t, ct);
            return false;
        }
        var added = await AddAsync(ct);
        await store.SetSettingAsync(UpgradeKey, "1", ct);
        if (added.Count > 0) log.LogInformation("Sites added: {Items}.", string.Join(", ", added));
        return added.Count > 0;
    }

    /// <summary>Languages (e.g. "en, fr-CA"; empty = all configured) and DefaultLanguage fields on the Site template.</summary>
    private async Task EnsureLanguageFieldsAsync(Template site, CancellationToken ct)
    {
        var section = site.Definition.Sections.FirstOrDefault() ?? new TemplateSection { Name = "Site" };
        if (!site.Definition.Sections.Contains(section)) site.Definition.Sections.Add(section);
        var added = false;
        foreach (var (name, help) in new[] { (SiteService.LanguagesField, "en, fr-CA"), (SiteService.DefaultLanguageField, "en") })
            if (!site.Definition.Sections.SelectMany(s => s.Fields).Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                section.Fields.Add(new FieldDefinition { Name = name, Type = FieldTypes.Text });
                added = true;
            }
        if (!added) return;
        await store.SaveTemplateAsync(site, ct);
        templates.Invalidate();
        log.LogInformation("Site template: added the Languages and DefaultLanguage fields.");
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
        var site = await T(SiteService.SiteTemplate, d => d.Sections.Add(new TemplateSection
        {
            Name = "Site",
            Fields =
            [
                new FieldDefinition { Name = SiteService.HostnamesField, Type = FieldTypes.MultiLine },
                new FieldDefinition { Name = SiteService.UrlField, Type = FieldTypes.Text },
                new FieldDefinition { Name = SiteService.HomeField, Type = FieldTypes.Droplink, Source = "pages" }
            ]
        }));
        await EnsureLanguageFieldsAsync(site, ct);
        var folder = await T(SiteService.SitesFolderTemplate, d => d.InsertOptions = [site.Id]);
        templates.Invalidate();

        var root = await tree.FindByPathAsync("/keystone", ct);
        if (root is null || await tree.FindByPathAsync(SiteService.SitesPath, ct) is not null) return added;
        var item = new Item { Id = SiteService.RootId, Name = "sites", ParentId = root.Id, TemplateId = folder.Id, Path = SiteService.SitesPath, SortOrder = 50, CreatedBy = "Seeder" };
        await store.SaveItemAsync(item, ct);
        await store.SaveVersionAsync(new ItemVersion { ItemId = item.Id, Language = options.DefaultLanguage, Number = 1, State = WorkflowState.None, UpdatedBy = "Seeder" }, ct);
        added.Add(SiteService.SitesPath);

        // The configured site gets a definition, so its host names can be set like any other site's.
        var name = string.IsNullOrWhiteSpace(options.SiteName) ? "default" : options.SiteName;
        if (await tree.FindByPathAsync(options.SiteRoot, ct) is { } home && SiteMap.IdOf(name).Length > 0)
        {
            var path = $"{SiteService.SitesPath}/{name}";
            var def = new Item { Id = StableId.ForItemPath(path), Name = name, ParentId = item.Id, TemplateId = site.Id, Path = path, SortOrder = 100, CreatedBy = "Seeder" };
            await store.SaveItemAsync(def, ct);
            await store.SaveVersionAsync(new ItemVersion
            {
                ItemId = def.Id, Language = options.DefaultLanguage, Number = 1, State = WorkflowState.None, UpdatedBy = "Seeder",
                Fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [SiteService.HostnamesField] = "", [SiteService.UrlField] = options.DeliveryBaseUrl.TrimEnd('/'), [SiteService.HomeField] = home.Id.ToString("D")
                }
            }, ct);
            added.Add(path);
        }
        tree.Invalidate();
        return added;
    }
}
