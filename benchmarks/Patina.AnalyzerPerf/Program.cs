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
//
// --parts breaks Patina's time down by part (each kind of callback, control-flow graphs, the inference solves and the
// binding they do), exclusive of the parts nested inside, averaged over the measured runs. Best with --serial, where a
// part's time is its work rather than its waiting.

var runs = 5;
var serial = false;
var parts = false;
var paths = new List<string>();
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
        case "--parts":
            parts = true;
            break;
        case "--path" when i + 1 < args.Length:
            paths.Add(Path.GetFullPath(args[++i]));
            break;
        default:
            Console.Error.WriteLine($"Unknown argument '{args[i]}'. Usage: [--runs N] [--serial] [--parts] [--path <dir>]...");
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
var references = References();
Console.WriteLine($"{files.Count} files, {lines:N0} lines, {references.Length} references");

var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true, nullableContextOptions: NullableContextOptions.Enable);
Console.WriteLine(serial ? "serial: one analyzer thread" : "concurrent analysis");
var added = new List<double>();
var partTotals = new Dictionary<string, (double Milliseconds, long Calls)>();
CallbackTiming.Enabled = parts;
var analyzerTimes = new List<double>();
for (var run = 0; run <= runs; run++)
{
    var (baseline, _, _) = await AnalyzeAsync(new BaselineAnalyzer(), $"Base{run}");
    var patina = new OwnershipAnalyzer();
    CallbackTiming.TakeTotals();
    var (wall, telemetry, diagnostics) = await AnalyzeAsync(patina, $"Perf{run}");
    foreach (var (name, milliseconds, calls) in CallbackTiming.TakeTotals())
    {
        if (run > 0)
        {
            partTotals[name] = partTotals.TryGetValue(name, out var sum) ? (sum.Milliseconds + milliseconds, sum.Calls + calls) : (milliseconds, calls);
        }
    }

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

if (parts && runs > 0)
{
    var total = partTotals.Values.Sum(p => p.Milliseconds) / runs;
    Console.WriteLine();
    Console.WriteLine($"{"part (exclusive, per run)",-58} {"ms",8} {"share",6} {"calls",9}");
    foreach (var (name, (milliseconds, calls)) in partTotals.OrderByDescending(p => p.Value.Milliseconds))
    {
        Console.WriteLine($"{name,-58} {milliseconds / runs,8:N1} {milliseconds / runs / total,6:P0} {calls / runs,9:N0}");
    }

    Console.WriteLine($"{"total",-58} {total,8:N1}");
}

return 0;

async Task<(double Wall, AnalyzerTelemetryInfo Telemetry, int Diagnostics)> AnalyzeAsync(DiagnosticAnalyzer analyzer, string name)
{
    var compilation = CSharpCompilation.Create(name, trees, references, options);
    var withAnalyzers = compilation.WithAnalyzers(
        ImmutableArray.Create(analyzer),
        new CompilationWithAnalyzersOptions(new AnalyzerOptions(ImmutableArray<AdditionalText>.Empty), null, concurrentAnalysis: !serial, logAnalyzerExecutionTime: true));
    var watch = Stopwatch.StartNew();
    var diagnostics = await withAnalyzers.GetAnalyzerDiagnosticsAsync(CancellationToken.None);
    watch.Stop();
    var telemetry = await withAnalyzers.GetAnalyzerTelemetryInfoAsync(analyzer, CancellationToken.None);
    return (watch.Elapsed.TotalMilliseconds, telemetry, diagnostics.Length);
}

static double Median(List<double> values)
{
    var sorted = values.OrderBy(v => v).ToList();
    return sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;
}

static ImmutableArray<MetadataReference> References()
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
