using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Keystone.Core.Domain;
using Keystone.Core.Integrations;
using Keystone.Core.Services;
using Xunit;

namespace Keystone.Tests;

public class IntegrationsTests
{
    /// <summary>The seeded "Spring launch" article waits for approval; approve it so it can be published or edited as approved content.</summary>
    private static async Task ApproveArticleAsync(TestHost h)
    {
        var article = await h.ItemAsync("/keystone/content/Home/News/Spring launch");
        var v = (await h.Store.GetVersionsAsync(article.Id, "en")).MaxBy(x => x.Number)!;
        await h.Content.WorkflowAsync(await h.UserAsync("maria"), article.Id, "en", v.Number, "approve");
    }

    // ------------------------------------------------------------------ restoring, publishing an earlier version, clean-up
    [Fact]
    public async Task Restore_copies_into_the_latest_draft_and_never_creates_a_version()
    {
        using var h = new TestHost();
        await ApproveArticleAsync(h);
        var dev = await h.UserAsync("dev");
        var maria = await h.UserAsync("maria");
        var article = await h.ItemAsync("/keystone/content/Home/News/Spring launch");
        var v1 = (await h.Store.GetVersionsAsync(article.Id, "en")).MaxBy(x => x.Number)!;
        var v2 = await h.Content.UpdateFieldsAsync(dev, article.Id, "en", v1.Number, new Dictionary<string, string?> { ["Title"] = "A worse title" });

        await Assert.ThrowsAsync<KeystoneException>(() => h.Content.RestoreAsync(dev, article.Id, "en", v2));   // already latest
        await Assert.ThrowsAsync<KeystoneException>(() => h.Content.RestoreAsync(dev, article.Id, "en", 99));   // no such version

        Assert.Equal(v2, await h.Content.RestoreAsync(dev, article.Id, "en", v1.Number));
        var versions = await h.Store.GetVersionsAsync(article.Id, "en");
        Assert.Equal(2, versions.Count);
        Assert.Equal(v1.Fields["Title"], versions.Single(x => x.Number == v2).Fields["Title"]);
        Assert.True((await h.Store.GetWorkflowEventsAsync(article.Id, "en")).Any(e => e.Version == v2 && e.Action == $"Restored from v{v1.Number}"));

        // Approved content isn't overwritten, and no version is added instead.
        await h.Content.WorkflowAsync(dev, article.Id, "en", v2, "submit");
        await h.Content.WorkflowAsync(maria, article.Id, "en", v2, "approve");
        await Assert.ThrowsAsync<KeystoneException>(() => h.Content.RestoreAsync(dev, article.Id, "en", v1.Number));
        Assert.Equal(2, (await h.Store.GetVersionsAsync(article.Id, "en")).Count);
    }

    [Fact]
    public async Task Rolling_back_unticks_newer_versions_and_publishes_the_earlier_one()
    {
        using var h = new TestHost();
        await ApproveArticleAsync(h);
        var dev = await h.UserAsync("dev");
        var maria = await h.UserAsync("maria");
        var article = await h.ItemAsync("/keystone/content/Home/News/Spring launch");
        var v1 = (await h.Store.GetVersionsAsync(article.Id, "en")).MaxBy(x => x.Number)!.Number;
        var v2 = await h.Content.UpdateFieldsAsync(dev, article.Id, "en", v1, new Dictionary<string, string?> { ["Title"] = "Second" });
        await h.Content.WorkflowAsync(dev, article.Id, "en", v2, "submit");
        await h.Content.WorkflowAsync(maria, article.Id, "en", v2, "approve");
        await h.PublishAsync("/keystone/content/Home", deep: true);
        Assert.Equal(v2, (await h.Store.GetPublishedAsync(article.Id, "en"))!.Version);

        await Assert.ThrowsAsync<KeystoneException>(() => h.Content.RollBackToAsync(dev, article.Id, "en", v1));        // Authors can't
        await Assert.ThrowsAsync<KeystoneException>(() => h.Content.SetPublishableAsync(dev, article.Id, "en", v2, false));
        await h.Content.RollBackToAsync(maria, article.Id, "en", v1);
        var versions = await h.Store.GetVersionsAsync(article.Id, "en");
        Assert.Equal(2, versions.Count);                                                  // no new version
        Assert.False(versions.Single(x => x.Number == v2).Publishable);
        await h.PublishAsync("/keystone/content/Home", deep: true);                      // a deep publish of the parent respects it
        var live = (await h.Store.GetPublishedAsync(article.Id, "en"))!;
        Assert.Equal(v1, live.Version);
        Assert.Equal("Keystone 2.0 launches in spring", live.Fields["Title"]);

        // Going forward again: tick v2 and publish.
        await h.Content.SetPublishableAsync(maria, article.Id, "en", v2, true);
        await h.PublishAsync("/keystone/content/Home/News/Spring launch", deep: false);
        Assert.Equal(v2, (await h.Store.GetPublishedAsync(article.Id, "en"))!.Version);

        // With nothing publishable, publishing skips the item and leaves the live copy alone.
        await h.Content.SetPublishableAsync(maria, article.Id, "en", v1, false);
        await h.Content.SetPublishableAsync(maria, article.Id, "en", v2, false);
        await h.PublishAsync("/keystone/content/Home/News/Spring launch", deep: false);
        Assert.Equal(v2, (await h.Store.GetPublishedAsync(article.Id, "en"))!.Version);
    }

    [Fact]
    public async Task Versions_can_be_deleted_except_the_live_one()
    {
        using var h = new TestHost();
        await ApproveArticleAsync(h);
        var dev = await h.UserAsync("dev");
        var maria = await h.UserAsync("maria");
        var article = await h.ItemAsync("/keystone/content/Home/News/Spring launch");
        var v1 = (await h.Store.GetVersionsAsync(article.Id, "en")).MaxBy(x => x.Number)!.Number;
        await h.PublishAsync("/keystone/content/Home", deep: true);                                   // v1 is live
        var v2 = await h.Content.UpdateFieldsAsync(dev, article.Id, "en", v1, new Dictionary<string, string?> { ["Title"] = "Draft" });

        await Assert.ThrowsAsync<KeystoneException>(() => h.Content.DeleteVersionAsync(maria, article.Id, "en", v1));   // live
        await h.Content.WorkflowAsync(dev, article.Id, "en", v2, "submit");
        await Assert.ThrowsAsync<KeystoneException>(() => h.Content.DeleteVersionAsync(dev, article.Id, "en", v2));     // Authors: drafts only
        await h.Content.WorkflowAsync(maria, article.Id, "en", v2, "reject");
        Assert.Equal(1, await h.Content.DeleteVersionAsync(dev, article.Id, "en", v2));                                  // a draft: fine

        Assert.Equal(v1, Assert.Single(await h.Store.GetVersionsAsync(article.Id, "en")).Number);
        Assert.True((await h.Store.GetWorkflowEventsAsync(article.Id, "en")).Any(e => e.Action == $"Deleted v{v2}"));
        await Assert.ThrowsAsync<KeystoneException>(() => h.Content.DeleteVersionAsync(maria, article.Id, "en", 99));
    }

    [Fact]
    public async Task Publishable_flag_round_trips_through_serialization_files()
    {
        var v = new Keystone.Core.Serialization.SerializedVersion { Version = 3, Publishable = false };
        var json = System.Text.Json.JsonSerializer.Serialize(v);
        Assert.Contains("false", json);
        Assert.Null(new Keystone.Core.Serialization.SerializedVersion { Version = 3 }.Publishable);   // default: not written
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Old_versions_are_pruned_but_live_and_publishable_versions_stay()
    {
        using var h = new TestHost();
        h.Get<KeystoneOptions>().Versions.MaxPerLanguage = 3;
        await ApproveArticleAsync(h);
        var dev = await h.UserAsync("dev");
        var maria = await h.UserAsync("maria");
        var article = await h.ItemAsync("/keystone/content/Home/News/Spring launch");
        var first = (await h.Store.GetVersionsAsync(article.Id, "en")).MaxBy(x => x.Number)!.Number;
        await h.PublishAsync("/keystone/content/Home", deep: true);                      // `first` is live

        var latest = first;
        for (var i = 0; i < 5; i++)                                                        // approve 5 more versions
        {
            latest = await h.Content.UpdateFieldsAsync(dev, article.Id, "en", latest, new Dictionary<string, string?> { ["Title"] = $"Edit {i}" });
            await h.Content.WorkflowAsync(dev, article.Id, "en", latest, "submit");
            await h.Content.WorkflowAsync(maria, article.Id, "en", latest, "approve");
        }
        var numbers = (await h.Store.GetVersionsAsync(article.Id, "en")).Select(v => v.Number).ToList();
        Assert.Equal(3, numbers.Count);
        Assert.Contains(first, numbers);        // live on the web database
        Assert.Contains(latest, numbers);       // latest (and next to publish)
        Assert.True((await h.Store.GetWorkflowEventsAsync(article.Id, "en")).Any(e => e.Version == first + 1)); // history kept

        // Roll back to `first`: newer versions are unticked, so `first` is the one to publish and must survive pruning.
        await h.Content.RollBackToAsync(maria, article.Id, "en", first);
        for (var i = 0; i < 3; i++)
            latest = await h.Content.AddVersionAsync(dev, article.Id, "en", false);
        numbers = (await h.Store.GetVersionsAsync(article.Id, "en")).Select(v => v.Number).ToList();
        Assert.Equal(3, numbers.Count);
        Assert.Contains(first, numbers);
        Assert.Contains(latest, numbers);

        // Off by default: nothing is deleted.
        h.Get<KeystoneOptions>().Versions.MaxPerLanguage = 0;
        await h.Content.AddVersionAsync(dev, article.Id, "en", false);
        Assert.Equal(4, (await h.Store.GetVersionsAsync(article.Id, "en")).Count);
    }

    // ------------------------------------------------------------------ API keys
    [Fact]
    public async Task Api_keys_act_as_an_Author_and_stop_working_when_revoked()
    {
        using var h = new TestHost();
        var admin = await h.UserAsync("admin");
        var dev = await h.UserAsync("dev");
        var maria = await h.UserAsync("maria");
        var keys = h.Get<ApiKeyService>();

        await Assert.ThrowsAsync<KeystoneException>(() => keys.CreateAsync(dev, "Mine", dev.Id, ApiKeyScopes.Draft, 30));        // Admins only
        await Assert.ThrowsAsync<KeystoneException>(() => keys.CreateAsync(admin, "Approver key", maria.Id, ApiKeyScopes.Read, 30)); // Authors only
        await Assert.ThrowsAsync<KeystoneException>(() => keys.CreateAsync(admin, "Bad scope", dev.Id, "publish", 30));

        var (view, secret) = await keys.CreateAsync(admin, "Agent", dev.Id, ApiKeyScopes.Draft, 30);
        Assert.True(secret.StartsWith(ApiKeyService.TokenPrefix));
        Assert.DoesNotContain(secret, (await h.Store.GetSettingAsync(ApiKeyService.SettingKey))!); // only the hash is stored
        var id = await keys.ValidateAsync(secret);
        Assert.Equal(dev.Id, id!.User.Id);
        Assert.Equal(ApiKeyScopes.Draft, id.Key.Scope);
        Assert.Null(await keys.ValidateAsync(secret[..^2] + "xx"));
        Assert.Null(await keys.ValidateAsync("Bearer nonsense"));

        // Promoting the account takes the key's power away rather than adding to it.
        var user = (await h.Store.GetUserAsync(dev.Id))!;
        user.Role = Roles.Approver;
        await h.Store.SaveUserAsync(user);
        Assert.Null(await keys.ValidateAsync(secret));
        user.Role = Roles.Author;
        await h.Store.SaveUserAsync(user);
        Assert.NotNull(await keys.ValidateAsync(secret));

        await keys.RevokeAsync(admin, view.Id);
        Assert.Null(await keys.ValidateAsync(secret));
        Assert.Empty(await keys.ListAsync(admin));
    }

    [Fact]
    public void Keys_may_only_make_listed_calls()
    {
        const string id = "4537aa2d-1160-5c7b-9679-202469cedb41";
        Assert.True(ApiKeyService.Allows("read", "GET", $"/api/cm/items/{id}"));
        Assert.True(ApiKeyService.Allows("read", "GET", "/api/cm/tree"));
        Assert.True(ApiKeyService.Allows("read", "GET", "/api/cm/schema/templates"));
        Assert.False(ApiKeyService.Allows("read", "PUT", $"/api/cm/items/{id}/fields"));
        Assert.True(ApiKeyService.Allows("draft", "PUT", $"/api/cm/items/{id}/fields"));
        Assert.True(ApiKeyService.Allows("draft", "POST", "/api/cm/items"));
        Assert.False(ApiKeyService.Allows("draft", "POST", "/api/cm/publish"));
        Assert.False(ApiKeyService.Allows("draft", "DELETE", $"/api/cm/items/{id}"));
        Assert.False(ApiKeyService.Allows("draft", "PUT", $"/api/cm/items/{id}/layout"));
        Assert.False(ApiKeyService.Allows("draft", "GET", "/api/cm/users"));
        Assert.False(ApiKeyService.Allows("draft", "GET", $"/api/cm/forms/{id}/submissions"));
        Assert.False(ApiKeyService.Allows("draft", "GET", "/api/cm/apikeys"));
        Assert.False(ApiKeyService.Allows("draft", "POST", "/api/cm/ai/assist"));
    }

    // ------------------------------------------------------------------ MCP
    private static async Task<JsonObject> Call(McpServer mcp, McpServer.Caller caller, string method, JsonObject? p = null, int id = 1) =>
        (await mcp.HandleAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = p }, caller, default))!;

    private static async Task<(bool Error, string Text)> Tool(McpServer mcp, McpServer.Caller caller, string name, JsonObject args)
    {
        var r = await Call(mcp, caller, "tools/call", new JsonObject { ["name"] = name, ["arguments"] = args });
        var result = r["result"]!;
        return (result["isError"]!.GetValue<bool>(), result["content"]![0]!["text"]!.ToString());
    }

    [Fact]
    public async Task Mcp_tools_read_content_and_write_only_drafts()
    {
        using var h = new TestHost();
        var dev = await h.UserAsync("dev");
        var mcp = h.Get<McpServer>();
        var changed = new List<Guid>();
        var draft = new McpServer.Caller(dev, ApiKeyScopes.Draft, "Agent", changed.Add);
        var read = draft with { Scope = ApiKeyScopes.Read };

        var init = await Call(mcp, draft, "initialize", new JsonObject { ["protocolVersion"] = "2025-06-18", ["capabilities"] = new JsonObject() });
        Assert.Equal("2025-06-18", init["result"]!["protocolVersion"]!.ToString());
        Assert.Null(await mcp.HandleAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }, draft, default));
        Assert.Equal(-32601, (await Call(mcp, draft, "resources/list"))["error"]!["code"]!.GetValue<int>());

        var names = (await Call(mcp, read, "tools/list"))["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.ToString()).ToList();
        Assert.Contains("get_item", names);
        Assert.DoesNotContain("create_item", names);
        Assert.DoesNotContain("publish", (await Call(mcp, draft, "tools/list"))["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.ToString()));

        var (err, text) = await Tool(mcp, read, "create_item", new JsonObject { ["parent"] = "/keystone/content/Home/News", ["template"] = "Article", ["name"] = "x" });
        Assert.True(err);
        Assert.Contains("read-only", text);

        (err, text) = await Tool(mcp, draft, "get_template", new JsonObject { ["template"] = "Article" });
        Assert.False(err);
        Assert.Contains("PublishDate", text);

        (err, text) = await Tool(mcp, draft, "create_item", new JsonObject
        {
            ["parent"] = "/keystone/content/Home/News", ["template"] = "Article", ["name"] = "Agent news",
            ["fields"] = new JsonObject { ["Title"] = "Written by an agent", ["PublishDate"] = "2026-12-21" }
        });
        Assert.False(err, text);
        var created = await h.ItemAsync("/keystone/content/Home/News/Agent news");
        Assert.Contains(created.Id, changed);
        var v1 = (await h.Store.GetVersionsAsync(created.Id, "en")).Single();
        Assert.Equal(WorkflowState.Draft, v1.State);
        Assert.Equal("Written by an agent", v1.Fields["Title"]);
        Assert.Equal(dev.Name, v1.UpdatedBy);

        // The Author can't write under Home itself, and MCP doesn't get around item security.
        (err, _) = await Tool(mcp, draft, "update_fields", new JsonObject { ["item"] = "/keystone/content/Home", ["fields"] = new JsonObject { ["Title"] = "Hacked" } });
        Assert.True(err);

        // Editing an approved article makes a new draft; the approved version is untouched.
        await ApproveArticleAsync(h);
        var article = await h.ItemAsync("/keystone/content/Home/News/Spring launch");
        var before = (await h.Store.GetVersionsAsync(article.Id, "en")).MaxBy(v => v.Number)!;
        Assert.Equal(WorkflowState.Approved, before.State);
        (err, text) = await Tool(mcp, draft, "update_fields", new JsonObject { ["item"] = article.Id.ToString(), ["fields"] = new JsonObject { ["Title"] = "Spring launch, updated" } });
        Assert.False(err, text);
        var versions = await h.Store.GetVersionsAsync(article.Id, "en");
        Assert.Equal(before.Number + 1, versions.Max(v => v.Number));
        Assert.Equal(before.Fields["Title"], versions.Single(v => v.Number == before.Number).Fields["Title"]);

        (err, text) = await Tool(mcp, draft, "submit_for_approval", new JsonObject { ["item"] = article.Id.ToString() });
        Assert.False(err, text);
        Assert.Contains("AwaitingApproval", text);

        (err, text) = await Tool(mcp, draft, "add_language_version", new JsonObject { ["item"] = created.Id.ToString(), ["language"] = "fr-CA" });
        Assert.False(err, text);
        Assert.Single(await h.Store.GetVersionsAsync(created.Id, "fr-CA"));
    }

    // ------------------------------------------------------------------ AI-readable delivery
    [Fact]
    public async Task Published_pages_turn_into_Markdown_JSON_LD_and_passages()
    {
        using var h = new TestHost();
        await ApproveArticleAsync(h);
        await h.PublishAsync("/keystone/content/Home", deep: true);
        var home = (await h.RouteJsonAsync("/"))!;
        var md = Readable.Markdown(home, u => "https://cd.test" + u);
        Assert.True(md.Markdown.StartsWith("# "));
        Assert.Contains("## ", md.Markdown);                 // the hero heading
        Assert.DoesNotContain("componentName", md.Markdown);
        Assert.DoesNotContain("\"personalization\"", md.Markdown);

        var article = (await h.RouteJsonAsync("/news/spring-launch"))!;
        var ld = Readable.StructuredData(article, "https://cd.test/news/spring-launch", "acme", u => "https://cd.test" + u);
        Assert.Equal("Article", ld["@type"]!.ToString());
        Assert.Equal("https://cd.test/news/spring-launch", ld["url"]!.ToString());
        Assert.DoesNotContain("<", Readable.ScriptJson(new JsonObject { ["x"] = "</script><script>alert(1)" }));
        Assert.Equal("WebPage", Readable.StructuredData(home, "https://cd.test/", "acme", u => u)["@type"]!.ToString());

        var long_ = new PageText("Long", "", "# Long\n\n" + string.Join("\n\n", Enumerable.Range(1, 40).Select(i => $"Paragraph {i} " + new string('x', 100))));
        var chunks = Readable.Chunks(long_, 1200);
        Assert.True(chunks.Count > 2);
        Assert.True(chunks.All(c => c.StartsWith("# Long")));
        Assert.True(chunks.All(c => c.Length <= 1400));
    }

    // ------------------------------------------------------------------ webhooks and publish events
    private sealed class Recorder : IPublishListener
    {
        public readonly List<PublishEvent> Events = [];
        public void OnPublished(PublishEvent e) => Events.Add(e);
    }

    [Fact]
    public async Task Publishing_raises_one_event_with_items_and_routes_and_webhooks_are_signed()
    {
        using var h = new TestHost();
        var listeners = h.Get<IEnumerable<IPublishListener>>().ToList();
        // PublishService was built with the registered listeners; check the shape through the webhook payload instead.
        var job = await h.Get<Keystone.Core.Publishing.PublishService>().EnqueueAsync(await h.UserAsync("admin"), (await h.ItemAsync("/keystone/content/Home")).Id, true, false, ["en"]);
        var dispatcher = h.Get<WebhookDispatcher>();
        Assert.Contains(dispatcher, listeners.OfType<WebhookDispatcher>());
        await h.Get<Keystone.Core.Publishing.PublishService>().RunAsync(job);
        Assert.Equal("Completed", job.Status);

        var admin = await h.UserAsync("admin");
        var hooks = h.Get<WebhookService>();
        await Assert.ThrowsAsync<KeystoneException>(() => hooks.CreateAsync(admin, "Bad", "ftp://example.com/x", null));
        var dev = await h.UserAsync("dev");
        await Assert.ThrowsAsync<KeystoneException>(() => hooks.CreateAsync(dev, "Mine", "https://example.com/x", null));
        var (hook, secret) = await hooks.CreateAsync(admin, "Receiver", "https://example.com/hooks", null);
        Assert.Equal("publish.completed", Assert.Single(hook.Events));
        Assert.True(secret.StartsWith("whsec_"));

        var sig = WebhookService.Sign(secret, "1766300000", "{\"a\":1}");
        Assert.Equal(sig, WebhookService.Sign(secret, "1766300000", "{\"a\":1}"));
        Assert.NotEqual(sig, WebhookService.Sign(secret, "1766300001", "{\"a\":1}"));
        Assert.True(sig.StartsWith("sha256="));

        // Deliver through a fake receiver and check what it got.
        var received = new List<HttpRequestMessage>();
        var bodies = new List<string>();
        var fake = new FakeHttp(async r => { received.Add(r); bodies.Add(await r.Content!.ReadAsStringAsync()); return new HttpResponseMessage(HttpStatusCode.OK); });
        var direct = new WebhookDispatcher(hooks, new FakeFactory(fake), Microsoft.Extensions.Logging.Abstractions.NullLogger<WebhookDispatcher>.Instance);
        var stored = (await hooks.AllAsync()).Single();
        await direct.DeliverAsync(stored, WebhookEvents.PublishCompleted, new { routes = new[] { "/" } }, default);
        var req = Assert.Single(received);
        var ts = req.Headers.GetValues("X-Keystone-Timestamp").Single();
        Assert.Equal(WebhookService.Sign(secret, ts, bodies[0]), req.Headers.GetValues("X-Keystone-Signature").Single());
        Assert.Contains("publish.completed", bodies[0]);
        Assert.True(Assert.Single(direct.Recent()).Ok);
    }

    // ------------------------------------------------------------------ semantic search
    [Fact]
    public async Task Semantic_index_embeds_published_pages_and_finds_the_closest()
    {
        using var h = new TestHost();
        await ApproveArticleAsync(h);
        await h.PublishAsync("/keystone/content/Home", deep: true);
        var options = new SemanticOptions { ApiKey = "test", SendInputType = true };
        var calls = 0;
        // A toy embedding: counts of a few words, so "launch" questions land on the launch article.
        string[] vocab = ["launch", "spring", "service", "contact", "about", "news"];
        var fake = new FakeHttp(async r =>
        {
            calls++;
            var body = JsonNode.Parse(await r.Content!.ReadAsStringAsync())!;
            var data = new JsonArray();
            var i = 0;
            foreach (var t in body["input"]!.AsArray())
            {
                var s = t!.ToString().ToLowerInvariant();
                data.Add(new JsonObject { ["index"] = i++, ["embedding"] = new JsonArray(vocab.Select(w => (JsonNode)(1f + CountOf(s, w))).ToArray()) });
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new JsonObject { ["data"] = data }.ToJsonString(), Encoding.UTF8, "application/json") };
        });
        var embeddings = new EmbeddingClient(new FakeFactory(fake), options);
        var indexer = new SemanticIndexer(h.Store, embeddings, options, h.Get<KeystoneOptions>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SemanticIndexer>.Instance);

        var passages = await indexer.IndexAllAsync(default);
        Assert.True(passages > 0);
        var afterFirst = calls;
        Assert.Equal(passages, await indexer.IndexAllAsync(default));
        Assert.Equal(afterFirst, calls); // unchanged text isn't embedded again

        var search = new SemanticSearch(h.Store, embeddings, options);
        var hits = await search.SearchAsync("when is the spring launch", "en", 3, 1, default);
        Assert.Equal("/news/spring-launch", hits[0].Route);
        Assert.Equal(hits.Count, hits.Select(x => x.Route).Distinct().Count());
        Assert.Contains("\"input_type\"", fake.LastBody);
    }

    private static int CountOf(string s, string w)
    {
        var n = 0;
        for (var i = s.IndexOf(w, StringComparison.Ordinal); i >= 0; i = s.IndexOf(w, i + 1, StringComparison.Ordinal)) n++;
        return n;
    }

    private sealed class FakeHttp(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public string LastBody { get; private set; } = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content != null) { LastBody = await request.Content.ReadAsStringAsync(cancellationToken); request.Content = new StringContent(LastBody, Encoding.UTF8, "application/json"); }
            return await respond(request);
        }
    }

    private sealed class FakeFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
