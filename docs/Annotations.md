# Annotations: saying what you mean

Patina's defaults (see [What Patina checks without annotations](Analysis.md)) cover code that creates, uses, and
releases values in one place. Ownership that crosses a boundary (a constructor that keeps a stream, a factory that
hands one out, a collection that owns its elements, a try-method that keeps its argument only on success) needs one
attribute to say so. The attributes and the `Own` helper live in the `Patina.Annotations` package, which `Patina.NET`
includes.

Library authors can annotate a public API with just `Patina.Annotations` (no dependencies, no analyzer). Consumers
who use `Patina.NET` get those contracts checked automatically, because the analyzer reads the attributes from
referenced assemblies.

## Attributes

All in namespace `Patina`. The analyzer matches them by name, so you may also declare your own copies (as with nullable attributes).

| Attribute | Targets | Meaning |
| --- | --- | --- |
| `[Owned]` | class, struct, interface | Values of this type are tracked |
| `[Owned]` + `: IDisposable` | partial class or struct | No `Dispose` of your own: Patina generates one from the `[Owns]` fields ([Generated Dispose](GeneratedDispose.md)) |
| `[return: Owned]` | method | The caller receives ownership of the return value |
| `[return: Borrowed]` | method, property | The caller receives a borrow (overrides the factory-name convention) |
| `[Owns]` | parameter | The callee takes ownership; the caller's variable is moved |
| `[Owns]` | field, auto-property | The containing type owns the value (for a collection of disposables, every element) and must release it in `Dispose` |
| `[Owns(Pool = …, Release = …)]` | field | How generated `Dispose` releases this field |
| `[Borrowed]` | parameter, field | Explicit borrow; documents intent |
| `[Releases]` | method | Calling it releases the receiver (`Close()`, `Shutdown()`) |
| `[Releases(nameof(param))]` | method | Calling it releases the named argument (a custom pool's `Return`) |
| `[OwnsWhen(bool)]` | parameter | The callee takes ownership only when the method returns that value (try-patterns) |
| `[return: AllocatedFrom]` | instance method | The caller owns the return value, allocated from the receiver (its allocator): release it before the allocator, and don't let it escape past it (PAT025). Implies `[return: Owned]` |
| `[return: AllocatedFrom(nameof(pool))]` | method | The same, with the allocator passed as the named argument (`PooledArray<T>.Rent(n, pool)`); a default argument (the shared pool) isn't judged |
| `[InvalidatesBorrows]` | instance method | Calling it invalidates every view (span, memory, pointer) into the receiver without releasing it, like an arena's `Reset()` |
| `[MoveSafe]` | generic type parameter | The generic never duplicates a value of this type, it only moves it, so `[Owned]` types may be its type argument (PAT026) |
| `[Consuming]` | instance method | The method takes ownership of its receiver (Rust's `self`): the caller's variable is moved, and the method must release or move `this` |
| `[return: This]` | instance method's return value | The method returns its receiver on every path: the result is owned if the receiver was an owned temporary, otherwise a borrow of it |
| `[return: Moved]` | owned struct method's return value | A clearing move: the method returns the receiver's value and leaves the receiver `default`, so `x.Move()` moves `x` like `Own.Move(ref x)`, and works on a `using` variable (PAT041) |
| `[ArenaObject]` | class, struct | Instances live in an arena's region: not owned, shared freely inside the region, never outliving it (PAT032). For a struct, the values are pointers to it |
| `[return: RegionOf]` | method | The result lives in the region of the receiver (an arena's `NewObject<T>()`), or of the named argument: `[return: RegionOf(nameof(arena))]` |
| `[StoredIn]` | parameter | The method may keep the argument in its receiver (for a constructor, the new object), or with `[StoredIn(nameof(arena))]` in an object from that argument's region; an arena object passed to it must outlive that holder |

**Renamed in 1.4.1:** `[ConsumesThis]` is now `[Consuming]`, and `[ReturnsThis]` is now `[return: This]` (`ThisAttribute`,
on the return value). The rules (PAT027-PAT031) are unchanged; Patina 1.3.0 code needs the new names to compile.

## Passing ownership to another object

Mark the parameter `[Owns]`. The caller's variable is moved at the call, and the callee now owns the value.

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
using var tail = new LogTail(s, Console.Out);    // 's' is moved: no leak reported for it
s.ReadByte();                                    // PAT002: used after move
```

`Own.Move(s)` is optional at the call site; write it when you want the move to stand out.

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

`[OwnsWhen(true)]` moves ownership only on the success branch, like `[NotNullWhen(true)]` for nullability:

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
    [Consuming] public Request Build() { var r = new Request(_url); Dispose(); return r; }  // must release or move 'this'
    public void Dispose() { ... }
}

var request = new RequestBuilder().Url("x").Build();   // fine: the temporary flows through Url into Build

var b = new RequestBuilder();
b.Url("x");                  // a borrow of b: no new owner, nothing to release
b.Build();                   // b is moved into Build
b.Url("y");                  // PAT002: 'b' is used after it was consumed by 'Build()'
```

- **Call sites of `[Consuming]`:** the receiver must be owned: an owned local, a temporary, or a field moved out
  first (`Own.Take(ref _builder).Build()`). A borrowed receiver (an unannotated, `in`, or `ref` parameter, a field, or
  `this` in a method that only borrows it) is PAT028. So is `b.Url("x").Build()`: `Url` returns a borrow of `b`; write
  `b.Build()` or start the chain from `Own.Move(b)`.
- **Inside a `[Consuming]` method,** `this` is owned like an `[Owns]` parameter: release it (`Dispose()`), move it
  (`return this`, pass it to an `[Owns]` parameter), or move its `[Owns]` fields out, on every path (PAT001). Owned
  structs work the same way (`[Consuming] public void Complete()` on a `Lease<T>`). The containing type must be
  tracked, and the method must not be static (PAT027).
- **`[return: This]`:** every return must be `return this;` or `=> this`, and the return type must be the containing
  type, a base type or interface of it, or a `TSelf` type parameter constrained to it (PAT029). Overrides and interface
  implementations inherit the contract: they must return `this` too, and should say so with `[return: This]` (PAT030).
  Abstract and interface declarations are trusted.
- A method can't be both (PAT031): returning the receiver hands ownership straight back.

## Moving out of a `using` variable

C# won't pass a `using` local by `ref` (CS1657), so `Own.Move(ref x)` can't move out of one, and a plain move out
of it is PAT009: the `using` would dispose a value that someone else now owns. But a struct method called on a
`using` local runs on the variable itself, not on a copy (the same rule that lets a struct enumerator advance), so a
method can empty it. `[return: Moved]` marks such a method:

```csharp
[Owned]
public struct Frame : IDisposable
{
    [return: Moved]
    public Frame Move() { var moved = this; this = default; return moved; }   // or: => Own.Take(ref this);
    public void Dispose() { ... }                                             // must do nothing on a default Frame
}

using var frame = new Frame(pool.New(16));
if (frame.Priority >= threshold)
{
    urgent.Enqueue(frame.Move());   // moved: 'frame' is empty, and the using's Dispose does nothing
    continue;
}

log(frame);                         // otherwise the using releases it
```

No `try`/`finally`, no `Own.Take`, and the drop on the paths that keep the value is still the `using`'s.

- **The call site** is `Own.Move(ref x)`: `x` is moved, so reading it afterwards is PAT002 (PAT003 after a
  conditional move) until it is assigned again, the result is owned by whoever receives it, and disposing the empty
  `x`, by hand or through `using`, is quiet. PAT009 doesn't fire. A discarded `x.Move();` is PAT008.
- **The receiver** must be one this method owns: an owned local or `[Owns]` parameter, a `ref` parameter, or a mutable
  field (which `_field.Move()` empties, like `Own.Take(ref _field)`). A borrowed parameter is PAT028, and so is an `in`
  parameter, a readonly field or a property: the call would run on a defensive copy and leave the original holding
  the value.
- **The method** must be an instance method of a struct Patina tracks (`[Owned]` or disposable), return that struct,
  and assign `this = default` (or call `Own.Take(ref this)`) on every path that returns (PAT041). The struct's
  `Dispose` must do nothing on a `default` value.
- **Patina.Runtime's owned structs all have one:** `PooledArray<T>`, `TempArray<T>`, `PooledList<T>`,
  `RecyclePool<T>`, `Arena`, and in Patina.Runtime.Native `NativeArray<T>`, `NativeArrayPool<T>` and
  `NativeArena`. A mutable struct whose `Dispose` Patina generates gets one too ([Generated Dispose](GeneratedDispose.md)).
- **A class** can't do this: a method can't empty the caller's variable. For a class moved out of a `using`, PAT009's
  fix releases it in a `finally` instead.

## Allocators

An allocator hands out values that live in memory it owns: a pool's slots, an arena's chunks. Two attributes
describe one:

```csharp
[Owned]
public struct Pool<T> : IDisposable
{
    [return: AllocatedFrom] public Lease<T> New() { ... }   // owned by the caller, allocated from this pool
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
using var pool = new Pool<int>(4);
using var lease = pool.New();          // disposed before 'pool'

var other = new Pool<int>(4);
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
public sealed class Node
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

## Move-only types and generics

An `[Owned]` type is move-only: a copy would be a second owner. Generic code assumes it may copy its type
parameters freely (`List<T>` copies elements when it grows, LINQ copies values into iterators), so using an
`[Owned]` type as a type argument is PAT026, unless the type parameter is `[MoveSafe]`:

```csharp
public sealed class MoveList<[MoveSafe] T> { ... }  // moves elements on growth, never duplicates one

var a = new List<Lease<int>>();      // PAT026: List<T> may copy its T
var b = new MoveList<Lease<int>>();  // fine
var c = new List<int>();             // fine: int is copyable
```

Generic methods and delegate types that take the type parameter only by reference (`ref`, `in`, `out`), and
`Span<T>`/`ReadOnlySpan<T>`, never copy on their own and are accepted as they are. For a library generic, add
`movesafe=true` to its manifest entry (see [Manifest](Manifest.md)).

## Generated `Dispose`

`[Owns]` fields also drive a source generator that writes `Dispose`/`DisposeAsync` for you. See
[Generated Dispose](GeneratedDispose.md).

## The `Own` helper

```csharp
public static class Own
{
    public static T Move<[MoveSafe] T>(T value);                 // move to a new owner; the source is dead afterward
    public static T Move<[MoveSafe] T>(ref T location);          // clearing move: also resets the source to default
    public static T Take<[MoveSafe] T>(ref T? location);         // move that also clears the source (null, or default for a struct)
    public static void Replace<[MoveSafe] T>(ref T slot, [Owns] T value) where T : IDisposable?;  // store, then dispose the old value
    public static T Escape<[MoveSafe] T>(T value);               // move to an owner Patina can't see; the source is dead afterward
    public static T Claim<[MoveSafe] T>(T value);                // take ownership from an API that doesn't declare it
    public static void Forget<[MoveSafe] T>(T value);            // deliberate leak: still usable, never released
}
```

For code Patina can't see into, such as an unannotated library or a background handler, ownership crosses the
boundary explicitly:

| You write | Meaning | Afterwards |
| --- | --- | --- |
| `var c = Own.Claim(repo.GetConnection());` | The API gave you ownership but doesn't declare it | `c` is owned: leaks, double releases, and use-after-release are checked |
| `foo(Own.Move(x))` | `foo` takes it, even though it doesn't declare `[Owns]` | `x` is dead; no PAT008 for the hand-off |
| `foo(Own.Move(ref x))` | The same move, and `x` is reset to `default` | `x` is moved: reading it is PAT002 until it is assigned again, but dropping what is left (`x?.Dispose()`, or `x.Dispose()` on a struct) is quiet and discharges any path where `x` is still owned |
| `foo(Own.Take(ref x))` | Move out and leave the variable empty, like Rust's `mem::take` | `x` is empty and usable: assign it again or leave it |
| `Own.Replace(ref _field, next)` | Overwrite an owned field or element, dropping what it held, like Rust's assignment to an owned place | `next` is moved into `_field`; the old value was disposed (nothing for an empty slot) |
| `list.Add(Own.Escape(x))` | Something Patina can't see will release it | `x` is dead: using it again is PAT002/PAT003 |
| `Own.Forget(x)` | Nobody will release it, on purpose | `x` stays usable; releasing it is PAT017 |

`Own.Claim` and `Own.Move` into an unannotated parameter are assertions Patina can't verify. When the API is
yours, prefer `[return: Owned]` or `[Owns]`, and for a library add a manifest line: one declaration covers every
caller. A claim that contradicts what Patina knows (a declared borrow, a borrowed parameter, a field) is PAT018.
The clearing move suits code that drops every owned local at the end of its scope, as generated code often does:

```csharp
var lease = pool.New();
try
{
    if (done) Keeper.Keep(Own.Move(ref lease));   // moved on this path
    lease.Touch();                                // PAT003: may be used after it was moved
}
finally
{
    lease.Dispose();                              // quiet: a no-op where it was moved, a release where it wasn't
}
```

`Own.Replace(ref slot, value)` is assignment to an owned place: it stores `value` (moved in, like any `[Owns]`
argument), then disposes what the slot held, so the old value is dropped rather than leaked. The new value is stored
first, so the slot holds it even if the old value's `Dispose` throws; an empty slot (`null`, or a `default` struct)
drops nothing, and an owned struct is disposed in place, without boxing. It works on fields, array elements and `ref`
locals alike:

```csharp
[Owns] private PooledArray<byte> _frame;

public void Resize(int size) => Own.Replace(ref _frame, PooledArray<byte>.Rent(size));
```

Every unverified assertion is listed as PAT019 (Info): set `dotnet_diagnostic.PAT019.severity = warning` to review
them all, or `error` to forbid them, the way a Rust codebase audits `unsafe`.
