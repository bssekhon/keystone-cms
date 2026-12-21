using Keystone.Core.Data;
using Keystone.Core.Publishing;
using Keystone.Core.Search;
using Keystone.Core.Seeding;
using Keystone.Core.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Keystone.Core;

public static class KeystoneServiceCollectionExtensions
{
    /// <summary>
    /// Registers Keystone services. Register an <see cref="IKeystoneStore"/> separately
    /// (<see cref="AddKeystoneFileStore"/> or Keystone.Data.SqlServer's AddKeystoneSqlServer). The store must be thread-safe.
    /// </summary>
    public static IServiceCollection AddKeystoneCore(this IServiceCollection services, IConfiguration config)
    {
        var section = config.GetSection("Keystone");
        var keystone = section.Get<KeystoneOptions>() ?? new KeystoneOptions();
        // Binding a list from configuration appends to the default list instead of replacing it; configured languages replace it here.
        if (section.GetSection("Languages").Get<List<string>>() is { Count: > 0 } languages)
            keystone.Languages = languages.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        services.AddSingleton(keystone);
        services.AddSingleton(section.GetSection("Seed").Get<SeedOptions>() ?? new SeedOptions());
        var solr = section.GetSection("Search:Solr").Get<SolrOptions>() ?? new SolrOptions();
        services.AddSingleton(solr);

        services.AddSingleton<ItemTree>();
        services.AddSingleton<TemplateService>();
        services.AddSingleton<AccessService>();
        services.AddSingleton<LayoutRegistry>();
        services.AddSingleton<ContentService>();
        services.AddSingleton<UserService>();
        services.AddSingleton<TemplateAdminService>();
        services.AddSingleton<SearchDocumentFactory>();
        services.AddSingleton<IComponentResolver, NavigationResolver>();
        services.AddSingleton<IComponentResolver, CardListResolver>();
        services.AddSingleton(section.GetSection("Forms").Get<Keystone.Core.Forms.FormsOptions>() ?? new Keystone.Core.Forms.FormsOptions());
        services.AddSingleton<Keystone.Core.Forms.IFormMailer, Keystone.Core.Forms.SmtpFormMailer>();
        services.AddHttpClient(nameof(Keystone.Core.Forms.FormService));
        services.AddSingleton<Keystone.Core.Forms.FormService>();
        services.AddSingleton<IComponentResolver, Keystone.Core.Forms.FormResolver>();
        services.AddSingleton<LayoutServiceBuilder>();
        services.AddSingleton<PublishService>();
        services.AddSingleton<Seeder>();
        services.AddSingleton<Keystone.Core.Forms.FormsSetup>();
        services.AddSingleton(section.GetSection("Analytics").Get<Keystone.Core.Analytics.AnalyticsOptions>() ?? new Keystone.Core.Analytics.AnalyticsOptions());
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<Keystone.Core.Analytics.AnalyticsQueue>();
        services.AddSingleton<Keystone.Core.Analytics.AnalyticsCollector>();
        services.AddSingleton<Keystone.Core.Analytics.AnalyticsWriter>();
        services.AddSingleton<Keystone.Core.Analytics.AnalyticsReportService>();
        services.AddSingleton<Keystone.Core.Analytics.MarketingDefinitions>();
        services.AddSingleton<Keystone.Core.Analytics.MarketingSetup>();
        services.AddSingleton<AliasSetup>();
        services.AddSingleton<FolderSetup>();
        services.AddSingleton<DictionarySetup>();
        services.AddSingleton<LayoutSetup>();
        services.AddSingleton<SiteSetup>();
        services.AddSingleton<SiteService>();
        services.AddSingleton<StructureService>();
        services.AddSingleton<Keystone.Core.Publishing.ScheduleService>();
        services.AddSingleton<AliasService>();
        services.AddSingleton<DictionaryService>();
        services.AddSingleton(config.GetSection("Keystone:Personalization").Get<Keystone.Core.Personalization.PersonalizationOptions>() ?? new Keystone.Core.Personalization.PersonalizationOptions());
        services.AddSingleton<Keystone.Core.Personalization.PersonalizationCompiler>();
        services.AddSingleton<Keystone.Core.Personalization.PersonalizationEngine>();
        services.AddSingleton<Keystone.Core.Personalization.VisitorHistoryService>();
        services.AddSingleton<SearchBootstrapper>();
        services.AddSingleton<Keystone.Core.Integrations.ApiKeyService>();
        services.AddSingleton<Keystone.Core.Integrations.McpServer>();
        services.AddHttpClient();
        services.AddSingleton<Keystone.Core.Integrations.WebhookService>();
        services.AddSingleton<Keystone.Core.Integrations.WebhookDispatcher>();
        services.AddSingleton<Keystone.Core.Integrations.IPublishListener>(sp => sp.GetRequiredService<Keystone.Core.Integrations.WebhookDispatcher>());
        services.AddSingleton(config.GetSection("Keystone:Semantic").Get<Keystone.Core.Integrations.SemanticOptions>() ?? new Keystone.Core.Integrations.SemanticOptions());
        services.AddSingleton<Keystone.Core.Integrations.EmbeddingClient>();
        services.AddSingleton<Keystone.Core.Integrations.SemanticIndexer>();
        services.AddSingleton<Keystone.Core.Integrations.IPublishListener>(sp => sp.GetRequiredService<Keystone.Core.Integrations.SemanticIndexer>());
        services.AddSingleton<Keystone.Core.Integrations.SemanticSearch>();
        services.AddSingleton<Keystone.Core.Serialization.SerializationService>();

        if (string.Equals(section["Search:Provider"], "Solr", StringComparison.OrdinalIgnoreCase))
        {
            services.AddHttpClient<SolrSearchIndex>(c => c.Timeout = TimeSpan.FromSeconds(10));
            services.AddSingleton<ISearchIndex>(sp => sp.GetRequiredService<SolrSearchIndex>());
        }
        else services.AddSingleton<ISearchIndex, MemorySearchIndex>();

        var purge = section["Cdn:PurgeWebhook"];
        if (!string.IsNullOrWhiteSpace(purge))
        {
            services.AddHttpClient(nameof(WebhookCdnPurger));
            services.AddSingleton<ICdnPurger>(sp => new WebhookCdnPurger(sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(WebhookCdnPurger)),
                purge, sp.GetRequiredService<ILogger<WebhookCdnPurger>>()));
        }
        else services.AddSingleton<ICdnPurger, NoCdnPurger>();
        return services;
    }

    public static IServiceCollection AddKeystoneFileStore(this IServiceCollection services, string folder) =>
        services.AddSingleton<IKeystoneStore>(new FileStore(folder));
}

/// <summary>Fills the in-memory search index from the store (development only; Solr keeps its own data).</summary>
public sealed class SearchBootstrapper(IKeystoneStore store, ISearchIndex search, SearchDocumentFactory docs, Keystone.Core.Services.TemplateService templates, ILogger<SearchBootstrapper> log)
{
    public bool NeedsBootstrap => search is MemorySearchIndex;

    public async Task RebuildAsync(bool master, bool web, CancellationToken ct = default)
    {
        if (web)
        {
            await search.ClearAsync("web", ct);
            var list = new List<SearchDocument>();
            foreach (var p in await store.GetAllPublishedAsync(null, ct))
                list.Add(await docs.CreateAsync(p.ItemId, p.Name, p.TemplateId, p.Path, p.ParentId, p.Layout != null, p.Language, p.Fields, p.PublishedUtc, ct));
            await search.IndexAsync("web", list, ct);
        }
        if (master)
        {
            await search.ClearAsync("master", ct);
            var list = new List<SearchDocument>();
            foreach (var item in await store.GetAllItemsAsync(ct))
                foreach (var g in (await store.GetVersionsAsync(item.Id, null, ct)).GroupBy(v => v.Language))
                {
                    var v = g.MaxBy(x => x.Number)!;
                    list.Add(await docs.CreateAsync(item.Id, item.Name, item.TemplateId, item.Path, item.ParentId, item.Layout != null, v.Language, await templates.ValuesAsync(item, v.Language, v, ct), v.UpdatedUtc, ct));
                }
            await search.IndexAsync("master", list, ct);
        }
        log.LogInformation("Search index rebuilt (master: {Master}, web: {Web})", master, web);
    }
}
