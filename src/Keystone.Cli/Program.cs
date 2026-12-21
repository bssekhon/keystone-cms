// Keystone command line: content serialization between environments.
//   keystone ser pull   master database → serialization folder
//   keystone ser push   serialization folder → master database   (--what-if to preview)
//   keystone ser diff   same as push --what-if
using Keystone.Core;
using Keystone.Core.Data;
using Keystone.Core.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

const string Usage = """
    Usage: keystone ser <pull|push|diff> [options]

      pull   Write items and templates from the master database to the serialization folder.
      push   Make the master database match the serialization folder. Doesn't publish.
      diff   Show what push would change, without changing anything.

    Options:
      --module <file>         Module file (default: serialization/keystone.module.json).
      --connection <string>   SQL Server connection string.
      --store-folder <dir>    File store folder (local development).
      --what-if               With push: preview only.

    The database can also come from environment variables, as for CM:
      ConnectionStrings__Keystone, or Keystone__Store__Provider=File with Keystone__Store__Folder.
    """;

var list = args.ToList();
if (list.Count < 2 || list[0] != "ser" || list.Contains("--help") || list.Contains("-h")) { Console.WriteLine(Usage); return list.Contains("--help") || list.Contains("-h") ? 0 : 2; }
var command = list[1];
if (command is not ("pull" or "push" or "diff")) { Console.Error.WriteLine($"Unknown command '{command}'.\n"); Console.WriteLine(Usage); return 2; }

string? Option(string name)
{
    var i = list.IndexOf(name);
    if (i < 0) return null;
    if (i + 1 >= list.Count) throw new ArgumentException($"{name} needs a value.");
    return list[i + 1];
}

try
{
    var module = Path.GetFullPath(Option("--module") ?? Path.Combine("serialization", SerializationModule.DefaultFileName));
    var whatIf = command == "diff" || list.Contains("--what-if");

    var overrides = new Dictionary<string, string?>();
    if (Option("--connection") is { } cs) { overrides["ConnectionStrings:Keystone"] = cs; overrides["Keystone:Store:Provider"] = "SqlServer"; }
    else if (Option("--store-folder") is { } folder) { overrides["Keystone:Store:Provider"] = "File"; overrides["Keystone:Store:Folder"] = Path.GetFullPath(folder); }
    var config = new ConfigurationBuilder().AddEnvironmentVariables().AddInMemoryCollection(overrides).Build();

    var services = new ServiceCollection();
    services.AddLogging(b => b.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning));
    var provider = config["Keystone:Store:Provider"] ?? (config.GetConnectionString("Keystone") != null ? "SqlServer" : null);
    string where;
    if (string.Equals(provider, "SqlServer", StringComparison.OrdinalIgnoreCase))
    {
#if KEYSTONE_OFFLINE
        throw new InvalidOperationException("This build leaves out the SQL Server store. Build without KeystoneOffline=true.");
#else
        var connection = config.GetConnectionString("Keystone") ?? throw new ArgumentException("Set ConnectionStrings__Keystone or pass --connection.");
        Keystone.Data.SqlServer.SqlServerStoreExtensions.AddKeystoneSqlServer(services, connection);
        where = Describe(connection);
#endif
    }
    else if (string.Equals(provider, "File", StringComparison.OrdinalIgnoreCase))
    {
        var folder = config["Keystone:Store:Folder"] ?? throw new ArgumentException("Set Keystone__Store__Folder or pass --store-folder.");
        services.AddKeystoneFileStore(folder);
        where = folder;
    }
    else throw new ArgumentException("Which database? Pass --connection or --store-folder (or set ConnectionStrings__Keystone).");

    services.AddKeystoneCore(config);
    await using var sp = services.BuildServiceProvider();
    var store = sp.GetRequiredService<IKeystoneStore>();
    await store.InitializeAsync();
    if (await store.IsEmptyAsync())
        throw new InvalidOperationException("The database is empty. Start CM against it once so it creates the system items and the admin account, then run this again.");

    var ser = sp.GetRequiredService<SerializationService>();
    var verb = command == "pull" ? "Pull" : whatIf ? "Diff (push preview)" : "Push";
    Console.WriteLine($"{verb}: {Path.GetRelativePath(Environment.CurrentDirectory, module)} {(command == "pull" ? "←" : "→")} {where}");
    var report = command == "pull" ? await ser.PullAsync(module) : await ser.PushAsync(module, whatIf);

    foreach (var c in report.Changes)
    {
        var (mark, color) = c.Kind switch { ChangeKind.Create => ("+", ConsoleColor.Green), ChangeKind.Update => ("~", ConsoleColor.Yellow), _ => ("-", ConsoleColor.Red) };
        Console.ForegroundColor = color;
        Console.Write($"  {mark} {c.What,-8} ");
        Console.ResetColor();
        Console.WriteLine(c.Path + (c.Detail is { Length: > 0 } d ? $"  ({d})" : ""));
    }
    foreach (var w in report.Warnings) { Console.ForegroundColor = ConsoleColor.Yellow; Console.WriteLine("  warning: " + w); Console.ResetColor(); }
    foreach (var e in report.Errors) { Console.ForegroundColor = ConsoleColor.Red; Console.WriteLine("  error: " + e); Console.ResetColor(); }

    var summary = $"{report.Changes.Count} change(s), {report.Unchanged} unchanged.";
    if (report.HasErrors) summary += command == "pull" ? "" : " Nothing was written; fix the errors above first.";
    else if (whatIf) summary += " Nothing was written (preview).";
    else if (command == "push" && report.Changes.Count > 0) summary += " Publish to put the changes live.";
    Console.WriteLine(summary);
    return report.HasErrors ? 1 : 0;
}
catch (Exception e) when (e is ArgumentException or InvalidOperationException or InvalidDataException or IOException)
{
    Console.ForegroundColor = ConsoleColor.Red;
    Console.Error.WriteLine("error: " + e.Message);
    Console.ResetColor();
    return 1;
}

// Shows server and database only, never credentials.
static string Describe(string connection)
{
    var parts = connection.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2)).Where(p => p.Length == 2)
        .ToDictionary(p => p[0].Trim(), p => p[1].Trim(), StringComparer.OrdinalIgnoreCase);
    var server = parts.GetValueOrDefault("Server") ?? parts.GetValueOrDefault("Data Source") ?? "?";
    var database = parts.GetValueOrDefault("Database") ?? parts.GetValueOrDefault("Initial Catalog") ?? "?";
    return $"{server} / {database}";
}
