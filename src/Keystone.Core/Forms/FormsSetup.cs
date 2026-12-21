using Keystone.Core.Data;
using Keystone.Core.Domain;
using Keystone.Core.Publishing;
using Keystone.Core.Seeding;
using Keystone.Core.Services;
using Microsoft.Extensions.Logging;

namespace Keystone.Core.Forms;

/// <summary>
/// Adds forms to a store: the Form and Forms Folder templates, /keystone/forms, the Form rendering, "Form" on the main
/// placeholder and a sample Contact form (plus a Contact page when demo content is on). Fresh stores get this during
/// seeding; stores seeded before forms existed get it once at CM startup. Every piece is skipped when already there,
/// and IDs come from <see cref="StableId"/> so every environment matches.
/// </summary>
public sealed class FormsSetup(IKeystoneStore store, TemplateService templates, ItemTree tree, AccessService access,
    PublishService publisher, KeystoneOptions options, SeedOptions seed, ILogger<FormsSetup> log)
{
    public const string UpgradeKey = "upgrade:forms";
    public const string FormTemplate = "Form", FolderTemplate = "Forms Folder", DefinitionField = "Definition";
    public string FormsPath => options.FormsPath;

    /// <summary>Runs once per store (remembered in a setting). Returns true when anything was added.</summary>
    public async Task<bool> EnsureAsync(CancellationToken ct = default)
    {
        if (await store.GetSettingAsync(UpgradeKey, ct) == "1") return false;
        var added = await AddAsync(publish: true, ct);
        await store.SetSettingAsync(UpgradeKey, "1", ct);
        if (added.Count > 0) log.LogInformation("Forms added to this store: {Items}.", string.Join(", ", added));
        return added.Count > 0;
    }

    /// <summary>Adds whatever is missing. The seeder calls this before its first publish, so it passes publish: false.</summary>
    internal async Task<List<string>> AddAsync(bool publish, CancellationToken ct)
    {
        var added = new List<string>();
        var toPublish = new List<Guid>();

        // ---- templates
        var all = await store.GetTemplatesAsync(ct);
        var form = all.FirstOrDefault(t => t.Id == StableId.ForTemplate(FormTemplate));
        if (form is null)
        {
            form = new Template { Id = StableId.ForTemplate(FormTemplate), Name = FormTemplate };
            form.Definition.Sections.Add(new TemplateSection { Name = "Form", Fields = [new FieldDefinition { Name = DefinitionField, Type = FieldTypes.MultiLine }] });
            form.Definition.StandardValues[DefinitionField] = new FormDefinition().ToJson();
            await store.SaveTemplateAsync(form, ct);
            added.Add("template " + FormTemplate);
        }
        var folder = all.FirstOrDefault(t => t.Id == StableId.ForTemplate(FolderTemplate));
        if (folder is null)
        {
            folder = new Template { Id = StableId.ForTemplate(FolderTemplate), Name = FolderTemplate };
            folder.Definition.InsertOptions = [form.Id, folder.Id];
            await store.SaveTemplateAsync(folder, ct);
            added.Add("template " + FolderTemplate);
        }
        templates.Invalidate();

        // ---- /keystone/forms
        var root = await tree.FindByPathAsync("/keystone", ct);
        if (root is null) return added;
        var formsRoot = await EnsureItemAsync(root, FormsPath.Split('/')[^1], folder.Id, 1000, new(), added, ct);
        if (formsRoot.Created) toPublish.Add(formsRoot.Item.Id);

        // ---- rendering and placeholder rule
        if (await tree.FindByPathAsync(options.RenderingsPath, ct) is { } renderings)
        {
            var r = await EnsureItemAsync(renderings, "Form", (await TemplateByNameAsync("View Rendering", ct))?.Id, 1000,
                new() { ["ComponentName"] = "Form", ["DatasourceTemplate"] = FormTemplate }, added, ct);
            if (r.Created) toPublish.Add(r.Item.Id);
        }
        if (await tree.FindByPathAsync(options.PlaceholderSettingsPath + "/main", ct) is { } main)
        {
            var v = (await store.GetVersionsAsync(main.Id, options.DefaultLanguage, ct)).LastOrDefault();
            if (v != null)
            {
                var allowed = (v.Fields.GetValueOrDefault("AllowedRenderings") ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                if (allowed.Count > 0 && !allowed.Contains("Form", StringComparer.OrdinalIgnoreCase))
                {
                    allowed.Add("Form");
                    v.Fields["AllowedRenderings"] = string.Join("|", allowed);
                    v.UpdatedUtc = DateTime.UtcNow;
                    await store.SaveVersionAsync(v, ct);
                    toPublish.Add(main.Id);
                    added.Add("Form on the main placeholder");
                }
            }
        }

        // ---- sample form and page
        var contact = await EnsureItemAsync(formsRoot.Item, "Contact", form.Id, 0,
            new() { [DefinitionField] = SampleContactForm().ToJson() }, added, ct);
        if (contact.Created) toPublish.Add(contact.Item.Id);

        if (seed.DemoContent && await tree.FindByPathAsync(options.SiteRoot, ct) is { } home
            && await TemplateByNameAsync("Page", ct) is { } page && await tree.FindByPathAsync(options.SiteRoot + "/Contact", ct) is null)
        {
            var path = home.Path + "/Contact";
            var item = new Item
            {
                Id = StableId.ForItemPath(path), Name = "Contact", ParentId = home.Id, TemplateId = page.Id, Path = path, SortOrder = 1000, CreatedBy = "Seeder",
                // The page template's layout without its card list, plus the form (stored as changes over the template's layout).
                Layout = LayoutMerge.FromLegacy(page.Definition.DefaultLayout, LayoutDelta.Whole(new LayoutDefinition
                {
                    Renderings =
                    [
                        new() { Uid = StableId.Create("item:" + path + ":rendering:0"), Placeholder = "header", Rendering = "Navigation" },
                        new() { Uid = StableId.Create("item:" + path + ":rendering:1"), Placeholder = "main", Rendering = "Rich Text" },
                        new() { Uid = StableId.Create("item:" + path + ":rendering:2"), Placeholder = "main", Rendering = "Form", DataSource = contact.Item.Id },
                    ]
                }))
            };
            await store.SaveItemAsync(item, ct);
            await store.SaveVersionAsync(new ItemVersion
            {
                ItemId = item.Id, Language = options.DefaultLanguage, Number = 1, State = WorkflowState.Approved, UpdatedBy = "Seeder",
                Fields = new(StringComparer.OrdinalIgnoreCase) { ["Title"] = "Contact us", ["Body"] = "Tell us about your project and we'll get back to you within one working day.", ["MetaDescription"] = "Get in touch with Acme" }
            }, ct);
            await store.AddWorkflowEventAsync(new WorkflowEvent { ItemId = item.Id, Language = options.DefaultLanguage, Version = 1, Action = "Approved", User = "Seeder" }, ct);
            toPublish.Add(item.Id);
            added.Add(path);
        }

        tree.Invalidate(); access.Invalidate();
        if (publish && toPublish.Count > 0)
            foreach (var id in toPublish)
                await publisher.RunAsync(new PublishJob { RootItemId = id, Deep = false, Related = false, Languages = [options.DefaultLanguage], RequestedBy = "Forms setup" }, ct);
        return added;
    }

    private async Task<Template?> TemplateByNameAsync(string name, CancellationToken ct) =>
        (await store.GetTemplatesAsync(ct)).FirstOrDefault(t => t.Name == name);

    private async Task<(Item Item, bool Created)> EnsureItemAsync(Item parent, string name, Guid? templateId, int sort, Dictionary<string, string> fields, List<string> added, CancellationToken ct)
    {
        var path = parent.Path + "/" + name;
        if (await tree.FindByPathAsync(path, ct) is { } existing) return (existing, false);
        if (templateId is not Guid tid) throw new InvalidOperationException($"Can't create {path}: its template is missing.");
        var item = new Item { Id = StableId.ForItemPath(path), Name = name, ParentId = parent.Id, TemplateId = tid, Path = path, SortOrder = sort, CreatedBy = "Seeder" };
        await store.SaveItemAsync(item, ct);
        await store.SaveVersionAsync(new ItemVersion { ItemId = item.Id, Language = options.DefaultLanguage, Number = 1, State = WorkflowState.None, UpdatedBy = "Seeder", Fields = new(fields, StringComparer.OrdinalIgnoreCase) }, ct);
        tree.Invalidate();
        added.Add(path);
        return (item, true);
    }

    public static FormDefinition SampleContactForm() => new()
    {
        SubmitText = "Send message",
        SuccessMessage = "Thanks for getting in touch. We'll reply within one working day.",
        Fields =
        [
            new() { Name = "FirstName", Label = "First name", Required = true, MaxLength = 100, Width = "half" },
            new() { Name = "LastName", Label = "Last name", Required = true, MaxLength = 100, Width = "half" },
            new() { Name = "Email", Type = FormFieldTypes.Email, Label = "Email", Required = true },
            new() { Name = "Phone", Type = FormFieldTypes.Tel, Label = "Phone", Help = "Optional. We'll only call if you ask us to." },
            new()
            {
                Name = "Topic", Type = FormFieldTypes.Select, Label = "What can we help with?", Required = true,
                Options = [new() { Value = "sales", Label = "A new project" }, new() { Value = "support", Label = "Support" }, new() { Value = "other", Label = "Something else" }]
            },
            new() { Name = "Message", Type = FormFieldTypes.TextArea, Label = "Message", Required = true, MinLength = 10, MaxLength = 2000 },
            new() { Name = "Consent", Type = FormFieldTypes.Checkbox, Label = "I agree that Acme can store my details to answer this message.", Required = true },
        ],
        Actions = [new() { Type = FormActionTypes.SaveData }],
    };
}
