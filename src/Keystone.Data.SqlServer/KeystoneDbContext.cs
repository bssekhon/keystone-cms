using System.Text.Json;
using Keystone.Core.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Keystone.Data.SqlServer;

public sealed class RouteDependencyRow
{
    public string Route { get; set; } = "";
    public string Language { get; set; } = "";
    public Guid ItemId { get; set; }
}

public sealed class SettingRow
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}

/// <summary>
/// One SQL Server database holds master tables (Items, ItemVersions, ...) and web tables (Published*).
/// Structured values that are always read whole (field values, layouts, template definitions) are JSON columns.
/// </summary>
public sealed class KeystoneDbContext(DbContextOptions<KeystoneDbContext> options) : DbContext(options)
{
    public DbSet<Item> Items => Set<Item>();
    public DbSet<ItemVersion> Versions => Set<ItemVersion>();
    public DbSet<WorkflowEvent> WorkflowEvents => Set<WorkflowEvent>();
    public DbSet<Template> Templates => Set<Template>();
    public DbSet<AccessRule> AccessRules => Set<AccessRule>();
    public DbSet<User> Users => Set<User>();
    public DbSet<PublishedItem> PublishedItems => Set<PublishedItem>();
    public DbSet<PublishedRoute> PublishedRoutes => Set<PublishedRoute>();
    public DbSet<RouteDependencyRow> RouteDependencies => Set<RouteDependencyRow>();
    public DbSet<PublishJob> PublishJobs => Set<PublishJob>();
    public DbSet<SettingRow> Settings => Set<SettingRow>();
    public DbSet<MediaBlob> Media => Set<MediaBlob>();
    public DbSet<Keystone.Core.Forms.FormSubmission> FormSubmissions => Set<Keystone.Core.Forms.FormSubmission>();
    public DbSet<ContentVector> ContentVectors => Set<ContentVector>();
    public DbSet<Keystone.Core.Analytics.AnalyticsEvent> AnalyticsEvents => Set<Keystone.Core.Analytics.AnalyticsEvent>();

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.General);

    private static void JsonColumn<TEntity, TProp>(EntityTypeBuilder<TEntity> e, System.Linq.Expressions.Expression<Func<TEntity, TProp>> prop)
        where TEntity : class
    {
        var comparer = new ValueComparer<TProp>(
            (a, b) => JsonSerializer.Serialize(a, Json) == JsonSerializer.Serialize(b, Json),
            v => JsonSerializer.Serialize(v, Json).GetHashCode(),
            v => JsonSerializer.Deserialize<TProp>(JsonSerializer.Serialize(v, Json), Json)!);
        e.Property(prop)
            .HasConversion(v => JsonSerializer.Serialize(v, Json), s => JsonSerializer.Deserialize<TProp>(s, Json)!)
            .HasColumnType("nvarchar(max)")
            .Metadata.SetValueComparer(comparer);
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Item>(e =>
        {
            e.ToTable("Items");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(100);
            e.Property(x => x.Path).HasMaxLength(440);
            e.Property(x => x.CreatedBy).HasMaxLength(200);
            e.HasIndex(x => x.ParentId);
            e.HasIndex(x => x.Path);
            e.HasIndex(x => x.TemplateId);
            JsonColumn(e, x => x.Layout);
            JsonColumn(e, x => x.SharedFields);
            JsonColumn(e, x => x.UnversionedFields);
        });
        b.Entity<ItemVersion>(e =>
        {
            e.ToTable("ItemVersions");
            e.HasKey(x => x.Id);
            e.Property(x => x.Language).HasMaxLength(20);
            e.Property(x => x.UpdatedBy).HasMaxLength(200);
            e.HasIndex(x => new { x.ItemId, x.Language, x.Number }).IsUnique();
            JsonColumn(e, x => x.Fields);
            JsonColumn(e, x => x.FinalLayout);
        });
        b.Entity<WorkflowEvent>(e =>
        {
            e.ToTable("WorkflowEvents");
            e.HasKey(x => x.Id);
            e.Property(x => x.Language).HasMaxLength(20);
            e.Property(x => x.Action).HasMaxLength(100);
            e.Property(x => x.User).HasMaxLength(200);
            e.HasIndex(x => new { x.ItemId, x.Language });
        });
        b.Entity<Template>(e =>
        {
            e.ToTable("Templates");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(100);
            JsonColumn(e, x => x.Definition);
        });
        b.Entity<AccessRule>(e =>
        {
            e.ToTable("AccessRules");
            e.HasKey(x => x.Id);
            e.Property(x => x.Account).HasMaxLength(100);
            e.HasIndex(x => x.ItemId);
        });
        b.Entity<User>(e =>
        {
            e.ToTable("Users");
            e.HasKey(x => x.Id);
            e.Property(x => x.UserName).HasMaxLength(100);
            e.Property(x => x.FullName).HasMaxLength(100);
            e.Property(x => x.Email).HasMaxLength(254);
            e.Property(x => x.Role).HasMaxLength(20);
            e.Property(x => x.Sites).HasMaxLength(1000).HasDefaultValue("");
            e.HasIndex(x => x.UserName).IsUnique();
        });
        b.Entity<Keystone.Core.Analytics.AnalyticsEvent>(e =>
        {
            e.ToTable("AnalyticsEvents");
            e.HasKey(x => x.Id);
            e.Property(x => x.Day).HasColumnType("date");
            e.Property(x => x.Type).HasMaxLength(20);
            e.Property(x => x.Name).HasMaxLength(100);
            e.Property(x => x.Route).HasMaxLength(440);
            e.Property(x => x.Language).HasMaxLength(20);
            e.Property(x => x.Visitor).HasMaxLength(32);
            e.Property(x => x.Referrer).HasMaxLength(100);
            e.Property(x => x.UtmSource).HasMaxLength(100);
            e.Property(x => x.UtmMedium).HasMaxLength(100);
            e.Property(x => x.UtmCampaign).HasMaxLength(100);
            e.Property(x => x.Device).HasMaxLength(20);
            e.Property(x => x.Browser).HasMaxLength(40);
            e.Property(x => x.Os).HasMaxLength(40);
            e.Property(x => x.Country).HasMaxLength(2);
            e.HasIndex(x => x.Utc);
            e.HasIndex(x => new { x.ItemId, x.Utc });
        });
        b.Entity<ContentVector>(e =>
        {
            e.ToTable("ContentVectors");
            e.HasKey(x => new { x.ItemId, x.Language, x.Chunk });
            e.Property(x => x.Language).HasMaxLength(20);
            e.Property(x => x.Route).HasMaxLength(440);
            e.Property(x => x.Title).HasMaxLength(400);
            e.Property(x => x.Model).HasMaxLength(100);
            e.HasIndex(x => x.Language);
        });
        b.Entity<Keystone.Core.Forms.FormSubmission>(e =>
        {
            e.ToTable("FormSubmissions");
            e.HasKey(x => x.Id);
            e.Property(x => x.Language).HasMaxLength(20);
            e.Property(x => x.PageRoute).HasMaxLength(440);
            e.HasIndex(x => new { x.FormId, x.SubmittedUtc });
            JsonColumn(e, x => x.Data);
        });
        b.Entity<PublishedItem>(e =>
        {
            e.ToTable("PublishedItems");
            e.HasKey(x => new { x.ItemId, x.Language });
            e.Property(x => x.Language).HasMaxLength(20);
            e.Property(x => x.Name).HasMaxLength(100);
            e.Property(x => x.Path).HasMaxLength(440);
            e.HasIndex(x => new { x.ParentId, x.Language });
            JsonColumn(e, x => x.Fields);
            JsonColumn(e, x => x.Layout);
            JsonColumn(e, x => x.FinalLayout);
        });
        b.Entity<PublishedRoute>(e =>
        {
            e.ToTable("PublishedRoutes");
            e.HasKey(x => new { x.Route, x.Language });
            e.Property(x => x.Route).HasMaxLength(400);
            e.Property(x => x.Language).HasMaxLength(20);
            e.Property(x => x.ETag).HasMaxLength(64);
            e.HasIndex(x => x.ItemId);
        });
        b.Entity<RouteDependencyRow>(e =>
        {
            e.ToTable("RouteDependencies");
            e.HasKey(x => new { x.Route, x.Language, x.ItemId });
            e.Property(x => x.Route).HasMaxLength(400);
            e.Property(x => x.Language).HasMaxLength(20);
            e.HasIndex(x => x.ItemId);
        });
        b.Entity<PublishJob>(e =>
        {
            e.ToTable("PublishJobs");
            e.HasKey(x => x.Id);
            e.Property(x => x.Status).HasMaxLength(20);
            e.Property(x => x.RequestedBy).HasMaxLength(200);
            e.HasIndex(x => new { x.Status, x.CreatedUtc });
            JsonColumn(e, x => x.Languages);
            JsonColumn(e, x => x.Results);
        });
        b.Entity<SettingRow>(e =>
        {
            e.ToTable("Settings");
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(100);
        });
        b.Entity<MediaBlob>(e =>
        {
            e.ToTable("MediaBlobs");
            e.HasKey(x => x.ItemId);
            e.Property(x => x.FileName).HasMaxLength(200);
            e.Property(x => x.ContentType).HasMaxLength(100);
        });
    }
}

/// <summary>Lets "dotnet ef migrations add" create the context. Set KEYSTONE_SQL to point at a real server if needed.</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<KeystoneDbContext>
{
    public KeystoneDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<KeystoneDbContext>()
            .UseSqlServer(Environment.GetEnvironmentVariable("KEYSTONE_SQL") ?? "Server=localhost,1433;Database=Keystone;Trusted_Connection=False;TrustServerCertificate=True")
            .Options);
}
