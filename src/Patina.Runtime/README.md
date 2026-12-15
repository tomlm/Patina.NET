[![NuGet](https://img.shields.io/nuget/v/Patina.Runtime.svg)](https://www.nuget.org/packages/Patina.Runtime)

![Logo](https://raw.githubusercontent.com/tomlm/Patina.NET/refs/heads/main/icon.png)

# Patina.Runtime

**Allocation without the GC churn, checked at compile time.** A small allocation library (arrays, pools and arenas)
that replaces the rent/try/finally/return idiom and the hand-rolled object pool,
designed to be checked by the [Patina](https://github.com/tomlm/Patina.NET) ownership analyzer. Its native-memory
counterpart is [Patina.Runtime.Native](https://www.nuget.org/packages/Patina.Runtime.Native).

```shell
dotnet add package Patina.Runtime
dotnet add package Patina.NET        # the analyzer that checks them (recommended)
```

net8.0 and later. NativeAOT and trim compatible, no reflection, no allocations on the fast path.

## High performance means managing lifetimes

Fast .NET code avoids the garbage collector: it rents buffers from `ArrayPool`, uses `stackalloc`, slices `Span`s
and `Memory`s instead of copying, and reuses memory instead of allocating it. Every one of those trades the GC's
safety for speed. The GC no longer decides when a buffer is dead; **you** do. You decide when it goes back to the
pool, who may still be reading it, and who is responsible for returning it. That is manual memory management, and it
brings the classic C bugs with it: leaks, use after free, double free, and dangling pointers (here, spans and
`Memory`s into an array that was already returned). The compiler doesn't help, and the bugs don't crash. They
corrupt data quietly, under load, somewhere far from the cause.

Rust showed that this class of bug can be stopped at compile time, without giving up performance, by making
lifetimes part of the program: **every buffer has exactly one owner, everyone else borrows it, and the owner releases
it exactly once or gives it to a new owner.** [Patina](https://github.com/tomlm/Patina.NET) brings that model to C#
as an analyzer, and Patina.Runtime provides allocation types built around it:

| Concept | In Patina.Runtime |
| --- | --- |
| **Own** | The buffer variable: `using var buffer = ArrayPool<byte>.Shared.New(n);`. It is responsible for returning the rental. |
| **Borrow** | `buffer.Span`, `buffer.Memory`, or passing the buffer to an ordinary parameter. Valid only while the owner is alive. |
| **Give** | Passing it to an `[Owns]` parameter, `return`, `Own.Give`, `Own.Take`, `Own.Replace`. The old variable is empty or given away afterwards. |
| **Release** | `Dispose`, usually through `using`. Exactly once, on every path. |

Patina then checks the rules at build time: a buffer that isn't released (PAT001), used after it was released or
given away (PAT002), released twice (PAT004), silently copied so two variables own it (PAT010), or a `Span`/`Memory` that
outlives its buffer (PAT021). The types do their part by construction: lengths are exact, growth and returns happen
inside.

It is not Rust's guarantee. C# can still copy a struct where the analyzer can't see, and Patina prefers staying
silent to guessing. So in Debug builds the debug guards back it up at run time: a double return throws, returned
memory is poisoned so a stale read shows up as obvious garbage instead of plausible data, and disposing a native pool
with arrays still out throws. Between the two, the
common ways to get pooled memory wrong are caught before they ship.

## Types

Fast code allocates in a handful of recurring shapes, and each shape has its own lifetime: scratch space that lives for
one method, a buffer that crosses an `await` or sits in a field, many buffers of one size reused
over and over, objects reused instead of collected, and a batch of values that all die together. Today each shape is
written by hand with `stackalloc`, `ArrayPool` and `try`/`finally`, and the lifetime exists only in the programmer's
head, where nothing can check it.

Patina.Runtime gives each shape a type, and builds on .NET's own types where they exist: arrays come from the BCL's
`ArrayPool<T>`, through extension methods. The type does the bookkeeping (exact lengths, returning the memory to where
it came from), and, more importantly, it makes the lifetime a value with one owner that is released with `Dispose`.
That is what lets Patina check it: the analyzer can't follow an array through `ArrayPool.Return`, but it can follow an
owned array, pool object or arena through hand-offs, borrows and `using`. A method that returns one is named `New`
(`TryNew` for the try-pattern).

| Type | What it is |
| --- | --- |
| `RentedArray<T>` | An owned array of exactly `Length` elements, rented from an `ArrayPool<T>` and returned to it on `Dispose`: `using var a = ArrayPool<byte>.Shared.New(4096);`. Reads like an array (`Length`, a `ref` indexer, `Span`, `AsSpan`, ranges, `foreach`); `Memory`, `Segment` and `IMemoryOwner<T>`; works across `await`, and as an `[Owns]` field of a type with a generated `Dispose`. When `T` is disposable it owns its elements too: `Dispose` drops each one, in order, before giving the memory back, and it lends them only as a `Span` (`Memory` and `Segment` throw). |
| `Arena` | Values (`New<T>()`, `NewArray<T>(n)`) bump-allocated in pooled chunks, and recycled objects of any number of classes (`arena.New<Node>(args)` for an `[ArenaObject]` or `[Recyclable]` class), all released at once by `Reset()` or `Dispose()`. Patina keeps arena memory and arena objects from outliving it (PAT021, PAT032-PAT035). |
| `ObjectPool<T>` | Like Microsoft.Extensions.ObjectPool's `ObjectPool<T>`, but `New(args)` runs your constructor on a reused object, and disposing the object returns it. `ObjectPool<T>.Shared` is a thread-safe pool per class, built like `ArrayPool<T>.Shared`. |
| `[Recyclable]` | Marks a `partial` class whose objects come from an `Arena` or an `ObjectPool<T>`: Patina's generator writes the `New(args)` factories that run its real constructor on a recycled object. |

**`ArrayPool<T>` extensions**

| Extension | What it does |
| --- | --- |
| `pool.New(n, clearOnReturn)` | A `RentedArray<T>` of `n` elements from `pool`, returned to it on `Dispose`. Like `pool.Rent(n)`, plain data isn't cleared: write before you read. |
| `pool.NewZeroed(n, clearOnReturn)` | The same, with every element cleared to `default` first (as `NativeMemory.AllocZeroed` is to `Alloc`): it costs a clear of `n` elements. |
| `pool.TryNew(n, out var a)`, `pool.TryNewZeroed(n, out var a)` | The same, or false when `pool` is at its limit. |
| `pool.WithLimit(n)` | Wraps any pool (`Shared`, or one from `ArrayPool<T>.Create`) so that at most `n` arrays are out at once: `New` (and `Rent`) throw at the limit, `TryNew` returns false. Thread-safe. |
| `pool.RentedCount()` | How many arrays a pool from `WithLimit` has out. |

`New` takes `clearOnReturn: true` to clear elements before they go back to the pool (for secrets). Elements with
references are always cleared, when rented and when returned, so a rental never sees another user's objects and the pool
doesn't keep them alive; elements the array owns (a disposable `T`) are cleared when rented too, so its `Dispose` never
disposes someone else's leftovers. In Debug builds returned memory is poisoned, so reading plain data before writing
it shows up as obvious garbage.

Code generic over the backing takes an arena as `void M<TArena>(ref TArena arena) where TArena : struct, IArena`
(Patina.Runtime.Native's `NativeArena` implements it too), specialized per arena type, with no boxing. In Debug builds,
an arena object used after its arena was reset throws `StaleArenaObjectException`.

## Recycled objects with real constructors: `[Recyclable]`

An arena or a `ObjectPool<T>` hands out the same objects again, and a constructor can't run on an object that
already exists, so `NewObject` returns one as its last user left it. Mark a `partial` class `[Recyclable]` and Patina's
generator (in the [Patina.NET](https://www.nuget.org/packages/Patina.NET) package) writes factories that run its **real
constructor** on a recycled object, through `[UnsafeAccessor]`: no reflection, the cost of an ordinary call, NativeAOT
and trim safe.

```csharp
[Recyclable]
public partial class Node
{
    public readonly int Key;
    public Node? Next;
    public List<int> Tags = new();          // field initializers re-run too: they're part of the constructor

    public Node(int key, Node? next = null) { Key = key; Next = next; }
}

using var arena = new Arena();
var n = arena.New<Node>(1);                 // a recycled Node (or a new one while the arena grows), built by Node(int, Node?)

using var pool = new ObjectPool<Node>();
var m = pool.New(2);                        // the same, from a pool
```

Plain `new Node(1)` still allocates on the GC heap.

- **The reset rule.** Before each construction, every instance field the class declares (`readonly` ones too) is set to
  `default`; then the constructor runs. A field the constructor doesn't assign is `default` on reuse, never the last
  user's value.
- **Arena or pool.** `[ArenaObject]` on a class implies `[Recyclable]` and adds the region checks: use it for classes
  that live in arenas. `[Recyclable]` alone is for classes reused through `ObjectPool<T>`. Writing both is PAT050;
  an `[ArenaObject]` class in an `ObjectPool<T>` is PAT049.
- **Base classes.** The base class must be recyclable too (its reset runs first, its constructor through the derived
  one), or declare no instance fields (PAT037).
- **Pools.** A class that declares `IDisposable` gets a generated `Dispose` that releases the `[Owns]` fields and then
  returns the object to its pool. Without `IDisposable` the class is arena-only, and can't own anything (PAT047).
- **Generic code** over `IArena` calls `NodeRecycling.Construct(ref arena, args)`. A generic class needs .NET 9
  (PAT036 on .NET 8).

Patina sees the results as it sees `NewObject`'s: an `[ArenaObject]` can't escape its arena (PAT032) or be used after
`Reset()` (PAT035), and a pool object is owned. `NewObject` on a `[Recyclable]` class is PAT039. Implementing
`IRecyclable<T>` by hand stays the fallback. **[More →](https://github.com/tomlm/Patina.NET/blob/main/docs/Recyclable.md)**

## What Patina checks

With [Patina.NET](https://www.nuget.org/packages/Patina.NET), these are ordinary owned types, checked by the same rules
as any disposable:

```csharp
var buffer = ArrayPool<byte>.Shared.New(n);      // PAT001: may leak (no using, no Dispose)

buffer.Dispose();
buffer.Span[0] = 1;                           // PAT002: used after it was released

var copy = buffer;                            // PAT010: both copies would return the same array

using var b = ArrayPool<byte>.Shared.New(n);
return b.Memory;                              // PAT021: the Memory outlives its array

var pool = ArrayPool<byte>.Shared.WithLimit(8);
return pool.New(4096);                        // PAT025: the array outlives its pool

using var arena = new Arena();
var values = arena.NewArray<int>(8);
arena.Reset();
values[0] = 1;                                // PAT002: arena memory used after Reset()
```

## Handing arrays around

- **Keep it here:** `using var b = ArrayPool<byte>.Shared.New(n);`

- **Hand it to a callee that keeps it:** declare it without `using` and pass it to an `[Owns]` parameter:

  ```csharp
  var chunk = ArrayPool<byte>.Shared.New(size);
  Fill(chunk.Span);
  Consume(chunk);                             // void Consume([Owns] RentedArray<byte> chunk)
  ```

- **Store it in a field:** an `[Owns]` field of a partial type that declares `IDisposable` (Patina generates its `Dispose`); `Own.Take(ref _field)` takes it
  out, and `Own.Replace(ref _field, next)` stores a new one and disposes the old.

- **Let a callee change an owned struct:** pass it by `ref` (PAT024 reports a copy). C# can't pass a `using` variable
  by `ref`, so release it in `finally`.

## Debug guards

In Debug builds, memory going back to a pool or an arena is poisoned (unmanaged elements are filled with `0xDD`,
references are cleared), returning an array to its pool twice throws `InvalidOperationException`, and so does
disposing a Patina.Runtime.Native `NativeArrayPool<T>` with arrays still out. Set `<PatinaRuntimeDebugGuards>` to `true` or `false`
to override; the switch is the `Patina.Runtime.DebugGuards` AppContext switch, and it covers Patina.Runtime.Native too.
Outside Debug the guards are off, the JIT folds the check away, and trimming removes the code.

## Before and after
Before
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

After
```csharp
using var chars = ArrayPool<char>.Shared.New(utf8.Length);
int written = Encoding.UTF8.GetChars(utf8, chars.Span);
return new string(chars.Span[..written]);
```

## Pitfalls of manual lifetime management

A rented array looks like an ordinary array, but the compiler doesn't know it has to go back, that it is longer than
you asked for, or that it belongs to someone else once returned. Each of these is a real bug that ships, and each is
quiet: no exception, just wrong data later, somewhere else.

### 1. `Rent` gives you more than you asked for

`ArrayPool<T>.Rent(100)` returns an array of at least 100 elements, often 128. Code that uses the array's length
reads past the data into whatever the last renter left there.

```csharp
// Bug: hashes 128 bytes, 28 of them garbage from a previous renter
byte[] buffer = ArrayPool<byte>.Shared.Rent(100);
FillHeader(buffer.AsSpan(0, 100));
var hash = SHA256.HashData(buffer);
```

```csharp
// Patina.Runtime: Span, Memory and Length are exactly what you asked for
using var buffer = ArrayPool<byte>.Shared.New(100);
FillHeader(buffer.Span);
var hash = SHA256.HashData(buffer.Span);
```

### 2. Using the array after it went back

Once returned, the array belongs to the next renter. A span or `Memory` kept past the `finally`, or a buffer used
after an early `Return`, reads (or writes) someone else's data.

```csharp
// Bug: 'payload' points into an array the pool may already have handed out again
ReadOnlyMemory<byte> payload;
byte[] buffer = ArrayPool<byte>.Shared.Rent(size);
try { payload = buffer.AsMemory(0, Read(buffer)); }
finally { ArrayPool<byte>.Shared.Return(buffer); }
await SendAsync(payload);
```

```csharp
// Patina.Runtime + Patina
var buffer = ArrayPool<byte>.Shared.New(size);
Memory<byte> payload = buffer.Memory[..Read(buffer.Span)];
buffer.Dispose();
await SendAsync(payload);                       // PAT002: 'payload' points into 'buffer', which was released
```

### 3. Returning twice

A second `Return` puts the same array in the pool twice, so two later renters share it and overwrite each other.
It happens with an early return in one branch and the `finally` in another, or with a struct copied and disposed
twice.

```csharp
// Bug: on the error path the array is returned twice
byte[] buffer = ArrayPool<byte>.Shared.Rent(size);
try
{
    if (!TryParse(buffer)) { ArrayPool<byte>.Shared.Return(buffer); return false; }
    return true;
}
finally { ArrayPool<byte>.Shared.Return(buffer); }
```

With the types, there is one `Dispose` (usually the `using`), and Patina reports a second one (PAT004) or a copy that
would release the same rental (PAT010). In Debug builds the debug guards also throw on a double return at run time,
even through copies the analyzer can't see.

### 4. Growing by hand

A buffer that grows needs rent-larger, copy, return-old, swap, in that order, with the right counts. Return the new
array instead of the old, copy the capacity instead of the count, or forget the old array, and you have a leak or a
corruption that only shows under load.

```csharp
// Bug: the old array is never returned, and 'items' is swapped before the copy
int[] larger = ArrayPool<int>.Shared.Rent(items.Length * 2);
items = larger;
items.AsSpan(0, count).CopyTo(larger);
```

```csharp
// Patina.Runtime: rent the worst case once, and keep a count
using var items = ArrayPool<int>.Shared.New(maxItems);
items[count++] = value;
```

### 5. Forgetting it on some path

Without `try`/`finally`, an exception or early `return` skips the `Return`. The pool doesn't break; it just stops
pooling, and the allocations you meant to avoid come back. With the types the release is a `using`, and Patina
reports a buffer that isn't released on every path (PAT001).

### 6. Secrets and object references left in the pool

The pool doesn't clear arrays. A buffer that held a password or key stays readable by the next renter, and an array
of references keeps every object in it alive until someone overwrites it.

```csharp
using var key = ArrayPool<byte>.Shared.New(32, clearOnReturn: true);   // zeroed before it goes back
using var names = ArrayPool<string>.Shared.New(16);                     // references are always cleared
```

### 7. `await` and fields

`stackalloc` and `Span` can't cross an `await`, and a rented array stored in a field needs disposal plumbing. A
`RentedArray<T>` crosses `await` through `Memory`, and as an `[Owns]` field of a type that declares `IDisposable` it is
returned by a generated `Dispose`:

```csharp
[Owned]
sealed partial class FrameReader : IDisposable
{
    [Owns] private RentedArray<byte> _frame = ArrayPool<byte>.Shared.New(64 * 1024);    // returned when the reader is disposed

    public async ValueTask<int> ReadAsync(Stream stream) => await stream.ReadAsync(_frame.Memory);
}
```

None of this costs anything: the types are the same idioms with the bookkeeping moved inside, and they allocate
nothing on the fast path (see [Performance](#performance)).



## Performance

The types cost the same as the hand-written idioms, and allocate nothing once warmed up: mark the code that uses them
[`[NoGC]`](https://github.com/tomlm/Patina.NET/blob/main/docs/NoGC.md) and Patina proves it at build time, and
Patina.Testing's `AllocationAssert.None` confirms it at run time. Benchmarks:
[benchmarks/Patina.Benchmarks](https://github.com/tomlm/Patina.NET/tree/main/benchmarks/Patina.Benchmarks).

Full documentation: [github.com/tomlm/Patina.NET](https://github.com/tomlm/Patina.NET).
