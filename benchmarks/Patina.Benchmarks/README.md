# Patina.Benchmarks

Raw `ArrayPool` idioms against Patina.Runtime, time and allocations.

```bash
dotnet run -c Release --project benchmarks/Patina.Benchmarks -- --filter "*"
```

BenchmarkDotNet's default job on .NET 10.0.16, x64, Windows 11, a 13th Gen Intel Core i7-1360P laptop (16 logical
cores). Ratios are against rent/try/finally/return; on a laptop the nanoseconds move between runs, the ratios much less.

| Rental of `n` bytes | 4 KB | Ratio | 80 KB | Ratio | Allocated |
| --- | ---: | ---: | ---: | ---: | --- |
| `ArrayPool<byte>.Shared.Rent` / try / finally / `Return` | 76 ns | 1.00 | 2.16 µs | 1.00 | none |
| `using var a = ArrayPool<byte>.Shared.New(n)` (`RentedArray`) | 79 ns | 1.04 | 2.23 µs | 1.04 | none |
| `using var a = ArrayPool<byte>.Shared.NewZeroed(n)` | 110 ns | 1.45 | 3.94 µs | 1.84 | none |
| `new byte[n]` | 282 ns | 3.71 | 6.08 µs | 2.83 | 4 KB / 80 KB per call |

Notes:

- `ArrayPool<T>.New` is the raw idiom with the bookkeeping moved into `RentedArray<T>`: the same cost, within the noise.
  Like `Rent`, it doesn't clear plain data.
- `NewZeroed` clears the elements first, and the difference is what clearing them costs. Use it when the code reads
  before it writes, or needs zeros.
- Every benchmark fills the array once, so `new byte[n]` pays for the GC allocation and its zeroing on top of the fill.
- BenchmarkDotNet flagged the 80 KB raw idiom's timings as bimodal; its ratio column is the steadier number.
