[![NuGet](https://img.shields.io/nuget/v/Patina.Runtime.Native.svg)](https://www.nuget.org/packages/Patina.Runtime.Native)

![Logo](https://raw.githubusercontent.com/tomlm/Patina.NET/refs/heads/main/icon.png)

# Patina.Runtime.Native

**Native memory, checked at compile time.** Pools, arenas and a heap over `NativeMemory`, behind the same allocator
interfaces as [Patina.Runtime](https://www.nuget.org/packages/Patina.Runtime), and checked by the
[Patina](https://github.com/tomlm/Patina.NET) ownership analyzer. Nothing they do touches the GC heap.

```shell
dotnet add package Patina.Runtime.Native
dotnet add package Patina.NET        # the analyzer that checks them (recommended)
```

net8.0 and later. NativeAOT and trim compatible, no reflection. Depends on Patina.Runtime.

## When to use it

Patina.Runtime's managed types are the default (`PooledArray<T>` over .NET's `ArrayPool<T>`, and `Arena`): they never
leak memory the GC can't see, and their arrays work with any `Memory<T>` API. Reach for the native types when the code must make no GC allocations at all,
when it needs memory that never moves (pointers, alignment stricter than 8 bytes, interop), or when a large working
set should stay out of the GC's view.

## Types

| Type                     | What it is                                                   |
| ------------------------ | ------------------------------------------------------------ |
| `NativeArrayPool<T>`    | A fixed number of fixed-length slots of an unmanaged `T` in one native block, shaped like a limited `ArrayPool<T>`: `pool.Rent(n)` lends a slot's first `n` elements as a `NativeArray<T>` and throws when every slot is out; `pool.TryRent(n, out var array)` returns false instead. Disposing the array returns the slot, and a copy returning a slot twice always throws. Implements `INativeAllocator`. |
| `NativeArray<T>`        | An array in a slot of a `NativeArrayPool<T>`: `Length`, `Span`, `Value`, a `ref` indexer. Owned: dispose it exactly once; it must not outlive its pool. |
| `NativeArena`            | A bump arena over native chunks that double as it grows: `New<T>()`, `NewArray<T>(n)`, freed all at once by `Reset()`, `Trim()` or `Dispose()`. Implements `IArena` and `INativeAllocator`. |
| `NativeHeap`             | The C runtime's aligned `malloc`/`free`, as a stateless `INativeAllocator`: each block freed on its own. |
| `INativeAllocator`       | The low-level layer under all three: `Allocate(size, alignment)` and `Free(block)` on raw, zeroed blocks. |
| `NativeAllocator`        | Typed allocation over any `INativeAllocator` (`NativeAllocator.New<T, TAlloc>(ref alloc)`, `NativeAllocator.Free`) and over any `IArena` (`NewObject<T, TArena>`). |
| `NativeMemoryManager<T>` | Lends a native block or a `NativeArray<T>` to `Memory<T>`-based APIs (`Stream.ReadAsync`, sockets, pipelines). Create it once and retarget it. |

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
outlives its pool (PAT025), and arena memory used after `Reset()` (PAT002) or escaping the arena (PAT021).

```csharp
using var pool = new NativeArrayPool<int>(capacity: 4, slotLength: 16);
using var slot = pool.Rent();
slot.Span.Fill(2);

var copy = slot;                              // PAT010: both copies would return the same slot
```

## Debug guards

Patina.Runtime's one switch, `Patina.Runtime.DebugGuards` (MSBuild `PatinaRuntimeDebugGuards`, on in Debug builds),
covers the native allocators too: freed slots and reset arena chunks are filled with `0xDD`, and disposing a
`NativeArrayPool<T>` with slots still out throws.

Full documentation: [github.com/tomlm/Patina.NET](https://github.com/tomlm/Patina.NET).
