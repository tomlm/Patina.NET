# What Patina checks without annotations

Add `Patina.NET` and build. This page covers what the analyzer finds in code that has no Patina attributes at all:
which values it tracks, the conventions it assumes, and the bugs it reports. To state intent where these defaults
aren't enough, see [Annotations](Annotations.md).

## How the analysis works

Every tracked value has **exactly one owner** at a time; everyone else only **borrows** it. The owner must
**release** the value exactly once, or **give** it to a new owner, on every control-flow path.

Patina runs a flow-sensitive dataflow analysis over Roslyn's control-flow graph for every method, lambda, and local
function. It follows each owned variable through the states *Unassigned, Live, Given, Released, Escaped*. States
combine at control-flow joins, so Patina can tell "definitely used after release" (an error, PAT002) from "possibly
used after release" (a warning, PAT003). Library behavior comes from annotations and an
[ownership manifest](Manifest.md), never from analyzing other assemblies' IL.

Paths covered: early returns, `switch`, `goto`, loops, `try`/`catch`/`finally`, `using` declarations and statements,
`await using`, iterators, `async` methods, lambdas, and local functions.

## What is tracked

Patina doesn't track every `IDisposable`, so adding it to an existing codebase doesn't flag every library type. It tracks:

1. **Disposable types declared in your own project** (and their subclasses). You wrote the type and you `new` it, so it's owned:

   ```csharp
   public class Foo : IDisposable { public void Dispose() { } }

   var x = new Foo();   // PAT001: no attribute needed
   return;
   ```

2. Types marked `[Owned]`, including their subtypes and implementations.
3. Types listed in the ownership manifest. The built-in manifest covers `Stream`, `TextReader`/`TextWriter`, `BinaryReader`/`BinaryWriter`, `Process`, `Socket`, `TcpClient`, `HttpResponseMessage`, `HttpRequestMessage`, `CancellationTokenSource`, timers, `SemaphoreSlim`, `WaitHandle`, `SafeHandle`, `IMemoryOwner<T>`, crypto algorithms, `X509Certificate`, `ZipArchive`, `WebSocket`, and ADO.NET connections, commands, readers, and transactions.
4. Arrays from `ArrayPool<T>.Rent`, pointers from `NativeMemory.Alloc*` and `Marshal.AllocHGlobal`/`AllocCoTaskMem`/`StringTo*`/`StringToBSTR`, pins (`GCHandle.Alloc` until `Free()`, `Memory<T>.Pin()` until disposed), and OS handles: every `SafeHandle` subclass, including ones returned from `[DllImport]`/`[LibraryImport]` methods. A raw `IntPtr` handle is just a number to Patina: return a `SafeHandle`, or declare the pair with `[return: Owned]` and `[Releases(nameof(handle))]`.
5. Optionally, every `IDisposable`, including library types (`patina.track_all_disposables = true`).

An explicit fact always wins: a manifest line `T:MyApp.Foo tracked=false` opts one of your types out, and
`patina.track_source_disposables = false` turns item 1 off for teams that want strict opt-in.

Types where a leak is harmless are opted out: `MemoryStream`, `StringReader`, `StringWriter`, `HttpClient`, `HttpContent`, `HttpMessageHandler`, and `Task`.

The built-in manifest also covers the library abstractions most apps use, on the base types and interfaces, which stay
stable across versions and cover every implementation: ADO.NET (`DbConnection`, `DbCommand`, `DbDataReader`,
`DbTransaction` and their `IDb*` interfaces), `Microsoft.Extensions` (`ILogger.BeginScope`, service scopes from
`CreateScope`), and EF Core (`DbContext` from `CreateDbContext`, and transactions). A `DbContext` injected into a
constructor is a borrowed parameter, as any is. `IObservable<T>.Subscribe` is deliberately not owned: subscribing for
an object's lifetime and dropping the subscription is the normal pattern in Avalonia and ReactiveUI code.

## Default conventions

These keep most code annotation-free:

- `new` of a tracked type, or a collection expression of one (`MyList<int> xs = [1, 2];` for a `[CollectionBuilder]` type), creates an owned value.
- Methods named `Create*`, `Open*`, `Rent*`, `Build*`, `Clone*`, `Execute*` (`DbCommand.ExecuteReader`), or `Begin*`
  (`DbConnection.BeginTransaction`), and static (non-extension) methods returning a tracked type, return owned values.
  For `Task<T>`/`ValueTask<T>`, this applies to the awaited result.
- Properties and other instance methods return borrows.
- Parameters are borrows unless `[Owns]`.
- `return x` gives `x` to the caller.

For a member only this compilation calls, Patina reads its body instead of relying on these conventions; see
[What Patina infers](#what-patina-infers).

## What Patina infers

Most ownership attributes Patina works out from the method body, for every member whose callers it can all see:

- **Which members:** `private` and `internal` methods, constructors and local functions, counting the containing
  types (a `public` method of an `internal` class is internal). Not virtual, abstract or override, not implementing an
  interface, and with a body. With `[InternalsVisibleTo]`, `internal` counts as public, since another assembly can
  call it.
- **What is inferred:**

  | Attribute | When the body... |
  | --- | --- |
  | `[Owns]` on a parameter | releases it (`Dispose`, a `[Releases]` or `[Consuming]` method, a `using` alias), stores it in an `[Owns]` member, or passes it to an owning parameter (declared or inferred). A release followed on every path by a `throw` (`catch { p.Dispose(); throw; }`) is cleanup on failure and doesn't count: on success the caller keeps the value |
  | `[Borrowed]` on an arena-object or delegate parameter | only uses it: member access, calls on it, comparisons, returns, arguments to borrowing parameters, lambdas that go straight to one |
  | `[StoredIn]` / `[StoredIn(nameof(x))]` | keeps it in the receiver, or in an arena object or arena passed as `x`. Kept anywhere else (a static, an ordinary heap object), it escapes, and gets no attribute |
  | `[return: Owned]`, or a borrow | every `return` agrees: a new or owned value (also through a local), or a field, borrowed parameter or other borrow. A local the body has passed to `Own.Forget` before every `return` is a borrow: nobody owns a deliberate leak, the caller included. This replaces the naming conventions above |
  | `[Owned]` on an `out` parameter | every value written to it is owned (judged as a returned value is) or null, or it is passed on as another method's `[Owned] out` argument. A borrow written to it, or a deconstruction into it, infers nothing |
  | `[return: RegionOf(nameof(x))]` | every `return` is allocated in the region of `x` (or the receiver), or is `x` itself |
  | `[return: This]` | a class method returns `this` on every path |

- **The declaration wins:** a written attribute (or a manifest entry) is never overridden. If the body contradicts it,
  the usual rule reports it: `[Borrowed] Stream s` disposed is PAT007, a `[return: This]` method that returns something
  else is PAT029, a `[Borrowed]` arena object that is kept is PAT032.
- **Calls and recursion:** facts are solved together for a method and every inferable method it calls, iterating to a
  fixed point from "borrowed, not owned". A recursive tree walk that only reads its nodes stays `[Borrowed]`;
  a method that releases its parameter at the bottom of the recursion is `[Owns]`.
- **Public API** still declares its attributes, as a Rust signature does: its callers are elsewhere. When a public
  member's body implies an attribute its signature lacks, Patina reports [PAT042](rules/PAT042.md) (Info), whose code
  fix adds them.

```csharp
void Pump()
{
    var stream = File.OpenRead(path);
    Close(stream);             // given away: Close owns it now
}

void Close(Stream s) => s.Dispose();                        // [Owns] inferred: no PAT007, nothing to write

static Node Build(in Arena arena, int depth)                // [return: RegionOf(nameof(arena))] inferred
    => depth == 0 ? arena.New<Node>(0) : arena.New<Node>(depth, Build(arena, depth - 1), Build(arena, depth - 1));
```

## Examples

### Leaks and early exits

```csharp
var s = File.OpenRead(path);            // PAT001: 's' may leak: not released on the early return
if (s.Length == 0) return;
s.Dispose();

using var ok = File.OpenRead(path);     // fine: 'using' releases it on every path
```

### Use after give

```csharp
var s = File.OpenRead(path);
using var reader = new StreamReader(s); // the manifest says StreamReader(Stream) takes ownership
s.ReadByte();                           // PAT002: 's' is used after it was given away
```

### Pooled buffers

```csharp
byte[] buf = ArrayPool<byte>.Shared.Rent(4096);
try { Fill(buf); }
finally { ArrayPool<byte>.Shared.Return(buf); }
buf[0] = 0;                             // PAT002: 'buf' is used after it was released

var arr = ArrayPool<int>.Shared.Rent(16);
if (flag) ArrayPool<int>.Shared.Return(arr);
ArrayPool<int>.Shared.Return(arr);      // PAT004: 'arr' may already have been released

readonly ArrayPool<byte> _private = ArrayPool<byte>.Create();
var rented = _private.Rent(256);
ArrayPool<byte>.Shared.Return(rented);  // PAT011: rented from '_private' but returned to 'ArrayPool<byte>.Shared'
```

A rental remembers its pool when Patina can be sure of the pool's identity: a static member such as
`ArrayPool<T>.Shared`, or a field or local initialized in its declaration with `ArrayPool<T>.Create()`, `new`, or
`.Shared`. Pools passed in as parameters or assigned elsewhere are not compared, so PAT011 never guesses.

### Views into owned buffers

A `Span<T>`, `Memory<T>`, `ArraySegment<T>`, or pointer derived from an owned buffer is a borrow of it: it is
valid only while the buffer is.

```csharp
var buf  = ArrayPool<byte>.Shared.Rent(256);
var span = buf.AsSpan(0, 16);
ArrayPool<byte>.Shared.Return(buf);
span[0] = 1;                            // PAT002: 'span' points into 'buf', which was released

Memory<byte> Payload()
{
    using var owner = MemoryPool<byte>.Shared.Rent(16);   // PAT021: released while its view escapes
    return owner.Memory;
}
```

Plain `new byte[n]` arrays, `stackalloc`, and spans over them need nothing: the GC (or the stack) frees them.

An `[InvalidatesBorrows]` method (an arena's `Reset()`) invalidates every view into its receiver without releasing
it: using one afterwards is PAT002/PAT003 ("which was reset").

### Allocators

A value returned by an `[AllocatedFrom]` method (a pool's `New()`, or `pool.New(n)`, which names its
pool argument) is owned, and linked to the allocator it was allocated from when this method owns that allocator: one it
created, an `[Owns]` parameter, or a local `ArrayPool<T>` from `.WithLimit(n)` or `ArrayPool<T>.Create(...)`, whose
lifetime is the method. The allocator must outlive it:

```csharp
var pool = new NativeArrayPool<int>(capacity: 4, slotLength: 16);
var slot = pool.New();
pool.Dispose();                         // PAT025: 'pool' is released while 'slot', allocated from it, is still live

NativeArray<int> Make()
{
    using var pool = new NativeArrayPool<int>(capacity: 4, slotLength: 16);
    return pool.New();                  // PAT025: returned, and 'pool' is disposed as the method returns
}
```

An allocator that is a parameter, field, or static outlives the call and is not judged. See
[Annotations](Annotations.md#allocators).

### Arena regions

`[ArenaObject]` values (objects an arena's `[return: RegionOf]` method hands out) aren't owned: they can be shared
freely within their arena's region, and must not outlive it. The region is the arena local's block (or the `try` block
whose `finally` resets it), so the check is lexical and needs no lifetime annotations:

```csharp
using var arena = new Arena();
var node = Node.New(arena, null, null);
s_last = node;                          // PAT032: ... can't be stored in static 's_last', which outlives it
Task.Run(() => node.Check());           // PAT032: ... can't be captured by a task that outlives it
```

See [Annotations](Annotations.md#arena-regions), [PAT032](rules/PAT032.md) and [PAT033](rules/PAT033.md).

### Native memory

```csharp
byte* p = (byte*)NativeMemory.Alloc(64);
NativeMemory.Free(p);
p[0] = 1;                               // PAT002: 'p' is used after it was released
NativeMemory.Free(p);                   // PAT004: 'p' may already have been released
```

For objects in native memory behind checked handles, see [Native objects](NativeObjects.md).


### Borrowed values must not be released

```csharp
void Close(Stream s) => s.Dispose();             // PAT007: 's' is borrowed

void Close([Owns] Stream s) => s.Dispose();      // fine: the method owns it
```

### Returning a `using` variable

```csharp
Stream Open(string path)
{
    using var conn = File.OpenRead(path);
    return conn;                                 // PAT009: disposed at the end of the scope
}

using var fs = File.OpenRead(path);
using var reader = new StreamReader(fs);         // fine: the wrapper is disposed first
```

### Escapes and aliases

```csharp
_cache.Add(File.OpenRead(path));                 // PAT005: escapes to a collection (unless _cache is [Owns])

var s = File.OpenRead(path);
Task.Run(() => Process(s));                      // PAT005: the lambda keeps it, and nothing releases it

var a = File.OpenRead(path);
var b = a;                                       // PAT010: write Own.Give(a)

File.OpenRead(path).CopyTo(destination);         // PAT008: discarded without being released
```

### Lambdas and local functions

Each lambda and local function is checked as its own method. Where it is created (a lambda) or called (a local
function), it uses everything it captures:

```csharp
var s = File.OpenRead(path);
s.Dispose();
Action read = () => s.ReadByte();                // PAT002: captures a disposed stream

var t = File.OpenRead(path);
Task.Run(() => t.Dispose());                     // fine: the lambda takes it, so it owns it

var u = File.OpenRead(path);
Close();                                         // fine: the local function releases it
void Close() => u.Dispose();
```

A function *takes* a captured value when it releases it, hands it to an `[Owns]` parameter, or stores it. A lambda
that only borrows a value it captured (and outlives the method) is PAT005. A `using` variable stays the `using`
scope's to dispose.

A lambda that borrows a capture and escapes (returned, stored, subscribed, or run later without being awaited) must
not outlive it:

```csharp
var log = File.OpenWrite(path);
Task.Run(() => log.WriteByte(1));                // runs later, borrowing 'log' (with or without '_ =')
log.Dispose();                                   // PAT021: the task may still use it

using var s = File.OpenRead(path);
return () => s.ReadByte();                       // PAT021: 's' is disposed when the method returns
```

Storing the lambda in the value it captures (`w.Hook = _ => w.Poke();`) is not an escape: the delegate lives and
dies with `w`. A hook put back in a `finally` before the value is released (`Hooks.Current = previous;`, or `-=` of a
delegate local) ends the escape there. See [PAT021](rules/PAT021.md).


## Design principles and limits

- **Prefer silence to a false positive.** Values passed somewhere Patina can't follow are marked *Escaped* and never reported. This covers aliases through ternaries, generic storage like `Task.FromResult`, `ref` arguments, method groups, and the outputs of a `Deconstruct` call. A pattern alias (`s is FileStream f`, a `case FileStream f:`) is followed as another name for `s`'s value, unless it could go stale: `f` written again, `s` written more than once, either passed by `ref`, or `f` read in a lambda or local function. A tuple written out and deconstructed (`var (a, b) = (x, y)`) is followed: each target is assigned its element. Paths that end in `throw` are not leak paths.
- **Opt-in by type.** Field rules (PAT005 on fields, PAT007 on fields) apply only to ownership-aware types: those marked `[Owned]` or declaring an `[Owns]` member.
- **`using` is trusted.** Compiler-generated disposal is never reported as a double release.
- **Exceptions:** a `catch` block starts from every point in its `try` where an operation may throw (a call, a creation, a property, an element access, an `await`), so a value opened in the `try` and not released in a `catch` that returns is PAT001. Creating an object whose constructor only stores its arguments is not such a point: a record's positional constructor, an implicit one, or one whose body is only `Member = parameter;` into the type's own fields or auto-properties of the same type, in a type with no field or property initializers and no static constructor, whose base constructor is the same kind. An exception leaving a `using` (or other `try`/`finally`) inside the `try` runs the `finally` first.
- **Array elements and raw pointers:** Patina doesn't track owned values stored in array elements (`arrays[i] = ArrayPool<int>.Shared.New(16)`) or behind raw pointers (`*p = handle`). A value leaked from an array slot, or overwritten in one, isn't reported. Use an `[Owns]` collection, which Patina does follow, when the elements must be released.
- **Not covered:** soundness against `unsafe` code, reflection, or `Unsafe.As`; analyzing other assemblies' IL (use the manifest); callbacks run later by APIs Patina doesn't know (`Thread`, `Timer`); a span from a growable buffer used after the buffer reallocates. An `out` value is owned where it is declared (`[Owned] out`, `argN=owned`), inferred for a method whose callers Patina can all see, or taken out of an `[Owns]` collection; a public library method that declares nothing hands back an untracked value.

A false-positive corpus of idiomatic code (BCL-style pooled buffers, `System.IO.Pipelines`-style segments, ASP.NET Core-style middleware and `HttpClient` use, standard dispose patterns) must produce zero diagnostics in CI. Any false positive found in the wild becomes a corpus test before it is fixed.
