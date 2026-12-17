[![NuGet](https://img.shields.io/nuget/v/Patina.Runtime.svg)](https://www.nuget.org/packages/Patina.Runtime)

![Logo](https://raw.githubusercontent.com/tomlm/Patina.NET/refs/heads/main/icon.png)

# Patina.Runtime

**Allocation without the GC churn.** Array pools, object pools and arenas that replace the rent/try/finally/return
idiom and the hand-rolled object pool. Every allocation is an owned value released with `Dispose`, so the
[Patina](https://github.com/tomlm/Patina.NET) ownership analyzer can check it at build time.

```shell
dotnet add package Patina.Runtime
dotnet add package Patina.NET        # the analyzer that checks them (recommended)
```

net8.0 and later. NativeAOT and trim compatible, no reflection, no allocations on the fast path.

```csharp
using var buffer = ArrayPool<byte>.Shared.New(4096);   // exactly 4096 elements, back to the pool on Dispose

using var arena = new Arena();
Span<int> scratch = arena.NewArray<int>(256);          // released with everything else by Reset() or Dispose()

using var message = ObjectPool<Message>.Shared.New(1, 64);  // a [Recyclable] class, built by its constructor
```

## What's in it

| Type | What it is |
| --- | --- |
| `ArrayPool<T>` extensions | `New`, `NewZeroed`, `TryNew`, `TryNewZeroed`, `WithLimit` and `RentedCount` on the BCL's `ArrayPool<T>`. |
| `RentedArray<T>` | The owned array `New` returns: exactly `Length` elements, `Span`, `Memory`, returned to its pool on `Dispose`. |
| `Arena` | Values and recycled objects that are all released at once by `Reset()` or `Dispose()`. |
| `ObjectPool<T>` | Reused objects of a `[Recyclable]` class; disposing an object returns it. |
| `[Recyclable]`, `IRecyclable<T>` | Marks a class whose recycled objects are built by its real constructor. |
| `IArena` | For code generic over `Arena` and Patina.Runtime.Native's `NativeArena`. |
| `DebugGuards` | Debug-build poisoning and double-return checks. |

Its native-memory counterpart is [Patina.Runtime.Native](https://www.nuget.org/packages/Patina.Runtime.Native).

## Documentation

- [Patina.Runtime](https://github.com/tomlm/Patina.NET/blob/main/docs/Runtime.md): the allocators, `RentedArray<T>`, debug guards
- [Pooled memory](https://github.com/tomlm/Patina.NET/blob/main/docs/PooledMemory.md): lifetimes, the pitfalls of pooled arrays, and what Patina checks
- [Recycled objects](https://github.com/tomlm/Patina.NET/blob/main/docs/Recyclable.md): `[Recyclable]` and `[ArenaObject]`
- [Patina.NET](https://github.com/tomlm/Patina.NET): the analyzer and full documentation
