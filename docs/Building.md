# Building from source

```shell
dotnet build Patina.NET.slnx
dotnet test Patina.NET.slnx
dotnet pack Patina.NET.slnx -c Release           # -> artifacts/packages: Patina.NET, Patina.Runtime,
                                                 #    Patina.Runtime.Native, Patina.Testing, and (4.0 only, its final
                                                 #    release) Patina.Annotations

# The runtime ships for net8.0; its tests run there too (CI does both):
dotnet test tests/Patina.Runtime.Tests -p:PatinaTestFramework=net8.0
dotnet test tests/Patina.Runtime.Native.Tests -p:PatinaTestFramework=net8.0

# Prove the packed packages work end to end. A repack keeps the version, and NuGet's cache keeps the first package
# of a version it saw: point NUGET_PACKAGES at an empty folder (or clear ~/.nuget/packages/patina.*) to test this one.
dotnet build samples/Patina.Samples -p:PatinaFromPackage=true

# Strict mode end to end: the sample must still build with no errors (the analyzer test harness doesn't apply
# configured severities to the flow-analysis rules, so PatinaStrict is checked with a real build):
dotnet build samples/Patina.Samples -p:PatinaFromPackage=true -p:PatinaStrict=true

# The sample under NativeAOT (no trim or AOT warnings allowed):
dotnet publish samples/Patina.Samples -c Release -r linux-x64 -p:PatinaAot=true

# Benchmarks: raw ArrayPool idioms against Patina.Runtime
dotnet run -c Release --project benchmarks/Patina.Benchmarks -- --filter "*"

# The analyzer's own cost over a codebase (this repository by default; --path for another, --serial for one thread)
dotnet run -c Release --project benchmarks/Patina.AnalyzerPerf -- --runs 5
```

```text
src/
  Patina.Annotations/     the attributes and the Own helper: Patina.Generators embeds these sources and generates
                          internal copies (AnnotationsGenerator); the tests use the compiled copy. Packed for 4.0
                          only, as the retired package's final release (warns PATINA001); not packed after that
  Patina.Analyzers/       ownership model, manifest, dataflow, rules
    Manifest/bcl.patina.txt
  Patina.Generators/      incremental generators: Dispose/DisposeAsync, recycled-object factories, [NativeObject] handles
  Patina.CodeFixes/       IDE code fixes (separate: they need Roslyn Workspaces)
  Patina.Package/         packs analyzers, generator, and code fixes into Patina.NET.nupkg
  Patina.Runtime/         net8.0: ArrayPool<T> extensions and RentedArray<T>, ObjectPool<T>, Arena (the Patina.Runtime package)
  Patina.Runtime.Native/  net8.0: NativeArrayPool<T>, NativeArena, NativeHeap, INativeAllocator (the Patina.Runtime.Native package)
  Patina.Testing/         net8.0: AllocationAssert, the run-time check behind [NoGC] (the Patina.Testing package)
  Patina.Cli/             the 'patina' command line (patina manifest), not packaged yet
tests/
  Patina.Analyzers.Tests/     rule tests (markup-based), model and manifest tests
  Patina.Corpus.Tests/        false-positive corpus: must stay at zero diagnostics
  Patina.Generators.Tests/    Verify snapshots, compile-and-run, diagnostics
  Patina.CodeFixes.Tests/     before/after for every fix, including Fix All
  Patina.Runtime.Tests/       rented arrays, limits, clear-on-return, object pools, arenas, debug guards
  Patina.Runtime.Native.Tests/  native pools, arenas and heap, and the analyzer over every allocator
  Patina.Testing.Tests/       AllocationAssert, and the [NoGC] WordStats sample measured at run time
  Patina.Cli.Tests/           manifest drafting from IL
benchmarks/
  Patina.Benchmarks/          BenchmarkDotNet: raw ArrayPool idioms vs Patina.Runtime
  Patina.AnalyzerPerf/        the analyzer's time and action counts over a codebase, against a do-nothing baseline
  BinaryTrees.CSharpNative/   binary-trees over [NativeObject] and NativeArena
samples/
  Patina.Samples/             real-world-shaped code; builds with zero warnings
docs/
  history/original-design.md  the original implementation plan, kept for history
  Analysis.md, Annotations.md, OwnHelper.md, GeneratedDispose.md, Manifest.md, NoGC.md, Recyclable.md, NativeObjects.md,
  Runtime.md, PooledMemory.md, NativeMemory.md
  coverage.md                 which of the mistakes Rust's compiler prevents Patina catches
  rules/                      one page per diagnostic
```
