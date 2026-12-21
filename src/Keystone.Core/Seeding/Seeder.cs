using System.Security.Cryptography;
using System.Text;
using Keystone.Core.Data;
using Keystone.Core.Domain;
using Keystone.Core.Publishing;
using Keystone.Core.Services;
using Microsoft.Extensions.Logging;

namespace Keystone.Core.Seeding;

public sealed class SeedOptions
{
    /// <summary>Password for keystone\admin. If empty, a random one is generated and written to the log once.</summary>
    public string? AdminPassword { get; set; }
    /// <summary>Password for the demo users (maria, dev). If empty, they get random passwords written to the log.</summary>
    public string? DemoPassword { get; set; }
    public bool DemoContent { get; set; } = true;
}

/// <summary>Creates templates, system items, sample content, users and default security on an empty store.</summary>
public sealed class Seeder(IKeystoneStore store, TemplateService templates, ItemTree tree, AccessService access, UserService users,
    PublishService publisher, KeystoneOptions options, SeedOptions seed, Keystone.Core.Forms.FormsSetup forms, Keystone.Core.Analytics.MarketingSetup marketing, AliasSetup aliases, FolderSetup folders, SiteSetup sites, DictionarySetup dictionary, LayoutSetup layouts, ILogger<Seeder> log)
{
    private sealed record T(Guid Id);

    public async Task<bool> SeedIfEmptyAsync(CancellationToken ct = default)
    {
        if (!await store.IsEmptyAsync(ct)) return false;
        log.LogInformation("Empty store: creating templates, system items and sample content.");
        var t = await TemplatesAsync(ct);
        var items = await ItemsAsync(t, ct);
        await SecurityAsync(items, ct);
        await UsersAsync(ct);
        tree.Invalidate(); templates.Invalidate(); access.Invalidate();
        await forms.AddAsync(publish: false, ct);
        await store.SetSettingAsync(Keystone.Core.Forms.FormsSetup.UpgradeKey, "1", ct);
        await marketing.AddAsync(ct);
        await store.SetSettingAsync(Keystone.Core.Analytics.MarketingSetup.UpgradeKey, "1", ct);
        await folders.AddAsync(ct);
        await store.SetSettingAsync(FolderSetup.UpgradeKey, "1", ct);
        await aliases.AddAsync(ct);
        await store.SetSettingAsync(AliasSetup.UpgradeKey, "1", ct);
        await sites.AddAsync(ct);
        await store.SetSettingAsync(SiteSetup.UpgradeKey, "1", ct);
        await dictionary.AddAsync(ct);
        await store.SetSettingAsync(DictionarySetup.UpgradeKey, "1", ct);
        await layouts.AddAsync(ct);
        await store.SetSettingAsync(LayoutSetup.UpgradeKey, "1", ct);

        var job = new PublishJob { RootItemId = items["keystone"].Id, Deep = true, Related = false, Languages = options.Languages.ToList(), RequestedBy = "Seeder" };
        await publisher.RunAsync(job, ct);
        log.LogInformation("Initial publish: {Count} item versions published.", job.Results.Count(r => r.Outcome == "published"));
        return true;
    }

    /// <summary>Rendering UIDs derived from the owner, so fresh environments match and serialization sees no change.</summary>
    private static LayoutDefinition StableUids(LayoutDefinition layout, string owner)
    {
        for (var i = 0; i < layout.Renderings.Count; i++) layout.Renderings[i].Uid = StableId.Create($"{owner}:rendering:{i}");
        return layout;
    }

    private static FieldDefinition F(string name, string type, string? source = null) => new() { Name = name, Type = type, Source = source };
    private static TemplateSection S(string name, params FieldDefinition[] fields) => new() { Name = name, Fields = fields.ToList() };

    private async Task<Dictionary<string, Template>> TemplatesAsync(CancellationToken ct)
    {
        var d = new Dictionary<string, Template>();
        Template Add(string key, string name, Action<TemplateDefinition> build)
        {
            var tpl = new Template { Id = StableId.ForTemplate(name), Name = name };
            build(tpl.Definition);
            d[key] = tpl;
            return tpl;
        }
        Add("seo", "_Seo", x => { x.Sections.Add(S("SEO", F("MetaTitle", FieldTypes.Text), F("MetaDescription", FieldTypes.MultiLine))); x.StandardValues["MetaTitle"] = "$name | Acme"; });
        Add("nav", "_Navigable", x => { x.Sections.Add(S("Navigation", F("NavTitle", FieldTypes.Text), F("ShowInNav", FieldTypes.Checkbox))); x.StandardValues["ShowInNav"] = "1"; });
        Add("page", "Page", x =>
        {
            x.BaseTemplates = [d["seo"].Id, d["nav"].Id];
            x.Sections.Add(S("Content", F("Title", FieldTypes.Text), F("Body", FieldTypes.Rich), F("HeroImage", FieldTypes.Image)));
            x.StandardValues["Title"] = "$name";
            x.Workflow = true;
            x.DefaultLayout = new LayoutDefinition { Renderings = [new() { Placeholder = "header", Rendering = "Navigation" }, new() { Placeholder = "main", Rendering = "Rich Text" }, new() { Placeholder = "main", Rendering = "Card List" }] };
        });
        Add("article", "Article", x =>
        {
            x.BaseTemplates = [d["page"].Id];
            x.Sections.Add(S("Article", F("Author", FieldTypes.Text), F("PublishDate", FieldTypes.Date)));
            x.StandardValues["Author"] = "Acme newsroom";
            x.Workflow = true;
            x.DefaultLayout = new LayoutDefinition { Renderings = [new() { Placeholder = "header", Rendering = "Navigation" }, new() { Placeholder = "main", Rendering = "Rich Text" }, new() { Placeholder = "main", Rendering = "Article Meta" }] };
        });
        Add("hero", "Hero", x => { x.Sections.Add(S("Hero", F("Heading", FieldTypes.Text), F("Subheading", FieldTypes.MultiLine), F("CtaText", FieldTypes.Text), F("CtaLink", FieldTypes.Text))); x.StandardValues["CtaText"] = "Learn more"; x.Workflow = true; });
        Add("folder", "Folder", _ => { });
        Add("image", "Image", x => x.Sections.Add(S("Media", F("Alt", FieldTypes.Text), F("Dimensions", FieldTypes.Text), F("MimeType", FieldTypes.Text))));
        Add("mediafolder", "Media Folder", _ => { });
        Add("rendering", "View Rendering", x => x.Sections.Add(S("Data", F("ComponentName", FieldTypes.Text), F("DatasourceTemplate", FieldTypes.Text))));
        Add("phs", "Placeholder Settings", x =>
        {
            x.Sections.Add(S("Settings", F("PlaceholderKey", FieldTypes.Text), F("AllowedRenderings", FieldTypes.Multilist, "renderings"), F("MaxComponents", FieldTypes.Number), F("Editable", FieldTypes.Checkbox)));
            x.StandardValues["Editable"] = "1";
        });
        Add("node", "Node", _ => { });
        Add("renderingsfolder", "Renderings Folder", _ => { });
        Add("phsfolder", "Placeholder Settings Folder", _ => { });

        d["page"].Definition.InsertOptions = [d["page"].Id, d["article"].Id, d["folder"].Id];
        d["folder"].Definition.InsertOptions = [d["folder"].Id, d["page"].Id, d["hero"].Id];
        d["mediafolder"].Definition.InsertOptions = [d["mediafolder"].Id];
        d["renderingsfolder"].Definition.InsertOptions = [d["rendering"].Id];
        d["phsfolder"].Definition.InsertOptions = [d["phs"].Id];
        foreach (var tpl in d.Values)
        {
            if (tpl.Definition.DefaultLayout is { } dl) StableUids(dl, "template:" + tpl.Name);
            await store.SaveTemplateAsync(tpl, ct);
        }
        templates.Invalidate();
        return d;
    }

    private async Task<Dictionary<string, Item>> ItemsAsync(Dictionary<string, Template> t, CancellationToken ct)
    {
        var map = new Dictionary<string, Item>();
        var order = 0;
        async Task<Item> Add(string key, string name, Item? parent, string template, Action<Item>? configure = null)
        {
            var path = (parent?.Path ?? "") + "/" + name;
            var item = new Item { Id = StableId.ForItemPath(path), Name = name, ParentId = parent?.Id, TemplateId = t[template].Id, Path = path, SortOrder = order++, CreatedBy = "Seeder" };
            // Pages inherit their template's layout; their own changes are stored as a delta (see LayoutMerge).
            if (t[template].Definition.DefaultLayout is not null) item.Layout = LayoutDelta.Empty();
            configure?.Invoke(item);
            await store.SaveItemAsync(item, ct);
            map[key] = item;
            return item;
        }
        async Task V(Item item, string lang, params (Dictionary<string, string> Fields, WorkflowState State, string By)[] versions)
        {
            var n = 0;
            foreach (var (fields, state, by) in versions)
            {
                n++;
                await store.SaveVersionAsync(new ItemVersion { ItemId = item.Id, Language = lang, Number = n, Fields = new(fields, StringComparer.OrdinalIgnoreCase), State = state, UpdatedBy = by }, ct);
                if (state != WorkflowState.None)
                    await store.AddWorkflowEventAsync(new WorkflowEvent { ItemId = item.Id, Language = lang, Version = n, Action = state == WorkflowState.Approved ? "Approved" : state == WorkflowState.AwaitingApproval ? "Submitted" : "Created", User = by }, ct);
            }
        }
        Dictionary<string, string> Fx(params (string, string)[] kv) => kv.ToDictionary(x => x.Item1, x => x.Item2, StringComparer.OrdinalIgnoreCase);
        var none = (Fx(), WorkflowState.None, "Seeder");
        const WorkflowState A = WorkflowState.Approved, D = WorkflowState.Draft, W = WorkflowState.AwaitingApproval;

        var root = await Add("keystone", "keystone", null, "node"); await V(root, "en", none);
        var content = await Add("content", "content", root, "node"); await V(content, "en", none);
        var media = await Add("media", "media library", root, "mediafolder"); await V(media, "en", none);
        var layout = await Add("layout", "layout", root, "node"); await V(layout, "en", none);
        var renderings = await Add("renderings", "Renderings", layout, "renderingsfolder"); await V(renderings, "en", none);
        var phs = await Add("phs", "Placeholder Settings", layout, "phsfolder"); await V(phs, "en", none);
        foreach (var (name, ds) in new[] { ("Navigation", ""), ("Hero", "Hero"), ("Rich Text", ""), ("Card List", ""), ("Article Meta", "") })
            await V(await Add("r-" + name, name, renderings, "rendering"), "en", (Fx(("ComponentName", name.Replace(" ", "")), ("DatasourceTemplate", ds)), WorkflowState.None, "Seeder"));
        await V(await Add("ph-header", "header", phs, "phs"), "en", (Fx(("AllowedRenderings", "Navigation|Hero"), ("MaxComponents", "2")), WorkflowState.None, "Seeder"));
        await V(await Add("ph-main", "main", phs, "phs"), "en", (Fx(("AllowedRenderings", "Hero|Rich Text|Card List|Article Meta"), ("MaxComponents", "0")), WorkflowState.None, "Seeder"));

        if (!seed.DemoContent)
        {
            var home0 = await Add("home", "Home", content, "page");
            await V(home0, "en", (Fx(("Title", "Welcome")), A, "Seeder"));
            return map;
        }

        var img1 = await Add("img1", "hero-team", media, "image");
        await V(img1, "en", (Fx(("Alt", "Abstract shapes in red and steel"), ("Dimensions", "1200 × 630"), ("MimeType", "image/svg+xml")), WorkflowState.None, "Seeder"));
        await store.SaveMediaAsync(new MediaBlob { ItemId = img1.Id, FileName = "hero-team.svg", ContentType = "image/svg+xml", Data = Encoding.UTF8.GetBytes(Svg("#e8251a", "#0b0d0e")) }, ct);
        var img2 = await Add("img2", "office", media, "image");
        await V(img2, "en", (Fx(("Alt", "Abstract office skyline"), ("Dimensions", "1200 × 630"), ("MimeType", "image/svg+xml")), WorkflowState.None, "Seeder"));
        await store.SaveMediaAsync(new MediaBlob { ItemId = img2.Id, FileName = "office.svg", ContentType = "image/svg+xml", Data = Encoding.UTF8.GetBytes(Svg("#1f5fae", "#d5dbe0")) }, ct);

        var home = await Add("home", "Home", content, "page");
        await V(home, "en",
            (Fx(("Title", "Welcome to Acme"), ("Body", "Acme helps teams publish faster.\n\nOne platform for content, approvals and delivery."), ("HeroImage", img1.Id.ToString()), ("MetaDescription", "Acme home page")), A, "Maria Lopez"),
            (Fx(("Title", "Build faster with Acme"), ("Body", "Acme helps teams publish faster, in every language.\n\nOne platform for content, approvals and delivery."), ("HeroImage", img1.Id.ToString()), ("MetaDescription", "Acme home page")), D, "Dev Author"));
        await V(home, "fr-CA", (Fx(("Title", "Bienvenue chez Acme"), ("Body", "Acme aide les équipes à publier plus vite."), ("HeroImage", img1.Id.ToString())), A, "Maria Lopez"));
        var data = await Add("data", "Data", home, "folder"); await V(data, "en", none); await V(data, "fr-CA", none);
        var hero = await Add("homehero", "Home Hero", data, "hero");
        await V(hero, "en", (Fx(("Heading", "Content that ships on time"), ("Subheading", "Templates, workflow and publishing in one place."), ("CtaText", "Book a demo"), ("CtaLink", "/about")), A, "Maria Lopez"));
        await V(hero, "fr-CA", (Fx(("Heading", "Du contenu livré à temps"), ("Subheading", "Modèles, flux de travail et publication."), ("CtaText", "Réserver une démo"), ("CtaLink", "/about")), A, "Maria Lopez"));
        var homeLayout = LayoutMerge.Apply(t["page"].Definition.DefaultLayout, null);
        homeLayout.Renderings.Insert(1, new RenderingReference { Uid = StableId.Create("item:" + home.Path + ":rendering:hero"), Placeholder = "main", Rendering = "Hero", DataSource = hero.Id });
        home.Layout = LayoutMerge.Diff(t["page"].Definition.DefaultLayout, homeLayout);
        await store.SaveItemAsync(home, ct);

        await V(await Add("about", "About", home, "page"), "en", (Fx(("Title", "About Acme"), ("Body", "Founded to make enterprise content simple."), ("HeroImage", img2.Id.ToString()), ("NavTitle", "About us"), ("MetaDescription", "Who we are")), A, "Maria Lopez"));
        var services = await Add("services", "Services", home, "page");
        await V(services, "en", (Fx(("Title", "Services"), ("Body", "Implementation, migration and support."), ("MetaDescription", "What we offer")), A, "Maria Lopez"));
        await V(await Add("consulting", "Consulting", services, "page"), "en", (Fx(("Title", "Consulting"), ("Body", "Architecture reviews and upgrade planning."), ("MetaDescription", "Expert guidance")), D, "Dev Author"));
        var news = await Add("news", "News", home, "page");
        await V(news, "en", (Fx(("Title", "News"), ("Body", "Latest updates from Acme."), ("MetaDescription", "Company news")), A, "Maria Lopez"));
        await V(await Add("spring", "Spring launch", news, "article"), "en", (Fx(("Title", "Keystone 2.0 launches in spring"), ("Body", "Our next release adds multisite and personalization."), ("PublishDate", "2026-12-18"), ("MetaDescription", "Release announcement")), W, "Dev Author"));
        return map;
    }

    private async Task SecurityAsync(Dictionary<string, Item> items, CancellationToken ct)
    {
        AccessRule Rule(string account, bool? read = null, bool? write = null, bool? create = null, bool? delete = null) =>
            new() { Account = account, Read = read, Write = write, Create = create, Delete = delete };
        await store.ReplaceAccessRulesAsync(items["layout"].Id, [Rule("role:Author", read: false), Rule("role:Approver", read: false)], ct);
        if (items.TryGetValue("news", out var news))
        {
            await store.ReplaceAccessRulesAsync(items["home"].Id, [Rule("role:Author", write: false, create: false, delete: false)], ct);
            await store.ReplaceAccessRulesAsync(news.Id, [Rule("role:Author", write: true, create: true, delete: true)], ct);
        }
    }

    private async Task UsersAsync(CancellationToken ct)
    {
        var adminPw = string.IsNullOrWhiteSpace(seed.AdminPassword) ? RandomPassword() : seed.AdminPassword!;
        await users.SeedAsync("admin", "Site Admin", "admin@acme.example", Roles.Admin, adminPw, ct);
        if (string.IsNullOrWhiteSpace(seed.AdminPassword))
            log.LogWarning("Created keystone\\admin with a generated password: {Password}  (shown once; change it after signing in)", adminPw);
        if (!seed.DemoContent) return;
        var demoPw = string.IsNullOrWhiteSpace(seed.DemoPassword) ? RandomPassword() : seed.DemoPassword!;
        await users.SeedAsync("maria", "Maria Lopez", "maria@acme.example", Roles.Approver, demoPw, ct);
        await users.SeedAsync("dev", "Dev Author", "dev@acme.example", Roles.Author, demoPw, ct);
        if (string.IsNullOrWhiteSpace(seed.DemoPassword))
            log.LogWarning("Created demo users keystone\\maria (Approver) and keystone\\dev (Author) with password: {Password}", demoPw);
    }

    private static string RandomPassword() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(12)).Replace('+', 'x').Replace('/', 'y');

    private static string Svg(string a, string b) =>
        $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 1200 630\"><rect width=\"1200\" height=\"630\" fill=\"{b}\"/>" +
        $"<circle cx=\"930\" cy=\"260\" r=\"220\" fill=\"{a}\" opacity=\".9\"/><rect x=\"120\" y=\"360\" width=\"520\" height=\"150\" fill=\"{a}\" opacity=\".55\"/>" +
        $"<rect x=\"120\" y=\"150\" width=\"300\" height=\"150\" fill=\"#ffffff\" opacity=\".18\"/></svg>";
}
