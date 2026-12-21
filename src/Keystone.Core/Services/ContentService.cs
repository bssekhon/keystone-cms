using System.Text.RegularExpressions;
using Keystone.Core.Data;
using Keystone.Core.Domain;

namespace Keystone.Core.Services;

public sealed record TreeNode(Guid Id, string Name, Guid TemplateId, string TemplateName, bool HasChildren, WorkflowState LatestState, bool HasRules);
public sealed record VersionInfo(int Number, WorkflowState State, string UpdatedBy, DateTime UpdatedUtc, bool Publishable = true);
public sealed record DatasourceChoice(Guid Id, string Name, string Path, bool InLocation);
public sealed record DatasourceOptions(string? Location, bool LocationExists, string? Template, Guid? TemplateId, bool CanCreate, IReadOnlyList<DatasourceChoice> Items);

public sealed record FieldValue(string Section, string Name, string Type, string? Source, Guid DefinedOn, string DefinedOnName, string Value, bool IsStandardValue, string? StandardValue, string Sharing = FieldSharing.Versioned);
public sealed record ItemRights(bool Read, bool Write, bool Create, bool Delete);
public sealed record NamedRef(Guid Id, string Name);
public sealed record PublishStatus(int? LiveVersion, int? PublishableVersion, string Summary);
public sealed record ItemDetail(
    Guid Id, string Name, string Path, Guid? ParentId, Guid TemplateId, string TemplateName, string Language,
    int? Version, IReadOnlyList<VersionInfo> Versions, IReadOnlyList<FieldValue> Fields, bool Workflow, WorkflowState? State,
    IReadOnlyList<WorkflowEvent> History, ItemRights Rights, string? ReadOnlyReason, IReadOnlyList<NamedRef> InsertOptions,
    LayoutDefinition? Layout, string? Route, PublishStatus Publish, bool HasRules, IReadOnlyList<string> LanguagesWithVersions,
    IReadOnlyList<NamedRef> Breadcrumb,
    // The shared layout (template + item's shared changes), and where each rendering comes from:
    // "template", "shared" (the item's shared layout) or "version" (this version's final layout).
    LayoutDefinition? SharedLayout = null, IReadOnlyDictionary<Guid, string>? LayoutOrigins = null, IReadOnlyDictionary<Guid, string>? SharedOrigins = null);

/// <summary>Authoring operations: tree, fields, versions, workflow and layout. Every call checks item security.</summary>
public sealed partial class ContentService(
    IKeystoneStore store, ItemTree tree, TemplateService templates, AccessService access,
    LayoutRegistry layouts, KeystoneOptions options)
{
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9 _\-\.]{0,99}$")]
    private static partial Regex NameRule();

    private IEnumerable<string> ProtectedPaths() =>
        ["/keystone", "/keystone/content", "/keystone/layout", "/keystone/templates", options.MediaLibraryPath,
         options.SiteRoot, options.RenderingsPath, options.PlaceholderSettingsPath, DictionaryService.DictionaryPath];

    private void ValidateLanguage(string lang)
    {
        if (!options.Languages.Contains(lang)) throw KeystoneException.Invalid($"Language '{lang}' is not configured.");
    }

    public async Task<Item> RequireItemAsync(Guid id, CancellationToken ct = default) =>
        await store.GetItemAsync(id, ct) ?? throw KeystoneException.NotFound("Item");

    // ------------------------------------------------------------------ tree
    public async Task<IReadOnlyList<TreeNode>> ChildrenAsync(UserContext user, Guid? parentId, string lang, bool web = false, CancellationToken ct = default)
    {
        if (web) return await WebChildrenAsync(user, parentId, lang, ct);
        IReadOnlyList<Item> items;
        if (parentId is Guid p)
        {
            await access.DemandAsync(user, Right.Read, p, ct);
            items = await tree.ChildrenAsync(p, ct);
        }
        else items = await tree.RootsAsync(ct);

        var result = new List<TreeNode>();
        foreach (var i in items)
        {
            if (!await access.CanAsync(user, Right.Read, i.Id, ct)) continue;
            var t = await templates.GetAsync(i.TemplateId, ct);
            var latest = (await store.GetVersionsAsync(i.Id, lang, ct)).LastOrDefault();
            result.Add(new TreeNode(i.Id, i.Name, i.TemplateId, t?.Name ?? "?", (await tree.ChildrenAsync(i.Id, ct)).Count > 0,
                latest?.State ?? WorkflowState.None, user.IsAdmin && await access.HasRulesAsync(i.Id, ct)));
        }
        return result;
    }

    /// <summary>The web database's tree: only items that have been published, as they were published.</summary>
    private async Task<IReadOnlyList<TreeNode>> WebChildrenAsync(UserContext user, Guid? parentId, string lang, CancellationToken ct)
    {
        if (parentId is Guid p && await tree.GetAsync(p, ct) is not null) await access.DemandAsync(user, Right.Read, p, ct);
        var ids = parentId is Guid wp ? await store.GetPublishedChildIdsAsync(wp, ct) : (await tree.RootsAsync(ct)).Select(i => i.Id).ToList();
        var nodes = new List<(int Sort, TreeNode Node)>();
        foreach (var id in ids)
        {
            var rows = await store.GetPublishedAllLanguagesAsync(id, ct);
            if (rows.Count == 0) continue;
            // Items deleted from master stay in web until their parent is published again; anyone who can read the parent sees them.
            if (await tree.GetAsync(id, ct) is not null && !await access.CanAsync(user, Right.Read, id, ct)) continue;
            var row = rows.FirstOrDefault(r => r.Language == lang) ?? rows[0];
            var t = await templates.GetAsync(row.TemplateId, ct);
            nodes.Add((row.SortOrder, new TreeNode(id, row.Name, row.TemplateId, t?.Name ?? "?", (await store.GetPublishedChildIdsAsync(id, ct)).Count > 0, WorkflowState.None, false)));
        }
        return nodes.OrderBy(n => n.Sort).ThenBy(n => n.Node.Name, StringComparer.OrdinalIgnoreCase).Select(n => n.Node).ToList();
    }

    /// <summary>An item as it is in the web database: the published version's fields and layout, read only.</summary>
    private async Task<ItemDetail> WebDetailAsync(UserContext user, Guid id, string lang, CancellationToken ct)
    {
        if (await tree.GetAsync(id, ct) is not null) await access.DemandAsync(user, Right.Read, id, ct);
        var rows = await store.GetPublishedAllLanguagesAsync(id, ct);
        if (rows.Count == 0) throw new KeystoneException(404, "This item isn't in the web database. Publish it (and its parent, if that isn't live) to make it live.");
        var live = rows.FirstOrDefault(r => r.Language == lang);
        var any = live ?? rows[0];
        var template = await templates.RequireAsync(any.TemplateId, ct);

        var fields = new List<FieldValue>();
        foreach (var f in await templates.FieldsAsync(any.TemplateId, ct))
        {
            var std = (await templates.StandardValueAsync(any.TemplateId, f.Name, ct))?.Replace("$name", any.Name);
            var has = live != null && live.Fields.ContainsKey(f.Name);
            fields.Add(new FieldValue(f.Section, f.Name, f.Type, f.Source, f.DefinedOn, f.DefinedOnName, has ? live!.Fields[f.Name] : std ?? "", !has, std, f.Sharing));
        }
        var crumbs = new List<NamedRef>();
        for (PublishedItem? at = any; at != null; at = at.ParentId is Guid pid ? (await store.GetPublishedAllLanguagesAsync(pid, ct)).FirstOrDefault() : null)
            crumbs.Insert(0, new NamedRef(at.ItemId, at.Name));

        var webLayout = await templates.EffectiveLayoutAsync(any.TemplateId, (live ?? any).Layout, live?.FinalLayout, ct);
        return new ItemDetail(id, any.Name, any.Path, any.ParentId, any.TemplateId, template.Name, lang, live?.Version,
            live != null ? [new VersionInfo(live.Version, WorkflowState.None, "Published", live.PublishedUtc)] : [], fields, false, null,
            [], new ItemRights(true, false, false, false), "The web database is read only.", [], webLayout,
            any.Layout != null ? options.RouteFor(any.Path) : null,
            new PublishStatus(live?.Version, null, live != null ? $"Live: v{live.Version}" : "Not live in this language"), false,
            rows.Select(r => r.Language).Distinct().ToList(), crumbs);
    }

    // ------------------------------------------------------------------ detail
    public async Task<ItemDetail> DetailAsync(UserContext user, Guid id, string lang, int? version = null, bool web = false, CancellationToken ct = default)
    {
        ValidateLanguage(lang);
        if (web) return await WebDetailAsync(user, id, lang, ct);
        await access.DemandAsync(user, Right.Read, id, ct);
        var item = await RequireItemAsync(id, ct);
        var template = await templates.RequireAsync(item.TemplateId, ct);
        var versions = await store.GetVersionsAsync(id, lang, ct);
        var current = version is int n ? versions.FirstOrDefault(v => v.Number == n) : versions.LastOrDefault();
        if (version is not null && current is null) throw KeystoneException.NotFound($"Version {version}");
        var workflow = await templates.UsesWorkflowAsync(item.TemplateId, ct);

        var values = await templates.ValuesAsync(item, lang, current, ct);
        var fields = new List<FieldValue>();
        foreach (var f in await templates.FieldsAsync(item.TemplateId, ct))
        {
            var std = (await templates.StandardValueAsync(item.TemplateId, f.Name, ct))?.Replace("$name", item.Name);
            var has = values.TryGetValue(f.Name, out var own);
            fields.Add(new FieldValue(f.Section, f.Name, f.Type, f.Source, f.DefinedOn, f.DefinedOnName, has ? own! : std ?? "", !has, std, f.Sharing));
        }

        var rights = new ItemRights(true,
            await access.CanAsync(user, Right.Write, id, ct), await access.CanAsync(user, Right.Create, id, ct), await access.CanAsync(user, Right.Delete, id, ct));
        string? readOnly = null;
        if (!rights.Write)
        {
            var d = await access.DecideAsync(user, Right.Write, id, ct);
            var at = d.SetOnItemId is Guid s ? (await tree.GetAsync(s, ct))?.Path : null;
            readOnly = $"You can view this item but not edit it." + (at != null ? $" Set on {at} for {(d.Via == "user" ? "your account" : "the " + user.Role + " role")}." : "");
        }
        else if (workflow && current?.State == WorkflowState.AwaitingApproval && user.Role == Roles.Author)
            readOnly = "Locked: this version is awaiting approval.";

        var insert = new List<NamedRef>();
        foreach (var opt in await InsertOptionsAsync(item, ct))
            if (await templates.GetAsync(opt, ct) is { } ot) insert.Add(new NamedRef(ot.Id, ot.Name));
        var history = await store.GetWorkflowEventsAsync(id, lang, ct);
        var crumbs = (await tree.SelfAndAncestorsAsync(id, ct)).Reverse().Select(i => new NamedRef(i.Id, i.Name)).ToList();

        LayoutDefinition? layout = null, shared = null;
        Dictionary<Guid, string>? origins = null, sharedOrigins = null;
        if (item.Layout is not null)
        {
            var tpl = await templates.TemplateLayoutAsync(item.TemplateId, ct);
            shared = LayoutMerge.Apply(tpl, item.Layout);
            layout = LayoutMerge.Apply(shared, current?.FinalLayout);
            string Key(RenderingReference r) => System.Text.Json.JsonSerializer.Serialize(r);
            bool Same(RenderingReference r, LayoutDefinition? below) => below?.Renderings.FirstOrDefault(x => x.Uid == r.Uid) is { } x && Key(x) == Key(r);
            sharedOrigins = shared.Renderings.DistinctBy(r => r.Uid).ToDictionary(r => r.Uid, r => Same(r, tpl) ? "template" : "shared");
            origins = layout.Renderings.DistinctBy(r => r.Uid).ToDictionary(r => r.Uid, r => Same(r, shared) ? sharedOrigins[r.Uid] : "version");
        }

        return new ItemDetail(item.Id, item.Name, item.Path, item.ParentId, item.TemplateId, template.Name, lang, current?.Number,
            versions.Select(v => new VersionInfo(v.Number, v.State, v.UpdatedBy, v.UpdatedUtc, v.Publishable)).ToList(), fields, workflow, current?.State,
            history, rights, readOnly, insert, layout, item.Layout != null ? options.RouteFor(item.Path) : null,
            await PublishStatusAsync(item, lang, versions, workflow, ct), user.IsAdmin && await access.HasRulesAsync(id, ct),
            await store.GetLanguagesWithVersionsAsync(id, ct), crumbs, shared, origins, sharedOrigins);
    }

    private async Task<PublishStatus> PublishStatusAsync(Item item, string lang, IReadOnlyList<ItemVersion> versions, bool workflow, CancellationToken ct)
    {
        var live = await store.GetPublishedAsync(item.Id, lang, ct);
        var publishable = PickPublishable(versions, workflow);
        string summary = live is null
            ? publishable is null ? "Not publishable yet" : "Not published"
            : publishable != null && publishable.Number != live.Version ? $"Live: v{live.Version} · v{publishable.Number} ready to publish" : $"Live: v{live.Version}";
        var held = versions.Where(v => !v.Publishable && v.Number > (publishable?.Number ?? 0)).Select(v => $"v{v.Number}").ToList();
        if (held.Count > 0) summary += $" · {string.Join(", ", held)} not publishable";
        if (live != null && await SharedChangesPendingAsync(item, lang, live, ct)) summary += " · shared changes not published";
        return new PublishStatus(live?.Version, publishable?.Number, summary);
    }

    /// <summary>True when the item's shared layout or its shared/unversioned field values differ from what is live.</summary>
    private async Task<bool> SharedChangesPendingAsync(Item item, string lang, PublishedItem live, CancellationToken ct)
    {
        // Compare what the pages show (live rows from before layout inheritance hold whole layouts with other rendering ids).
        var tpl = await templates.TemplateLayoutAsync(item.TemplateId, ct);
        if ((item.Layout is null) != (live.Layout is null)
            || (item.Layout != null && !LayoutMerge.SameContent(LayoutMerge.Apply(tpl, item.Layout), LayoutMerge.Apply(tpl, live.Layout)))) return true;
        var values = await templates.ValuesAsync(item, lang, null, ct);
        foreach (var f in (await templates.FieldsAsync(item.TemplateId, ct)).Where(f => f.Sharing != FieldSharing.Versioned))
            if (values.GetValueOrDefault(f.Name) != live.Fields.GetValueOrDefault(f.Name)) return true;
        return false;
    }

    /// <summary>
    /// The version publishing sends to web: the newest version marked Publishable that, in workflow, is approved.
    /// Unticking Publishable on newer versions is how an item is rolled back without creating a version.
    /// </summary>
    public static ItemVersion? PickPublishable(IReadOnlyList<ItemVersion> versions, bool workflow) =>
        versions.Where(v => v.Publishable && (!workflow || v.State == WorkflowState.Approved)).MaxBy(v => v.Number);

    // ------------------------------------------------------------------ publishable flag and rollback
    private async Task<(Item Item, IReadOnlyList<ItemVersion> Versions, ItemVersion Version, bool Workflow)> ForPublishingAsync(
        UserContext user, Guid id, string lang, int version, CancellationToken ct)
    {
        ValidateLanguage(lang);
        if (user.Role is not (Roles.Approver or Roles.Admin)) throw KeystoneException.Forbidden("Only Approvers and Admins decide what gets published.");
        await access.DemandAsync(user, Right.Read, id, ct);
        var item = await RequireItemAsync(id, ct);
        var versions = await store.GetVersionsAsync(id, lang, ct);
        var v = versions.FirstOrDefault(x => x.Number == version) ?? throw KeystoneException.NotFound($"Version {version}");
        return (item, versions, v, await templates.UsesWorkflowAsync(item.TemplateId, ct));
    }

    /// <summary>Ticks or unticks a version's Publishable box. Approvers and Admins only; takes effect at the next publish.</summary>
    public async Task SetPublishableAsync(UserContext user, Guid id, string lang, int version, bool publishable, CancellationToken ct = default)
    {
        var (_, _, v, _) = await ForPublishingAsync(user, id, lang, version, ct);
        if (v.Publishable == publishable) return;
        v.Publishable = publishable;
        await store.SaveVersionAsync(v, ct);
        await store.AddWorkflowEventAsync(new WorkflowEvent { ItemId = id, Language = lang, Version = version, Action = publishable ? "Marked publishable" : "Marked not publishable", User = user.Name }, ct);
    }

    /// <summary>
    /// "Publish this version": makes <paramref name="version"/> the one publishing uses by unticking Publishable on every
    /// newer version (and ticking it on this one). No version is created; the caller publishes the item.
    /// </summary>
    public async Task RollBackToAsync(UserContext user, Guid id, string lang, int version, CancellationToken ct = default)
    {
        var (_, versions, v, workflow) = await ForPublishingAsync(user, id, lang, version, ct);
        if (workflow && v.State != WorkflowState.Approved) throw KeystoneException.Invalid($"Version {version} isn't approved, so it can't be published.");
        if (!v.Publishable)
        {
            v.Publishable = true;
            await store.SaveVersionAsync(v, ct);
            await store.AddWorkflowEventAsync(new WorkflowEvent { ItemId = id, Language = lang, Version = version, Action = "Marked publishable", User = user.Name }, ct);
        }
        foreach (var newer in versions.Where(x => x.Number > version && x.Publishable))
        {
            newer.Publishable = false;
            await store.SaveVersionAsync(newer, ct);
            await store.AddWorkflowEventAsync(new WorkflowEvent { ItemId = id, Language = lang, Version = newer.Number, Action = $"Marked not publishable (rolled back to v{version})", User = user.Name }, ct);
        }
    }

    // ------------------------------------------------------------------ version clean-up
    private async Task PruneAsync(Guid id, string lang, bool workflow, CancellationToken ct)
    {
        var max = options.Versions.MaxPerLanguage;
        if (max <= 0) return;
        var versions = (await store.GetVersionsAsync(id, lang, ct)).OrderBy(v => v.Number).ToList();
        if (versions.Count <= max) return;
        var keep = new HashSet<int> { versions[^1].Number };
        if (await store.GetPublishedAsync(id, lang, ct) is { } live) keep.Add(live.Version);
        if (PickPublishable(versions, workflow) is { } next) keep.Add(next.Number);   // the version marked to go to web
        foreach (var v in versions.Where(v => v.State == WorkflowState.AwaitingApproval)) keep.Add(v.Number);
        var excess = versions.Count - max;
        foreach (var v in versions.Where(v => !keep.Contains(v.Number)).Take(excess))
            await store.DeleteVersionAsync(id, lang, v.Number, ct);
    }

    // ------------------------------------------------------------------ create / delete
    /// <summary>
    /// What can be created under an item: its template's insert options, plus Folder everywhere. A Folder offers the options
    /// of the nearest item above it that isn't a folder, so a folder under News holds articles and one under aliases holds aliases.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> InsertOptionsAsync(Item parent, CancellationToken ct = default)
    {
        var at = parent;
        for (var i = 0; i < 50 && at.TemplateId == FolderSetup.FolderTemplateId && at.ParentId is Guid up && await store.GetItemAsync(up, ct) is { } next; i++) at = next;
        var options = at.TemplateId == FolderSetup.FolderTemplateId ? [] : (await templates.GetAsync(at.TemplateId, ct))?.Definition.InsertOptions.ToList() ?? [];
        if (!options.Contains(FolderSetup.FolderTemplateId) && await templates.GetAsync(FolderSetup.FolderTemplateId, ct) is not null) options.Add(FolderSetup.FolderTemplateId);
        return options;
    }

    public Task<Item> CreateAsync(UserContext user, Guid parentId, Guid templateId, string name, string lang, CancellationToken ct = default) =>
        CreateAsync(user, parentId, templateId, name, lang, false, ct);

    /// <param name="anyTemplate">Skip the insert-options check (Admin tools such as the new-site wizard only).</param>
    internal Task<Item> CreateAsync(UserContext user, Guid parentId, Guid templateId, string name, string lang, bool anyTemplate, CancellationToken ct = default) =>
        CreateCoreAsync(user, parentId, templateId, name, lang, anyTemplate, null, ct);

    /// <param name="allowTemplate">Also allowed here whatever the insert options say (a rendering's datasource template in its datasource location).</param>
    private async Task<Item> CreateCoreAsync(UserContext user, Guid parentId, Guid templateId, string name, string lang, bool anyTemplate, Guid? allowTemplate, CancellationToken ct)
    {
        ValidateLanguage(lang);
        name = (name ?? "").Trim();
        if (!NameRule().IsMatch(name)) throw KeystoneException.Invalid("Use 1–100 letters, digits, spaces, dots, dashes or underscores, starting with a letter or digit.");
        await access.DemandAsync(user, Right.Read, parentId, ct);
        await access.DemandAsync(user, Right.Create, parentId, ct);
        var parent = await RequireItemAsync(parentId, ct);
        if (!(anyTemplate && user.IsAdmin) && templateId != allowTemplate && !(await InsertOptionsAsync(parent, ct)).Contains(templateId))
            throw KeystoneException.Invalid("That template isn't an insert option here.");
        var siblings = await tree.ChildrenAsync(parentId, ct);
        if (siblings.Any(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw KeystoneException.Conflict("An item with that name already exists here.");
        if (templateId == DictionaryService.EntryTemplateId)
        {
            DictionaryService.CheckKey(name);
            await DictionaryService.CheckUniqueAsync(tree, options, [(name, parent.Path + "/" + name)], new HashSet<Guid>(), ct);
        }

        // A page inherits its template's layout (live: later changes to the template reach it), so it starts with no changes.
        var layout = await templates.DefaultLayoutAsync(templateId, ct);
        var item = new Item
        {
            Name = name, ParentId = parentId, TemplateId = templateId, Path = parent.Path + "/" + name,
            SortOrder = siblings.Count == 0 ? 0 : siblings.Max(s => s.SortOrder) + 1,
            Layout = layout is null ? null : LayoutDelta.Empty(), CreatedBy = user.Name
        };
        await store.SaveItemAsync(item, ct);
        var workflow = await templates.UsesWorkflowAsync(templateId, ct);
        await store.SaveVersionAsync(new ItemVersion
        {
            ItemId = item.Id, Language = lang, Number = 1, State = workflow ? WorkflowState.Draft : WorkflowState.None, UpdatedBy = user.Name
        }, ct);
        if (workflow) await store.AddWorkflowEventAsync(new WorkflowEvent { ItemId = item.Id, Language = lang, Version = 1, Action = "Created", User = user.Name }, ct);
        tree.Invalidate();
        return item;
    }

    public async Task<int> DeleteAsync(UserContext user, Guid id, CancellationToken ct = default)
    {
        await access.DemandAsync(user, Right.Read, id, ct);
        await access.DemandAsync(user, Right.Delete, id, ct);
        var item = await RequireItemAsync(id, ct);
        if (item.ParentId is null || ProtectedPaths().Any(p => string.Equals(p, item.Path, StringComparison.OrdinalIgnoreCase)))
            throw KeystoneException.Forbidden("This is a system item and can't be deleted.");
        var subtree = await tree.SelfAndDescendantsAsync(id, ct);
        foreach (var d in subtree.Skip(1))
            if (!await access.CanAsync(user, Right.Delete, d.Id, ct))
                throw KeystoneException.Forbidden($"You can't delete '{d.Name}' under this item, so the branch wasn't deleted.");
        await store.DeleteItemsAsync(subtree.Select(i => i.Id).ToList(), ct);
        tree.Invalidate();
        access.Invalidate();
        return subtree.Count;
    }

    // ------------------------------------------------------------------ structure: rename, move, sort
    // Structure changes are made in master at once and go live when the item is published (its published children follow).

    private void DemandMovable(Item item, string verb)
    {
        if (item.ParentId is null || ProtectedPaths().Any(p => string.Equals(p, item.Path, StringComparison.OrdinalIgnoreCase)))
            throw KeystoneException.Forbidden($"This is a system item and can't be {verb}.");
        if (item.TemplateId == SiteService.SiteTemplateId)
            throw KeystoneException.Forbidden($"Site definitions can't be {verb}: the site's ID comes from its name. Create a new site instead.");
    }

    /// <summary>Gives an item a new name; its path and every descendant's path change with it.</summary>
    public async Task<Item> RenameAsync(UserContext user, Guid id, string name, CancellationToken ct = default)
    {
        await access.DemandAsync(user, Right.Read, id, ct);
        await access.DemandAsync(user, Right.Write, id, ct);
        var item = await RequireItemAsync(id, ct);
        DemandMovable(item, "renamed");
        name = (name ?? "").Trim();
        if (!NameRule().IsMatch(name)) throw KeystoneException.Invalid("Use 1–100 letters, digits, spaces, dots, dashes or underscores, starting with a letter or digit.");
        if (name == item.Name) return item;
        var siblings = await tree.ChildrenAsync(item.ParentId!.Value, ct);
        if (siblings.Any(s => s.Id != id && string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw KeystoneException.Conflict("An item with that name already exists here.");
        var parent = await RequireItemAsync(item.ParentId.Value, ct);
        await CheckDictionaryAsync(item, parent.Path + "/" + name, name, ct);
        var old = item.Name;
        await RepathAsync(item, parent.Path + "/" + name, ct, i => i.Name = name);
        await HistoryAsync(user, id, $"Renamed from {old} to {name}", ct);
        return (await store.GetItemAsync(id, ct))!;
    }

    /// <summary>Dictionary keys stay valid and unique per dictionary when entries (or folders of them) are renamed or moved.</summary>
    private async Task CheckDictionaryAsync(Item item, string newPath, string newName, CancellationToken ct)
    {
        if (DictionaryService.ScopeOf(newPath, options) is null) return;
        var branch = (await tree.SelfAndDescendantsAsync(item.Id, ct)).Where(i => i.TemplateId == DictionaryService.EntryTemplateId).ToList();
        if (branch.Count == 0) return;
        if (item.TemplateId == DictionaryService.EntryTemplateId) DictionaryService.CheckKey(newName);
        var moved = branch.Select(i => (Key: i.Id == item.Id ? newName : i.Name, Path: newPath + i.Path[item.Path.Length..])).ToList();
        await DictionaryService.CheckUniqueAsync(tree, options, moved, branch.Select(i => i.Id).ToHashSet(), ct);
    }

    /// <summary>
    /// Moves an item (and its branch) under another parent, at <paramref name="index"/> among its new siblings (end when null).
    /// Needs Delete where it is and Create where it goes; the new parent must offer its template (Admins may move anything).
    /// </summary>
    public async Task<Item> MoveAsync(UserContext user, Guid id, Guid newParentId, int? index, CancellationToken ct = default)
    {
        await access.DemandAsync(user, Right.Read, id, ct);
        await access.DemandAsync(user, Right.Delete, id, ct);
        await access.DemandAsync(user, Right.Read, newParentId, ct);
        await access.DemandAsync(user, Right.Create, newParentId, ct);
        var item = await RequireItemAsync(id, ct);
        DemandMovable(item, "moved");
        var target = await RequireItemAsync(newParentId, ct);
        if (target.Id == id || target.Path.StartsWith(item.Path + "/", StringComparison.OrdinalIgnoreCase))
            throw KeystoneException.Invalid("An item can't be moved into itself or its own subitems.");
        if (target.Id == item.ParentId)
        {
            if (index is int i) await SortAsync(user, target.Id, Reorder((await tree.ChildrenAsync(target.Id, ct)).Select(c => c.Id).ToList(), id, i), ct);
            return (await store.GetItemAsync(id, ct))!;
        }
        if (!user.IsAdmin && !(await InsertOptionsAsync(target, ct)).Contains(item.TemplateId))
            throw KeystoneException.Invalid($"{target.Name} doesn't allow {(await templates.GetAsync(item.TemplateId, ct))?.Name ?? "this kind of"} items. Ask an Admin, or add it to the template's insert options.");
        var siblings = await tree.ChildrenAsync(target.Id, ct);
        if (siblings.Any(s => string.Equals(s.Name, item.Name, StringComparison.OrdinalIgnoreCase)))
            throw KeystoneException.Conflict($"{target.Name} already has an item called {item.Name}. Rename one of them first.");
        await CheckDictionaryAsync(item, target.Path + "/" + item.Name, item.Name, ct);
        var from = (await store.GetItemAsync(item.ParentId!.Value, ct))?.Path ?? "";
        await RepathAsync(item, target.Path + "/" + item.Name, ct, i =>
        {
            i.ParentId = target.Id;
            i.SortOrder = siblings.Count == 0 ? 0 : siblings.Max(s => s.SortOrder) + 1;
        });
        if (index is int at) await SortAsync(user, target.Id, Reorder((await tree.ChildrenAsync(target.Id, ct)).Select(c => c.Id).ToList(), id, at), ct);
        await HistoryAsync(user, id, $"Moved from {from} to {target.Path}", ct);
        return (await store.GetItemAsync(id, ct))!;
    }

    private static List<Guid> Reorder(List<Guid> ids, Guid id, int index)
    {
        ids.Remove(id);
        ids.Insert(Math.Clamp(index, 0, ids.Count), id);
        return ids;
    }

    /// <summary>Puts a parent's children in the given order (IDs not listed keep their order, after the listed ones).</summary>
    public async Task SortAsync(UserContext user, Guid parentId, IReadOnlyList<Guid> order, CancellationToken ct = default)
    {
        await access.DemandAsync(user, Right.Read, parentId, ct);
        await access.DemandAsync(user, Right.Write, parentId, ct);
        var children = await tree.ChildrenAsync(parentId, ct);
        var ids = order.Distinct().Where(o => children.Any(c => c.Id == o)).ToList();
        ids.AddRange(children.Select(c => c.Id).Where(c => !ids.Contains(c)));
        for (var i = 0; i < ids.Count; i++)
        {
            var c = await store.GetItemAsync(ids[i], ct);
            if (c is null || c.SortOrder == i * 10) continue;
            c.SortOrder = i * 10;
            await store.SaveItemAsync(c, ct);
        }
        tree.Invalidate();
    }

    /// <summary>Changes an item's path (and its descendants'), after <paramref name="change"/> updates the item itself.</summary>
    private async Task RepathAsync(Item item, string newPath, CancellationToken ct, Action<Item> change)
    {
        var oldPath = item.Path;
        var branch = await tree.SelfAndDescendantsAsync(item.Id, ct);
        foreach (var b in branch)
        {
            var full = await store.GetItemAsync(b.Id, ct);
            if (full is null) continue;
            if (full.Id == item.Id) change(full);
            full.Path = newPath + full.Path[oldPath.Length..];
            await store.SaveItemAsync(full, ct);
        }
        tree.Invalidate();
        access.Invalidate();
    }

    private async Task HistoryAsync(UserContext user, Guid id, string action, CancellationToken ct)
    {
        foreach (var lang in await store.GetLanguagesWithVersionsAsync(id, ct))
            if ((await store.GetVersionsAsync(id, lang, ct)).LastOrDefault() is { } v)
                await store.AddWorkflowEventAsync(new WorkflowEvent { ItemId = id, Language = lang, Version = v.Number, Action = action, User = user.Name }, ct);
    }

    // ------------------------------------------------------------------ fields and versions
    /// <summary>
    /// Saves field changes (null resets a field to its standard value). Editing an approved version creates a new
    /// draft version first, so the approved one stays live. Returns the version number that was changed.
    /// </summary>
    public async Task<int> UpdateFieldsAsync(UserContext user, Guid id, string lang, int version, IReadOnlyDictionary<string, string?> changes, CancellationToken ct = default)
    {
        ValidateLanguage(lang);
        await access.DemandAsync(user, Right.Read, id, ct);
        await access.DemandAsync(user, Right.Write, id, ct);
        var item = await RequireItemAsync(id, ct);
        var versions = await store.GetVersionsAsync(id, lang, ct);
        var v = versions.FirstOrDefault(x => x.Number == version) ?? throw KeystoneException.NotFound($"Version {version}");
        var known = (await templates.FieldsAsync(item.TemplateId, ct)).ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var k in changes.Keys)
            if (!known.ContainsKey(k)) throw KeystoneException.Invalid($"Field '{k}' isn't on this item's template.");
        if (item.TemplateId == Keystone.Core.Forms.FormService.FormTemplateId
            && changes.FirstOrDefault(c => string.Equals(c.Key, Keystone.Core.Forms.FormsSetup.DefinitionField, StringComparison.OrdinalIgnoreCase)).Value is { Length: > 0 } formJson)
        {
            Keystone.Core.Forms.FormDefinition parsed;
            try { parsed = Keystone.Core.Forms.FormDefinition.Parse(formJson); }
            catch (System.Text.Json.JsonException) { throw KeystoneException.Invalid("The form definition isn't valid JSON."); }
            if (parsed.Problems() is { Count: > 0 } problems) throw KeystoneException.Invalid(string.Join(" ", problems));
        }

        var workflow = await templates.UsesWorkflowAsync(item.TemplateId, ct);
        if (workflow && v.State == WorkflowState.AwaitingApproval && user.Role == Roles.Author)
            throw KeystoneException.Conflict("This version is awaiting approval and is locked for Authors.");
        foreach (var (k, val) in changes)
            if (val != null && known[k].Type == FieldTypes.Droplist && val.Length > 0 && !DroplistValues(known[k].Source).Contains(val))
                throw KeystoneException.Invalid($"{known[k].Name} must be one of: {string.Join(", ", DroplistValues(known[k].Source))}.");

        // Shared and unversioned fields live on the item: changed in place, without a new version or workflow.
        var onItem = changes.Where(c => known[c.Key].Sharing != FieldSharing.Versioned).ToList();
        if (onItem.Count > 0)
        {
            foreach (var (k, val) in onItem)
            {
                var f = known[k];
                var bag = f.Sharing == FieldSharing.Shared ? item.SharedFields
                    : item.UnversionedFields.TryGetValue(lang, out var u) ? u : item.UnversionedFields[lang] = new(StringComparer.OrdinalIgnoreCase);
                if (val is null) bag.Remove(f.Name); else bag[f.Name] = Normalize(f.Type, val);
            }
            if (item.UnversionedFields.TryGetValue(lang, out var empty) && empty.Count == 0) item.UnversionedFields.Remove(lang);
            await store.SaveItemAsync(item, ct);
            var label = string.Join(", ", onItem.Select(c => known[c.Key].Name));
            await store.AddWorkflowEventAsync(new WorkflowEvent { ItemId = id, Language = lang, Version = versions[^1].Number,
                Action = Trim($"Changed {label} (not versioned)"), User = user.Name }, ct);
        }
        var versioned = changes.Where(c => known[c.Key].Sharing == FieldSharing.Versioned).ToList();
        if (versioned.Count == 0) return v.Number;

        if (workflow && v.State == WorkflowState.Approved) v = await NewDraftAsync(user, v, versions, ct);
        var isNew = v.Id == 0;
        foreach (var (k, val) in versioned)
        {
            var name = known[k].Name;
            if (val is null) v.Fields.Remove(name);
            else v.Fields[name] = Normalize(known[k].Type, val);
        }
        v.UpdatedBy = user.Name;
        v.UpdatedUtc = DateTime.UtcNow;
        await store.SaveVersionAsync(v, ct);
        if (isNew) await PruneAsync(id, lang, workflow, ct);
        return v.Number;
    }

    private static string Trim(string s) => s.Length <= 100 ? s : s[..97] + "...";

    /// <summary>The values a droplist field allows (Source "a|b|c").</summary>
    public static IReadOnlyList<string> DroplistValues(string? source) =>
        (source ?? "").Split(['|', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>A new Draft version copied from an approved one (fields and final layout), so the approved one stays live.</summary>
    private async Task<ItemVersion> NewDraftAsync(UserContext user, ItemVersion from, IReadOnlyList<ItemVersion> versions, CancellationToken ct)
    {
        var created = new ItemVersion
        {
            ItemId = from.ItemId, Language = from.Language, Number = versions.Max(x => x.Number) + 1, State = WorkflowState.Draft,
            Fields = new Dictionary<string, string>(from.Fields, StringComparer.OrdinalIgnoreCase), FinalLayout = from.FinalLayout?.Clone(), UpdatedBy = user.Name
        };
        await store.AddWorkflowEventAsync(new WorkflowEvent { ItemId = from.ItemId, Language = from.Language, Version = created.Number, Action = $"Created from v{from.Number}", User = user.Name }, ct);
        return created;
    }

    private static string Normalize(string type, string value) => type switch
    {
        FieldTypes.Checkbox => value is "1" or "true" or "True" ? "1" : "",
        FieldTypes.Number => decimal.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d.ToString(System.Globalization.CultureInfo.InvariantCulture) : "",
        FieldTypes.Date => DateOnly.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var date) ? date.ToString("yyyy-MM-dd") : "",
        FieldTypes.Text => value.ReplaceLineEndings(" ").Trim(),
        FieldTypes.Droplink => Guid.TryParse(value, out var g) ? g.ToString("D") : "",
        FieldTypes.Droplist => value.Trim(),
        // Rich text from the editor is HTML and is sanitized here; plain text (API clients, older values) is kept as is.
        FieldTypes.Rich => RichText.IsHtml(value) ? RichText.Sanitize(value) : value.ReplaceLineEndings("\n"),
        _ => value.ReplaceLineEndings("\n")
    };

    /// <summary>Adds a version: a copy of the latest, or an empty one.</summary>
    public async Task<int> AddVersionAsync(UserContext user, Guid id, string lang, bool empty, CancellationToken ct = default)
    {
        ValidateLanguage(lang);
        await access.DemandAsync(user, Right.Read, id, ct);
        await access.DemandAsync(user, Right.Write, id, ct);
        var item = await RequireItemAsync(id, ct);
        var versions = await store.GetVersionsAsync(id, lang, ct);
        var last = versions.LastOrDefault();
        var workflow = await templates.UsesWorkflowAsync(item.TemplateId, ct);
        var v = new ItemVersion
        {
            ItemId = id, Language = lang, Number = (last?.Number ?? 0) + 1, UpdatedBy = user.Name,
            State = workflow ? WorkflowState.Draft : WorkflowState.None,
            Fields = empty || last is null ? new(StringComparer.OrdinalIgnoreCase) : new Dictionary<string, string>(last.Fields, StringComparer.OrdinalIgnoreCase),
            FinalLayout = empty ? null : last?.FinalLayout?.Clone()
        };
        await store.SaveVersionAsync(v, ct);
        if (workflow) await store.AddWorkflowEventAsync(new WorkflowEvent { ItemId = id, Language = lang, Version = v.Number, Action = "Created", User = user.Name }, ct);
        await PruneAsync(id, lang, workflow, ct);
        return v.Number;
    }

    /// <summary>
    /// Deletes one version of an item in one language; the workflow history stays. The live (published) version can't be
    /// deleted: publish another version first. Authors may delete only versions nobody has signed off: Drafts in workflow,
    /// or versions that aren't live without workflow. Returns the number of versions left in that language.
    /// </summary>
    public async Task<int> DeleteVersionAsync(UserContext user, Guid id, string lang, int version, CancellationToken ct = default)
    {
        ValidateLanguage(lang);
        await access.DemandAsync(user, Right.Read, id, ct);
        await access.DemandAsync(user, Right.Write, id, ct);
        var item = await RequireItemAsync(id, ct);
        var versions = await store.GetVersionsAsync(id, lang, ct);
        var v = versions.FirstOrDefault(x => x.Number == version) ?? throw KeystoneException.NotFound($"Version {version}");
        if ((await store.GetPublishedAsync(id, lang, ct))?.Version == version)
            throw KeystoneException.Conflict($"Version {version} is live on the site, so it can't be deleted. Publish another version first.");
        var workflow = await templates.UsesWorkflowAsync(item.TemplateId, ct);
        if (user.Role == Roles.Author && workflow && v.State != WorkflowState.Draft)
            throw KeystoneException.Forbidden($"Version {version} is {v.State}. Authors can delete draft versions only.");
        await store.DeleteVersionAsync(id, lang, version, ct);
        await store.AddWorkflowEventAsync(new WorkflowEvent { ItemId = id, Language = lang, Version = version, Action = $"Deleted v{version}", User = user.Name }, ct);
        return versions.Count - 1;
    }

    /// <summary>
    /// Copies an older version's fields (and final layout) into the latest version. Never creates a version: in workflow the latest must be
    /// a Draft (approved content isn't changed in place; to put an older version live use "Publish this version").
    /// </summary>
    public async Task<int> RestoreAsync(UserContext user, Guid id, string lang, int from, CancellationToken ct = default)
    {
        ValidateLanguage(lang);
        await access.DemandAsync(user, Right.Read, id, ct);
        await access.DemandAsync(user, Right.Write, id, ct);
        var item = await RequireItemAsync(id, ct);
        var versions = await store.GetVersionsAsync(id, lang, ct);
        var source = versions.FirstOrDefault(x => x.Number == from) ?? throw KeystoneException.NotFound($"Version {from}");
        var last = versions[^1];
        if (source.Number == last.Number) throw KeystoneException.Invalid($"Version {from} is already the latest version.");
        if (await templates.UsesWorkflowAsync(item.TemplateId, ct) && last.State != WorkflowState.Draft)
            throw KeystoneException.Conflict($"The latest version (v{last.Number}) is {last.State}, so it can't be overwritten. " +
                $"To put v{from} live, use Publish this version.");
        last.Fields = new Dictionary<string, string>(source.Fields, StringComparer.OrdinalIgnoreCase);
        last.FinalLayout = source.FinalLayout?.Clone();
        last.UpdatedBy = user.Name;
        last.UpdatedUtc = DateTime.UtcNow;
        await store.SaveVersionAsync(last, ct);
        await store.AddWorkflowEventAsync(new WorkflowEvent { ItemId = id, Language = lang, Version = last.Number, Action = $"Restored from v{from}", User = user.Name }, ct);
        return last.Number;
    }

    // ------------------------------------------------------------------ workflow
    public async Task<WorkflowState> WorkflowAsync(UserContext user, Guid id, string lang, int version, string action, CancellationToken ct = default)
    {
        ValidateLanguage(lang);
        await access.DemandAsync(user, Right.Read, id, ct);
        var item = await RequireItemAsync(id, ct);
        if (!await templates.UsesWorkflowAsync(item.TemplateId, ct)) throw KeystoneException.Invalid("This item isn't in a workflow.");
        var v = (await store.GetVersionsAsync(id, lang, ct)).FirstOrDefault(x => x.Number == version) ?? throw KeystoneException.NotFound($"Version {version}");
        (WorkflowState from, WorkflowState to, string label, string[] roles) = action.ToLowerInvariant() switch
        {
            "submit" => (WorkflowState.Draft, WorkflowState.AwaitingApproval, "Submitted", new[] { Roles.Author, Roles.Admin }),
            "approve" => (WorkflowState.AwaitingApproval, WorkflowState.Approved, "Approved", new[] { Roles.Approver, Roles.Admin }),
            "reject" => (WorkflowState.AwaitingApproval, WorkflowState.Draft, "Rejected", new[] { Roles.Approver, Roles.Admin }),
            _ => throw KeystoneException.Invalid($"Unknown workflow action '{action}'.")
        };
        if (!roles.Contains(user.Role)) throw KeystoneException.Forbidden($"The {user.Role} role can't {action.ToLowerInvariant()} items.");
        if (action.Equals("submit", StringComparison.OrdinalIgnoreCase)) await access.DemandAsync(user, Right.Write, id, ct);
        if (v.State != from) throw KeystoneException.Conflict($"Version {version} is {v.State}, so it can't be {label.ToLowerInvariant()}.");
        v.State = to;
        v.UpdatedUtc = DateTime.UtcNow;
        await store.SaveVersionAsync(v, ct);
        await store.AddWorkflowEventAsync(new WorkflowEvent { ItemId = id, Language = lang, Version = version, Action = label, User = user.Name }, ct);
        return to;
    }

    // ------------------------------------------------------------------ datasources
    /// <summary>
    /// What a rendering on a page can use as its datasource: items of the rendering's datasource template (its location first),
    /// or, with no template set, whatever is in its location. Only items the user can see.
    /// </summary>
    public async Task<DatasourceOptions> DatasourceOptionsAsync(UserContext user, Guid pageId, string rendering, CancellationToken ct = default)
    {
        await access.DemandAsync(user, Right.Read, pageId, ct);
        var page = await RequireItemAsync(pageId, ct);
        var def = (await layouts.RenderingsAsync(ct)).FirstOrDefault(d => string.Equals(d.Name, rendering, StringComparison.OrdinalIgnoreCase))
            ?? throw KeystoneException.NotFound("Rendering " + rendering);
        var location = def.LocationFor(page.Path);
        var locItem = location is null ? null : await tree.FindByPathAsync(location, ct);
        var template = def.DatasourceTemplate is { Length: > 0 } tn ? await templates.FindByNameAsync(tn, ct) : null;
        var kinds = template is null ? null : await templates.SelfAndDerivedAsync(template.Id, ct);
        bool Under(Item i) => location != null && i.Path.StartsWith(location + "/", StringComparison.OrdinalIgnoreCase);
        var list = new List<DatasourceChoice>();
        foreach (var i in await store.GetAllItemsAsync(ct))
        {
            if (kinds != null ? !kinds.Contains(i.TemplateId) : !Under(i) || i.TemplateId == FolderSetup.FolderTemplateId) continue;
            if (!await access.IsVisibleAsync(user, i.Id, ct)) continue;
            list.Add(new DatasourceChoice(i.Id, i.Name, i.Path, Under(i)));
        }
        list = list.OrderBy(c => c.InLocation ? 0 : 1).ThenBy(c => c.Path, StringComparer.OrdinalIgnoreCase).Take(500).ToList();
        // Creating needs a template and a location; a missing relative location (./Data) is created under the page.
        var createUnder = locItem ?? (location != null && location.StartsWith(page.Path + "/", StringComparison.OrdinalIgnoreCase) ? page : null);
        var canCreate = template != null && createUnder != null && await access.CanAsync(user, Right.Create, createUnder.Id, ct);
        return new DatasourceOptions(location, locItem != null, template?.Name, template?.Id, canCreate, list);
    }

    /// <summary>
    /// Creates a datasource for a rendering in its datasource location (made under the page first if it is a missing
    /// relative location such as ./Data). The rendering's datasource template is allowed there whatever the insert options say.
    /// </summary>
    public async Task<Item> CreateDatasourceAsync(UserContext user, Guid pageId, string rendering, string name, string lang, CancellationToken ct = default)
    {
        var page = await RequireItemAsync(pageId, ct);
        var def = (await layouts.RenderingsAsync(ct)).FirstOrDefault(d => string.Equals(d.Name, rendering, StringComparison.OrdinalIgnoreCase))
            ?? throw KeystoneException.NotFound("Rendering " + rendering);
        var template = def.DatasourceTemplate is { Length: > 0 } tn ? await templates.FindByNameAsync(tn, ct) : null;
        if (template is null) throw KeystoneException.Invalid($"{def.Name} has no datasource template, so there is nothing to create.");
        var location = def.LocationFor(page.Path) ?? throw KeystoneException.Invalid($"{def.Name} has no datasource location. Pick an existing item instead.");
        var parent = await tree.FindByPathAsync(location, ct);
        if (parent is null)
        {
            if (!location.StartsWith(page.Path + "/", StringComparison.OrdinalIgnoreCase)) throw KeystoneException.NotFound(location);
            parent = page;
            foreach (var seg in location[(page.Path.Length + 1)..].Split('/', StringSplitOptions.RemoveEmptyEntries))
                parent = await tree.FindByPathAsync(parent.Path + "/" + seg, ct)
                    ?? await CreateAsync(user, parent.Id, FolderSetup.FolderTemplateId, seg, lang, ct);
        }
        return await CreateCoreAsync(user, parent.Id, template.Id, name, lang, false, template.Id, ct);
    }

    // ------------------------------------------------------------------ layout
    /// <summary>Replaces the shared layout (every language and version). Kept for callers that predate final layouts.</summary>
    public Task UpdateLayoutAsync(UserContext user, Guid id, LayoutDefinition layout, CancellationToken ct = default) =>
        UpdateLayoutAsync(user, id, layout, null, null, true, ct);

    /// <summary>
    /// Saves a page's layout. <paramref name="shared"/>: the shared layout (every language and version), stored as changes over
    /// the template's layout. Otherwise the final layout of one version (<paramref name="version"/>, or the latest, in
    /// <paramref name="lang"/>), stored as changes over the shared layout; like a field change, editing an approved version
    /// creates a new Draft first. Placeholder settings apply to renderings that are new or moved to another placeholder;
    /// components already in place stay even if the rules changed since. Returns the version changed (null for shared).
    /// </summary>
    public async Task<int?> UpdateLayoutAsync(UserContext user, Guid id, LayoutDefinition layout, string? lang, int? version, bool shared, CancellationToken ct = default)
    {
        await access.DemandAsync(user, Right.Read, id, ct);
        await access.DemandAsync(user, Right.Write, id, ct);
        var item = await RequireItemAsync(id, ct);
        if (item.Layout is null) throw KeystoneException.Invalid("This item has no layout. Only pages have presentation details.");
        var tpl = await templates.TemplateLayoutAsync(item.TemplateId, ct);
        var sharedFull = LayoutMerge.Apply(tpl, item.Layout);
        ItemVersion? v = null;
        IReadOnlyList<ItemVersion> versions = [];
        var workflow = await templates.UsesWorkflowAsync(item.TemplateId, ct);
        LayoutDefinition old = sharedFull;
        if (!shared)
        {
            lang ??= options.DefaultLanguage;
            ValidateLanguage(lang);
            versions = await store.GetVersionsAsync(id, lang, ct);
            v = (version is int n ? versions.FirstOrDefault(x => x.Number == n) : versions.LastOrDefault())
                ?? throw KeystoneException.Invalid(version is null ? "This item has no version in this language. Add one first." : $"Version {version} doesn't exist.");
            if (workflow && v.State == WorkflowState.AwaitingApproval && user.Role == Roles.Author)
                throw KeystoneException.Conflict("This version is awaiting approval and is locked for Authors.");
            old = LayoutMerge.Apply(sharedFull, v.FinalLayout);
        }
        await ValidateLayoutAsync(layout, old, ct);

        if (shared)
        {
            item.Layout = LayoutMerge.Diff(tpl, layout);
            await store.SaveItemAsync(item, ct);
            await HistoryAsync(user, id, "Changed the shared layout", ct);
            return null;
        }
        if (workflow && v!.State == WorkflowState.Approved) v = await NewDraftAsync(user, v, versions, ct);
        var isNew = v!.Id == 0;
        var delta = LayoutMerge.Diff(sharedFull, layout);
        v.FinalLayout = delta.IsEmpty ? null : delta;
        v.UpdatedBy = user.Name;
        v.UpdatedUtc = DateTime.UtcNow;
        await store.SaveVersionAsync(v, ct);
        if (isNew) await PruneAsync(id, v.Language, workflow, ct);
        return v.Number;
    }

    /// <summary>
    /// Checks renderings, datasources, parameters, personalization, nested placeholders and placeholder settings.
    /// Also fills in Uids and canonical rendering names, and normalizes parameter values by their type.
    /// </summary>
    /// <summary>Checks a template's layout (every rendering counts as new, so placeholder settings apply to all of them).</summary>
    public Task ValidateTemplateLayoutAsync(LayoutDefinition layout, CancellationToken ct = default) => ValidateLayoutAsync(layout, new LayoutDefinition(), ct);

    private async Task ValidateLayoutAsync(LayoutDefinition layout, LayoutDefinition old, CancellationToken ct)
    {
        var renderings = await layouts.RenderingsAsync(ct);
        layout.Renderings ??= [];
        foreach (var r in layout.Renderings)
        {
            if (r.Uid == Guid.Empty) r.Uid = Guid.NewGuid();
            r.Parameters ??= [];
        }
        if (layout.Renderings.Select(r => r.Uid).Distinct().Count() != layout.Renderings.Count)
            throw KeystoneException.Invalid("Each rendering needs a unique id.");
        // A container that was removed takes what was inside it along (children whose owner was on the page before).
        var oldUids = old.Renderings.Select(r => r.Uid).ToHashSet();
        for (var removed = true; removed;)
        {
            var present = layout.Renderings.Select(r => r.Uid).ToHashSet();
            removed = layout.Renderings.RemoveAll(r => PlaceholderKeys.Parse(r.Placeholder).Owner is Guid o && !present.Contains(o) && oldUids.Contains(o)) > 0;
        }
        var byUid = layout.Renderings.ToDictionary(r => r.Uid);
        foreach (var r in layout.Renderings)
        {
            var def = renderings.FirstOrDefault(d => string.Equals(d.Name, r.Rendering, StringComparison.OrdinalIgnoreCase))
                ?? throw KeystoneException.Invalid($"Unknown rendering '{r.Rendering}'.");
            r.Rendering = def.Name;
            if (string.IsNullOrWhiteSpace(r.Placeholder)) throw KeystoneException.Invalid($"{def.Name} needs a placeholder.");
            // A placeholder inside another component: that component must be on the page and have a placeholder of that name.
            var (phName, owner) = PlaceholderKeys.Parse(r.Placeholder);
            if (owner is Guid o)
            {
                if (!byUid.TryGetValue(o, out var parent))
                    throw KeystoneException.Invalid($"{def.Name} is inside a component that isn't on the page any more. Remove it or move it first.");
                var pdef = renderings.FirstOrDefault(d => string.Equals(d.Name, parent.Rendering, StringComparison.OrdinalIgnoreCase));
                if (pdef is null || !pdef.Placeholders.Contains(phName, StringComparer.OrdinalIgnoreCase))
                    throw KeystoneException.Invalid($"{parent.Rendering} has no placeholder called {phName}.");
                r.Placeholder = PlaceholderKeys.Nested(pdef.Placeholders.First(x => string.Equals(x, phName, StringComparison.OrdinalIgnoreCase)), o);
                var depth = 0;
                for (var at = parent; PlaceholderKeys.Parse(at.Placeholder).Owner is Guid up; at = byUid[up])
                {
                    if (++depth > 8 || up == r.Uid || !byUid.ContainsKey(up)) throw KeystoneException.Invalid("Components can be nested at most 8 deep, and never inside themselves.");
                }
            }
            if (r.DataSource is Guid ds)
            {
                var dsItem = await store.GetItemAsync(ds, ct) ?? throw KeystoneException.Invalid($"The content for {def.Name} no longer exists.");
                if (def.DatasourceTemplate != null && !string.Equals((await templates.GetAsync(dsItem.TemplateId, ct))?.Name, def.DatasourceTemplate, StringComparison.OrdinalIgnoreCase))
                    throw KeystoneException.Invalid($"{def.Name} needs content based on the {def.DatasourceTemplate} template.");
            }
            r.Parameters = await CheckParametersAsync(def, r.Parameters, ct);
            r.Personalization ??= [];
            await Keystone.Core.Personalization.PersonalizationValidator.ValidateAsync(r.Personalization, def.Name, def.DatasourceTemplate,
                async id => await store.GetItemAsync(id, ct) is { } it ? (await templates.GetAsync(it.TemplateId, ct))?.Name : null, ct);
            var before = old.Renderings.FirstOrDefault(x => x.Uid == r.Uid);
            if (before is null || !string.Equals(before.Placeholder, r.Placeholder, StringComparison.OrdinalIgnoreCase))
            {
                var rule = await layouts.RuleForAsync(r.Placeholder, ct);
                if (!rule.Editable) throw KeystoneException.Invalid($"The {phName} placeholder is locked by its placeholder settings.");
                if (!rule.Allowed.Contains(def.Name, StringComparer.OrdinalIgnoreCase))
                    throw KeystoneException.Invalid($"{def.Name} isn't allowed in {phName}. Allowed: {(rule.Allowed.Count == 0 ? "nothing" : string.Join(", ", rule.Allowed))}.");
            }
        }
        foreach (var group in layout.Renderings.GroupBy(r => r.Placeholder, StringComparer.OrdinalIgnoreCase))
        {
            var rule = await layouts.RuleForAsync(group.Key, ct);
            var before = old.Renderings.Count(o => string.Equals(o.Placeholder, group.Key, StringComparison.OrdinalIgnoreCase));
            if (rule.Max > 0 && group.Count() > rule.Max && group.Count() > before)
                throw KeystoneException.Invalid($"{PlaceholderKeys.Parse(group.Key).Name} holds at most {rule.Max} component{(rule.Max == 1 ? "" : "s")}.");
        }
    }

    /// <summary>
    /// With a parameters template, parameters must be its fields and are normalized by type (empty values are dropped, so the
    /// template's standard value applies). Without one, any text key/value pairs are kept.
    /// </summary>
    private async Task<Dictionary<string, string>> CheckParametersAsync(RenderingDefinition def, Dictionary<string, string> parameters, CancellationToken ct)
    {
        if (def.ParametersTemplate is null || await templates.FindByNameAsync(def.ParametersTemplate, ct) is not { } pt) return parameters;
        var fields = (await templates.FieldsAsync(pt.Id, ct)).ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, string>();
        foreach (var (k, val) in parameters)
        {
            if (!fields.TryGetValue(k, out var f)) throw KeystoneException.Invalid($"{def.Name} has no parameter called {k}. Its parameters: {string.Join(", ", fields.Keys)}.");
            if (f.Type == FieldTypes.Droplist && !string.IsNullOrEmpty(val) && !DroplistValues(f.Source).Contains(val))
                throw KeystoneException.Invalid($"{def.Name}: {f.Name} must be one of {string.Join(", ", DroplistValues(f.Source))}.");
            var v = Normalize(f.Type, val ?? "");
            if (v.Length > 0 || f.Type == FieldTypes.Checkbox) result[f.Name] = v;
        }
        return result;
    }
}
