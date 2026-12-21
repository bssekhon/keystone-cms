using Keystone.Core.Data;
using Keystone.Core.Domain;
using Keystone.Core.Services;
using Microsoft.Extensions.Logging;

namespace Keystone.Core.Analytics;

/// <summary>A goal definition (an item under /keystone/marketing/Goals). Triggers are applied when reports run, so new goals count past events too.</summary>
public sealed record GoalDefinition(Guid Id, string Name, string? Description, int Points, bool Active,
    string? EventName, IReadOnlyList<Guid> FormIds, IReadOnlyList<string> FormNames, IReadOnlyList<Guid> PageIds)
{
    /// <summary>Goal event names that complete this goal: the custom event name and "Form: name" for each form.</summary>
    public IReadOnlyList<string> EventNames =>
        (EventName is { Length: > 0 } e ? new[] { e } : []).Concat(FormNames.Select(f => "Form: " + f)).ToList();
}

/// <summary>A campaign definition (an item under /keystone/marketing/Campaigns), matched by the utm_campaign tag.</summary>
public sealed record CampaignDefinition(Guid Id, string Name, string? Description, string Tag, string? Channel, DateOnly? Start, DateOnly? End, bool Active)
{
    public string Status(DateOnly today) =>
        !Active ? "Inactive" : Start is DateOnly s && today < s ? "Scheduled" : End is DateOnly e && today > e ? "Ended" : "Running";
}

/// <summary>Reads goal and campaign definitions from master (reports run on CM, so definitions need no publishing).</summary>
public sealed class MarketingDefinitions(IKeystoneStore store, TemplateService templates, ItemTree tree, KeystoneOptions options)
{
    public static readonly Guid GoalTemplateId = StableId.ForTemplate(MarketingSetup.GoalTemplate);
    public static readonly Guid CampaignTemplateId = StableId.ForTemplate(MarketingSetup.CampaignTemplate);

    private async Task<List<(Item Item, Dictionary<string, string> Fields)>> ItemsAsync(Guid templateId, CancellationToken ct)
    {
        var list = new List<(Item, Dictionary<string, string>)>();
        foreach (var item in (await store.GetAllItemsAsync(ct)).Where(i => i.TemplateId == templateId).OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
        {
            var latest = (await store.GetVersionsAsync(item.Id, options.DefaultLanguage, ct)).LastOrDefault();
            list.Add((item, await templates.ResolveAsync(item.TemplateId, item.Name, latest?.Fields, ct)));
        }
        return list;
    }

    private static IReadOnlyList<Guid> Ids(string? v) =>
        (v ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => Guid.TryParse(x, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToList();
    private static string? Text(Dictionary<string, string> f, string name) => f.GetValueOrDefault(name) is { Length: > 0 } s ? s.Trim() : null;

    public async Task<IReadOnlyList<GoalDefinition>> GoalsAsync(CancellationToken ct = default)
    {
        var result = new List<GoalDefinition>();
        foreach (var (item, f) in await ItemsAsync(GoalTemplateId, ct))
        {
            var forms = Ids(f.GetValueOrDefault("Forms"));
            var formNames = new List<string>();
            foreach (var id in forms) if (await tree.GetAsync(id, ct) is { } form) formNames.Add(form.Name);
            result.Add(new GoalDefinition(item.Id, item.Name, Text(f, "Description"), int.TryParse(f.GetValueOrDefault("Points"), out var p) ? Math.Max(0, p) : 0,
                f.GetValueOrDefault("Active") != "0", Text(f, "EventName"), forms, formNames, Ids(f.GetValueOrDefault("Pages"))));
        }
        return result;
    }

    public async Task<IReadOnlyList<CampaignDefinition>> CampaignsAsync(CancellationToken ct = default)
    {
        static DateOnly? D(string? s) => DateOnly.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;
        return (await ItemsAsync(CampaignTemplateId, ct)).Select(x => new CampaignDefinition(x.Item.Id, x.Item.Name, Text(x.Fields, "Description"),
            (Text(x.Fields, "UtmCampaign") ?? x.Item.Name).ToLowerInvariant(), Text(x.Fields, "Channel"), D(x.Fields.GetValueOrDefault("StartDate")),
            D(x.Fields.GetValueOrDefault("EndDate")), x.Fields.GetValueOrDefault("Active") != "0")).ToList();
    }
}

/// <summary>
/// Adds the Goal and Campaign templates and /keystone/marketing/{Goals,Campaigns} with a few samples. Fresh stores get it
/// during seeding, older stores once at CM startup (setting upgrade:marketing). IDs come from StableId.
/// </summary>
public sealed class MarketingSetup(IKeystoneStore store, TemplateService templates, ItemTree tree, KeystoneOptions options, ILogger<MarketingSetup> log)
{
    public const string UpgradeKey = "upgrade:marketing";
    public const string GoalTemplate = "Goal", CampaignTemplate = "Campaign", GoalsFolderTemplate = "Goals Folder", CampaignsFolderTemplate = "Campaigns Folder";
    public const string MarketingPath = "/keystone/marketing";

    public async Task<bool> EnsureAsync(CancellationToken ct = default)
    {
        if (await store.GetSettingAsync(UpgradeKey, ct) == "1") return false;
        var added = await AddAsync(ct);
        await store.SetSettingAsync(UpgradeKey, "1", ct);
        if (added.Count > 0) log.LogInformation("Marketing definitions added: {Items}.", string.Join(", ", added));
        return added.Count > 0;
    }

    private static FieldDefinition F(string name, string type, string? source = null) => new() { Name = name, Type = type, Source = source };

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
        var goal = await T(GoalTemplate, d =>
        {
            d.Sections.Add(new TemplateSection { Name = "Goal", Fields = [F("Description", FieldTypes.MultiLine), F("Points", FieldTypes.Number), F("Active", FieldTypes.Checkbox)] });
            d.Sections.Add(new TemplateSection { Name = "Triggers", Fields = [F("EventName", FieldTypes.Text), F("Forms", FieldTypes.Multilist, "template:Form"), F("Pages", FieldTypes.Multilist, "template:Page,Article")] });
            d.StandardValues["Active"] = "1";
            d.StandardValues["Points"] = "10";
        });
        var campaign = await T(CampaignTemplate, d =>
        {
            d.Sections.Add(new TemplateSection
            {
                Name = "Campaign",
                Fields = [F("Description", FieldTypes.MultiLine), F("UtmCampaign", FieldTypes.Text), F("Channel", FieldTypes.Text),
                          F("StartDate", FieldTypes.Date), F("EndDate", FieldTypes.Date), F("Active", FieldTypes.Checkbox)]
            });
            d.StandardValues["Active"] = "1";
        });
        var goals = await T(GoalsFolderTemplate, d => d.InsertOptions = [goal.Id]);
        var campaigns = await T(CampaignsFolderTemplate, d => d.InsertOptions = [campaign.Id]);
        templates.Invalidate();

        var root = await tree.FindByPathAsync("/keystone", ct);
        var node = (await store.GetTemplatesAsync(ct)).FirstOrDefault(t => t.Name == "Node");
        if (root is null || node is null) return added;
        var marketing = await ItemAsync(root, "marketing", node.Id, 1100, new(), added, ct);
        var goalsRoot = await ItemAsync(marketing, "Goals", goals.Id, 0, new(), added, ct);
        var campaignsRoot = await ItemAsync(marketing, "Campaigns", campaigns.Id, 1, new(), added, ct);

        var contactForm = await tree.FindByPathAsync(options.FormsPath + "/Contact", ct);
        var contactPage = await tree.FindByPathAsync(options.SiteRoot + "/Contact", ct);
        await ItemAsync(goalsRoot, "Contact enquiry", goal.Id, 0, new()
        {
            ["Description"] = "Someone sent the Contact form.", ["Points"] = "50", ["Forms"] = contactForm?.Id.ToString() ?? ""
        }, added, ct);
        await ItemAsync(goalsRoot, "Download brochure", goal.Id, 1, new()
        {
            ["Description"] = "A click on any link marked data-ks-goal=\"Download brochure\".", ["Points"] = "20", ["EventName"] = "Download brochure"
        }, added, ct);
        if (contactPage != null)
            await ItemAsync(goalsRoot, "Visited contact page", goal.Id, 2, new()
            {
                ["Description"] = "Opened the Contact page: interest, but not yet an enquiry.", ["Points"] = "5", ["Pages"] = contactPage.Id.ToString()
            }, added, ct);
        await ItemAsync(campaignsRoot, "Winter newsletter", campaign.Id, 0, new()
        {
            ["Description"] = "December email to subscribers.", ["UtmCampaign"] = "winter", ["Channel"] = "email",
            ["StartDate"] = "2026-12-01", ["EndDate"] = "2027-01-31"
        }, added, ct);
        tree.Invalidate();
        return added;
    }

    private async Task<Item> ItemAsync(Item parent, string name, Guid templateId, int sort, Dictionary<string, string> fields, List<string> added, CancellationToken ct)
    {
        var path = parent.Path + "/" + name;
        if (await tree.FindByPathAsync(path, ct) is { } existing) return existing;
        var item = new Item { Id = StableId.ForItemPath(path), Name = name, ParentId = parent.Id, TemplateId = templateId, Path = path, SortOrder = sort, CreatedBy = "Seeder" };
        await store.SaveItemAsync(item, ct);
        await store.SaveVersionAsync(new ItemVersion { ItemId = item.Id, Language = options.DefaultLanguage, Number = 1, State = WorkflowState.None, UpdatedBy = "Seeder", Fields = new(fields, StringComparer.OrdinalIgnoreCase) }, ct);
        tree.Invalidate();
        added.Add(path);
        return item;
    }
}
