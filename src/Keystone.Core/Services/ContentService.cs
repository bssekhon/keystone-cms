using System.Text.RegularExpressions;
using Keystone.Core.Data;
using Keystone.Core.Domain;

namespace Keystone.Core.Services;

public sealed record TreeNode(Guid Id, string Name, Guid TemplateId, string TemplateName, bool HasChildren, WorkflowState LatestState, bool HasRules);
public sealed record VersionInfo(int Number, WorkflowState State, string UpdatedBy, DateTime UpdatedUtc, bool Publishable = true);
public sealed record FieldValue(string Section, string Name, string Type, string? Source, Guid DefinedOn, string DefinedOnName, string Value, bool IsStandardValue, string? StandardValue);
public sealed record ItemRights(bool Read, bool Write, bool Create, bool Delete);
public sealed record NamedRef(Guid Id, string Name);
public sealed record PublishStatus(int? LiveVersion, int? PublishableVersion, string Summary);
public sealed record ItemDetail(
    Guid Id, string Name, string Path, Guid? ParentId, Guid TemplateId, string TemplateName, string Language,
    int? Version, IReadOnlyList<VersionInfo> Versions, IReadOnlyList<FieldValue> Fields, bool Workflow, WorkflowState? State,
    IReadOnlyList<WorkflowEvent> History, ItemRights Rights, string? ReadOnlyReason, IReadOnlyList<NamedRef> InsertOptions,
    LayoutDefinition? Layout, string? Route, PublishStatus Publish, bool HasRules, IReadOnlyList<string> LanguagesWithVersions,
    IReadOnlyList<NamedRef> Breadcrumb);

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
            fields.Add(new FieldValue(f.Section, f.Name, f.Type, f.Source, f.DefinedOn, f.DefinedOnName, has ? live!.Fields[f.Name] : std ?? "", !has, std));
        }
        var crumbs = new List<NamedRef>();
        for (PublishedItem? at = any; at != null; at = at.ParentId is Guid pid ? (await store.GetPublishedAllLanguagesAsync(pid, ct)).FirstOrDefault() : null)
            crumbs.Insert(0, new NamedRef(at.ItemId, at.Name));

        return new ItemDetail(id, any.Name, any.Path, any.ParentId, any.TemplateId, template.Name, lang, live?.Version,
            live != null ? [new VersionInfo(live.Version, WorkflowState.None, "Published", live.PublishedUtc)] : [], fields, false, null,
            [], new ItemRights(true, false, false, false), "The web database is read only.", [], any.Layout,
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

        var fields = new List<FieldValue>();
        foreach (var f in await templates.FieldsAsync(item.TemplateId, ct))
        {
            var std = (await templates.StandardValueAsync(item.TemplateId, f.Name, ct))?.Replace("$name", item.Name);
            var has = current != null && current.Fields.ContainsKey(f.Name);
            fields.Add(new FieldValue(f.Section, f.Name, f.Type, f.Source, f.DefinedOn, f.DefinedOnName,
                has ? current!.Fields[f.Name] : std ?? "", !has, std));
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

        return new ItemDetail(item.Id, item.Name, item.Path, item.ParentId, item.TemplateId, template.Name, lang, current?.Number,
            versions.Select(v => new VersionInfo(v.Number, v.State, v.UpdatedBy, v.UpdatedUtc, v.Publishable)).ToList(), fields, workflow, current?.State,
            history, rights, readOnly, insert, item.Layout, item.Layout != null ? options.RouteFor(item.Path) : null,
            await PublishStatusAsync(item, lang, versions, workflow, ct), user.IsAdmin && await access.HasRulesAsync(id, ct),
            await store.GetLanguagesWithVersionsAsync(id, ct), crumbs);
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
        return new PublishStatus(live?.Version, publishable?.Number, summary);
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
    internal async Task<Item> CreateAsync(UserContext user, Guid parentId, Guid templateId, string name, string lang, bool anyTemplate, CancellationToken ct = default)
    {
        ValidateLanguage(lang);
        name = (name ?? "").Trim();
        if (!NameRule().IsMatch(name)) throw KeystoneException.Invalid("Use 1–100 letters, digits, spaces, dots, dashes or underscores, starting with a letter or digit.");
        await access.DemandAsync(user, Right.Read, parentId, ct);
        await access.DemandAsync(user, Right.Create, parentId, ct);
        var parent = await RequireItemAsync(parentId, ct);
        if (!(anyTemplate && user.IsAdmin) && !(await InsertOptionsAsync(parent, ct)).Contains(templateId))
            throw KeystoneException.Invalid("That template isn't an insert option here.");
        var siblings = await tree.ChildrenAsync(parentId, ct);
        if (siblings.Any(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw KeystoneException.Conflict("An item with that name already exists here.");
        if (templateId == DictionaryService.EntryTemplateId)
        {
            DictionaryService.CheckKey(name);
            await DictionaryService.CheckUniqueAsync(tree, options, [(name, parent.Path + "/" + name)], new HashSet<Guid>(), ct);
        }

        var layout = await templates.DefaultLayoutAsync(templateId, ct);
        var item = new Item
        {
            Name = name, ParentId = parentId, TemplateId = templateId, Path = parent.Path + "/" + name,
            SortOrder = siblings.Count == 0 ? 0 : siblings.Max(s => s.SortOrder) + 1,
            Layout = layout?.Clone(newUids: true), CreatedBy = user.Name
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
        if (workflow && v.State == WorkflowState.Approved)
        {
            var created = new ItemVersion
            {
                ItemId = id, Language = lang, Number = versions.Max(x => x.Number) + 1, State = WorkflowState.Draft,
                Fields = new Dictionary<string, string>(v.Fields, StringComparer.OrdinalIgnoreCase), UpdatedBy = user.Name
            };
            await store.AddWorkflowEventAsync(new WorkflowEvent { ItemId = id, Language = lang, Version = created.Number, Action = $"Created from v{v.Number}", User = user.Name }, ct);
            v = created;
        }
        var isNew = v.Id == 0;
        foreach (var (k, val) in changes)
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

    private static string Normalize(string type, string value) => type switch
    {
        FieldTypes.Checkbox => value is "1" or "true" or "True" ? "1" : "",
        FieldTypes.Number => decimal.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d.ToString(System.Globalization.CultureInfo.InvariantCulture) : "",
        FieldTypes.Date => DateOnly.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var date) ? date.ToString("yyyy-MM-dd") : "",
        FieldTypes.Text => value.ReplaceLineEndings(" ").Trim(),
        FieldTypes.Droplink => Guid.TryParse(value, out var g) ? g.ToString("D") : "",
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
            Fields = empty || last is null ? new(StringComparer.OrdinalIgnoreCase) : new Dictionary<string, string>(last.Fields, StringComparer.OrdinalIgnoreCase)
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
    /// Copies an older version's fields into the latest version. Never creates a version: in workflow the latest must be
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

    // ------------------------------------------------------------------ layout
    /// <summary>
    /// Replaces the shared layout. Placeholder settings apply to renderings that are new or moved to another
    /// placeholder; components already in place stay even if the rules changed since.
    /// </summary>
    public async Task UpdateLayoutAsync(UserContext user, Guid id, LayoutDefinition layout, CancellationToken ct = default)
    {
        await access.DemandAsync(user, Right.Read, id, ct);
        await access.DemandAsync(user, Right.Write, id, ct);
        var item = await RequireItemAsync(id, ct);
        if (item.Layout is null) throw KeystoneException.Invalid("This item has no layout. Only pages have presentation details.");
        var old = item.Layout;
        var renderings = await layouts.RenderingsAsync(ct);

        foreach (var r in layout.Renderings)
        {
            if (r.Uid == Guid.Empty) r.Uid = Guid.NewGuid();
            var def = renderings.FirstOrDefault(d => string.Equals(d.Name, r.Rendering, StringComparison.OrdinalIgnoreCase))
                ?? throw KeystoneException.Invalid($"Unknown rendering '{r.Rendering}'.");
            r.Rendering = def.Name;
            if (r.DataSource is Guid ds)
            {
                var dsItem = await store.GetItemAsync(ds, ct) ?? throw KeystoneException.Invalid($"The content for {def.Name} no longer exists.");
                if (def.DatasourceTemplate != null && !string.Equals((await templates.GetAsync(dsItem.TemplateId, ct))?.Name, def.DatasourceTemplate, StringComparison.OrdinalIgnoreCase))
                    throw KeystoneException.Invalid($"{def.Name} needs content based on the {def.DatasourceTemplate} template.");
            }
            r.Personalization ??= [];
            await Keystone.Core.Personalization.PersonalizationValidator.ValidateAsync(r.Personalization, def.Name, def.DatasourceTemplate,
                async id => await store.GetItemAsync(id, ct) is { } it ? (await templates.GetAsync(it.TemplateId, ct))?.Name : null, ct);
            var before = old.Renderings.FirstOrDefault(o => o.Uid == r.Uid);
            if (before is null || !string.Equals(before.Placeholder, r.Placeholder, StringComparison.OrdinalIgnoreCase))
            {
                var rule = await layouts.RuleForAsync(r.Placeholder, ct);
                if (!rule.Editable) throw KeystoneException.Invalid($"The {r.Placeholder} placeholder is locked by its placeholder settings.");
                if (!rule.Allowed.Contains(def.Name, StringComparer.OrdinalIgnoreCase))
                    throw KeystoneException.Invalid($"{def.Name} isn't allowed in {r.Placeholder}. Allowed: {(rule.Allowed.Count == 0 ? "nothing" : string.Join(", ", rule.Allowed))}.");
            }
        }
        foreach (var group in layout.Renderings.GroupBy(r => r.Placeholder, StringComparer.OrdinalIgnoreCase))
        {
            var rule = await layouts.RuleForAsync(group.Key, ct);
            var before = old.Renderings.Count(o => string.Equals(o.Placeholder, group.Key, StringComparison.OrdinalIgnoreCase));
            if (rule.Max > 0 && group.Count() > rule.Max && group.Count() > before)
                throw KeystoneException.Invalid($"{group.Key} holds at most {rule.Max} component{(rule.Max == 1 ? "" : "s")}.");
        }
        if (layout.Renderings.Select(r => r.Uid).Distinct().Count() != layout.Renderings.Count)
            throw KeystoneException.Invalid("Each rendering needs a unique id.");
        item.Layout = layout;
        await store.SaveItemAsync(item, ct);
    }
}
