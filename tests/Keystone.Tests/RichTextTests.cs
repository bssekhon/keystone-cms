using Keystone.Core.Domain;
using Keystone.Core.Services;
using Xunit;

namespace Keystone.Tests;

public class RichTextTests
{
    [Fact]
    public void Sanitize_keeps_formatting_and_removes_anything_unsafe()
    {
        var html = RichText.Sanitize(
            "<h1 style=\"color:red\">Title</h1><p class=\"x\" onclick=\"alert(1)\">Hi <b>bold</b> <i>it</i> <span>plain</span></p>" +
            "<script>alert('x')</script><style>p{}</style><iframe src=\"https://evil.test\"></iframe>" +
            "<ul><li>One</li><li><a href=\"https://example.com/?a=1&amp;b=2\" target=\"_blank\">Two</a></li></ul>" +
            "<p><a href=\"javascript:alert(1)\">bad</a> <a href=\"/about\">about</a> <img src=x onerror=alert(1)>&lt;tag&gt;</p>");

        Assert.Equal("<h2>Title</h2><p>Hi <strong>bold</strong> <em>it</em> plain</p>" +
                     "<ul><li>One</li><li><a href=\"https://example.com/?a=1&amp;b=2\">Two</a></li></ul>" +
                     "<p>bad <a href=\"/about\">about</a> &lt;tag&gt;</p>", html);
        Assert.Equal("", RichText.Sanitize("<p><br></p><p> </p>"));
        Assert.Equal("<p><strong>open</strong></p>", RichText.Sanitize("<p><b>open"));          // unclosed tags are closed
        Assert.Equal("<p>x</p>", RichText.Sanitize("<p>x</p><script>never closed"));             // everything after is dropped
        Assert.Null(RichText.SafeHref("//evil.test"));
        Assert.Null(RichText.SafeHref("data:text/html,hi"));
        Assert.Equal("mailto:a@example.com", RichText.SafeHref("mailto:a@example.com"));
    }

    [Fact]
    public void Plain_text_values_become_paragraphs_and_html_converts_to_text_and_markdown()
    {
        Assert.False(RichText.IsHtml("First paragraph\n\nSecond <3 line"));
        Assert.Equal("<p>First paragraph</p><p>Second &lt;3<br>line</p>", RichText.ToHtml("First paragraph\n\nSecond <3\nline"));

        const string html = "<h2>Plans</h2><p>Pick <strong>one</strong> of <a href=\"/pricing\">these</a>:</p><ol><li>Basic</li><li>Pro</li></ol><ul><li>Cancel any time</li></ul>";
        Assert.Equal("## Plans\n\nPick **one** of [these](/pricing):\n\n1. Basic\n2. Pro\n\n- Cancel any time", RichText.ToMarkdown(html));
        var text = RichText.ToText(html);
        Assert.Contains("Pick one of these:", text);
        Assert.DoesNotContain("<", text);
        Assert.Equal("Plain stays plain", RichText.ToMarkdown("Plain stays plain"));
    }

    [Fact]
    public async Task Rich_fields_are_sanitized_when_saved()
    {
        using var h = new TestHost();
        var admin = await h.UserAsync("admin");
        var home = await h.ItemAsync("/keystone/content/Home");
        var v = (await h.Store.GetVersionsAsync(home.Id, "en")).MaxBy(x => x.Number)!;

        var n = await h.Content.UpdateFieldsAsync(admin, home.Id, "en", v.Number, new Dictionary<string, string?>
            { ["Body"] = "<p onmouseover=\"x()\">Hello <b>world</b></p><script>steal()</script>" });
        var saved = (await h.Store.GetVersionsAsync(home.Id, "en")).Single(x => x.Number == n).Fields["Body"];
        Assert.Equal("<p>Hello <strong>world</strong></p>", saved);

        // Plain text from API clients is stored as is and rendered as paragraphs.
        n = await h.Content.UpdateFieldsAsync(admin, home.Id, "en", n, new Dictionary<string, string?> { ["Body"] = "One\n\nTwo" });
        Assert.Equal("One\n\nTwo", (await h.Store.GetVersionsAsync(home.Id, "en")).Single(x => x.Number == n).Fields["Body"]);
        Assert.Equal("<p>One</p><p>Two</p>", RichText.ToHtml("One\n\nTwo"));
    }
}

public class RichTextLinkTests
{
    [Fact]
    public async Task Page_links_are_stored_by_id_and_resolved_or_dropped()
    {
        var id = Guid.NewGuid();
        var html = RichText.Sanitize($"<p><a href=\"item:{id.ToString().ToUpperInvariant()}\">Pricing</a> and <a href=\"item:not-a-guid\">bad</a></p>");
        Assert.Equal($"<p><a href=\"item:{id}\">Pricing</a> and bad</p>", html);
        Assert.Equal(id, RichText.ItemLinks(html).Single());

        Assert.Equal("<p><a href=\"/pricing\">Pricing</a> and bad</p>", await RichText.ResolveLinksAsync(html, _ => Task.FromResult<string?>("/pricing")));
        Assert.Equal("<p>Pricing and bad</p>", await RichText.ResolveLinksAsync(html, _ => Task.FromResult<string?>(null)));
    }

    private static async Task ApproveLatestAsync(TestHost h, Guid id)
    {
        var admin = await h.UserAsync("admin");
        var v = (await h.Store.GetVersionsAsync(id, "en")).MaxBy(x => x.Number)!;
        if (v.State == WorkflowState.Draft) await h.Content.WorkflowAsync(admin, id, "en", v.Number, "submit");
        if (v.State != WorkflowState.Approved && v.State != WorkflowState.None) await h.Content.WorkflowAsync(admin, id, "en", v.Number, "approve");
    }

    [Fact]
    public async Task A_page_link_appears_once_its_target_is_published()
    {
        using var h = new TestHost();
        var admin = await h.UserAsync("admin");
        var home = await h.ItemAsync("/keystone/content/Home");
        var page = (await h.Get<TemplateService>().FindByNameAsync("Page"))!;
        var pricing = await h.Content.CreateAsync(admin, home.Id, page.Id, "Pricing", "en");
        await h.Content.UpdateFieldsAsync(admin, pricing.Id, "en", 1, new Dictionary<string, string?> { ["Title"] = "Pricing" });
        await ApproveLatestAsync(h, pricing.Id);

        var hv = (await h.Store.GetVersionsAsync(home.Id, "en")).MaxBy(x => x.Number)!.Number;
        hv = await h.Content.UpdateFieldsAsync(admin, home.Id, "en", hv, new Dictionary<string, string?>
            { ["Body"] = $"<p>See <a href=\"item:{pricing.Id}\">our prices</a>.</p>" });
        await ApproveLatestAsync(h, home.Id);

        // Only the home page is published: the link target isn't live, so the text shows without a link.
        await h.PublishAsync("/keystone/content/Home", deep: false);
        Assert.Contains("<p>See our prices.</p>", await BodyAsync(h, "/"));

        // Publishing the target rebuilds the home page (it depends on the target), and the link appears.
        await h.PublishAsync("/keystone/content/Home/Pricing", deep: false);
        Assert.Contains("<p>See <a href=\"/pricing\">our prices</a>.</p>", await BodyAsync(h, "/"));
    }

    private static async Task<string> BodyAsync(TestHost h, string route)
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse((await h.Store.GetRouteAsync(route, "en"))!.Json)!;
        return json["keystone"]!["route"]!["fields"]!["Body"]!["value"]!.ToString();
    }
}
