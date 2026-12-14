# Patina.Benchmarks

Raw `ArrayPool` idioms against Patina.Runtime, time and allocations.

```bash
dotnet run -c Release --project benchmarks/Patina.Benchmarks -- --filter "*"
```

Indicative numbers from a `--job short` run (.NET 10, x64, Windows); short runs are noisy, so read ratios, not nanoseconds.

| Benchmark | Raw idiom | Patina.Runtime | Allocated |
| --- | --- | --- | --- |
| Scratch, 64 bytes | stackalloc-or-rent 26–32 ns | `ValueBuffer` 22–28 ns | 0 / 0 |
| Scratch, 4096 bytes | stackalloc-or-rent 124 ns | `ValueBuffer` 158 ns (1.07× with `[SkipLocalsInit]`, see below) | 0 / 0 |
| Rental, 4 KB | rent/try/finally/return 128 ns | `OwnedBuffer` 130 ns | 0 / 0 (`new byte[]`: 941 ns, 4 KB) |
| Rental, 80 KB | 3.07 µs | `OwnedBuffer` 3.21 µs | 0 / 0 (`new byte[]`: 9.6 µs, 80 KB) |
| Collect 16 ints | hand-grown rental 37 ns | `PooledList` 57 ns | 0 / 0 (`List<int>`: 110 ns, 216 B) |
| Collect 1000 ints | 2.1 µs | `PooledList` 2.6 µs | 0 / 0 (`List<int>`: 3.2 µs, 8.4 KB) |

Notes:

- `ValueBuffer<T>` carries its 512-byte inline storage even when it rents. C# zeroes locals by default, so on the rented
  path the caller pays for zeroing those 512 bytes (about 30 ns here). With `[module: SkipLocalsInit]` in the calling
  assembly the 4096-byte case measured 108 ns against 101 ns for the raw idiom.
- `PooledList<T>.Add` keeps its count and array in fields, where the hand-grown loop keeps them in registers; it is
  still faster than `List<T>` and allocates nothing.
- `OwnedBuffer<T>.Rent` is the raw idiom with the bookkeeping moved into the type: the same cost. (These numbers were
  measured as `PooledBuffer<T>`, which `OwnedBuffer<T>` replaced in 1.5.0 with the same rent and return path.)
