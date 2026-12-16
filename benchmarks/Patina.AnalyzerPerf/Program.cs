using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Diagnostics.Telemetry;
using Patina.Analyzers;

// How long Patina's analyzer takes over a codebase.
//
//   dotnet run -c Release --project benchmarks/Patina.AnalyzerPerf [-- --runs 5] [--serial] [--path <dir>]...
//
// Without --path it analyzes this repository's src, samples and false-positive corpus. With one or more --path, every
// *.cs file under them (bin and obj excluded). The code is compiled against the .NET runtime's assemblies and the ones
// next to this program (Roslyn, the Patina packages); references another codebase needs and this doesn't have leave
// types unresolved, which binds less and so understates the time. Each run analyzes a fresh compilation of the same
// trees, so no per-compilation cache carries over; the first run also pays for JIT and is reported but left out of the
// median.
//
// Each run also times a baseline analyzer that registers the same kinds of actions and does nothing, so Roslyn binds the
// same code for it: 'Patina' is the wall time Patina adds on top. 'analyzer' is Roslyn's measure of Patina's own
// callbacks, summed over threads (so it can exceed the wall time), including time spent waiting on Patina's locks.
// --serial runs the analyzers on one thread: no contention, so 'analyzer' is the work alone.

var runs = 5;
var serial = false;
var paths = new List<string>();
var referenceDirectories = new List<string>();
var listIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--runs" when i + 1 < args.Length:
            runs = int.Parse(args[++i]);
            break;
        case "--serial":
            serial = true;
            break;
        case "--references" when i + 1 < args.Length:
            referenceDirectories.Add(Path.GetFullPath(args[++i]));
            break;
        case "--list" when i + 1 < args.Length:
            listIds.Add(args[++i]);
            break;
        case "--path" when i + 1 < args.Length:
            paths.Add(Path.GetFullPath(args[++i]));
            break;
        default:
            Console.Error.WriteLine($"Unknown argument '{args[i]}'. Usage: [--runs N] [--serial] [--path <dir>]... [--references <dir>]... [--list <ID>]...");
            return 2;
    }
}

if (paths.Count == 0)
{
    var root = FindRepositoryRoot();
    paths.Add(Path.Combine(root, "src"));
    paths.Add(Path.Combine(root, "samples"));
    paths.Add(Path.Combine(root, "tests", "Patina.Corpus.Tests", "Corpus"));
}

var parse = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
var files = paths
    .SelectMany(p => Directory.EnumerateFiles(p, "*.cs", SearchOption.AllDirectories))
    .Where(f => !f.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(part => part is "bin" or "obj"))
    .OrderBy(f => f, StringComparer.Ordinal)
    .ToList();
var trees = files.Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), parse, f)).ToImmutableArray();
var lines = trees.Sum(t => t.GetText().Lines.Count);
var references = References(referenceDirectories);
Console.WriteLine($"{files.Count} files, {lines:N0} lines, {references.Length} references");

var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true, nullableContextOptions: NullableContextOptions.Enable);
Console.WriteLine(serial ? "serial: one analyzer thread" : "concurrent analysis");
var added = new List<double>();
var analyzerTimes = new List<double>();
for (var run = 0; run <= runs; run++)
{
    var (baseline, _, _) = await AnalyzeAsync(new BaselineAnalyzer(), $"Base{run}");
    var patina = new OwnershipAnalyzer();
    var (wall, telemetry, diagnostics) = await AnalyzeAsync(patina, $"Perf{run}", report: run == 0);

    var label = run == 0 ? "warm-up" : $"run {run}";
    Console.WriteLine(
        $"{label,-8} baseline {baseline,7:N0} ms   with Patina {wall,7:N0} ms   Patina {wall - baseline,7:N0} ms   " +
        $"analyzer {telemetry.ExecutionTime.TotalMilliseconds,7:N0} ms   {diagnostics} diagnostics");
    if (run == 0)
    {
        Console.WriteLine(
            $"         registered: {telemetry.OperationActionsCount} operation, {telemetry.OperationBlockActionsCount} operation block, " +
            $"{telemetry.SymbolActionsCount} symbol, {telemetry.SymbolStartActionsCount} symbol start, {telemetry.SyntaxNodeActionsCount} syntax node actions");
        continue;
    }

    added.Add(wall - baseline);
    analyzerTimes.Add(telemetry.ExecutionTime.TotalMilliseconds);
}

if (runs > 0)
{
    Console.WriteLine($"median   Patina {Median(added),7:N0} ms   analyzer {Median(analyzerTimes),7:N0} ms");
}

return 0;

async Task<(double Wall, AnalyzerTelemetryInfo Telemetry, int Diagnostics)> AnalyzeAsync(DiagnosticAnalyzer analyzer, string name, bool report = false)
{
    var compilation = CSharpCompilation.Create(name, trees, references, options);
    var withAnalyzers = compilation.WithAnalyzers(
        ImmutableArray.Create(analyzer),
        new CompilationWithAnalyzersOptions(new AnalyzerOptions(ImmutableArray<AdditionalText>.Empty), null, concurrentAnalysis: !serial, logAnalyzerExecutionTime: true));
    var watch = Stopwatch.StartNew();
    var diagnostics = await withAnalyzers.GetAnalyzerDiagnosticsAsync(CancellationToken.None);
    watch.Stop();
    var telemetry = await withAnalyzers.GetAnalyzerTelemetryInfoAsync(analyzer, CancellationToken.None);
    if (report)
    {
        // What Patina reports, by rule: the first run's diagnostics (every run reports the same).
        Console.WriteLine("         diagnostics: " + string.Join(", ", diagnostics.GroupBy(d => d.Id).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count()}")));
        foreach (var diagnostic in diagnostics.Where(d => listIds.Contains(d.Id)).OrderBy(d => d.Location.SourceTree?.FilePath).ThenBy(d => d.Location.SourceSpan.Start))
        {
            var position = diagnostic.Location.GetLineSpan();
            Console.WriteLine($"         {diagnostic.Id} {Path.GetFileName(position.Path)}({position.StartLinePosition.Line + 1}): {diagnostic.GetMessage()}");
        }
    }

    return (watch.Elapsed.TotalMilliseconds, telemetry, diagnostics.Length);
}

static double Median(List<double> values)
{
    var sorted = values.OrderBy(v => v).ToList();
    return sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;
}

static ImmutableArray<MetadataReference> References(List<string> directories)
{
    var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var path in ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty).Split(Path.PathSeparator))
    {
        if (path.Length > 0)
        {
            paths.Add(path);
        }
    }

    foreach (var path in Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll"))
    {
        paths.Add(path);
    }

    // A codebase's own build output (--references), for the library types it uses: read, never written.
    foreach (var directory in directories)
    {
        foreach (var path in Directory.EnumerateFiles(directory, "*.dll"))
        {
            paths.Add(path);
        }
    }

    // One assembly per name: the runtime's copy wins over a duplicate next to the program.
    return paths
        .GroupBy(p => Path.GetFileNameWithoutExtension(p), StringComparer.OrdinalIgnoreCase)
        .Select(g => (MetadataReference)MetadataReference.CreateFromFile(g.First()))
        .ToImmutableArray();
}

static string FindRepositoryRoot()
{
    // From where it is run, then from where it was built (an artifacts path may be outside the repository).
    foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
    {
        for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Patina.NET.slnx")))
            {
                return directory.FullName;
            }
        }
    }

    throw new InvalidOperationException("Run from inside the Patina.NET repository, or pass --path.");
}

/// <summary>Registers the kinds of actions Patina does and does nothing: what binding the code costs any analyzer.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
internal sealed class BaselineAnalyzer : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor Unused = new("BASE001", "Unused", "Unused", "Perf", DiagnosticSeverity.Hidden, isEnabledByDefault: true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(Unused);

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterOperationBlockAction(_ => { });
        context.RegisterOperationAction(_ => { }, OperationKind.Invocation, OperationKind.ObjectCreation, OperationKind.Return, OperationKind.Argument);
        context.RegisterSymbolAction(_ => { }, SymbolKind.Method, SymbolKind.NamedType);
    }
}
