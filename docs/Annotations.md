# Annotations: saying what you mean

Patina's defaults (see [What Patina checks without annotations](Analysis.md)) cover code that creates, uses, and
releases values in one place. Ownership that crosses a boundary (a constructor that keeps a stream, a factory that
hands one out, a collection that owns its elements, a try-method that keeps its argument only on success) needs one
attribute to say so. The attributes come with `Patina.NET`: `using Patina;` and write them (see
[Where the attributes come from](#where-the-attributes-come-from)).

This page covers the attributes and how to use them. Hand-offs written in code rather than in a signature
(`Own.Give`, `Own.Take` and the rest) are in [The `Own` helper](OwnHelper.md).

## Attributes

All in namespace `Patina`. The analyzer matches them by name, so you may also declare your own copies (as with nullable attributes).

| Attribute | Targets | Meaning |
| --- | --- | --- |
| `[Owned]` | class, struct, interface | Values of this type are tracked |
| `[Owned]` + `: IDisposable` | partial class or struct | No `Dispose` of your own: Patina generates one from the `[Owns]` fields ([Generated Dispose](GeneratedDispose.md)) |
| `[return: Owned]` | method | The caller receives ownership of the return value |
| `[Owned] out` | out parameter | The caller receives ownership of what the method writes to it; for a method returning `bool`, only when it returns true (`pool.TryNew(n, out var array)`). On a parameter that isn't `out`, PAT055 |
| `[return: Borrowed]` | method, property | The caller receives a borrow (overrides the factory-name convention) |
| `[Owns]` | parameter | The callee takes ownership; the caller's variable is given away |
| `[Owns]` | field, auto-property | The containing type owns the value (for a collection of disposables, every element) and must release it in `Dispose` |
| `[Owns(Pool = …, Release = …)]` | field | How generated `Dispose` releases this field |
| `[Borrowed]` | parameter, field | Explicit borrow; documents intent |
| `[Releases]` | method | Calling it releases the receiver (`Close()`, `Shutdown()`) |
| `[Releases(nameof(param))]` | method | Calling it releases the named argument (a custom pool's `Return`) |
| `[OwnsWhen(bool)]` | parameter | The callee takes ownership only when the method returns that value (try-patterns). Not on an `out` parameter, which takes nothing in: write `[Owned] out` (PAT055) |
| `[return: AllocatedFrom]` | instance method | The caller owns the return value, allocated from the receiver (its allocator): release it before the allocator, and don't let it escape past it (PAT025). Implies `[return: Owned]` |
| `[return: AllocatedFrom(nameof(pool))]` | method | The same, with the allocator passed as the named argument (`pool.New(n)`); a default argument (the shared pool) isn't judged |
| `[InvalidatesBorrows]` | instance method | Calling it invalidates every view (span, memory, pointer) into the receiver without releasing it, like an arena's `Reset()` |
| `[NoGC]` | method, constructor, accessor, property, event, type, interface, assembly | The code makes no GC heap allocations, checked at build time (PAT051-PAT054); `[NoGC(false)]` opts out of an enclosing `[NoGC]`. See [NoGC](NoGC.md) |
| `[NoCopy]` | generic type parameter | The generic never copies a value of this type, so `[Owned]` types may be its type argument (PAT026) |
| `[Consuming]` | instance method | The method takes ownership of its receiver (Rust's `self`): the caller's variable is given away, and the method must release `this` or give it away |
| `[return: This]` | instance method's return value | The method returns its receiver on every path: the result is owned if the receiver was an owned temporary, otherwise a borrow of it |
| `[ArenaObject]` | class, struct | Instances live in an arena's region: not owned, shared freely inside the region, never outliving it (PAT032). On a class it implies `[Recyclable]` ([Recycled objects](Recyclable.md#arenaobject-or-recyclable)); for a struct, the values are pointers to it ([Native objects](NativeObjects.md)) |
| `[return: RegionOf]` | method | The result lives in the region of the receiver (an arena's `NewObject<T>()`), or of the named argument: `[return: RegionOf(nameof(arena))]` |
| `[StoredIn]` | parameter | The method may keep the argument in its receiver (for a constructor, the new object), or with `[StoredIn(nameof(arena))]` in an object from that argument's region; an arena object passed to it must outlive that holder |

## Passing ownership to another object

Mark the parameter `[Owns]`. The caller's variable is given away at the call, and the callee now owns the value.

```csharp
[Owned]
public sealed class LogTail : IDisposable
{
    [Owns] private readonly Stream _stream;      // this type releases it
    private readonly TextWriter _output;         // borrowed: someone else's

    public LogTail([Owns] Stream stream, TextWriter output)
    {
        _stream = stream;                        // the object owns it now; 'stream' is a borrow
        _output = output;
    }

    public void Dispose() => _stream.Dispose();  // without this, PAT006: '_stream' is [Owns] but never released
}

var s = File.OpenRead(path);
using var tail = new LogTail(s, Console.Out);    // 's' is given away: no leak reported for it
s.ReadByte();                                    // PAT002: used after give
```

Nothing else is needed at the call site. To make the hand-off stand out, or to empty `s` so a `using` on it releases
nothing, see [`Own.Give`](OwnHelper.md#owngive-hand-it-on-and-empty-the-variable).

## Collections that own their elements

`[Owns]` on a collection of disposables (`List<T>`, `Dictionary<K, V>`, `Queue<T>`, an array, ...) means the
object owns every element. Storing a value there hands it to the object, and the local keeps a borrow:

```csharp
public sealed class Catalog : IDisposable
{
    [Owns] private readonly Dictionary<string, Database> _databases = new();

    public Database Open(string id)
    {
        var db = new Database(id);
        _databases[id] = db;                     // the catalog owns it; without [Owns]: PAT005
        db.Start();                              // still usable: a borrow
        return db;                               // the caller gets a borrow too
    }

    public void Close(string id, Database db)
    {
        _databases[id] = db;
        db.Dispose();                            // PAT023: _databases still holds it
    }

    public void Dispose()
    {
        foreach (var db in _databases.Values)    // releasing every element releases the collection
            db.Dispose();
    }
}
```

The same holds for an `[Owns]` field of this object (`_stream = stream;` above). `TryAdd` stores only when it
returns true: `if (!_byId.TryAdd(id, s)) s.Dispose();` is clean. Taking a value out hands ownership back:
`_queue.Dequeue()` and `_stack.Pop()` return an owned value, and `TryRemove(id, out var s)`, `Remove(key, out s)`,
`TryDequeue`, `TryPop`, and `TryTake` make `s` owned when they return true (dropping it, `out _`, is PAT008). `Dispose` may also release a snapshot taken under a lock
(`open = [.. _databases.Values]; _databases.Clear();` then a `foreach` over `open`).

## Try-patterns

`[OwnsWhen(true)]` hands ownership over only on the success branch, like `[NotNullWhen(true)]` for nullability:

```csharp
sealed class Registry
{
    public bool TryAdd([OwnsWhen(true)] Stream stream) { /* keeps it on success */ }
}

var s = File.OpenRead(path);
if (!registry.TryAdd(s))
{
    s.Dispose();                                 // fine: still owned only on the failure branch
}
```

The other direction, a value handed out through an `out` parameter, is `[Owned] out`, the parameter form of
`[return: Owned]`. The caller owns what comes out; for a method that returns `bool`, only when it returns true:

```csharp
static class Opener
{
    public static bool TryOpen(string path, [Owned] out Stream? stream) { /* ... */ }
}

if (Opener.TryOpen(path, out var s))
{
    s.Dispose();                                 // s is owned here: without this, PAT001
}

Opener.TryOpen(path, out _);                     // PAT008: what came out is dropped
```

In the method, assigning an owned local to the parameter hands it to the caller, as returning it would
(`s = t;`, then using `t` is PAT002). Passing a variable that still owns a value as an `out` argument drops that value
(PAT001), whatever the parameter. For a library, the manifest says the same with `argN=owned`.

## Custom pools and release methods

```csharp
sealed class BytePool
{
    [return: Owned] public byte[] Get() => ...;
    [Releases(nameof(buffer))] public void Put(byte[] buffer) => ...;
}

[Owned]
sealed class Connection : IDisposable
{
    [Releases] public void Shutdown() { ... }    // calling Shutdown() releases the receiver
    public void Dispose() { ... }
}
```

## Methods that consume or return their receiver

`[Consuming]` is Rust's `self` (Swift's `consuming`): the method takes ownership of the object it is called on, as
a builder's `Build()` or a handle's `Complete()` does. `[return: This]` marks a fluent method that returns its own
receiver, so the result carries whatever ownership the receiver had. Together they let a builder chain need no other
annotations:

```csharp
[Owned]
public sealed class RequestBuilder : IDisposable
{
    [return: This] public RequestBuilder Url(string url) { _url = url; return this; }   // must return 'this' (PAT029)
    [Consuming] public Request Build() { var r = new Request(_url); Dispose(); return r; }  // must release 'this' or give it away
    public void Dispose() { ... }
}

var request = new RequestBuilder().Url("x").Build();   // fine: the temporary flows through Url into Build

var b = new RequestBuilder();
b.Url("x");                  // a borrow of b: no new owner, nothing to release
b.Build();                   // b is given to Build
b.Url("y");                  // PAT002: 'b' is used after it was consumed by 'Build()'
```

- **Call sites of `[Consuming]`:** the receiver must be owned: an owned local, a temporary, or a field taken out
  first (with [`Own.Take`](OwnHelper.md#owntake-take-it-out-and-keep-the-variable)). A borrowed receiver (an unannotated, `in`, or `ref` parameter, a field, or
  `this` in a method that only borrows it) is PAT028. So is `b.Url("x").Build()`: `Url` returns a borrow of `b`; write
  `b.Build()`, or give `b` away first with [`Own.Give`](OwnHelper.md#owngive-hand-it-on-and-empty-the-variable).
- **Inside a `[Consuming]` method,** `this` is owned like an `[Owns]` parameter: release it (`Dispose()`), give it away
  (`return this`, pass it to an `[Owns]` parameter), or take its `[Owns]` fields out, on every path (PAT001). Owned
  structs work the same way (`[Consuming] public void Commit()` on an owned `Transaction` struct of your own). The containing type must be
  tracked, and the method must not be static (PAT027).
- **`[return: This]`:** every return must be `return this;` or `=> this`, and the return type must be the containing
  type, a base type or interface of it, or a `TSelf` type parameter constrained to it (PAT029). Overrides and interface
  implementations inherit the contract: they must return `this` too, and should say so with `[return: This]` (PAT030).
  Abstract and interface declarations are trusted.
- A method can't be both (PAT031): returning the receiver hands ownership straight back.

## Allocators

An allocator hands out values that live in memory it owns: a pool's slots, an arena's chunks. Two attributes
describe one:

```csharp
// Your own allocators, declared the way Patina.Runtime.Native's NativeArrayPool<T> and Patina.Runtime's Arena are:
[Owned]
public struct SlotPool<T> : IDisposable
{
    [return: AllocatedFrom] public Slot<T> New() { ... }    // owned by the caller, allocated from this pool
    public void Dispose() { ... }                           // frees every slot
}

[Owned]
public struct Arena : IDisposable
{
    public Span<T> NewArray<T>(int count) { ... }           // a view into the arena (already tracked as one)
    [InvalidatesBorrows] public void Reset() { ... }        // frees every allocation, keeps the arena
    public void Dispose() { ... }
}
```

A value from an `[AllocatedFrom]` method is linked to the allocator it came from, when this method owns that
allocator. Releasing the allocator while the value is live, or after the value was returned, stored, or handed to
another owner, is PAT025. `using` declarations are disposed in reverse order, so declaring the allocator first is
always right:

```csharp
using var pool = new NativeArrayPool<int>(capacity: 4, slotLength: 16);
using var slot = pool.New();           // disposed before 'pool'

var other = new NativeArrayPool<int>(capacity: 4, slotLength: 16);
var early = other.New();
other.Dispose();                       // PAT025: 'other' is released while 'early', allocated from it, is still live
```

A span from `arena.NewArray<int>(8)` is a view into `arena`. After `arena.Reset()` the arena is still usable, but
using the span is PAT002 ("'values' points into 'arena', which was reset"), or PAT003 when the reset happens on
some paths.

## Arena regions

An arena frees everything it handed out at once, so its objects don't need owners: they can be copied and shared
freely, as long as none of them outlives the arena. `[ArenaObject]` marks such a type, and three facts tie its values
to a region:

```csharp
[Owned]
public sealed class Arena : IDisposable
{
    [return: RegionOf] public T NewObject<T>() where T : class, new() { ... }   // from this arena's region
    [InvalidatesBorrows] public void Reset() { ... }
    public void Dispose() { ... }
}

[ArenaObject]
public sealed partial class Node
{
    public Node? Left, Right;

    public Node Init([StoredIn] Node? left, [StoredIn] Node? right) { Left = left; Right = right; return this; }

    [return: RegionOf(nameof(arena))]                                          // from the caller's arena
    public static Node New(Arena arena, [StoredIn(nameof(arena))] Node? left, [StoredIn(nameof(arena))] Node? right)
        => arena.NewObject<Node>().Init(left, right);

    public int Check() => Left is null ? 1 : 1 + Left.Check() + Right!.Check();
}
```

A value's region is the block of the arena local it came from (or the `try` block whose `finally` resets that arena),
the instance's lifetime for an arena field of `this`, or the caller's region for a parameter. Regions nest as blocks
do, and an object from an inner region may point to one from an outer region, never the reverse. Storing an arena
object in a static, a heap object or an outer region's object, returning it past its region, passing it to a parameter
that isn't `[Borrowed]` (or `[StoredIn]` a holder it outlives), or capturing it in a lambda that may run later
(`Task.Run`, a thread, an event) is PAT032:

```csharp
using var arena = new Arena();
var node = Node.New(arena, null, null);
Parallel.For(0, 4, i => node.Check());   // fine: Parallel.For's body is borrowed (built-in manifest)
Task.Run(() => node.Check());            // PAT032: 'node' ... can't be captured by a task that outlives it
```

`[Borrowed]` on an arena-object parameter is a promise Patina checks in the method: it can use, pass on to other
borrows, and return the argument (a result without `[return: RegionOf]` lives as long as the shortest-lived arena-object
argument or receiver), but not keep it. An async method can't use such a parameter after an `await` (PAT033).

## Non-copyable types and generics

An `[Owned]` type is non-copyable: a copy would be a second owner. Generic code assumes it may copy its type
parameters freely (`List<T>` copies elements when it grows, LINQ copies values into iterators), so using an
`[Owned]` type as a type argument is PAT026, unless the type parameter is `[NoCopy]`:

```csharp
public sealed class NoCopyList<[NoCopy] T> { ... }  // never keeps a copy of an element, even as it grows

var a = new List<RentedArray<int>>();        // PAT026: List<T> may copy its T
var b = new NoCopyList<RentedArray<int>>();  // fine
var c = new List<int>();             // fine: int is copyable
```

Generic methods and delegate types that take the type parameter only by reference (`ref`, `in`, `out`), and
`Span<T>`/`ReadOnlySpan<T>` and `Memory<T>`/`ReadOnlyMemory<T>`, never copy on their own and are accepted as they are. For a library generic, add
`nocopy=true` to its manifest entry (see [Manifest](Manifest.md)).

## Generated `Dispose`

`[Owns]` fields also drive a source generator that writes `Dispose`/`DisposeAsync` for you. See
[Generated Dispose](GeneratedDispose.md).

## Where the attributes come from

`Patina.NET` writes the attributes and the [`Own` helper](OwnHelper.md) into your project, so there is no package to
add and nothing ships with your assembly. They are `internal` types in the `Patina` namespace, marked
`[Microsoft.CodeAnalysis.Embedded]` so that another project's copies never clash with yours, not even through
`InternalsVisibleTo`.

A library's contract still reaches its consumers. `[Owns]` and `[return: Owned]` on a public method are in the
library's metadata whether the attribute types are public or internal, and Patina reads them by name, so a consumer
that uses `Patina.NET` gets the library's contract checked.

So a library declares its contract by referencing Patina.NET, like any other project. Patina.NET is a development
dependency: nothing of it reaches the library's own package or its consumers.

To annotate without Patina checking your own code (no Patina diagnostics, no analysis time in your build), set
`PatinaAnalyze` to `false`. The attributes, `Own` and [generated `Dispose`](GeneratedDispose.md) stay; only the
analyzer and its code fixes are left out. Consumers that use Patina.NET still check your contract:

```xml
<PropertyGroup>
  <PatinaAnalyze>false</PatinaAnalyze>
</PropertyGroup>
```

The generated code compiles in any project, from .NET Framework and netstandard2.0 up: with nullable annotations from
C# 9 on, and without them before that. Where `Own.Give` can't be written for the target, calling it is a compile error
that says what to change (see [The `Own` helper](OwnHelper.md#owngive-hand-it-on-and-empty-the-variable)).

**A project that references Patina.Annotations** (the package these types came from before Patina 4.0, now retired)
gets nothing generated, and the package's types are used. A direct reference is warned about (PATINA001): remove it,
and the generated types take over with no code changes. Patina.Annotations 4.0 is its final release: the same types,
plus that warning.

**A project with its own copies** of the attributes in source sets `PatinaGenerateAnnotations` to `false`, or the two
definitions clash:

```xml
<PropertyGroup>
  <PatinaGenerateAnnotations>false</PatinaGenerateAnnotations>
</PropertyGroup>
```

What depends on the project (the language version, whether `Own.Give` can be written for the target, whether
Patina.Annotations is referenced) is decided at build time by `Patina.NET.targets`, which defines `PATINA_*`
preprocessor symbols that the generated code tests. A build system that doesn't run MSBuild targets still compiles the
generated code: without the symbols, it has no nullable annotations and `Own.Give` is unavailable.
