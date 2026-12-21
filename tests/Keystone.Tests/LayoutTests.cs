using System.Text.Json;
using System.Text.Json.Nodes;
using Keystone.Core;
using Keystone.Core.Domain;
using Keystone.Core.Publishing;
using Keystone.Core.Serialization;
using Keystone.Core.Services;
using Xunit;

namespace Keystone.Tests;

public class LayoutMergeTests
{
    private static RenderingReference R(string ph, string name, Guid? uid = null) => new() { Uid = uid ?? Guid.NewGuid(), Placeholder = ph, Rendering = name };

    private static LayoutDefinition Template() => new() { Renderings = [R("header", "Navigation"), R("main", "Rich Text"), R("main", "Card List")] };

    [Fact]
    public void A_page_keeps_its_own_changes_when_the_template_changes()
    {
        var tpl = Template();
        var page = LayoutMerge.Apply(tpl, null);
        page.Renderings.RemoveAll(r => r.Rendering == "Card List");                     // the page drops one
        page.Renderings.Insert(1, R("main", "Hero"));                                    // and adds one at the top of main
        page.Renderings.Single(r => r.Rendering == "Rich Text").Parameters["x"] = "1";   // and changes one
        var delta = LayoutMerge.Diff(tpl, page);
        Assert.Single(delta.Removed);
        Assert.Equal(2, delta.Renderings.Count);

        Assert.Equal(JsonSerializer.Serialize(page), JsonSerializer.Serialize(LayoutMerge.Apply(tpl, delta)));  // round trip

        // The template gets a new rendering: the page shows it too, and its own changes stay.
        tpl.Renderings.Add(R("main", "Article Meta"));
        var now = LayoutMerge.Apply(tpl, delta);
        Assert.Equal(["Navigation", "Hero", "Rich Text", "Article Meta"], now.Renderings.Select(r => r.Rendering));
        Assert.Equal("1", now.Renderings.Single(r => r.Rendering == "Rich Text").Parameters["x"]);
        Assert.True(LayoutMerge.Diff(tpl, LayoutMerge.Apply(tpl, null)).IsEmpty);
    }

    [Fact]
    public void Whole_layouts_from_before_become_changes_over_the_template()
    {
        var tpl = Template();
        var legacy = new LayoutDefinition { Renderings = [R("header", "Navigation"), R("main", "Hero"), R("main", "Rich Text"), R("main", "Card List")] };
        var columns = R("main", "Columns");
        legacy.Renderings.Add(columns);
        legacy.Renderings.Add(R(PlaceholderKeys.Nested("column-left", columns.Uid), "Text Block"));
        var delta = LayoutMerge.FromLegacy(tpl, LayoutDelta.Whole(legacy));
        Assert.Equal(3, delta.Renderings.Count);   // Hero, Columns and its child: the rest matched the template's renderings
        var merged = LayoutMerge.Apply(tpl, delta);
        Assert.Equal(legacy.Renderings.Select(r => r.Rendering), merged.Renderings.Select(r => r.Rendering));
        Assert.Equal(tpl.Renderings[0].Uid, merged.Renderings[0].Uid);          // matched renderings take the template's Uid
        var child = merged.Renderings.Single(r => r.Rendering == "Text Block");
        Assert.Equal(merged.Renderings.Single(r => r.Rendering == "Columns").Uid, PlaceholderKeys.Parse(child.Placeholder).Owner);
    }

    [Fact]
    public void Nested_keys_parse_and_orphans_are_dropped()
    {
        var owner = Guid.NewGuid();
        var key = PlaceholderKeys.Nested("column-left", owner);
        Assert.Equal(("column-left", (Guid?)owner), PlaceholderKeys.Parse(key));
        Assert.Equal(("main", (Guid?)null), PlaceholderKeys.Parse("main"));
        var list = new List<RenderingReference> { R("main", "Hero"), R(key, "Text Block") };
        Assert.Single(PlaceholderKeys.DropOrphans(list));
    }

    [Fact]
    public void Template_selection_reads_true_false_and_name_lists()
    {
        static SerializationModule Read(string json) => SerializationJson.Read<SerializationModule>(json);
        Assert.True(Read("""{ "items": [] }""").Templates.Includes("Page"));
        Assert.False(Read("""{ "items": [], "templates": false }""").Templates.Any);
        var some = Read("""{ "items": [], "templates": ["Page", "Event*"] }""").Templates;
        Assert.True(some.Includes("page"));
        Assert.True(some.Includes("Event Listing"));
        Assert.False(some.Includes("Hero"));
        Assert.Contains("\"Event*\"", SerializationJson.Write(Read("""{ "items": [], "templates": ["Event*"] }""")));
    }
}

public class LayoutInheritanceTests
{
    private const string HomePath = "/keystone/content/Home";

    private static IEnumerable<string?> Main(JsonNode? route) =>
        ((route!["keystone"]!["route"]!["placeholders"]!["main"] as JsonArray) ?? []).Select(c => c?["componentName"]?.ToString());

    [Fact]
    public async Task Seeded_pages_inherit_and_a_template_change_goes_live_when_the_template_is_published()
    {
        using var h = new TestHost();
        var admin = await h.UserAsync("admin");
        var home = await h.ItemAsync(HomePath);
        Assert.Equal(["Hero", "RichText", "CardList"], Main(await h.RouteJsonAsync("/")));
        Assert.Single((await h.Store.GetItemAsync(home.Id))!.Layout!.Renderings);   // only its Hero is its own

        var page = (await h.Get<TemplateService>().AllAsync()).Single(t => t.Name == "Page");
        var layout = page.Definition.DefaultLayout!.Clone();
        layout.Renderings.Add(new RenderingReference { Placeholder = "main", Rendering = "Article Meta" });
        await h.Get<TemplateAdminService>().SetLayoutAsync(admin, page.Id, layout);

        Assert.Contains((await h.LayoutOf(home)).Renderings, r => r.Rendering == "Article Meta");   // master: at once
        Assert.DoesNotContain("ArticleMeta", Main(await h.RouteJsonAsync("/")));                   // live: not yet
        Assert.True(await h.Get<PublishService>().PublishTemplateAsync(admin, page.Id) > 0);
        Assert.Equal(["Hero", "RichText", "CardList", "ArticleMeta"], Main(await h.RouteJsonAsync("/")));

        var dev = await h.UserAsync("dev");
        await Assert.ThrowsAsync<KeystoneException>(() => h.Get<TemplateAdminService>().SetLayoutAsync(dev, page.Id, layout));
    }

    /// <summary>Gets the latest English version approved and live, so the test starts from an approved version.</summary>
    private static async Task StructureTests_Approve(TestHost h, Guid id)
    {
        var admin = await h.UserAsync("admin");
        var v = (await h.Store.GetVersionsAsync(id, "en")).MaxBy(x => x.Number)!;
        if (v.State == WorkflowState.Draft) await h.Content.WorkflowAsync(admin, id, "en", v.Number, "submit");
        if (v.State != WorkflowState.Approved) await h.Content.WorkflowAsync(admin, id, "en", v.Number, "approve");
        await h.PublishAsync(HomePath);
    }

    [Fact]
    public async Task A_final_layout_change_on_an_approved_version_makes_a_draft_and_stays_off_the_site()
    {
        using var h = new TestHost();
        var admin = await h.UserAsync("admin");
        var home = await h.ItemAsync(HomePath);
        await StructureTests_Approve(h, home.Id);
        var before = (await h.Store.GetVersionsAsync(home.Id, "en")).Count;
        var layout = await h.LayoutOf(home);
        layout.Renderings.RemoveAll(r => r.Rendering == "Card List");
        var draft = await h.Content.UpdateLayoutAsync(admin, home.Id, layout, "en", null, shared: false);
        Assert.Equal(before + 1, (await h.Store.GetVersionsAsync(home.Id, "en")).Count);
        Assert.Equal(WorkflowState.Draft, (await h.Store.GetVersionsAsync(home.Id, "en")).Single(v => v.Number == draft).State);
        Assert.Contains((await h.LayoutOf(home)).Renderings, r => r.Rendering == "Card List");    // shared layout unchanged

        var detail = await h.Content.DetailAsync(admin, home.Id, "en", draft);
        Assert.DoesNotContain(detail.Layout!.Renderings, r => r.Rendering == "Card List");
        Assert.Contains(detail.SharedLayout!.Renderings, r => r.Rendering == "Card List");

        await h.PublishAsync(HomePath);                                   // the draft isn't approved: the live version stays
        Assert.Contains("CardList", Main(await h.RouteJsonAsync("/")));
        await h.Content.WorkflowAsync(admin, home.Id, "en", draft!.Value, "submit");
        await h.Content.WorkflowAsync(admin, home.Id, "en", draft.Value, "approve");
        await h.PublishAsync(HomePath);
        Assert.DoesNotContain("CardList", Main(await h.RouteJsonAsync("/")));
        Assert.Contains("CardList", Main(await h.RouteJsonAsync("/", "fr-CA")));   // other languages keep theirs
    }

    [Fact]
    public async Task Shared_fields_change_without_a_new_version_and_reach_every_language()
    {
        using var h = new TestHost();
        var admin = await h.UserAsync("admin");
        var page = (await h.Get<TemplateService>().AllAsync()).Single(t => t.Name == "Page");
        await h.Get<TemplateAdminService>().AddFieldAsync(admin, page.Id, "Content", "Theme", FieldTypes.Droplist, "light|dark", "light", FieldSharing.Shared);
        var home = await h.ItemAsync(HomePath);
        var versions = await h.Store.GetVersionsAsync(home.Id, "en");
        await h.Content.UpdateFieldsAsync(admin, home.Id, "en", versions[^1].Number, new Dictionary<string, string?> { ["Theme"] = "dark" });
        Assert.Equal(versions.Count, (await h.Store.GetVersionsAsync(home.Id, "en")).Count);   // no new version
        await Assert.ThrowsAsync<KeystoneException>(() =>
            h.Content.UpdateFieldsAsync(admin, home.Id, "en", versions[^1].Number, new Dictionary<string, string?> { ["Theme"] = "neon" }));

        var fr = await h.Content.DetailAsync(admin, home.Id, "fr-CA", null);
        Assert.Equal("dark", fr.Fields.Single(f => f.Name == "Theme").Value);
        Assert.Equal(FieldSharing.Shared, fr.Fields.Single(f => f.Name == "Theme").Sharing);
        Assert.Contains("shared changes not published", (await h.Content.DetailAsync(admin, home.Id, "en", null)).Publish.Summary);

        await h.PublishAsync(HomePath);                                    // English only, yet French gets the shared value
        Assert.Equal("dark", (await h.Store.GetPublishedAsync(home.Id, "fr-CA"))!.Fields["Theme"]);

        // Back to versioned: the value is copied into the versions, so nothing is lost.
        await h.Get<TemplateAdminService>().UpdateFieldAsync(admin, page.Id, "Theme", FieldTypes.Droplist, "light|dark", FieldSharing.Versioned, null);
        Assert.All(await h.Store.GetVersionsAsync(home.Id, null), v => Assert.Equal("dark", v.Fields["Theme"]));
        Assert.False((await h.Store.GetItemAsync(home.Id))!.SharedFields.ContainsKey("Theme"));
    }
}

public class NestedPlaceholderTests
{
    private const string HomePath = "/keystone/content/Home";

    [Fact]
    public async Task Containers_nest_components_with_typed_parameters_and_rules()
    {
        using var h = new TestHost();
        var admin = await h.UserAsync("admin");
        var home = await h.ItemAsync(HomePath);

        // A Text Block datasource, created in the rendering's location (./Data under the page).
        var options = await h.Content.DatasourceOptionsAsync(admin, home.Id, "Text Block");
        Assert.Equal(HomePath + "/Data", options.Location);
        Assert.True(options.CanCreate);
        var block = await h.Content.CreateDatasourceAsync(admin, home.Id, "Text Block", "Intro", "en");
        Assert.Equal(HomePath + "/Data/Intro", block.Path);
        await h.Content.UpdateFieldsAsync(admin, block.Id, "en", 1, new Dictionary<string, string?> { ["Heading"] = "Hello", ["Text"] = "<p>Hi</p>" });
        Assert.Contains((await h.Content.DatasourceOptionsAsync(admin, home.Id, "Text Block")).Items, i => i.Id == block.Id && i.InLocation);

        var layout = await h.LayoutOf(home);
        var columns = new RenderingReference { Uid = Guid.NewGuid(), Placeholder = "main", Rendering = "Columns", Parameters = new() { ["Split"] = "33-67" } };
        layout.Renderings.Add(columns);
        layout.Renderings.Add(new RenderingReference { Placeholder = PlaceholderKeys.Nested("column-left", columns.Uid), Rendering = "Text Block", DataSource = block.Id });
        await h.Content.UpdateLayoutAsync(admin, home.Id, layout);

        // Not allowed in a column, unknown owners, undeclared placeholders, bad parameter values and unknown parameters.
        async Task Refused(Action<LayoutDefinition> change)
        {
            var bad = await h.LayoutOf(home);
            change(bad);
            await Assert.ThrowsAsync<KeystoneException>(() => h.Content.UpdateLayoutAsync(admin, home.Id, bad));
        }
        await Refused(l => l.Renderings.Add(new() { Placeholder = PlaceholderKeys.Nested("column-left", columns.Uid), Rendering = "Navigation" }));
        await Refused(l => l.Renderings.Add(new() { Placeholder = PlaceholderKeys.Nested("column-left", Guid.NewGuid()), Rendering = "Text Block" }));
        await Refused(l => l.Renderings.Add(new() { Placeholder = PlaceholderKeys.Nested("section-content", columns.Uid), Rendering = "Text Block" }));
        await Refused(l => l.Renderings.Single(r => r.Uid == columns.Uid).Parameters["Split"] = "40-60");
        await Refused(l => l.Renderings.Single(r => r.Uid == columns.Uid).Parameters["Colour"] = "red");

        var json = await h.Get<LayoutServiceBuilder>().BuildAsync(new MasterContentSource(h.Store, h.Get<ItemTree>(), h.Get<TemplateService>()), home.Id, "en");
        var main = (JsonArray)json!["keystone"]!["route"]!["placeholders"]!["main"]!;
        Assert.DoesNotContain(json["keystone"]!["route"]!["placeholders"]!.AsObject(), p => p.Key.Contains('{'));   // nested keys aren't top level
        var cols = main.Single(c => c!["componentName"]!.ToString() == "Columns")!;
        Assert.Equal("33-67", cols["params"]!["Split"]!.ToString());
        Assert.True(cols["params"]!["Stack"]!.GetValue<bool>());       // standard value of the parameters template, typed
        var inner = (JsonArray)cols["placeholders"]!["column-left"]!;
        Assert.Equal("TextBlock", inner.Single()!["componentName"]!.ToString());
        Assert.Equal("Hello", inner.Single()!["fields"]!["Heading"]!["value"]!.ToString());
        Assert.Empty((JsonArray)cols["placeholders"]!["column-right"]!);

        // Removing the container removes what was inside it.
        var without = await h.LayoutOf(home);
        without.Renderings.RemoveAll(r => r.Uid == columns.Uid);
        await h.Content.UpdateLayoutAsync(admin, home.Id, without);
        Assert.DoesNotContain((await h.LayoutOf(home)).Renderings, r => r.Rendering == "Text Block");
    }
}
