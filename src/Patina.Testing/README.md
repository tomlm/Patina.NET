# Patina.Testing

Test helpers for [Patina](https://github.com/tomlm/Patina.NET). For test projects only.

`[NoGC]` makes the analyzer prove at build time that code makes no GC heap allocations. `AllocationAssert.None` checks
the same thing at run time, on the steady state:

```csharp
[Fact]
public void Counting_Words_Allocates_Nothing()
{
    var text = "the quick brown fox"u8.ToArray();
    var log = new StatsLog(capacity: 128);
    void CountOnce()
    {
        log.Clear();
        WordStats.Count(text, log);
    }

    AllocationAssert.None(warmUp: CountOnce, measured: CountOnce);
}
```

`warmUp` runs first, unmeasured: the first run compiles code, loads types, and lets pools grow to their working size
(the first `ArrayPool<T>.Shared` return on a thread allocates, for one). Then `measured` runs, and any bytes it
allocates on the calling thread fail the check with an `AllocationAssertException` that says how many. It works with any
test framework.

Two overloads help with the rest. `warmUpRuns` runs the warm-up more than once, for code that reaches its steady state
gradually (a cache filling over several calls). Passing the code's input as state lets both delegates be `static`
lambdas, which allocate no closure: `AllocationAssert.None(values, static v => Sum(v), static v => Sum(v))`. A box only
the optimizing JIT removes can still show after a few runs, because tiered compilation recompiles in the background: run
such a test with `DOTNET_TieredCompilation=0`.

See [docs/NoGC.md](https://github.com/tomlm/Patina.NET/blob/main/docs/NoGC.md).
