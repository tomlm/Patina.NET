[![NuGet](https://img.shields.io/nuget/v/Patina.Runtime.Native.svg)](https://www.nuget.org/packages/Patina.Runtime.Native)

![Logo](https://raw.githubusercontent.com/tomlm/Patina.NET/refs/heads/main/icon.png)

# Patina.Runtime.Native

**Native memory, checked at compile time.** Each native type is its managed partner from
[Patina.Runtime](https://www.nuget.org/packages/Patina.Runtime) with `Native` in front, with the same methods, checked
by the [Patina](https://github.com/tomlm/Patina.NET) ownership analyzer. Nothing they do touches the GC heap.

| Managed | Native | Methods on both |
| --- | --- | --- |
| `ArrayPool<T>` (with Patina.Runtime's extensions) | `NativeArrayPool<T>` | `New(n)`, `NewZeroed(n)`, `TryNew(n, out a)`, `TryNewZeroed(n, out a)`, `WithLimit(n)`, `RentedCount()` |
| `ObjectPool<T>` | `NativeObjectPool<T>` | `New(args)`, `.Shared`, returned on `Dispose` |
| `Arena` | `NativeArena` | `New<T>(args)`, `NewArray<T>(n)`, `Reset()`, `Dispose()` |

Native keeps its own rules: unmanaged types only, links between objects are pointers or `[NativeObject]` handles, and
nothing is disposed on reset.

```shell
dotnet add package Patina.Runtime.Native
dotnet add package Patina.NET        # the analyzer that checks them (recommended)
```

net8.0 and later. NativeAOT and trim compatible, no reflection. Depends on Patina.Runtime.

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

## Native objects: `[NativeObject]`

A struct in a `NativeArena`, used like a class. Mark a `partial struct` `[NativeObject]` and Patina's generator (in the
[Patina.NET](https://www.nuget.org/packages/Patina.NET) package) writes `<Name>Ref`, a handle holding one pointer whose
members forward to the object's, plus `arena.New<Name>(...)` factories that run the constructor in place:

```csharp
[NativeObject]
public partial struct TreeNode
{
    public TreeNodeRef Left, Right;
    public TreeNode(TreeNodeRef left, TreeNodeRef right) { Left = left; Right = right; }
    public int Check() => 1 + (Left.IsNull ? 0 : Left.Check() + Right.Check());
}

using var arena = new NativeArena();
TreeNodeRef node = arena.New<TreeNode>(left, right);   // in native memory, constructor run in place
int n = node.Left.Check();                              // no pointers, no unsafe at the call site
```

Handles live in their arena's region: Patina reports one that escapes it (PAT032) or is used after `Reset()` (PAT035),
and Debug builds check every access at run time. **[More →](https://github.com/tomlm/Patina.NET/blob/main/docs/NativeObjects.md)**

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
allocator here is allocation-free for [`[NoGC]`](https://github.com/tomlm/Patina.NET/blob/main/docs/NoGC.md) code, and a
`[NativeObject]` factory is as allocation-free as the constructor it runs.

```csharp
using var pool = new NativeArrayPool<int>(capacity: 4, slotLength: 16);
using var slot = pool.New();
slot.Span.Fill(2);

var copy = slot;                              // PAT010: both copies would return the same slot
```

## Debug guards

Patina.Runtime's one switch, `Patina.Runtime.DebugGuards` (MSBuild `PatinaRuntimeDebugGuards`, on in Debug builds),
covers the native allocators too: freed slots and reset arena chunks are filled with `0xDD`, and disposing a
`NativeArrayPool<T>` with slots still out throws.

Full documentation: [github.com/tomlm/Patina.NET](https://github.com/tomlm/Patina.NET).
