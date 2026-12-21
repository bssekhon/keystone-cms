namespace Keystone.Core.Domain;

public enum WorkflowState { None = 0, Draft = 1, AwaitingApproval = 2, Approved = 3 }

public enum Right { Read, Write, Create, Delete }

public static class Roles
{
    public const string Author = "Author";
    public const string Approver = "Approver";
    public const string Admin = "Admin";
    public static readonly string[] All = [Author, Approver, Admin];
    public static bool IsValid(string role) => All.Contains(role);
}

public static class FieldTypes
{
    public const string Text = "text", MultiLine = "multiline", Rich = "rich", Checkbox = "checkbox",
        Date = "date", Image = "image", Number = "number", Multilist = "multilist",
        /// <summary>One item, stored as its ID. Source "pages" lists pages; "template:A,B" lists items of those templates.</summary>
        Droplink = "droplink",
        /// <summary>One of a fixed list of values: Source "a|b|c" (stored as the value).</summary>
        Droplist = "droplist";
    public static readonly string[] All = [Text, MultiLine, Rich, Checkbox, Date, Image, Number, Multilist, Droplink, Droplist];
}

/// <summary>
/// Where a field's value is kept. Versioned (default): each version of each language has its own value. Unversioned: one value
/// per language, the same in every version. Shared: one value for the item, the same in every language and version.
/// Unversioned and shared values are changed in place (no new version, no workflow) and go live with the item's next publish.
/// </summary>
public static class FieldSharing
{
    public const string Versioned = "versioned", Unversioned = "unversioned", Shared = "shared";
    public static readonly string[] All = [Versioned, Unversioned, Shared];
    public static string Normalize(string? s) => All.FirstOrDefault(a => string.Equals(a, s, StringComparison.OrdinalIgnoreCase)) ?? Versioned;
}

/// <summary>A content item in the master database. Field values live on <see cref="ItemVersion"/>.</summary>
public class Item
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public Guid? ParentId { get; set; }
    public Guid TemplateId { get; set; }
    /// <summary>Materialized path, e.g. /keystone/content/Home/About. Indexed for branch queries.</summary>
    public string Path { get; set; } = "";
    public int SortOrder { get; set; }
    /// <summary>
    /// Shared layout: changes over the template's layout, the same in every language and version (null = not a page).
    /// Each version adds its own changes on top (<see cref="ItemVersion.FinalLayout"/>); see <see cref="LayoutMerge"/>.
    /// </summary>
    public LayoutDelta? Layout { get; set; }
    /// <summary>Values of shared fields (one per item).</summary>
    public Dictionary<string, string> SharedFields { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Values of unversioned fields, by language.</summary>
    public Dictionary<string, Dictionary<string, string>> UnversionedFields { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public string CreatedBy { get; set; } = "";
}

public class ItemVersion
{
    public long Id { get; set; }
    public Guid ItemId { get; set; }
    public string Language { get; set; } = "en";
    public int Number { get; set; }
    /// <summary>Values of versioned fields (shared and unversioned ones live on the item).</summary>
    public Dictionary<string, string> Fields { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Final layout: this version's changes over the item's shared layout (null = none).</summary>
    public LayoutDelta? FinalLayout { get; set; }
    public WorkflowState State { get; set; }
    /// <summary>Unticked versions are never sent to web; publishing uses the newest publishable (and, in workflow, approved) one.</summary>
    public bool Publishable { get; set; } = true;
    public string UpdatedBy { get; set; } = "";
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

public class WorkflowEvent
{
    public long Id { get; set; }
    public Guid ItemId { get; set; }
    public string Language { get; set; } = "en";
    public int Version { get; set; }
    public string Action { get; set; } = "";
    public string User { get; set; } = "";
    public DateTime Utc { get; set; } = DateTime.UtcNow;
}

public class Template
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public TemplateDefinition Definition { get; set; } = new();
}

public class TemplateDefinition
{
    public List<Guid> BaseTemplates { get; set; } = [];
    public List<TemplateSection> Sections { get; set; } = [];
    public Dictionary<string, string> StandardValues { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<Guid> InsertOptions { get; set; } = [];
    public bool Workflow { get; set; }
    public LayoutDefinition? DefaultLayout { get; set; }
    public string Icon { get; set; } = "";
}

public class TemplateSection
{
    public string Name { get; set; } = "";
    public List<FieldDefinition> Fields { get; set; } = [];
}

public class FieldDefinition
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = FieldTypes.Text;
    /// <summary>For multilist: where options come from, e.g. "renderings".</summary>
    public string? Source { get; set; }
    /// <summary>unversioned or shared; null = versioned (the default, left out of stored JSON). See <see cref="FieldSharing"/>.</summary>
    public string? Sharing { get; set; }
}

public class LayoutDefinition
{
    public string Layout { get; set; } = "Main Layout";
    public List<RenderingReference> Renderings { get; set; } = [];

    public LayoutDefinition Clone() => new() { Layout = Layout, Renderings = Renderings.Select(r => r.Clone()).ToList() };
}

public class RenderingReference
{
    public Guid Uid { get; set; } = Guid.NewGuid();
    public string Placeholder { get; set; } = "main";
    public string Rendering { get; set; } = "";
    public Guid? DataSource { get; set; }
    public Dictionary<string, string> Parameters { get; set; } = [];
    /// <summary>Personalization rules, tried in order (see Keystone.Core.Personalization).</summary>
    public List<Keystone.Core.Personalization.PersonalizationRule> Personalization { get; set; } = [];

    public RenderingReference Clone() => new()
    {
        Uid = Uid, Placeholder = Placeholder, Rendering = Rendering, DataSource = DataSource,
        Parameters = new Dictionary<string, string>(Parameters),
        Personalization = (Personalization ?? []).Select(p => new Keystone.Core.Personalization.PersonalizationRule
        {
            Id = p.Id, Name = p.Name, Match = p.Match, Action = p.Action, DataSource = p.DataSource,
            Conditions = p.Conditions.Select(c => new Keystone.Core.Personalization.RuleCondition { Type = c.Type, Value = c.Value, Not = c.Not }).ToList()
        }).ToList()
    };
}

/// <summary>An item version copied to the web database by publishing.</summary>
public class PublishedItem
{
    public Guid ItemId { get; set; }
    public string Language { get; set; } = "en";
    public int Version { get; set; }
    public Guid? ParentId { get; set; }
    public Guid TemplateId { get; set; }
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public int SortOrder { get; set; }
    /// <summary>Every field's value as published: versioned, unversioned and shared values together.</summary>
    public Dictionary<string, string> Fields { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The shared layout as published (changes over the template's layout; null = not a page).</summary>
    public LayoutDelta? Layout { get; set; }
    /// <summary>The published version's final layout changes.</summary>
    public LayoutDelta? FinalLayout { get; set; }
    public DateTime PublishedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>Prebuilt Layout Service JSON for one page and language. Delivery serves it without assembling anything.</summary>
public class PublishedRoute
{
    public string Route { get; set; } = "/";
    public string Language { get; set; } = "en";
    public Guid ItemId { get; set; }
    public string Json { get; set; } = "";
    public string ETag { get; set; } = "";
    public long Generation { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

public class User
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string UserName { get; set; } = "";
    public string FullName { get; set; } = "";
    public string Email { get; set; } = "";
    public string Role { get; set; } = Roles.Author;
    public bool Enabled { get; set; } = true;
    public string PasswordHash { get; set; } = "";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    /// <summary>Site IDs this user may work on, comma separated; empty = every site (multi-site). Ignored for Admins.</summary>
    public string Sites { get; set; } = "";
    public IReadOnlyList<string> SiteList() => Sites.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>Item security entry. Account is "role:Author" or "user:{guid}". Null means inherit.</summary>
public class AccessRule
{
    public long Id { get; set; }
    public Guid ItemId { get; set; }
    public string Account { get; set; } = "";
    public bool? Read { get; set; }
    public bool? Write { get; set; }
    public bool? Create { get; set; }
    public bool? Delete { get; set; }

    public bool? Get(Right r) => r switch { Right.Read => Read, Right.Write => Write, Right.Create => Create, _ => Delete };
    public bool IsEmpty => Read is null && Write is null && Create is null && Delete is null;
}

public class PublishJob
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RootItemId { get; set; }
    public bool Deep { get; set; }
    public bool Related { get; set; } = true;
    public List<string> Languages { get; set; } = ["en"];
    public string RequestedBy { get; set; } = "";
    public string Status { get; set; } = "Queued";
    public List<PublishResultRow> Results { get; set; } = [];
    public string? Error { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedUtc { get; set; }
}

public class PublishResultRow
{
    public Guid ItemId { get; set; }
    public string Name { get; set; } = "";
    public string Language { get; set; } = "";
    public string Outcome { get; set; } = "";
    public string Message { get; set; } = "";
}

/// <summary>One passage of a published page with its embedding, for semantic search. Written by CM after a publish.</summary>
public class ContentVector
{
    public Guid ItemId { get; set; }
    public string Language { get; set; } = "en";
    public int Chunk { get; set; }
    public string Route { get; set; } = "/";
    public string Title { get; set; } = "";
    public string Text { get; set; } = "";
    /// <summary>float32 values, little-endian.</summary>
    public byte[] Vector { get; set; } = [];
    public string Model { get; set; } = "";
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

public class MediaBlob
{
    public Guid ItemId { get; set; }
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "application/octet-stream";
    public byte[] Data { get; set; } = [];
}
