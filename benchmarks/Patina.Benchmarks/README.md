# Patina.Benchmarks

Raw `ArrayPool` idioms against Patina.Runtime, time and allocations.

```bash
dotnet run -c Release --project benchmarks/Patina.Benchmarks -- --filter "*"
```

Indicative numbers from a `--job short` run (.NET 10, x64, Windows); short runs are noisy, so read ratios, not nanoseconds.

| Benchmark | Raw idiom | Patina.Runtime | Allocated |
| --- | --- | --- | --- |
| Rental, 4 KB | rent/try/finally/return 128 ns | `RentedArray` 130 ns | 0 / 0 (`new byte[]`: 941 ns, 4 KB) |
| Rental, 80 KB | 3.07 µs | `RentedArray` 3.21 µs | 0 / 0 (`new byte[]`: 9.6 µs, 80 KB) |

Notes:

- `ArrayPool<T>.New` is the raw idiom with the bookkeeping moved into `RentedArray<T>`: the same cost. Like `Rent`, it
  doesn't clear plain data. `NewZeroed` clears the elements first, which costs what a `Span.Clear` of them costs: measured
  at about 120 ns for 4 KB and 4.1 µs for 80 KB, against 83 ns and 2.3-2.5 µs without (a later run, .NET 10, i7-1360P).
  (The table's numbers were measured under an earlier name, with the same rent and return path.)
