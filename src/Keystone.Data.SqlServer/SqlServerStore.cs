using Keystone.Core.Data;
using Keystone.Core.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Keystone.Data.SqlServer;

public static class SqlServerStoreExtensions
{
    /// <summary>Registers the SQL Server store. Uses a pooled context factory, so the store is a thread-safe singleton.</summary>
    public static IServiceCollection AddKeystoneSqlServer(this IServiceCollection services, string connectionString)
    {
        services.AddPooledDbContextFactory<KeystoneDbContext>(o => o.UseSqlServer(connectionString, sql =>
        {
            sql.EnableRetryOnFailure(5);
            sql.CommandTimeout(60);
        }));
        services.AddSingleton<IKeystoneStore, SqlServerStore>();
        return services;
    }
}

/// <summary>Production store on SQL Server (EF Core 8). Every call uses a short-lived context from the pool.</summary>
public sealed class SqlServerStore(IDbContextFactory<KeystoneDbContext> factory) : IKeystoneStore
{
    private async Task<T> Q<T>(Func<KeystoneDbContext, Task<T>> f, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await f(db);
    }

    private async Task W(Func<KeystoneDbContext, Task> f, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await f(db);
        await db.SaveChangesAsync(ct);
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (db.Database.GetMigrations().Any()) await db.Database.MigrateAsync(ct);
        else
        {
            await db.Database.EnsureCreatedAsync(ct);
            // EnsureCreated does nothing on a database that already exists, so tables added later are created here until migrations arrive.
            await db.Database.ExecuteSqlRawAsync("""
                IF COL_LENGTH(N'dbo.Users', N'Sites') IS NULL
                    ALTER TABLE dbo.Users ADD Sites nvarchar(1000) NOT NULL CONSTRAINT DF_Users_Sites DEFAULT N'';
                IF COL_LENGTH(N'dbo.ItemVersions', N'Publishable') IS NULL
                    ALTER TABLE dbo.ItemVersions ADD Publishable bit NOT NULL CONSTRAINT DF_ItemVersions_Publishable DEFAULT 1;
                IF COL_LENGTH(N'dbo.ItemVersions', N'FinalLayout') IS NULL
                    ALTER TABLE dbo.ItemVersions ADD FinalLayout nvarchar(max) NULL;
                IF COL_LENGTH(N'dbo.Items', N'SharedFields') IS NULL
                    ALTER TABLE dbo.Items ADD SharedFields nvarchar(max) NOT NULL CONSTRAINT DF_Items_SharedFields DEFAULT N'{{}}';
                IF COL_LENGTH(N'dbo.Items', N'UnversionedFields') IS NULL
                    ALTER TABLE dbo.Items ADD UnversionedFields nvarchar(max) NOT NULL CONSTRAINT DF_Items_UnversionedFields DEFAULT N'{{}}';
                IF COL_LENGTH(N'dbo.PublishedItems', N'FinalLayout') IS NULL
                    ALTER TABLE dbo.PublishedItems ADD FinalLayout nvarchar(max) NULL;
                IF OBJECT_ID(N'dbo.FormSubmissions', N'U') IS NULL
                BEGIN
                    CREATE TABLE dbo.FormSubmissions (
                        Id uniqueidentifier NOT NULL CONSTRAINT PK_FormSubmissions PRIMARY KEY,
                        FormId uniqueidentifier NOT NULL,
                        Language nvarchar(20) NOT NULL,
                        FormVersion int NOT NULL,
                        SubmittedUtc datetime2 NOT NULL,
                        PageRoute nvarchar(440) NULL,
                        Data nvarchar(max) NOT NULL);
                    CREATE INDEX IX_FormSubmissions_FormId_SubmittedUtc ON dbo.FormSubmissions (FormId, SubmittedUtc);
                END
                IF OBJECT_ID(N'dbo.ContentVectors', N'U') IS NULL
                BEGIN
                    CREATE TABLE dbo.ContentVectors (
                        ItemId uniqueidentifier NOT NULL,
                        Language nvarchar(20) NOT NULL,
                        Chunk int NOT NULL,
                        Route nvarchar(440) NOT NULL,
                        Title nvarchar(400) NOT NULL,
                        Text nvarchar(max) NOT NULL,
                        Vector varbinary(max) NOT NULL,
                        Model nvarchar(100) NOT NULL,
                        UpdatedUtc datetime2 NOT NULL,
                        CONSTRAINT PK_ContentVectors PRIMARY KEY (ItemId, Language, Chunk));
                    CREATE INDEX IX_ContentVectors_Language ON dbo.ContentVectors (Language);
                END
                IF OBJECT_ID(N'dbo.AnalyticsEvents', N'U') IS NULL
                BEGIN
                    CREATE TABLE dbo.AnalyticsEvents (
                        Id bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_AnalyticsEvents PRIMARY KEY,
                        Utc datetime2 NOT NULL,
                        Day date NOT NULL,
                        Type nvarchar(20) NOT NULL,
                        Name nvarchar(100) NULL,
                        Route nvarchar(440) NOT NULL,
                        ItemId uniqueidentifier NULL,
                        Language nvarchar(20) NOT NULL,
                        Visitor nvarchar(32) NOT NULL,
                        Referrer nvarchar(100) NULL,
                        UtmSource nvarchar(100) NULL,
                        UtmMedium nvarchar(100) NULL,
                        UtmCampaign nvarchar(100) NULL,
                        Device nvarchar(20) NOT NULL,
                        Browser nvarchar(40) NOT NULL,
                        Os nvarchar(40) NOT NULL,
                        Country nvarchar(2) NULL);
                    CREATE INDEX IX_AnalyticsEvents_Utc ON dbo.AnalyticsEvents (Utc);
                    CREATE INDEX IX_AnalyticsEvents_ItemId_Utc ON dbo.AnalyticsEvents (ItemId, Utc);
                END
                -- Personalization looks up what one (anonymous, per-day) visitor did today.
                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AnalyticsEvents_Visitor_Day' AND object_id = OBJECT_ID(N'dbo.AnalyticsEvents'))
                    CREATE INDEX IX_AnalyticsEvents_Visitor_Day ON dbo.AnalyticsEvents (Visitor, Day);
                """, ct);
        }
    }

    public Task<bool> IsEmptyAsync(CancellationToken ct = default) => Q(async db => !await db.Items.AnyAsync(ct), ct);

    // ---- items
    public Task<Item?> GetItemAsync(Guid id, CancellationToken ct = default) => Q(db => db.Items.AsNoTracking().FirstOrDefaultAsync(i => i.Id == id, ct), ct);
    public Task<IReadOnlyList<Item>> GetChildrenAsync(Guid parentId, CancellationToken ct = default) =>
        Q<IReadOnlyList<Item>>(async db => await db.Items.AsNoTracking().Where(i => i.ParentId == parentId).OrderBy(i => i.SortOrder).ThenBy(i => i.Name).ToListAsync(ct), ct);
    public Task<IReadOnlyList<Item>> GetAllItemsAsync(CancellationToken ct = default) =>
        Q<IReadOnlyList<Item>>(async db => await db.Items.AsNoTracking().ToListAsync(ct), ct);
    public Task SaveItemAsync(Item item, CancellationToken ct = default) => W(async db =>
    {
        if (await db.Items.AnyAsync(i => i.Id == item.Id, ct)) db.Items.Update(item); else db.Items.Add(item);
    }, ct);
    public async Task DeleteItemsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        var list = ids.ToList();
        await using var db = await factory.CreateDbContextAsync(ct);
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            foreach (var chunk in list.Chunk(500))
            {
                await db.Versions.Where(v => chunk.Contains(v.ItemId)).ExecuteDeleteAsync(ct);
                await db.WorkflowEvents.Where(v => chunk.Contains(v.ItemId)).ExecuteDeleteAsync(ct);
                await db.AccessRules.Where(v => chunk.Contains(v.ItemId)).ExecuteDeleteAsync(ct);
                await db.Media.Where(v => chunk.Contains(v.ItemId)).ExecuteDeleteAsync(ct);
                await db.Items.Where(v => chunk.Contains(v.Id)).ExecuteDeleteAsync(ct);
            }
            await tx.CommitAsync(ct);
        });
    }

    public Task<IReadOnlyList<ItemVersion>> GetVersionsAsync(Guid itemId, string? language = null, CancellationToken ct = default) =>
        Q<IReadOnlyList<ItemVersion>>(async db => await db.Versions.AsNoTracking()
            .Where(v => v.ItemId == itemId && (language == null || v.Language == language))
            .OrderBy(v => v.Language).ThenBy(v => v.Number).ToListAsync(ct), ct);
    public Task DeleteVersionAsync(Guid itemId, string language, int number, CancellationToken ct = default) =>
        Q(db => db.Versions.Where(v => v.ItemId == itemId && v.Language == language && v.Number == number).ExecuteDeleteAsync(ct), ct);
    public Task SaveVersionAsync(ItemVersion version, CancellationToken ct = default) => W(db =>
    {
        if (version.Id == 0) db.Versions.Add(version); else db.Versions.Update(version);
        return Task.CompletedTask;
    }, ct);
    public Task<IReadOnlyList<string>> GetLanguagesWithVersionsAsync(Guid itemId, CancellationToken ct = default) =>
        Q<IReadOnlyList<string>>(async db => await db.Versions.Where(v => v.ItemId == itemId).Select(v => v.Language).Distinct().ToListAsync(ct), ct);

    public Task AddWorkflowEventAsync(WorkflowEvent e, CancellationToken ct = default) => W(db => { db.WorkflowEvents.Add(e); return Task.CompletedTask; }, ct);
    public Task<IReadOnlyList<WorkflowEvent>> GetWorkflowEventsAsync(Guid itemId, string language, CancellationToken ct = default) =>
        Q<IReadOnlyList<WorkflowEvent>>(async db => await db.WorkflowEvents.AsNoTracking().Where(e => e.ItemId == itemId && e.Language == language).OrderBy(e => e.Utc).ToListAsync(ct), ct);

    // ---- templates
    public Task<IReadOnlyList<Template>> GetTemplatesAsync(CancellationToken ct = default) =>
        Q<IReadOnlyList<Template>>(async db => await db.Templates.AsNoTracking().ToListAsync(ct), ct);
    public Task SaveTemplateAsync(Template template, CancellationToken ct = default) => W(async db =>
    {
        if (await db.Templates.AnyAsync(t => t.Id == template.Id, ct)) db.Templates.Update(template); else db.Templates.Add(template);
    }, ct);

    // ---- security
    public Task<IReadOnlyList<AccessRule>> GetAccessRulesAsync(CancellationToken ct = default) =>
        Q<IReadOnlyList<AccessRule>>(async db => await db.AccessRules.AsNoTracking().ToListAsync(ct), ct);
    public Task ReplaceAccessRulesAsync(Guid itemId, IReadOnlyCollection<AccessRule> rules, CancellationToken ct = default) => W(async db =>
    {
        await db.AccessRules.Where(r => r.ItemId == itemId).ExecuteDeleteAsync(ct);
        foreach (var r in rules.Where(r => !r.IsEmpty))
            db.AccessRules.Add(new AccessRule { ItemId = itemId, Account = r.Account, Read = r.Read, Write = r.Write, Create = r.Create, Delete = r.Delete });
    }, ct);

    // ---- users
    public Task<IReadOnlyList<User>> GetUsersAsync(CancellationToken ct = default) =>
        Q<IReadOnlyList<User>>(async db => await db.Users.AsNoTracking().OrderBy(u => u.UserName).ToListAsync(ct), ct);
    public Task<User?> GetUserAsync(Guid id, CancellationToken ct = default) => Q(db => db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, ct), ct);
    public Task<User?> FindUserByNameAsync(string userName, CancellationToken ct = default)
    {
        var n = userName.ToLowerInvariant();
        return Q(db => db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.UserName == n, ct), ct);
    }
    public Task SaveUserAsync(User user, CancellationToken ct = default) => W(async db =>
    {
        if (await db.Users.AnyAsync(u => u.Id == user.Id, ct)) db.Users.Update(user); else db.Users.Add(user);
    }, ct);
    public Task DeleteUserAsync(Guid id, CancellationToken ct = default) => W(async db =>
    {
        var account = "user:" + id;
        await db.AccessRules.Where(r => r.Account == account).ExecuteDeleteAsync(ct);
        await db.Users.Where(u => u.Id == id).ExecuteDeleteAsync(ct);
    }, ct);

    // ---- web
    public Task<PublishedItem?> GetPublishedAsync(Guid itemId, string language, CancellationToken ct = default) =>
        Q(db => db.PublishedItems.AsNoTracking().FirstOrDefaultAsync(p => p.ItemId == itemId && p.Language == language, ct), ct);
    public Task<IReadOnlyList<PublishedItem>> GetPublishedChildrenAsync(Guid parentId, string language, CancellationToken ct = default) =>
        Q<IReadOnlyList<PublishedItem>>(async db => await db.PublishedItems.AsNoTracking().Where(p => p.ParentId == parentId && p.Language == language)
            .OrderBy(p => p.SortOrder).ThenBy(p => p.Name).ToListAsync(ct), ct);
    public Task<IReadOnlyList<PublishedItem>> GetPublishedAllLanguagesAsync(Guid itemId, CancellationToken ct = default) =>
        Q<IReadOnlyList<PublishedItem>>(async db => await db.PublishedItems.AsNoTracking().Where(p => p.ItemId == itemId).ToListAsync(ct), ct);
    public Task<IReadOnlyList<Guid>> GetPublishedChildIdsAsync(Guid parentId, CancellationToken ct = default) =>
        Q<IReadOnlyList<Guid>>(async db => await db.PublishedItems.Where(p => p.ParentId == parentId).Select(p => p.ItemId).Distinct().ToListAsync(ct), ct);
    public Task<IReadOnlyList<PublishedItem>> GetAllPublishedAsync(string? language = null, CancellationToken ct = default) =>
        Q<IReadOnlyList<PublishedItem>>(async db => await db.PublishedItems.AsNoTracking().Where(p => language == null || p.Language == language).ToListAsync(ct), ct);
    public Task SavePublishedAsync(PublishedItem item, CancellationToken ct = default) => W(async db =>
    {
        if (await db.PublishedItems.AnyAsync(p => p.ItemId == item.ItemId && p.Language == item.Language, ct)) db.PublishedItems.Update(item);
        else db.PublishedItems.Add(item);
    }, ct);
    public Task DeletePublishedAsync(Guid itemId, CancellationToken ct = default) =>
        Q(db => db.PublishedItems.Where(p => p.ItemId == itemId).ExecuteDeleteAsync(ct), ct);

    public Task<PublishedRoute?> GetRouteAsync(string route, string language, CancellationToken ct = default) =>
        Q(db => db.PublishedRoutes.AsNoTracking().FirstOrDefaultAsync(r => r.Route == route && r.Language == language, ct), ct);
    public Task<IReadOnlyList<PublishedRoute>> GetRoutesForItemAsync(Guid itemId, CancellationToken ct = default) =>
        Q<IReadOnlyList<PublishedRoute>>(async db => await db.PublishedRoutes.AsNoTracking().Where(r => r.ItemId == itemId).ToListAsync(ct), ct);
    public async Task SaveRouteAsync(PublishedRoute route, IReadOnlyCollection<Guid> dependencies, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (await db.PublishedRoutes.AnyAsync(r => r.Route == route.Route && r.Language == route.Language, ct)) db.PublishedRoutes.Update(route);
            else db.PublishedRoutes.Add(route);
            await db.RouteDependencies.Where(d => d.Route == route.Route && d.Language == route.Language).ExecuteDeleteAsync(ct);
            db.RouteDependencies.AddRange(dependencies.Distinct().Select(d => new RouteDependencyRow { Route = route.Route, Language = route.Language, ItemId = d }));
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            db.ChangeTracker.Clear();
        });
    }
    public Task DeleteRouteAsync(string route, string language, CancellationToken ct = default) => Q(async db =>
    {
        await db.RouteDependencies.Where(d => d.Route == route && d.Language == language).ExecuteDeleteAsync(ct);
        return await db.PublishedRoutes.Where(r => r.Route == route && r.Language == language).ExecuteDeleteAsync(ct);
    }, ct);
    public Task<IReadOnlyList<(string Route, string Language)>> GetRoutesDependingOnAsync(IReadOnlyCollection<Guid> itemIds, CancellationToken ct = default) =>
        Q<IReadOnlyList<(string, string)>>(async db =>
        {
            var result = new HashSet<(string, string)>();
            foreach (var chunk in itemIds.Chunk(1000))
                foreach (var r in await db.RouteDependencies.Where(d => chunk.Contains(d.ItemId)).Select(d => new { d.Route, d.Language }).Distinct().ToListAsync(ct))
                    result.Add((r.Route, r.Language));
            return result.ToList();
        }, ct);

    // ---- jobs
    public Task SaveJobAsync(PublishJob job, CancellationToken ct = default) => W(async db =>
    {
        if (await db.PublishJobs.AnyAsync(j => j.Id == job.Id, ct)) db.PublishJobs.Update(job); else db.PublishJobs.Add(job);
    }, ct);
    public Task<PublishJob?> GetJobAsync(Guid id, CancellationToken ct = default) => Q(db => db.PublishJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == id, ct), ct);

    /// <summary>Claims the oldest queued job atomically; READPAST lets several CM nodes share the queue safely.</summary>
    public Task<PublishJob?> DequeueJobAsync(CancellationToken ct = default) => Q(async db =>
    {
        var ids = await db.Database.SqlQueryRaw<Guid>(
            """
            WITH next AS (SELECT TOP (1) * FROM PublishJobs WITH (UPDLOCK, READPAST, ROWLOCK) WHERE Status = 'Queued' ORDER BY CreatedUtc)
            UPDATE next SET Status = 'Running' OUTPUT inserted.Id AS Value;
            """).ToListAsync(ct);
        return ids.Count == 0 ? null : await db.PublishJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == ids[0], ct);
    }, ct);

    // ---- settings / media
    public Task<string?> GetSettingAsync(string key, CancellationToken ct = default) =>
        Q(db => db.Settings.AsNoTracking().Where(s => s.Key == key).Select(s => s.Value).FirstOrDefaultAsync(ct), ct);
    public Task DeleteSettingAsync(string key, CancellationToken ct = default) =>
        Q(db => db.Settings.Where(s => s.Key == key).ExecuteDeleteAsync(ct), ct);

    public Task SaveAnalyticsEventsAsync(IReadOnlyCollection<Keystone.Core.Analytics.AnalyticsEvent> events, CancellationToken ct = default) =>
        W(db => { foreach (var e in events) e.Id = 0; db.AnalyticsEvents.AddRange(events); return Task.CompletedTask; }, ct);
    public async Task<T> QueryAnalyticsAsync<T>(Func<IQueryable<Keystone.Core.Analytics.AnalyticsEvent>, T> query, CancellationToken ct = default)
    {
        // Report queries are composed as LINQ and run synchronously on their own context, off the request thread.
        return await Task.Run(() =>
        {
            using var db = factory.CreateDbContext();
            db.Database.SetCommandTimeout(TimeSpan.FromSeconds(60));
            return query(db.AnalyticsEvents.AsNoTracking());
        }, ct);
    }
    public Task<int> DeleteAnalyticsBeforeAsync(DateTime utc, CancellationToken ct = default) =>
        Q(db => db.AnalyticsEvents.Where(e => e.Utc < utc).ExecuteDeleteAsync(ct), ct);

    public Task SetSettingAsync(string key, string value, CancellationToken ct = default) => W(async db =>
    {
        var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == key, ct);
        if (row is null) db.Settings.Add(new SettingRow { Key = key, Value = value }); else row.Value = value;
    }, ct);
    public Task SaveMediaAsync(MediaBlob blob, CancellationToken ct = default) => W(async db =>
    {
        if (await db.Media.AnyAsync(m => m.ItemId == blob.ItemId, ct)) db.Media.Update(blob); else db.Media.Add(blob);
    }, ct);
    public Task<MediaBlob?> GetMediaAsync(Guid itemId, CancellationToken ct = default) =>
        Q(db => db.Media.AsNoTracking().FirstOrDefaultAsync(m => m.ItemId == itemId, ct), ct);

    public async Task ReplaceContentVectorsAsync(Guid itemId, string language, IReadOnlyList<ContentVector> vectors, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.ContentVectors.Where(v => v.ItemId == itemId && v.Language == language).ExecuteDeleteAsync(ct);
        db.ContentVectors.AddRange(vectors);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }
    public async Task DeleteContentVectorsAsync(IReadOnlyCollection<Guid> itemIds, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.ContentVectors.Where(v => itemIds.Contains(v.ItemId)).ExecuteDeleteAsync(ct);
    }
    public async Task<IReadOnlyList<ContentVector>> GetContentVectorsAsync(string language, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.ContentVectors.AsNoTracking().Where(v => v.Language == language).ToListAsync(ct);
    }

    public Task SaveFormSubmissionAsync(Keystone.Core.Forms.FormSubmission submission, CancellationToken ct = default) =>
        W(db => { db.FormSubmissions.Add(submission); return Task.CompletedTask; }, ct);
    public Task<(IReadOnlyList<Keystone.Core.Forms.FormSubmission> Items, int Total)> GetFormSubmissionsAsync(Guid formId, int skip, int take, CancellationToken ct = default) =>
        Q<(IReadOnlyList<Keystone.Core.Forms.FormSubmission>, int)>(async db =>
        {
            var q = db.FormSubmissions.AsNoTracking().Where(x => x.FormId == formId);
            return (await q.OrderByDescending(x => x.SubmittedUtc).Skip(skip).Take(take).ToListAsync(ct), await q.CountAsync(ct));
        }, ct);
    public async Task<int> DeleteFormSubmissionsAsync(Guid formId, IReadOnlyCollection<Guid>? ids, CancellationToken ct = default)
    {
        var n = 0;
        await W(async db =>
        {
            var q = db.FormSubmissions.Where(x => x.FormId == formId);
            if (ids != null) q = q.Where(x => ids.Contains(x.Id));
            n = await q.ExecuteDeleteAsync(ct);
        }, ct);
        return n;
    }
}
