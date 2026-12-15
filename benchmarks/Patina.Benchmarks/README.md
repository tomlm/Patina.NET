# Patina.Benchmarks

Raw `ArrayPool` idioms against Patina.Runtime, time and allocations.

```bash
dotnet run -c Release --project benchmarks/Patina.Benchmarks -- --filter "*"
```

Indicative numbers from a `--job short` run (.NET 10, x64, Windows); short runs are noisy, so read ratios, not nanoseconds.

| Benchmark | Raw idiom | Patina.Runtime | Allocated |
| --- | --- | --- | --- |
| Scratch, 64 bytes | stackalloc-or-rent 26–32 ns | `TempArray` 22–28 ns | 0 / 0 |
| Scratch, 4096 bytes | stackalloc-or-rent 124 ns | `TempArray` 158 ns (1.07× with `[SkipLocalsInit]`, see below) | 0 / 0 |
| Rental, 4 KB | rent/try/finally/return 128 ns | `RentedArray` 130 ns | 0 / 0 (`new byte[]`: 941 ns, 4 KB) |
| Rental, 80 KB | 3.07 µs | `RentedArray` 3.21 µs | 0 / 0 (`new byte[]`: 9.6 µs, 80 KB) |

Notes:

- `TempArray<T>` carries its 512-byte inline storage even when it rents. C# zeroes locals by default, so on the rented
  path the caller pays for zeroing those 512 bytes (about 30 ns here). With `[module: SkipLocalsInit]` in the calling
  assembly the 4096-byte case measured 108 ns against 101 ns for the raw idiom.
- `ArrayPool<T>.New` is the raw idiom with the bookkeeping moved into `RentedArray<T>`: the same cost. (These numbers
  were measured under an earlier name, with the same rent and return path.)
- `TempArray<T>` is created with its constructor, not an `ArrayPool<T>` extension: returning the ref struct from a method
  copies its inline storage, and an extension measured 3-4× the constructor (16 elements: 13 ns against 47-58 ns;
  256: 12-19 ns against 35-58 ns), with or without `[SkipLocalsInit]`.
