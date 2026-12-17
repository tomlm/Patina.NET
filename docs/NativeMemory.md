# Patina.Runtime.Native

Native memory, checked at compile time. Each native type is its managed partner from [Patina.Runtime](Runtime.md) with
`Native` in front, with the same methods, checked by the Patina ownership analyzer. Nothing they do touches the GC
heap.

| Managed | Native | Methods on both |
| --- | --- | --- |
| `ArrayPool<T>` (with Patina.Runtime's extensions) | `NativeArrayPool<T>` | `New(n)`, `NewZeroed(n)`, `TryNew(n, out a)`, `TryNewZeroed(n, out a)`, `WithLimit(n)`, `RentedCount()` |
| `ObjectPool<T>` | `NativeObjectPool<T>` | `New(args)`, `.Shared`, returned on `Dispose` |
| `Arena` | `NativeArena` | `New<T>(args)`, `NewArray<T>(n)`, `Reset()`, `Dispose()` |

Native keeps its own rules: unmanaged types only, links between objects are pointers or `[NativeObject]` handles, and
nothing is disposed on reset.

## When to use it

Patina.Runtime's managed types are the default: they never leak memory the GC can't see, and their arrays work with any
`Memory<T>` API. Reach for the native types when the code must make no GC allocations at all, when it needs memory that
never moves (pointers, alignment stricter than 8 bytes, interop), or when a large working set should stay out of the
GC's view.

## Types

| Type | What it is |
| --- | --- |
| `NativeArrayPool<T>` | A fixed number of fixed-length slots of an unmanaged `T` in one native block: `pool.New(n)` lends a slot's first `n` elements as a `NativeArray<T>`, not cleared (`pool.NewZeroed(n)` clears them), and throws at the limit (its capacity, or less with `WithLimit(n)`); `pool.TryNew(n, out var array)` returns false instead. Disposing the array returns the slot, and a copy returning a slot twice always throws. |
| `NativeArray<T>` | An array in a slot of a `NativeArrayPool<T>`: `Length`, `IsEmpty`, `Span`, `AsSpan(...)`, `Slice` and ranges (`a[1..^1]`), `foreach` by reference, `Value`, a `ref` indexer, as `RentedArray<T>` has. Owned: dispose it exactly once; it must not outlive its pool. |
| `NativeObjectPool<T>` | A pool of `[NativeObject]` structs that declare `IDisposable`, one per slot: `pool.New(args)` (generated per constructor) runs the constructor in place and returns the object's handle, which owns its slot; disposing the handle returns it. `NativeObjectPool<T>.Shared` is a thread-safe pool per type. |
| `NativeArena` | A bump arena over native chunks that double as it grows: `New<T>()`, `NewArray<T>(n)`, `arena.New<Node>(args)` for a `[NativeObject]` struct, freed all at once by `Reset()`, `Trim()` or `Dispose()`. |
| `NativeMemoryManager<T>` | Lends a native block or a `NativeArray<T>` to `Memory<T>`-based APIs (`Stream.ReadAsync`, sockets, pipelines). Create it once and retarget it. |

**Low level.** `NativeHeap` (the C runtime's aligned `malloc`/`free`, each block freed on its own), the
`INativeAllocator` interface the heap, the arena and the array pool all implement (`Allocate(size, alignment)` and
`Free(block)` on raw, zeroed blocks), and `NativeAllocator` (typed allocation over any of them:
`NativeAllocator.New<T, TAlloc>(ref alloc)`, `NativeAllocator.Free`). See [The allocator layers](#the-allocator-layers).

Structs in a `NativeArena` or `NativeObjectPool<T>` that are used like classes are `[NativeObject]` structs, with
generated handles and factories: see [Native objects](NativeObjects.md).

## The allocator layers

`INativeAllocator` is the low-level layer: raw blocks at any power-of-two alignment, one shape for a heap (frees each
block), a pool (frees a slot) and an arena (frees nothing until it resets). Use it through a constrained generic and
pass the allocator by `ref`, so the JIT specializes the code per allocator, with no boxing and no interface dispatch:

```csharp
static unsafe long Churn<TAlloc>(ref TAlloc allocator) where TAlloc : INativeAllocator
{
    long* value = NativeAllocator.New<long, TAlloc>(ref allocator);
    *value = 5;
    var result = *value;
    NativeAllocator.Free(ref allocator, value);
    return result;
}
```

Above it, `NativeArena` implements Patina.Runtime's `IArena`, so code written against it runs on either backing, managed
or native:

```csharp
static int Sum<TArena>(ref TArena arena, int n) where TArena : struct, IArena
{
    var values = arena.NewArray<int>(n);
    values.Fill(1);
    var sum = 0;
    foreach (var v in values) sum += v;
    return sum;
}

using var managed = new Arena();
using var native = new NativeArena();
Sum(ref managed, 8);
Sum(ref native, 8);
```

## What Patina checks

These are ordinary owned types, checked by the same rules as any disposable: a pool, arena or array that isn't
released (PAT001), used after it was released (PAT002), released twice (PAT004), copied (PAT010), an array that
outlives its pool (PAT025), and arena memory used after `Reset()` (PAT002) or escaping the arena (PAT021). Every
allocator here is allocation-free for [`[NoGC]`](NoGC.md) code, and a `[NativeObject]` factory is as allocation-free as
the constructor it runs. See also [Native memory in the analysis](Analysis.md#native-memory).

```csharp
using var pool = new NativeArrayPool<int>(capacity: 4, slotLength: 16);
using var slot = pool.New();
slot.Span.Fill(2);

var copy = slot;                              // PAT010: both copies would return the same slot
```

## Debug guards

Patina.Runtime's one switch, `Patina.Runtime.DebugGuards` (MSBuild `PatinaRuntimeDebugGuards`, on in Debug builds),
covers the native allocators too: freed slots and reset arena chunks are filled with `0xDD`, and disposing a
`NativeArrayPool<T>` with slots still out throws. See [Patina.Runtime's debug guards](Runtime.md#debug-guards).
