using System.Security.Cryptography;
using System.Text;
using Keystone.Core.Data;
using Keystone.Core.Domain;
using Keystone.Core.Services;

namespace Keystone.Core.Serialization;

/// <summary>
/// Content serialization: <see cref="PullAsync"/> writes items and templates from the master database to disk,
/// <see cref="PushAsync"/> makes the master database match disk. Push never publishes; publish afterwards.
/// </summary>
public sealed class SerializationService(IKeystoneStore store, ItemTree tree, TemplateService templates, AccessService access)
{
    /// <summary>Bumped after a push so running CM nodes drop their caches and reindex master.</summary>
    public const string MasterGenerationKey = "master-generation";
    private const string Actor = "serialization";

    // ================================================================ pull: database → disk

    public async Task<SerializationReport> PullAsync(string moduleFile, CancellationToken ct = default)
    {
        var report = new SerializationReport();
        var root = Path.GetDirectoryName(Path.GetFullPath(moduleFile))!;
        if (!File.Exists(moduleFile))
        {
            Directory.CreateDirectory(root);
            await File.WriteAllTextAsync(moduleFile, SerializationJson.Write(SerializationModule.CreateDefault()), ct);
            report.Changes.Add(new(ChangeKind.Create, "module", Rel(root, moduleFile), "default includes: content, media, layout"));
        }
        var module = SerializationModule.Load(moduleFile);
        var db = await DbSnapshot.LoadAsync(store, ct);

        var itemsDir = Path.Combine(root, "items");
        foreach (var inc in module.Items)
        {
            var incDir = Path.Combine(itemsDir, inc.Name);
            if (!db.ByPath.TryGetValue(inc.Path, out var rootItem))
            {
                report.Warnings.Add($"Include '{inc.Name}': {inc.Path} doesn't exist in this database. Its files were left alone.");
                continue;
            }
            var desired = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var (item, rel) in FilePaths(Scope(rootItem, inc, db), db))
            {
                var (dto, blob) = await BuildAsync(item, db, module.Security, report, ct);
                desired[Path.GetFullPath(Path.Combine(incDir, rel + ".json"))] = Encoding.UTF8.GetBytes(SerializationJson.Write(dto));
                if (blob != null) desired[Path.GetFullPath(Path.Combine(incDir, rel + ".media"))] = blob.Data;
            }
            await SyncFolderAsync(root, incDir, desired, "item", report, ct);
        }
        // Include folders that are no longer in the module.
        if (Directory.Exists(itemsDir))
            foreach (var dir in Directory.GetDirectories(itemsDir))
                if (!module.Items.Any(i => string.Equals(i.Name, Path.GetFileName(dir), StringComparison.OrdinalIgnoreCase)))
                {
                    Directory.Delete(dir, true);
                    report.Changes.Add(new(ChangeKind.Delete, "include", Rel(root, dir), "not in the module any more"));
                }

        if (module.Templates.Any)
        {
            var desired = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in db.Templates.Values.Where(t => module.Templates.Includes(t.Name)).OrderBy(t => t.Name, StringComparer.Ordinal).ThenBy(t => t.Id))
            {
                var name = FileNames.Sanitize(t.Name);
                if (!used.Add(name)) name += "~" + t.Id.ToString("N")[..8];
                desired[Path.GetFullPath(Path.Combine(root, "templates", name + ".json"))] = Encoding.UTF8.GetBytes(SerializationJson.Write(ToDto(t)));
            }
            await SyncFolderAsync(root, Path.Combine(root, "templates"), desired, "template", report, ct);
        }
        return report;
    }

    private static async Task SyncFolderAsync(string root, string dir, Dictionary<string, byte[]> desired, string what, SerializationReport report, CancellationToken ct)
    {
        foreach (var (file, bytes) in desired.OrderBy(d => d.Key, StringComparer.Ordinal))
        {
            var exists = File.Exists(file);
            if (exists && (await File.ReadAllBytesAsync(file, ct)).AsSpan().SequenceEqual(bytes)) { report.Unchanged++; continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllBytesAsync(file, bytes, ct);
            report.Changes.Add(new(exists ? ChangeKind.Update : ChangeKind.Create, file.EndsWith(".media") ? "media" : what, Rel(root, file)));
        }
        if (!Directory.Exists(dir)) return;
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToList())
            if ((file.EndsWith(".json") || file.EndsWith(".media")) && !desired.ContainsKey(Path.GetFullPath(file)))
            {
                File.Delete(file);
                report.Changes.Add(new(ChangeKind.Delete, file.EndsWith(".media") ? "media" : what, Rel(root, file)));
            }
        foreach (var sub in Directory.GetDirectories(dir, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
            if (!Directory.EnumerateFileSystemEntries(sub).Any()) Directory.Delete(sub);
    }

    // ================================================================ push: disk → database

    public async Task<SerializationReport> PushAsync(string moduleFile, bool whatIf, CancellationToken ct = default)
    {
        // A real push runs a preview first and writes nothing if anything is wrong.
        if (!whatIf && await PushAsync(moduleFile, whatIf: true, ct) is { HasErrors: true } preview) return preview;
        var report = new SerializationReport { WhatIf = whatIf };
        if (!File.Exists(moduleFile)) { report.Errors.Add($"{moduleFile} not found. Run pull first."); return report; }
        var root = Path.GetDirectoryName(Path.GetFullPath(moduleFile))!;
        var module = SerializationModule.Load(moduleFile);

        // ---- read and check everything on disk before changing anything
        var disk = new List<(IncludeRule Inc, SerializedItem Dto, string File)>();
        foreach (var inc in module.Items)
        {
            var incDir = Path.Combine(root, "items", inc.Name);
            var files = Directory.Exists(incDir) ? Directory.GetFiles(incDir, "*.json", SearchOption.AllDirectories) : [];
            if (files.Length == 0) { report.Errors.Add($"Include '{inc.Name}' has no files in {Rel(root, incDir)}. Run pull first; pushing it would delete {inc.Path}."); continue; }
            foreach (var file in files.Order(StringComparer.Ordinal))
            {
                SerializedItem dto;
                try { dto = SerializationJson.Read<SerializedItem>(await File.ReadAllTextAsync(file, ct)); }
                catch (Exception e) { report.Errors.Add($"{Rel(root, file)}: {e.Message}"); continue; }
                if (!inc.Covers(dto.Path)) report.Errors.Add($"{Rel(root, file)}: {dto.Path} is outside include '{inc.Name}'.");
                else if (dto.Media != null && !MediaFileOk(file, dto.Media)) report.Errors.Add($"{Rel(root, file)}: the .media file is missing or doesn't match its sha256.");
                else disk.Add((inc, dto, file));
            }
        }
        foreach (var dup in disk.GroupBy(d => d.Dto.Id).Where(g => g.Count() > 1))
            report.Errors.Add($"Item {dup.Key} is in more than one file: {string.Join(", ", dup.Select(d => Rel(root, d.File)))}.");

        var diskTemplates = new List<SerializedTemplate>();
        if (module.Templates.Any)
        {
            var dir = Path.Combine(root, "templates");
            foreach (var file in Directory.Exists(dir) ? Directory.GetFiles(dir, "*.json").Order(StringComparer.Ordinal).ToArray() : [])
            {
                try
                {
                    var t = SerializationJson.Read<SerializedTemplate>(await File.ReadAllTextAsync(file, ct));
                    if (module.Templates.Includes(t.Name)) diskTemplates.Add(t);
                    else report.Warnings.Add($"{Rel(root, file)}: template {t.Name} isn't in the module's templates list, so it was skipped.");
                }
                catch (Exception e) { report.Errors.Add($"{Rel(root, file)}: {e.Message}"); }
            }
        }
        if (report.HasErrors) return report;

        var db = await DbSnapshot.LoadAsync(store, ct);
        var changed = false;

        // Files written before layouts were inherited hold whole layouts: read them as changes over the template's layout.
        var templateDefs = db.Templates.Values.ToDictionary(t => t.Id, t => t.Definition);
        foreach (var t in diskTemplates) templateDefs[t.Id] = t.Definition;
        LayoutDefinition? TemplateLayout(Guid id, HashSet<Guid> seen) =>
            !seen.Add(id) || !templateDefs.TryGetValue(id, out var d) ? null : d.DefaultLayout ?? d.BaseTemplates.Select(b => TemplateLayout(b, seen)).FirstOrDefault(l => l != null);
        foreach (var (_, dto, _) in disk)
            if (dto.Layout is { Format: 0 } legacy) dto.Layout = LayoutMerge.FromLegacy(TemplateLayout(dto.Template, []), legacy);

        // ---- templates first: items refer to them
        var templateIds = db.Templates.Keys.ToHashSet();
        foreach (var t in diskTemplates)
        {
            var wanted = SerializationJson.Write(t);
            if (db.Templates.TryGetValue(t.Id, out var current))
            {
                if (SerializationJson.Write(ToDto(current)) == wanted) { report.Unchanged++; continue; }
                report.Changes.Add(new(ChangeKind.Update, "template", t.Name));
            }
            else
            {
                if (db.Templates.Values.FirstOrDefault(x => string.Equals(x.Name, t.Name, StringComparison.OrdinalIgnoreCase)) is { } clash)
                    report.Warnings.Add($"Template '{t.Name}' already exists here with a different ID ({clash.Id}); both will exist after the push.");
                report.Changes.Add(new(ChangeKind.Create, "template", t.Name));
                templateIds.Add(t.Id);
            }
            if (!whatIf) await store.SaveTemplateAsync(new Template { Id = t.Id, Name = t.Name, Definition = t.Definition }, ct);
            // (Definition.StandardValues keeps its case-insensitive comparer: the JSON options populate existing collections.)
            changed = true;
        }

        // ---- deletes: items in an include's scope that aren't on disk (and everything under them)
        var diskIds = disk.Select(d => d.Dto.Id).ToHashSet();
        var known = db.Items.Keys.ToHashSet();
        foreach (var inc in module.Items.Where(i => i.AllowedPushOperations == PushOperations.CreateUpdateAndDelete))
        {
            if (!db.ByPath.TryGetValue(inc.Path, out var rootItem)) continue;
            foreach (var gone in Scope(rootItem, inc, db).Where(i => !diskIds.Contains(i.Id)).OrderBy(i => i.Path.Length))
            {
                if (!known.Contains(gone.Id)) continue; // already removed with an ancestor
                var subtree = db.SelfAndDescendants(gone.Id).Where(i => !diskIds.Contains(i.Id)).Select(i => i.Id).ToList();
                var outside = db.SelfAndDescendants(gone.Id).Count(i => !inc.Covers(i.Path));
                var notes = new List<string>();
                if (subtree.Count > 1) notes.Add($"with {subtree.Count - 1} item(s) under it");
                if (outside > 0) notes.Add($"{outside} of them excluded from serialization");
                report.Changes.Add(new(ChangeKind.Delete, "item", gone.Path, notes.Count > 0 ? string.Join("; ", notes) : null));
                if (!whatIf) await store.DeleteItemsAsync(subtree, ct);
                known.ExceptWith(subtree);
                changed = true;
            }
        }

        // ---- creates and updates, parents before children
        var pathOf = db.Items.Values.Where(i => known.Contains(i.Id)).ToDictionary(i => i.Id, i => i.Path);
        var idAt = pathOf.ToDictionary(p => p.Value, p => p.Key, StringComparer.OrdinalIgnoreCase);
        var moved = new List<Guid>();
        foreach (var (inc, dto, file) in disk.OrderBy(d => d.Dto.Depth).ThenBy(d => d.Dto.Path, StringComparer.OrdinalIgnoreCase))
        {
            var where = Rel(root, file);
            if (dto.Parent is not { } parentId || !pathOf.TryGetValue(parentId, out var parentPath)) { report.Errors.Add($"{where}: parent {dto.Parent} isn't in the database or on disk."); continue; }
            if (!string.Equals(parentPath + "/" + dto.Name, dto.Path, StringComparison.OrdinalIgnoreCase)) { report.Errors.Add($"{where}: path {dto.Path} doesn't match its parent's path {parentPath}."); continue; }
            if (!templateIds.Contains(dto.Template)) { report.Errors.Add($"{where}: template {dto.TemplateName ?? dto.Template.ToString()} doesn't exist here. Serialize templates too."); continue; }
            if (idAt.TryGetValue(dto.Path, out var holder) && holder != dto.Id) { report.Errors.Add($"{where}: {dto.Path} is already taken by another item ({holder})."); continue; }

            if (!known.Contains(dto.Id))
            {
                report.Changes.Add(new(ChangeKind.Create, "item", dto.Path));
                if (!whatIf) await CreateAsync(dto, file, db, report, ct);
            }
            else
            {
                if (inc.AllowedPushOperations == PushOperations.CreateOnly) { report.Unchanged++; continue; }
                var item = db.Items[dto.Id];
                var (current, _) = await BuildAsync(item, db, module.Security, null, ct);
                var differences = Differences(current, dto);
                if (differences.Count == 0) { report.Unchanged++; continue; }
                report.Changes.Add(new(ChangeKind.Update, "item", dto.Path, string.Join(", ", differences)));
                var oldPath = item.Path;
                if (!whatIf) await UpdateAsync(item, current, dto, file, db, module.Security, report, ct);
                if (!string.Equals(oldPath, dto.Path, StringComparison.Ordinal)) { moved.Add(dto.Id); idAt.Remove(oldPath); }
            }
            known.Add(dto.Id);
            pathOf[dto.Id] = dto.Path;
            idAt[dto.Path] = dto.Id;
            changed = true;
        }

        if (!whatIf && moved.Count > 0) await RepairPathsAsync(moved, ct);
        if (!whatIf && changed)
        {
            long.TryParse(await store.GetSettingAsync(MasterGenerationKey, ct), out var g);
            await store.SetSettingAsync(MasterGenerationKey, (g + 1).ToString(), ct);
            tree.Invalidate(); templates.Invalidate(); access.Invalidate();
        }
        return report;
    }

    private async Task CreateAsync(SerializedItem dto, string file, DbSnapshot db, SerializationReport report, CancellationToken ct)
    {
        await store.SaveItemAsync(new Item
        {
            Id = dto.Id, Name = dto.Name, ParentId = dto.Parent, TemplateId = dto.Template, Path = dto.Path,
            SortOrder = dto.SortOrder, Layout = dto.Layout, CreatedBy = Actor,
            SharedFields = SharedOf(dto), UnversionedFields = UnversionedOf(dto)
        }, ct);
        foreach (var (lang, versions) in dto.Languages)
            foreach (var v in versions)
            {
                await store.SaveVersionAsync(NewVersion(dto.Id, lang, v), ct);
                await store.AddWorkflowEventAsync(new WorkflowEvent { ItemId = dto.Id, Language = lang, Version = v.Version, Action = "Created by serialization push", User = Actor }, ct);
            }
        if (dto.Security is { Count: > 0 }) await store.ReplaceAccessRulesAsync(dto.Id, ToRules(dto, db, report), ct);
        if (dto.Media != null) await store.SaveMediaAsync(await ReadMediaAsync(dto, file, ct), ct);
    }

    private async Task UpdateAsync(Item item, SerializedItem current, SerializedItem dto, string file, DbSnapshot db, bool security, SerializationReport report, CancellationToken ct)
    {
        item.Name = dto.Name; item.ParentId = dto.Parent; item.TemplateId = dto.Template; item.Path = dto.Path;
        item.SortOrder = dto.SortOrder; item.Layout = dto.Layout;
        item.SharedFields = SharedOf(dto); item.UnversionedFields = UnversionedOf(dto);
        await store.SaveItemAsync(item, ct);

        var existing = await store.GetVersionsAsync(item.Id, null, ct);
        foreach (var (lang, versions) in dto.Languages)
            foreach (var v in versions)
            {
                var have = existing.FirstOrDefault(x => x.Language == lang && x.Number == v.Version);
                if (have != null && have.State == v.State && have.Publishable == (v.Publishable ?? true) && SameFields(have.Fields, v.Fields)
                    && SerializationJson.Write(have.FinalLayout) == SerializationJson.Write(v.FinalLayout)) continue;
                var save = have ?? NewVersion(item.Id, lang, v);
                save.State = v.State;
                save.Publishable = v.Publishable ?? true;
                save.Fields = new Dictionary<string, string>(v.Fields, StringComparer.OrdinalIgnoreCase);
                save.FinalLayout = v.FinalLayout;
                save.UpdatedBy = Actor;
                save.UpdatedUtc = DateTime.UtcNow;
                await store.SaveVersionAsync(save, ct);
                await store.AddWorkflowEventAsync(new WorkflowEvent { ItemId = item.Id, Language = lang, Version = v.Version, Action = (have == null ? "Created" : "Updated") + " by serialization push", User = Actor }, ct);
            }
        foreach (var x in existing.Where(x => !dto.Languages.TryGetValue(x.Language, out var list) || list.All(v => v.Version != x.Number)))
            await store.DeleteVersionAsync(item.Id, x.Language, x.Number, ct);

        if (security && SerializationJson.Write(current.Security) != SerializationJson.Write(dto.Security))
            await store.ReplaceAccessRulesAsync(item.Id, ToRules(dto, db, report), ct);
        if (dto.Media != null && dto.Media.Sha256 != current.Media?.Sha256)
            await store.SaveMediaAsync(await ReadMediaAsync(dto, file, ct), ct);
        else if (dto.Media == null && current.Media != null)
            report.Warnings.Add($"{dto.Path}: has media here but none on disk; the media was kept.");
    }

    /// <summary>After a move or rename, items under it (including ones outside serialization) get new paths.</summary>
    private async Task RepairPathsAsync(IEnumerable<Guid> moved, CancellationToken ct)
    {
        var db = await DbSnapshot.LoadAsync(store, ct);
        foreach (var id in moved)
            foreach (var item in db.SelfAndDescendants(id).Skip(1))
            {
                var path = db.Items[item.ParentId!.Value].Path + "/" + item.Name;
                if (item.Path == path) continue;
                item.Path = path;
                await store.SaveItemAsync(item, ct);
            }
    }

    private static List<string> Differences(SerializedItem a, SerializedItem b)
    {
        var list = new List<string>();
        if (a.Path != b.Path) list.Add(a.Parent != b.Parent ? "moved" : "renamed");
        if (a.Template != b.Template) list.Add("template");
        if (a.SortOrder != b.SortOrder) list.Add("sort order");
        if (SerializationJson.Write(a.Layout) != SerializationJson.Write(b.Layout)) list.Add("layout");
        if (SerializationJson.Write(a.Shared) != SerializationJson.Write(b.Shared) || SerializationJson.Write(a.Unversioned) != SerializationJson.Write(b.Unversioned))
            list.Add("shared fields");
        foreach (var lang in a.Languages.Keys.Union(b.Languages.Keys).Order(StringComparer.Ordinal))
            if (SerializationJson.Write(a.Languages.GetValueOrDefault(lang)) != SerializationJson.Write(b.Languages.GetValueOrDefault(lang)))
                list.Add("versions " + lang);
        if (SerializationJson.Write(a.Security) != SerializationJson.Write(b.Security)) list.Add("security");
        if (a.Media?.Sha256 != b.Media?.Sha256 || a.Media?.FileName != b.Media?.FileName) list.Add("media");
        return list;
    }

    // ================================================================ shared

    /// <summary>The item as it would be written to disk, plus its media bytes.</summary>
    private async Task<(SerializedItem, MediaBlob?)> BuildAsync(Item item, DbSnapshot db, bool security, SerializationReport? report, CancellationToken ct)
    {
        var dto = new SerializedItem
        {
            Id = item.Id, Parent = item.ParentId, Path = item.Path, Template = item.TemplateId,
            TemplateName = db.Templates.GetValueOrDefault(item.TemplateId)?.Name, SortOrder = item.SortOrder, Layout = item.Layout,
            Shared = item.SharedFields.Count == 0 ? null : new SortedDictionary<string, string>(item.SharedFields, StringComparer.Ordinal),
            Unversioned = item.UnversionedFields.Count == 0 ? null : new SortedDictionary<string, SortedDictionary<string, string>>(
                item.UnversionedFields.Where(kv => kv.Value.Count > 0).ToDictionary(kv => kv.Key, kv => new SortedDictionary<string, string>(kv.Value, StringComparer.Ordinal)), StringComparer.Ordinal)
        };
        foreach (var g in (await store.GetVersionsAsync(item.Id, null, ct)).GroupBy(v => v.Language))
            dto.Languages[g.Key] = g.OrderBy(v => v.Number).Select(v => new SerializedVersion
            {
                Version = v.Number, State = v.State, Publishable = v.Publishable ? null : false, Fields = new SortedDictionary<string, string>(v.Fields, StringComparer.Ordinal),
                FinalLayout = v.FinalLayout
            }).ToList();
        if (security && db.Rules.TryGetValue(item.Id, out var rules))
        {
            var list = new List<SerializedRule>();
            foreach (var r in rules.Where(r => !r.IsEmpty))
            {
                var account = r.Account;
                if (account.StartsWith("user:") && Guid.TryParse(account[5..], out var uid))
                {
                    if (!db.UserNames.TryGetValue(uid, out var userName)) { report?.Warnings.Add($"{item.Path}: a security rule names a user that no longer exists; it was left out."); continue; }
                    account = "user:" + userName;
                }
                list.Add(new SerializedRule { Account = account, Read = r.Read, Write = r.Write, Create = r.Create, Delete = r.Delete });
            }
            if (list.Count > 0) dto.Security = list.OrderBy(r => r.Account, StringComparer.Ordinal).ToList();
        }
        var blob = await store.GetMediaAsync(item.Id, ct);
        if (blob != null) dto.Media = new SerializedMedia { FileName = blob.FileName, ContentType = blob.ContentType, Sha256 = Sha(blob.Data) };
        return (dto, blob);
    }

    private static List<AccessRule> ToRules(SerializedItem dto, DbSnapshot db, SerializationReport report)
    {
        var list = new List<AccessRule>();
        foreach (var r in dto.Security ?? [])
        {
            var account = r.Account;
            if (account.StartsWith("user:"))
            {
                if (!db.UserIds.TryGetValue(account[5..], out var uid)) { report.Warnings.Add($"{dto.Path}: no user {account[5..]} here, so that security rule was skipped."); continue; }
                account = "user:" + uid;
            }
            list.Add(new AccessRule { ItemId = dto.Id, Account = account, Read = r.Read, Write = r.Write, Create = r.Create, Delete = r.Delete });
        }
        return list;
    }

    private static SerializedTemplate ToDto(Template t)
    {
        // Copy with standard values in a fixed order so files don't churn.
        var d = SerializationJson.Read<TemplateDefinition>(SerializationJson.Write(t.Definition));
        d.StandardValues = t.Definition.StandardValues.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        return new SerializedTemplate { Id = t.Id, Name = t.Name, Definition = d };
    }

    private static ItemVersion NewVersion(Guid itemId, string lang, SerializedVersion v) => new()
    {
        ItemId = itemId, Language = lang, Number = v.Version, State = v.State, Publishable = v.Publishable ?? true,
        Fields = new Dictionary<string, string>(v.Fields, StringComparer.OrdinalIgnoreCase), FinalLayout = v.FinalLayout, UpdatedBy = Actor
    };

    private static Dictionary<string, string> SharedOf(SerializedItem dto) => new(dto.Shared ?? [], StringComparer.OrdinalIgnoreCase);
    private static Dictionary<string, Dictionary<string, string>> UnversionedOf(SerializedItem dto) =>
        (dto.Unversioned ?? []).ToDictionary(kv => kv.Key, kv => new Dictionary<string, string>(kv.Value, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);

    private static bool SameFields(Dictionary<string, string> a, SortedDictionary<string, string> b) =>
        a.Count == b.Count && b.All(kv => a.TryGetValue(kv.Key, out var v) && v == kv.Value);

    private static string MediaPath(string itemFile) => Path.ChangeExtension(itemFile, ".media");
    private static bool MediaFileOk(string itemFile, SerializedMedia media) =>
        File.Exists(MediaPath(itemFile)) && Sha(File.ReadAllBytes(MediaPath(itemFile))) == media.Sha256;
    private static async Task<MediaBlob> ReadMediaAsync(SerializedItem dto, string file, CancellationToken ct) => new()
    {
        ItemId = dto.Id, FileName = dto.Media!.FileName, ContentType = dto.Media.ContentType, Data = await File.ReadAllBytesAsync(MediaPath(file), ct)
    };

    private static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
    private static string Rel(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    /// <summary>Items an include covers, starting at its root item.</summary>
    private static List<Item> Scope(Item root, IncludeRule inc, DbSnapshot db) =>
        db.SelfAndDescendants(root.Id).Where(i => inc.Covers(i.Path)).ToList();

    /// <summary>File path (no extension) for each item, relative to the include folder. Mirrors the tree.</summary>
    private static List<(Item Item, string Rel)> FilePaths(List<Item> scope, DbSnapshot db)
    {
        var inScope = scope.Select(i => i.Id).ToHashSet();
        var segment = new Dictionary<Guid, string>();
        foreach (var siblings in scope.GroupBy(i => i.ParentId))
        {
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var i in siblings.OrderBy(i => i.SortOrder).ThenBy(i => i.Name, StringComparer.Ordinal).ThenBy(i => i.Id))
            {
                var s = FileNames.Sanitize(i.Name);
                if (!taken.Add(s)) { s += "~" + i.Id.ToString("N")[..8]; taken.Add(s); }
                segment[i.Id] = s;
            }
        }
        string RelOf(Item i) => i.ParentId is { } p && inScope.Contains(p) ? RelOf(db.Items[p]) + "/" + segment[i.Id] : segment[i.Id];
        return scope.Select(i => (i, RelOf(i))).ToList();
    }

    /// <summary>Everything a pull or push needs from the master database, read once.</summary>
    private sealed class DbSnapshot
    {
        public Dictionary<Guid, Item> Items { get; private init; } = [];
        public Dictionary<string, Item> ByPath { get; private init; } = [];
        public ILookup<Guid?, Item> Children { get; private init; } = null!;
        public Dictionary<Guid, Template> Templates { get; private init; } = [];
        public Dictionary<Guid, List<AccessRule>> Rules { get; private init; } = [];
        public Dictionary<Guid, string> UserNames { get; private init; } = [];
        public Dictionary<string, Guid> UserIds { get; private init; } = [];

        public static async Task<DbSnapshot> LoadAsync(IKeystoneStore store, CancellationToken ct)
        {
            var items = await store.GetAllItemsAsync(ct);
            var users = await store.GetUsersAsync(ct);
            return new DbSnapshot
            {
                Items = items.ToDictionary(i => i.Id),
                ByPath = items.GroupBy(i => i.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase),
                Children = items.ToLookup(i => i.ParentId),
                Templates = (await store.GetTemplatesAsync(ct)).ToDictionary(t => t.Id),
                Rules = (await store.GetAccessRulesAsync(ct)).GroupBy(r => r.ItemId).ToDictionary(g => g.Key, g => g.ToList()),
                UserNames = users.ToDictionary(u => u.Id, u => u.UserName),
                UserIds = users.ToDictionary(u => u.UserName, u => u.Id, StringComparer.OrdinalIgnoreCase),
            };
        }

        public IEnumerable<Item> SelfAndDescendants(Guid id)
        {
            if (!Items.TryGetValue(id, out var self)) yield break;
            var stack = new Stack<Item>(new[] { self });
            while (stack.Count > 0)
            {
                var i = stack.Pop();
                yield return i;
                foreach (var c in Children[i.Id].OrderByDescending(c => c.SortOrder).ThenByDescending(c => c.Name, StringComparer.Ordinal)) stack.Push(c);
            }
        }
    }
}
