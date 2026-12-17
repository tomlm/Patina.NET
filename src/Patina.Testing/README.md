# Patina.Testing

Test helpers for [Patina](https://github.com/tomlm/Patina.NET). For test projects only.

## What's in it

- **`AllocationAssert.None`:** checks at run time that code makes no GC heap allocations on its steady state, the
  run-time counterpart of `[NoGC]`. A warm-up runs first, unmeasured; then any bytes the measured code allocates on the
  calling thread fail the check with an `AllocationAssertException`. Works with any test framework.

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

## Documentation

- [Run-time checking and warm-up](https://github.com/tomlm/Patina.NET/blob/main/docs/NoGC.md#run-time-checking-and-warm-up): the overloads, `static` lambdas, and tiered compilation
- [NoGC](https://github.com/tomlm/Patina.NET/blob/main/docs/NoGC.md): compile-time allocation checking
