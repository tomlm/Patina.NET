# Building from source

```shell
dotnet build Patina.NET.slnx
dotnet test Patina.NET.slnx
dotnet pack Patina.NET.slnx -c Release           # -> artifacts/packages: Patina.NET, Patina.Annotations, Patina.Runtime

# Prove the packed packages work end to end:
dotnet build samples/Patina.Samples -p:PatinaFromPackage=true

# Strict mode end to end: the sample must still build with no errors (the analyzer test harness doesn't apply
# configured severities to the flow-analysis rules, so PatinaStrict is checked with a real build):
dotnet build samples/Patina.Samples -p:PatinaFromPackage=true -p:PatinaStrict=true

# The sample under NativeAOT (no trim or AOT warnings allowed):
dotnet publish samples/Patina.Samples -c Release -r linux-x64 -p:PatinaAot=true

# Benchmarks: raw ArrayPool idioms against Patina.Runtime
dotnet run -c Release --project benchmarks/Patina.Benchmarks -- --filter "*"
```

```text
src/
  Patina.Annotations/     netstandard2.0: attributes and the Own helper (the Patina.Annotations package)
  Patina.Analyzers/       ownership model, manifest, dataflow, rules
    Manifest/bcl.patina.txt
  Patina.Generators/      incremental generator for Dispose/DisposeAsync
  Patina.CodeFixes/       IDE code fixes (separate: they need Roslyn Workspaces)
  Patina.Package/         packs analyzers, generator, and code fixes into Patina.NET.nupkg
  Patina.Runtime/         net8.0: buffers, pools, arenas and owned arrays (the Patina.Runtime package)
  Patina.Runtime.Native/  net8.0: NativeArrayPool<T>, NativeArena, NativeHeap, INativeAllocator (the Patina.Runtime.Native package)
  Patina.Cli/             the 'patina' command line (patina manifest), not packaged yet
tests/
  Patina.Analyzers.Tests/     rule tests (markup-based), model and manifest tests
  Patina.Corpus.Tests/        false-positive corpus: must stay at zero diagnostics
  Patina.Generators.Tests/    Verify snapshots, compile-and-run, diagnostics
  Patina.CodeFixes.Tests/     before/after for every fix, including Fix All
  Patina.Runtime.Tests/       inline and pooled paths, growth, clear-on-return, pools, arenas, debug guards
  Patina.Runtime.Native.Tests/  native pools, arenas and heap, and the analyzer over every allocator
  Patina.Cli.Tests/           manifest drafting from IL
benchmarks/
  Patina.Benchmarks/          BenchmarkDotNet: raw ArrayPool idioms vs Patina.Runtime
samples/
  Patina.Samples/             real-world-shaped code; builds with zero warnings
docs/
  history/original-design.md  the original implementation plan, kept for history
  Analysis.md, Annotations.md, GeneratedDispose.md, Manifest.md
  rules/                      one page per diagnostic
```
