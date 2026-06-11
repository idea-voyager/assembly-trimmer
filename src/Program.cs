using IdeaVoyager.AssemblyTrimmer;

if (args.Length is 0 || args.Contains("--help") || args.Contains("-h"))
{
    PrintHelp();
    return 0;
}

var dryRun   = args.Contains("--dry-run") || args.Contains("-d");
var verbose  = args.Contains("--verbose") || args.Contains("-v");
var prefixes = new List<string>();

for (var i = 0; i < args.Length - 1; i++)
    if (args[i] is "--prefix" or "-p")
        prefixes.Add(args[i + 1]);

var appPath = args.FirstOrDefault(x => !x.StartsWith("-") && File.Exists(x));

if (appPath is null)
{
    Console.Error.WriteLine("[ERROR] Application assembly not found. Pass the path as the first argument.");
    return 1;
}

if (prefixes.Count is 0)
{
    Console.Error.WriteLine("[ERROR] At least one --prefix is required.");
    Console.Error.WriteLine("        Example: --prefix MyApp.Shared");
    return 1;
}

var outputDir = Path.GetDirectoryName(appPath)!;

var libraryPaths = new[] { "*.dll", "*.exe" }
    .SelectMany(pattern => Directory.GetFiles(outputDir, pattern))
    .Where(x => prefixes.Any(p =>
        Path.GetFileNameWithoutExtension(x)
            .StartsWith(p, StringComparison.OrdinalIgnoreCase)))
    .Distinct()
    .OrderBy(x => x)
    .ToList();

if (libraryPaths.Count is 0)
{
    Console.Error.WriteLine(
        $"[ERROR] No assemblies (.dll/.exe) matching prefixes [{string.Join(", ", prefixes)}] " +
        $"found in: {outputDir}");
    return 1;
}

Console.WriteLine($"Application : {Path.GetFileName(appPath)}");
Console.WriteLine($"Output dir  : {outputDir}");
Console.WriteLine($"Prefixes    : {string.Join(", ", prefixes)}");
Console.WriteLine($"Libraries   : {libraryPaths.Count}");

foreach (var libraryPath in libraryPaths)
    Console.WriteLine($"              + {Path.GetFileName(libraryPath)}");

Console.WriteLine();

try
{
    var trimmer = new AssemblyTrimmer(verbose);
    trimmer.TrimAll(appPath, libraryPaths, dryRun);
    return 0;
}
catch (Exception exception)
{
    Console.Error.WriteLine($"[ERROR] {exception.Message}");
    Console.Error.WriteLine(exception.StackTrace);
    return 1;
}

void PrintHelp()
{
    Console.WriteLine("AssemblyTrimmer — removes unused types from library assemblies");
    Console.WriteLine();
    Console.WriteLine("Usage:");
    Console.WriteLine("  AssemblyTrimmer <app.dll> --prefix <Prefix> [--prefix <Prefix2>] [options]");
    Console.WriteLine();
    Console.WriteLine("Arguments:");
    Console.WriteLine("  app.dll                 Path to the application assembly (the consumer)");
    Console.WriteLine("  --prefix (-p) <Prefix>  Assembly name prefix identifying libraries to trim.");
    Console.WriteLine("                          All matching assemblies in the output directory");
    Console.WriteLine("                          will be trimmed. Can be repeated.");
    Console.WriteLine();
    Console.WriteLine("Options:");
    Console.WriteLine("  --dry-run (-d)  Print what would be removed, don't write files");
    Console.WriteLine("  --verbose (-v)  Also print types that are kept");
    Console.WriteLine("  --help    (-h)  Show this help");
    Console.WriteLine();
    Console.WriteLine("Examples:");
    Console.WriteLine("  AssemblyTrimmer MyApp.dll --prefix MyApp.Shared");
    Console.WriteLine("  AssemblyTrimmer MyApp.dll --prefix MyApp.Shared --prefix MyApp.Core --dry-run");
    Console.WriteLine("  AssemblyTrimmer MyApp.dll -p MyApp.Shared -p MyApp.Core -d");
}