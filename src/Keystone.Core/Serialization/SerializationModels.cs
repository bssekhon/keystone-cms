using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Keystone.Core.Domain;

namespace Keystone.Core.Serialization;

public enum SerializationScope { SingleItem, ItemAndChildren, ItemAndDescendants }

/// <summary>What a push may do to items under an include (items only; versions always follow disk).</summary>
public enum PushOperations { CreateOnly, CreateAndUpdate, CreateUpdateAndDelete }

/// <summary>
/// The module file (serialization/keystone.module.json): which parts of the tree are serialized.
/// Files are written next to it: items/&lt;include name&gt;/... and templates/....
/// </summary>
public sealed class SerializationModule
{
    public const string DefaultFileName = "keystone.module.json";

    public List<IncludeRule> Items { get; set; } = [];
    /// <summary>
    /// Which templates to serialize: true (every template, the default), false (none) or a list of names, where a trailing *
    /// matches the start ("Event*"). Templates are created and updated on push, never deleted.
    /// </summary>
    public TemplateSelection Templates { get; set; } = TemplateSelection.Everything;
    /// <summary>Serialize item security rules. User rules are written by user name and matched by name on push.</summary>
    public bool Security { get; set; } = true;

    public static SerializationModule CreateDefault() => new()
    {
        Items =
        [
            new() { Name = "content", Path = "/keystone/content" },
            new() { Name = "media", Path = "/keystone/media library" },
            new() { Name = "layout", Path = "/keystone/layout" },
            new() { Name = "forms", Path = "/keystone/forms" },
            new() { Name = "marketing", Path = "/keystone/marketing" },
            new() { Name = "aliases", Path = "/keystone/aliases" },
        ]
    };

    public static SerializationModule Load(string file)
    {
        var module = JsonSerializer.Deserialize<SerializationModule>(File.ReadAllText(file), SerializationJson.Options)
            ?? throw new InvalidDataException($"{file} is empty.");
        module.Validate();
        return module;
    }

    public void Validate()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var inc in Items)
        {
            if (string.IsNullOrWhiteSpace(inc.Name) || inc.Name != FileNames.Sanitize(inc.Name))
                throw new InvalidDataException($"Include name '{inc.Name}' must be a plain folder name.");
            if (!names.Add(inc.Name)) throw new InvalidDataException($"Include name '{inc.Name}' is used twice.");
            if (!inc.Path.StartsWith('/') || inc.Path.EndsWith('/')) throw new InvalidDataException($"Include '{inc.Name}': path must look like /keystone/content.");
        }
        foreach (var a in Items)
            foreach (var b in Items)
                if (a != b && b.Covers(a.Path))
                    throw new InvalidDataException($"Includes '{a.Name}' and '{b.Name}' overlap. Exclude {a.Path} from '{b.Name}' or remove one of them.");
    }
}

/// <summary>The module's "templates" value: true, false, or a list of template names (a trailing * matches the start).</summary>
[JsonConverter(typeof(TemplateSelectionConverter))]
public sealed class TemplateSelection
{
    public bool All { get; init; }
    public IReadOnlyList<string> Names { get; init; } = [];
    public static TemplateSelection Everything => new() { All = true };
    public static TemplateSelection Nothing => new();
    public bool Any => All || Names.Count > 0;

    public bool Includes(string templateName) => All || Names.Any(n => n.EndsWith('*')
        ? templateName.StartsWith(n[..^1], StringComparison.OrdinalIgnoreCase)
        : string.Equals(n, templateName, StringComparison.OrdinalIgnoreCase));
}

public sealed class TemplateSelectionConverter : JsonConverter<TemplateSelection>
{
    public override TemplateSelection Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
    {
        JsonTokenType.True => TemplateSelection.Everything,
        JsonTokenType.False or JsonTokenType.Null => TemplateSelection.Nothing,
        JsonTokenType.StartArray => new TemplateSelection
        {
            Names = (JsonSerializer.Deserialize<List<string>>(ref reader, options) ?? []).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).ToList()
        },
        _ => throw new JsonException("\"templates\" must be true, false or a list of template names.")
    };

    public override void Write(Utf8JsonWriter writer, TemplateSelection value, JsonSerializerOptions options)
    {
        if (value.All) writer.WriteBooleanValue(true);
        else if (value.Names.Count == 0) writer.WriteBooleanValue(false);
        else JsonSerializer.Serialize(writer, value.Names, options);
    }
}

public sealed class IncludeRule
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public SerializationScope Scope { get; set; } = SerializationScope.ItemAndDescendants;
    public PushOperations AllowedPushOperations { get; set; } = PushOperations.CreateUpdateAndDelete;
    /// <summary>Paths left out, with everything under them.</summary>
    public List<string> Exclude { get; set; } = [];

    public bool Covers(string itemPath)
    {
        if (Exclude.Any(e => SamePath(itemPath, e) || IsUnder(itemPath, e))) return false;
        if (SamePath(itemPath, Path)) return true;
        if (!IsUnder(itemPath, Path)) return false;
        return Scope switch
        {
            SerializationScope.SingleItem => false,
            SerializationScope.ItemAndChildren => !itemPath[(Path.Length + 1)..].Contains('/'),
            _ => true
        };
    }

    internal static bool SamePath(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    internal static bool IsUnder(string path, string ancestor) =>
        path.Length > ancestor.Length + 1 && path[ancestor.Length] == '/' && path.StartsWith(ancestor, StringComparison.OrdinalIgnoreCase);
}

// ---- file formats

/// <summary>One item on disk: shared data, security, media and every version in every language.</summary>
public sealed class SerializedItem
{
    public Guid Id { get; set; }
    public Guid? Parent { get; set; }
    public string Path { get; set; } = "";
    public Guid Template { get; set; }
    /// <summary>For people reading the file; push goes by <see cref="Template"/>.</summary>
    public string? TemplateName { get; set; }
    public int SortOrder { get; set; }
    /// <summary>The shared layout: changes over the template's layout (files from before layout inheritance hold a whole layout).</summary>
    public LayoutDelta? Layout { get; set; }
    /// <summary>Shared field values.</summary>
    public SortedDictionary<string, string>? Shared { get; set; }
    /// <summary>Unversioned field values by language.</summary>
    public SortedDictionary<string, SortedDictionary<string, string>>? Unversioned { get; set; }
    public List<SerializedRule>? Security { get; set; }
    public SerializedMedia? Media { get; set; }
    public SortedDictionary<string, List<SerializedVersion>> Languages { get; set; } = new(StringComparer.Ordinal);

    [JsonIgnore] public string Name => Path[(Path.LastIndexOf('/') + 1)..];
    [JsonIgnore] public int Depth => Path.Count(c => c == '/');
}

public sealed class SerializedVersion
{
    public int Version { get; set; }
    public WorkflowState State { get; set; }
    /// <summary>Written only when false, so files of publishable versions don't change.</summary>
    public bool? Publishable { get; set; }
    public SortedDictionary<string, string> Fields { get; set; } = new(StringComparer.Ordinal);
    /// <summary>This version's final layout changes, if any.</summary>
    public LayoutDelta? FinalLayout { get; set; }
}

/// <summary>Account is "role:Author" or "user:keystone\name" (user IDs differ between environments).</summary>
public sealed class SerializedRule
{
    public string Account { get; set; } = "";
    public bool? Read { get; set; }
    public bool? Write { get; set; }
    public bool? Create { get; set; }
    public bool? Delete { get; set; }
}

/// <summary>Media metadata. The bytes sit next to the item file, with the extension .media.</summary>
public sealed class SerializedMedia
{
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public string Sha256 { get; set; } = "";
}

public sealed class SerializedTemplate
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public TemplateDefinition Definition { get; set; } = new();
}

// ---- results

public enum ChangeKind { Create, Update, Delete }

public sealed record SerializationChange(ChangeKind Kind, string What, string Path, string? Detail = null);

public sealed class SerializationReport
{
    public bool WhatIf { get; init; }
    public List<SerializationChange> Changes { get; } = [];
    public List<string> Warnings { get; } = [];
    public List<string> Errors { get; } = [];
    public int Unchanged { get; set; }
    public bool HasErrors => Errors.Count > 0;
}

public static class SerializationJson
{
    /// <summary>Stable, diff-friendly output: indented, LF line endings, readable characters, enums as names.</summary>
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        NewLine = "\n",
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        // Fill the collections the classes create, so dictionaries keep their comparers (ordinal ordering for
        // fields, case-insensitive standard values) instead of being replaced by plain ones.
        PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate,
    };

    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options) + "\n";
    public static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, Options) ?? throw new InvalidDataException("Empty file.");
}

/// <summary>Turns item names into file names that work the same on Windows, macOS and Linux.</summary>
public static class FileNames
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string Sanitize(string name)
    {
        var chars = name.Select(c => c < 32 || "<>:\"/\\|?*".Contains(c) ? '_' : c).ToArray();
        var s = new string(chars).TrimEnd('.', ' ');
        if (s.Length == 0) s = "_";
        if (Reserved.Contains(s.Split('.')[0])) s = "_" + s;
        return s;
    }
}
