# Patina.Runtime

Array pools, object pools and arenas whose allocations are owned values, released with `Dispose`, so the Patina
analyzer checks them like any other owned value. For how the analyzer checks them, and the bugs they replace, see
[Pooled memory](PooledMemory.md). Native-memory counterparts are in Patina.Runtime.Native
([Native objects](NativeObjects.md)).

| Allocate from | What you get |
| --- | --- |
| [`ArrayPool<T>`](#arraypoolt) | The BCL's array pool (`Shared`, or one from `ArrayPool<T>.Create`), through extension methods: `using var a = ArrayPool<byte>.Shared.New(4096);` returns a `RentedArray<T>` of exactly 4096 elements that goes back to the pool on `Dispose`. |
| [`Arena`](#arena) | Values (`New<T>()`, `NewArray<T>(n)`) bump-allocated in pooled chunks, and recycled objects of any number of classes (`arena.New<Node>(args)`), all released at once by `Reset()` or `Dispose()`. |
| [`ObjectPool<T>`](#objectpoolt) | Reused objects of a `[Recyclable]` class: `pool.New(args)` runs the class's constructor on a reused object, and disposing the object returns it. `ObjectPool<T>.Shared` is a thread-safe pool per class, built like `ArrayPool<T>.Shared`. |

A method that allocates is named `New` (`TryNew` for the try-pattern).

## `ArrayPool<T>`

Arrays come from .NET's own `ArrayPool<T>`, through extension methods:

| Extension | What it does |
| --- | --- |
| `pool.New(n, clearOnReturn)` | A `RentedArray<T>` of `n` elements from `pool`, returned to it on `Dispose`. Like `pool.Rent(n)`, plain data isn't cleared: write before you read. |
| `pool.NewZeroed(n, clearOnReturn)` | The same, with every element cleared to `default` first (as `NativeMemory.AllocZeroed` is to `Alloc`): it costs a clear of `n` elements. |
| `pool.TryNew(n, out var a)`, `pool.TryNewZeroed(n, out var a)` | The same, or false when `pool` is at its limit. |
| `pool.WithLimit(n)` | Wraps any pool so that at most `n` arrays are out at once: `New` (and `Rent`) throw at the limit, `TryNew` returns false. Thread-safe. |
| `pool.RentedCount()` | How many arrays a pool from `WithLimit` has out. |

`RentedArray<T>`, the array `New` returns, has exactly `Length` elements (not the rented array's larger size) and reads
like an array: a `ref` indexer, `Span`, `AsSpan`, `Slice`, ranges, `foreach`. It has `Memory`, `Segment` and
implements `IMemoryOwner<T>`, so it works across `await` and with `Memory`-based APIs.

`clearOnReturn: true` clears elements before they go back to the pool (for secrets). Elements with references are
always cleared, when rented and when returned, so a rental never sees another user's objects and the pool doesn't keep
them alive. When `T` is disposable the array owns its elements: they are cleared when rented, `Dispose` disposes each
one, in order, before giving the memory back, and they are lent only as a `Span` (`Memory` and `Segment` throw).

```csharp
// Before: rent, return in finally
char[] chars = ArrayPool<char>.Shared.Rent(utf8.Length);
try
{
    int written = Encoding.UTF8.GetChars(utf8, chars);
    return new string(chars, 0, written);
}
finally
{
    ArrayPool<char>.Shared.Return(chars);
}
```

```csharp
// After
using var chars = ArrayPool<char>.Shared.New(utf8.Length);
int written = Encoding.UTF8.GetChars(utf8, chars.Span);
return new string(chars.Span[..written]);
```

## `Arena`

For values and objects that die together (a request, a frame, a parse, a tree). Values are bump-allocated in byte
chunks rented from `ArrayPool<byte>.Shared`; objects are recycled instances, one list per class, so a mixed object
graph lives in one arena. After warm-up an allocate-and-reset cycle makes no GC allocations.

```csharp
using var arena = new Arena();                  // or new Arena(chunkSize); the default is 64 KiB
ref Point p = ref arena.New<Point>();           // unmanaged values, zeroed
Span<int> scratch = arena.NewArray<int>(256);
var node = arena.New<Node>(1);                  // a [Recyclable] class, built by its constructor
arena.Reset();                                  // everything above is released; the first chunk is kept
```

- `New<T>()` and `NewArray<T>(n)` serve `unmanaged` values, as `ref`s and `Span`s, never raw pointers (the GC may move
  the chunks). Values up to 8-byte alignment are naturally aligned; for stricter alignment use Patina.Runtime.Native's
  `NativeArena`.
- `NewObject<T>()` hands out an object as its last user left it. For a `[Recyclable]` class use the generated
  `arena.New<T>(args)` instead, which runs the constructor.
- `Allocated`, `Reserved` and `ChunkSize` report its size. Not thread-safe. There is no `Arena.Shared`: an arena that
  never drops never frees anything.
- Code generic over the backing takes an arena as `void M<TArena>(ref TArena arena) where TArena : struct, IArena`
  (`NativeArena` implements it too), specialized per arena type, with no boxing.
- In Debug builds, an arena object used after its arena was reset throws `StaleArenaObjectException`.

## `ObjectPool<T>`

Like Microsoft.Extensions.ObjectPool's `ObjectPool<T>`, but there is no `Get` and no `Return(obj)`: an object comes out
through `New(args)`, which runs its constructor, and goes back through its own `Dispose`, which can run once.

```csharp
using var m = ObjectPool<Message>.Shared.New(1, 64);    // thread-safe, one per class

using var pool = new ObjectPool<Message>(capacity: 16); // single-threaded, and itself owned
using var n = pool.New(2, 128);
```

- `Shared` keeps a few objects per thread in front of a bounded store behind a lock, so an object may be disposed on a
  different thread from the one that took it. Disposing `Shared` does nothing.
- A pool keeps at most `Capacity` returned objects (`DefaultCapacity` is 64); one returned to a full or disposed pool is
  left to the GC, so an object outliving its pool is harmless. `Idle` is how many it holds now.
- A pool object is an ordinary owned value: it can be given away (into a queue, to another thread) and returns
  wherever it is disposed. Its `[Owns]` members are released first.
- It shares its simple name with `Microsoft.Extensions.ObjectPool.ObjectPool<T>` on purpose; in a file that uses both,
  alias one.

## `[Recyclable]` and `IRecyclable<T>`

A constructor can't run on an object that already exists, so `NewObject` returns one as its last user left it. Mark a
`partial` class `[Recyclable]` and Patina's generator writes factories that run its **real constructor** on a recycled
object, through `[UnsafeAccessor]`: no reflection, the cost of an ordinary call, NativeAOT and trim safe.

```csharp
[Recyclable]
public partial class Message : IDisposable
{
    public readonly int Id;
    public List<string> Headers = new();        // field initializers re-run too: they're part of the constructor

    public Message(int id, int capacity) { Id = id; Headers.Capacity = capacity; }
}
```

Before each construction every instance field is reset to `default`, then the constructor runs, so a reused object
never carries the last user's values. A class that declares `IDisposable` gets a generated `Dispose` that returns it
to its pool; without it the class is arena-only. Plain `new Message(1, 64)` still allocates on the GC heap. Generic code
over `IArena` calls `MessageRecycling.Construct(ref arena, args)`.

`IRecyclable<TSelf>` is the interface the generator implements; implementing it by hand is the fallback for a class the
generator can't take. Full details: [Recycled objects](Recyclable.md).

## Debug guards

In Debug builds, memory going back to a pool or an arena is poisoned (unmanaged elements are filled with `0xDD`,
references are cleared), returning an array to its pool twice throws `InvalidOperationException`, and so does
disposing a Patina.Runtime.Native `NativeArrayPool<T>` with arrays still out. Set `<PatinaRuntimeDebugGuards>` to `true` or `false`
to override; the switch is the `Patina.Runtime.DebugGuards` AppContext switch (`DebugGuards.IsEnabled`), and it covers
Patina.Runtime.Native too. Outside Debug the guards are off, the JIT folds the check away, and trimming removes the code.

## Performance

The types cost the same as the hand-written idioms, and allocate nothing once warmed up: mark the code that uses them
[`[NoGC]`](NoGC.md) and Patina proves it at build time, and Patina.Testing's `AllocationAssert.None` confirms it at run
time. Benchmarks: [benchmarks/Patina.Benchmarks](../benchmarks/Patina.Benchmarks).
