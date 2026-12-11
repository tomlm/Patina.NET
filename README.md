[![Build and Test](https://github.com/tomlm/Patina.NET/actions/workflows/BuildAndRunTests.yml/badge.svg)](https://github.com/tomlm/Patina.NET/actions/workflows/BuildAndRunTests.yml)[![NuGet](https://img.shields.io/nuget/v/Patina.NET.svg)](https://www.nuget.org/packages/Patina.NET)

![Logo](https://raw.githubusercontent.com/tomlm/Patina.NET/refs/heads/main/icon.png)

# Patina.NET

<!-- Add screenshot.gif at the repo root, then restore:
![Screenshot](https://raw.githubusercontent.com/tomlm/Patina.NET/refs/heads/main/screenshot.gif)
-->

**Compile-time ownership checking for .NET.** Patina is a Roslyn analyzer and source generator that brings Rust-style move and borrow rules to the resources .NET developers already manage by hand: **disposables**, **pooled buffers**, and **native memory**.

---

## Why Patina

"Who disposes this?" is one of the most common unanswered questions in a .NET codebase.

- **Disposable leaks and double disposes.** Factory methods, ownership handed to constructors, and disposables stored in fields all blur who is responsible. CA2000 and CA2213 are noisy and miss many of these cases.
- **Pooled buffer misuse.** `ArrayPool<T>.Rent` without `Return`, use after `Return`, and double `Return` corrupt data far from the bug.
- **Native lifetimes.** `NativeMemory.Alloc`, `Marshal.AllocHGlobal`, `SafeHandle`, and `IMemoryOwner<T>` are C-style lifetimes with no compiler help.

Underneath all three is the same problem. .NET's garbage collector manages memory for you, but not everything else.
Files, sockets, handles, and connections must be released on time, and fast code goes further: it rents buffers from
pools, slices `Span`s instead of copying, and allocates native memory, all to keep the GC out of the hot path. Each of those hands a lifetime back to you, and
with it the classic C bugs: leaks, use after free, double free, and dangling views into memory that was already
returned. The compiler doesn't help, and these bugs rarely crash. They leak under load or corrupt data far from the
cause.

Rust showed that this class of bug can be stopped at compile time, at no run-time cost, with one rule: **every value
has exactly one owner, everyone else borrows it, and the owner releases it exactly once or moves it to a new owner.**
Patina brings that model to C# as an analyzer. It is not Rust's guarantee (C# can copy and alias where no analyzer can
see, and Patina stays silent rather than guess), but it catches the common mistakes where they are made, in the
editor and at build time.

Patina makes ownership **stated and checked, not guessed**. Most code needs no annotations at all; where intent is ambiguous, one attribute says it.

## How it works

Every tracked value has **exactly one owner** at a time; everyone else only **borrows** it. The owner must **release** the value exactly once, or **move** it to a new owner, on every control-flow path.

| Term | Meaning | C# surface |
| --- | --- | --- |
| **Owner** | The one local, field, or parameter responsible for releasing the value | `using var`, `[Owns]` field, `[Owns]` parameter |
| **Borrow** | Temporary use that must not release or keep the value | any unannotated parameter |
| **Move** | Transfer of ownership; the source is dead afterward | `Own.Move(x)`, passing to an `[Owns]` parameter, `return x` |
| **Release** | Ends the lifetime | `Dispose`, `DisposeAsync`, `ArrayPool.Return`, `NativeMemory.Free`, `[Releases]` methods |

Under the hood, Patina runs a flow-sensitive dataflow analysis over Roslyn's control-flow graph for every method, lambda, and local function. It follows each owned variable through the states *Unassigned, Live, Moved, Released, Escaped*. States combine at control-flow joins, so Patina can tell "definitely used after release" (an error) from "possibly used after release" (a warning). Behavior of library code comes from annotations and an ownership manifest, never from analyzing other assemblies' IL.

## Quick start

```shell
dotnet add package Patina.NET
```

Patina ships as three packages:

| Package | Contents | Use it when |
| --- | --- | --- |
| **`Patina.NET`** | The analyzers, the `Dispose` generator, and code fixes; depends on `Patina.Annotations` | You want ownership checked in your code |
| **[`Patina.Annotations`](https://github.com/tomlm/Patina.NET/tree/main/src/Patina.Annotations)** | `[Owned]`, `[Owns]`, `[Borrowed]`, `[Releases]`, `[OwnsWhen]`, and the `Own` helper. No dependencies. | You publish a library and want to declare its ownership contract without making your consumers run the analyzer |
| **[`Patina.Runtime`](https://github.com/tomlm/Patina.NET/tree/main/src/Patina.Runtime)** | `ValueBuffer<T>`, `PooledBuffer<T>`, `PooledList<T>`: pooled buffers in one line (optional, net8.0+) | You want the rent/try/finally/return idioms replaced by types Patina checks |

Library authors can annotate a public API with just `Patina.Annotations`. Consumers who use `Patina.NET` get those
contracts checked automatically, because the analyzer reads the attributes from referenced assemblies.

`Patina.NET` contains:

| Part | Where it goes | What it does |
| --- | --- | --- |
| `Patina.Analyzers.dll` | `analyzers/dotnet/cs` | The ownership analysis and all rules |
| `Patina.Generators.dll` | `analyzers/dotnet/cs` | Generates `Dispose`/`DisposeAsync` from `[Owns]` fields |
| `Patina.CodeFixes.dll` | `analyzers/dotnet/cs` | IDE code fixes, with Fix All |

It requires a C# compiler from Roslyn 4.8 or later (Visual Studio 2022 17.8 / .NET 8 SDK). The annotations target `netstandard2.0`, so any modern target framework works.

Build your project. Common BCL resources (streams, readers and writers, sockets, processes, HTTP responses, `CancellationTokenSource`, timers, `SafeHandle`, pools, native memory) are tracked immediately, with no annotations.

## Features

- **Leak detection** on every control-flow path: early returns, `switch`, `goto`, loops, `try`/`catch`/`finally`, `using` declarations and statements, `await using`, iterators, `async` methods, lambdas, and local functions.
- **Use after move or release**, split into definite errors (PAT002) and possible warnings (PAT003).
- **Double release** of disposables, pool rentals, and native memory.
- **Escape analysis**: owned values stored in unowned fields, statics, collections, boxes, or kept by lambdas.
- **Owner types**: a type's `[Owns]` fields must be released on every path of its `Dispose`/`DisposeAsync`. This understands the `Dispose(bool)` pattern, helper methods, inheritance, and `if (_disposed) return;` guards.
- **Borrow checking**: releasing a value you only borrowed is reported.
- **Discarded ownership**: `File.OpenRead(p).CopyTo(dest)`, `_ = CreateThing()`, and fire-and-forget timers.
- **Moves you can see**: implicit aliasing (`var b = a;`), moves out of `using` scopes, and moves repeated inside loops.
- **Try-patterns**: `bool TryAdd([OwnsWhen(true)] Stream s)` moves ownership only on the success branch, like `[NotNullWhen(true)]` for nullability.
- **Pools and native memory**: `ArrayPool<T>`, `MemoryPool<T>`, `NativeMemory`, and `Marshal` allocation are first-class.
- **Generated destruction**: write `public partial void Dispose();` and Patina writes the body from your `[Owns]` fields. It releases them in reverse declaration order, is idempotent, and is AOT safe.
- **Extensible**: teach Patina about any library with a one-line-per-API manifest file.
- **Code fixes** for most rules, each with Fix All: add `using`, release in a `finally` block, add the missing release to `Dispose`, implement or generate `Dispose`, mark a field or parameter `[Owns]`, insert `Own.Move`, and more.
- **Low noise by design**: when the analysis can't follow a value, it stays silent rather than guessing.

## Examples

### Leaks and early exits

```csharp
var s = File.OpenRead(path);            // PAT001: 's' may leak: not released on the early return
if (s.Length == 0) return;
s.Dispose();

using var ok = File.OpenRead(path);     // fine: 'using' releases it on every path
```

### Use after move

```csharp
var s = File.OpenRead(path);
using var reader = new StreamReader(s); // the manifest says StreamReader(Stream) takes ownership
s.ReadByte();                           // PAT002: 's' is used after it was moved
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

### Native memory

```csharp
byte* p = (byte*)NativeMemory.Alloc(64);
NativeMemory.Free(p);
p[0] = 1;                               // PAT002: 'p' is used after it was released
NativeMemory.Free(p);                   // PAT004: 'p' may already have been released
```

### Passing ownership to another object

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

### Collections that own their elements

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
var b = a;                                       // PAT010: write Own.Move(a)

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

### Try-patterns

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

### Custom pools and release methods

```csharp
sealed class BufferPool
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

## Patina.Runtime: pooled buffers in one line

`Patina.Runtime` is a separate, optional package (net8.0, NativeAOT- and trim-safe, no allocations on the fast path)
with three `[Owned]` types that replace the rent/try/finally/return ceremony. Patina checks them with its ordinary
rules; there is nothing special about them.

```csharp
// Instead of stackalloc-if-small-else-rent with a try/finally:
using var chars = new ValueBuffer<char>(utf8.Length);   // inline up to 512 bytes, rented above
int written = Encoding.UTF8.GetChars(utf8, chars.Span);

// Instead of ArrayPool<byte>.Shared.Rent + try/finally/Return (works across await):
using var buffer = new PooledBuffer<byte>(81920);
while ((read = await stream.ReadAsync(buffer.Memory)) > 0) { ... }

// A growable list over pooled arrays; growth returns the old array:
using PooledList<int> ids = [1, 2, 3];
ids.Add(4);
```

| Type | What it is |
| --- | --- |
| `ValueBuffer<T>` | `ref struct` scratch space of exactly `Length` elements; inline when `T` has no references and fits in 512 bytes, rented otherwise. Its `Span` cannot be returned (the compiler refuses). |
| `PooledBuffer<T>` | A struct over an `ArrayPool<T>.Shared` rental: `Span`, `Memory`, `Segment`. Crosses `await`, and can be an `[Owns]` field (`[Owned(AutoDispose = true)]` releases it). |
| `PooledList<T>` | A growable pooled list with collection-expression support. |

What Patina reports on them: a forgotten `using` (PAT001), use after `Dispose` or after handing the buffer to an
`[Owns]` parameter (PAT002), disposing twice (PAT004), `var copy = buffer;` (PAT010, since both copies would return the
same array), a `Memory`/`Segment` that outlives its buffer (PAT021), and a `PooledList<T>` passed by value to a
method that could grow its copy (PAT024, Info). To hand a buffer to a callee that takes
`[Owns]`, declare it without `using` and pass it; to let a callee grow a `PooledList<T>`, pass it by `ref` (and release
it in `finally`, because C# cannot pass a `using` variable by `ref`).

In Debug builds the package turns on debug guards: arrays are poisoned as they go back to the pool, and returning one
twice throws. Set `<PatinaRuntimeDebugGuards>` to `false` or `true` to override; with the switch off (the default
outside Debug) the guard code is trimmed away. Benchmarks are in
[benchmarks/Patina.Benchmarks](https://github.com/tomlm/Patina.NET/tree/main/benchmarks/Patina.Benchmarks): the types
cost the same as the hand-written idioms (`ValueBuffer` pays for zeroing its inline storage when it rents, unless the
caller uses `[SkipLocalsInit]`).

## Generated dispose

Declare the method and let Patina write it, like Rust's generated `Drop`:

```csharp
[Owned]
public sealed partial class PtySession : IDisposable
{
    [Owns] readonly SafeFileHandle _handle;
    [Owns] readonly Stream _stream;
    readonly ILogger _log;                       // not [Owns]: never disposed

    public partial void Dispose();
    partial void OnDisposing();                  // optional hook, runs first
}
```

Generated `PtySession.Patina.g.cs`:

```csharp
partial class PtySession
{
    private int _patinaDisposed;

    public partial void Dispose()
    {
        if (Interlocked.Exchange(ref _patinaDisposed, 1) != 0) return;
        OnDisposing();
        this._stream?.Dispose();
        this._handle?.Dispose();
    }

    private bool IsDisposed => Volatile.Read(ref _patinaDisposed) != 0;

    private void ThrowIfDisposed()
    {
        if (IsDisposed) throw new ObjectDisposedException(GetType().FullName);
    }
}
```

| You write | Patina generates |
| --- | --- |
| `public partial void Dispose();` | `Dispose` |
| `public partial ValueTask DisposeAsync();` | `DisposeAsync`. Async-disposable fields are awaited and the rest disposed, then `GC.SuppressFinalize(this)`. |
| `[Owned(AutoDispose = true)]` | `Dispose`, plus `DisposeAsync` when a field is async-disposable, and the matching interfaces. Use this on types derived from a disposable base. |
| Your own `Dispose` body | Nothing. PAT006 checks your code instead. |

- **Order:** `[Owns]` fields are released in reverse declaration order, after `OnDisposing()`. Across partial files, order is by file path, then position.
- **Idempotent:** an `Interlocked` flag makes the second call a no-op (classes; see the note below).
- **Release by field type:**
  - `IDisposable` or `IMemoryOwner<T>`: `Dispose()`.
  - A collection of disposables (`List<T>`, `Dictionary<K, V>`, arrays, ...): every element, `foreach (var item in field) item?.Dispose();` (awaited in `DisposeAsync` when the elements are async-disposable).
  - Pooled array: `pool.Return(field)`, using `[Owns(Pool = nameof(_pool))]`, or `ArrayPool<T>.Shared` by default.
  - `void*` or `nint`: `NativeMemory.Free`, plus a finalizer. This is the only case that gets one.
  - Anything else: `[Owns(Release = nameof(Close))]`, naming a method on the field's type or a method of the owner that takes the field.
- **Inheritance:**
  - Sealed types get a plain `Dispose()`.
  - Unsealed types get the standard pattern: `Dispose()` calling `protected virtual Dispose(bool)`, plus `DisposeAsyncCore()`.
  - Types derived from a disposable base override `Dispose(bool)` and call `base.Dispose(disposing)` last.
- **Safe output:** no reflection and no IL weaving, so the output is AOT and trim safe. It emits `#nullable enable` and `[GeneratedCode("Patina", …)]`.

> **Structs** get no idempotence flag. Adding a field to a partial struct makes the compiler warn about field
> ordering in your own declaration, and readonly structs can't set one anyway.

The analyzer reports problems with a generation request (PAT013–PAT016) using the same model the generator uses, so the diagnostics always match what gets generated.

## Annotations

All in namespace `Patina`. The analyzer matches them by name, so you may also declare your own copies (as with nullable attributes).

| Attribute | Targets | Meaning |
| --- | --- | --- |
| `[Owned]` | class, struct, interface | Values of this type are tracked |
| `[Owned(AutoDispose = true)]` | partial class or struct | Generate disposal from `[Owns]` fields |
| `[return: Owned]` | method | The caller receives ownership of the return value |
| `[return: Borrowed]` | method, property | The caller receives a borrow (overrides the factory-name convention) |
| `[Owns]` | parameter | The callee takes ownership; the caller's variable is moved |
| `[Owns]` | field, auto-property | The containing type owns the value (for a collection of disposables, every element) and must release it in `Dispose` |
| `[Owns(Pool = …, Release = …)]` | field | How generated `Dispose` releases this field |
| `[Borrowed]` | parameter, field | Explicit borrow; documents intent |
| `[Releases]` | method | Calling it releases the receiver (`Close()`, `Shutdown()`) |
| `[Releases(nameof(param))]` | method | Calling it releases the named argument (a custom pool's `Return`) |
| `[OwnsWhen(bool)]` | parameter | The callee takes ownership only when the method returns that value (try-patterns) |

```csharp
public static class Own
{
    public static T Move<T>(T value);                 // move to a new owner; the source is dead afterward
    public static T Take<T>(ref T? location);         // move that also clears the source (null, or default for a struct)
    public static T Escape<T>(T value);               // move to an owner Patina can't see; the source is dead afterward
    public static T Claim<T>(T value);                // take ownership from an API that doesn't declare it
    public static void Forget<T>(T value);            // deliberate leak: still usable, never released
}
```

For code Patina can't see into, such as an unannotated library or a background handler, ownership crosses the
boundary explicitly:

| You write | Meaning | Afterwards |
| --- | --- | --- |
| `var c = Own.Claim(repo.GetConnection());` | The API gave you ownership but doesn't declare it | `c` is owned: leaks, double releases, and use-after-release are checked |
| `foo(Own.Move(x))` | `foo` takes it, even though it doesn't declare `[Owns]` | `x` is dead; no PAT008 for the hand-off |
| `list.Add(Own.Escape(x))` | Something Patina can't see will release it | `x` is dead: using it again is PAT002/PAT003 |
| `Own.Forget(x)` | Nobody will release it, on purpose | `x` stays usable; releasing it is PAT017 |

`Own.Claim` and `Own.Move` into an unannotated parameter are assertions Patina can't verify. When the API is
yours, prefer `[return: Owned]` or `[Owns]`, and for a library add a manifest line: one declaration covers every
caller. A claim that contradicts what Patina knows (a declared borrow, a borrowed parameter, a field) is PAT018.
Every unverified assertion is listed as PAT019 (Info): set `dotnet_diagnostic.PAT019.severity = warning` to review
them all, or `error` to forbid them, the way a Rust codebase audits `unsafe`.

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

**Default conventions** keep most code annotation-free:

- `new` of a tracked type, or a collection expression of one (`PooledList<int> xs = [1, 2];`), creates an owned value.
- Methods named `Create*`, `Open*`, `Rent*`, `Build*`, or `Clone*`, and static (non-extension) methods returning a tracked type, return owned values. For `Task<T>`/`ValueTask<T>`, this applies to the awaited result.
- Properties and other instance methods return borrows.
- Parameters are borrows unless `[Owns]`.
- `return x` moves `x` to the caller.

## Diagnostics

All rules are in category `Ownership` and configurable through `.editorconfig`. Each has a page under [`docs/rules`](https://github.com/tomlm/Patina.NET/tree/main/docs/rules) with examples and fixes, linked from the diagnostic itself.

| ID | Default | Fires when |
| --- | --- | --- |
| PAT001 | Warning | An owned value is still Live on some path to exit, or is overwritten while Live |
| PAT002 | Error | A value is used after it was moved or released, on every path |
| PAT003 | Warning | A value is used after it was moved or released, on some path |
| PAT004 | Error | A value is released again after a release on some path |
| PAT005 | Warning | An owned value escapes to storage that doesn't own it: a non-`[Owns]` field of an ownership-aware type, a static, a collection that is not `[Owns]`, a box, or a lambda that keeps it |
| PAT006 | Warning | An `[Owns]` member isn't released on every path of `Dispose`/`DisposeAsync`, or the type has no `Dispose` |
| PAT007 | Warning | A method releases a value it only borrowed |
| PAT008 | Warning | An owned result is discarded, used once as a temporary, or passed to a parameter that only borrows it |
| PAT009 | Error | A `using` local is moved out of its scope (returned, stored, or handed to a new owner that outlives it) |
| PAT010 | Warning | An owned local is aliased (`var b = a;`) without `Own.Move` |
| PAT011 | Error | A rental is returned to a different pool than it came from (`ArrayPool`, or a custom pool using `[Releases]`) |
| PAT012 | Error | A value is moved inside a loop but assigned outside it |
| PAT013 | Info | Generated `Dispose` releases an async-disposable field synchronously |
| PAT014 | Error | Generated disposal was requested but can't be produced (not partial, no `[Owns]` fields, no base `Dispose(bool)` to chain to) |
| PAT015 | Error | `[Owns(Pool = …)]` or `[Owns(Release = …)]` names a missing or wrongly shaped member |
| PAT016 | Warning | An `[Owns]` field's type has no known release method |
| PAT017 | Warning | A value marked with `Own.Forget` is released |
| PAT018 | Warning | `Own.Claim` of something owned elsewhere: a declared borrow, a borrowed parameter, or a field |
| PAT019 | Info | Inventory of unverified assertions (`Own.Claim`, `Own.Move` into an unannotated parameter); raise it to review or forbid them |
| PAT021 | Warning | A value is released while something borrowing it has escaped: a view into a buffer (`Span`, `Memory`, `ArraySegment`, pointer), or a lambda that captured it (returned, stored, or run later) |
| PAT023 | Warning | A value stored in an `[Owns]` member or collection of this object is released, or handed to another owner, while the object still holds it |
| PAT024 | Info | An owned struct with mutating members (such as `PooledList<T>`) is passed by value to a parameter that only borrows it; a copy that grows returns storage the caller still uses |
| PAT900 | Warning | A line in a `*.patina.txt` manifest can't be parsed |

## Code fixes

Every fix supports Fix All (document, project, solution) and adds `using Patina;` when it needs it.

| Rule | Fixes |
| --- | --- |
| PAT001 | Declare with `using` (when the value never moves) · Release in a `finally` block, turning hand-offs into `Own.Take(ref x)` · Mark a deliberate leak with `Own.Forget` |
| PAT004 | Remove the second release (only when the first is unconditional) |
| PAT005 | Mark the destination field `[Owns]` (or the collection it was added to) · Hand off with `Own.Escape` |
| PAT006 | Release the member in `Dispose` · Implement `Dispose` · Let Patina generate `Dispose` (`[Owned(AutoDispose = true)]`) |
| PAT007 | Mark the parameter or field `[Owns]` |
| PAT008 | Keep the value in `using var <name>` |
| PAT009 | Release in a `finally` block instead of `using`, turning hand-offs into `Own.Take(ref x)` |
| PAT010 | Write `Own.Move(a)` |
| PAT011 | Return the rental to the pool it was rented from |
| PAT013 | Declare `partial ValueTask DisposeAsync()` |
| PAT014 | Make the type (and its containing types) partial |
| PAT017 | Remove the release of a value forgotten on every path |
| PAT018 | `Own.Take(ref _field)` for an `[Owns]` field · Mark the parameter `[Owns]` and write `Own.Move(p)` |

## Configuration

```ini
# .editorconfig
[*.cs]
# Disposable types declared in this project are tracked by default; set false for strict opt-in.
patina.track_source_disposables = false

# Track every IDisposable, including library types.
patina.track_all_disposables = true

# Tune any rule.
dotnet_diagnostic.PAT010.severity = suggestion
dotnet_diagnostic.PAT005.severity = none
```

## Ownership manifest

Teach Patina about any library without touching its source. Add a file ending in `.patina.txt` as an `AdditionalFiles` item:

```xml
<ItemGroup>
  <AdditionalFiles Include="ownership.patina.txt" />
</ItemGroup>
```

Each line is a documentation comment ID followed by facts:

```text
# returns=owned | borrowed | rental
# argN=owns | borrows | releases | releases-rental | owns-unless:<param> | owns-if:<param> | owns-when:true|false
# this=releases
# tracked=true | false
# wrapper=true   (holds nothing of its own beyond what its constructor takes ownership of)
T:MyLib.Handle tracked=true
T:MyLib.LineReader wrapper=true
M:MyLib.Native.Open returns=owned
M:MyLib.Native.Close(System.IntPtr) arg0=releases
M:MyLib.Wrapper.#ctor(System.IO.Stream,System.Boolean) arg0=owns-unless:leaveOpen
M:MyLib.Connection.Shutdown this=releases
```

A `wrapper=true` type built over a value it does not get to own (a `using` local, a borrowed parameter, a field,
or `leaveOpen: true`) is a borrow: `new StreamReader(s).ReadToEnd()` over a `using` stream is clean. The built-in
manifest marks `StreamReader` and `BinaryReader`; writers stay owned, because dropping one loses buffered data.

An `M:` entry without a parameter list applies to every overload. `owns-unless:leaveOpen` moves ownership only when that argument is the constant `false`; a non-constant argument is treated as an escape, so it never causes a false positive. User entries override the built-in manifest key by key. Malformed lines report PAT900.


### Manifests that ship with libraries

A library (or a separate package that describes one) can carry its manifest, and Patina picks it up from every
referenced assembly with no setup:

- `patina/Foo.patina.txt` at the root of the NuGet package that contains `Foo.dll`: one file for every target framework.
- `Foo.patina.txt` next to `Foo.dll` (a package's `lib/<tfm>/` folder, a plain DLL reference, or a referenced
  project's output), for a library whose facts differ between target frameworks.

```xml
<!-- in the library's .csproj -->
<None Include="MyLib.patina.txt" Pack="true" PackagePath="patina" />
```

A library that references Patina.Annotations needs none of this: its `[Owns]` and `[return: Owned]` attributes are
already in its metadata. Set `PatinaDiscoverManifests=false` to turn discovery off.

### Drafting a manifest: `patina manifest` (experimental)

`patina manifest -o:Foo.patina.txt Foo.dll` reads a compiled library's IL and drafts its manifest: owning
constructors (including `leaveOpen`-style conditions, constructor chaining, helper methods, and wrapped inner
objects), owned versus borrowed returns (a new value, a cached one, a field), release methods (`Close()`), and which
types hold real resources, are wrappers, or release nothing. Every line ends with the evidence for it, for a human to
review:

```text
M:System.IO.StreamReader.#ctor(System.IO.Stream,System.Boolean) arg0=owns    # passes 'stream' to this(...), which stores 'stream' in _stream, which Dispose releases (Close()) only if _closable is true, set from !'leaveOpen', with leaveOpen: false
T:System.IO.MemoryStream tracked=false    # Dispose releases nothing
```

Run over the .NET runtime's own assemblies and compared with the hand-written built-in manifest
(`-compare:bcl.patina.txt`), it reproduces 61% of its facts and contradicts 5 (3 of them deliberate policy, such as
`HttpClient` being untracked). Most of the rest cannot be seen in IL: async methods (compiled into state machines),
runtime intrinsics such as `NativeMemory`, and pool contracts. The tool lives in `src/Patina.Cli` (its command line is
[CShell](https://github.com/tomlm/CShell)'s `Cli`; options come before the assemblies) and is not packaged yet.
## Design principles and limits

- **Prefer silence to a false positive.** Values passed somewhere Patina can't follow are marked *Escaped* and never reported. This covers aliases through ternaries, generic storage like `Task.FromResult`, `ref`/`out` arguments, method groups, and pattern aliases. Paths that end in `throw` are not leak paths.
- **Opt-in by type.** Field rules (PAT005 on fields, PAT007 on fields) apply only to ownership-aware types: those marked `[Owned]` or declaring an `[Owns]` member.
- **`using` is trusted.** Compiler-generated disposal is never reported as a double release.
- **Exceptions:** a `catch` block starts from the state at the beginning of its `try`; Patina doesn't add an exception edge from every call.
- **Not covered:** soundness against `unsafe` code, reflection, or `Unsafe.As`; analyzing other assemblies' IL (use the manifest); callbacks run later by APIs Patina doesn't know (`Thread`, `Timer`); a span from a growable buffer used after the buffer reallocates; ownership through `out` parameters beyond try-patterns.

A false-positive corpus of idiomatic code (BCL-style pooled buffers, `System.IO.Pipelines`-style segments, ASP.NET Core-style middleware and `HttpClient` use, standard dispose patterns) must produce zero diagnostics in CI. Any false positive found in the wild becomes a corpus test before it is fixed.

## Building from source

```shell
dotnet build Patina.NET.slnx
dotnet test Patina.NET.slnx
dotnet pack Patina.NET.slnx -c Release           # -> artifacts/packages: Patina.NET, Patina.Annotations, Patina.Runtime

# Prove the packed packages work end to end:
dotnet build samples/Patina.Samples -p:PatinaFromPackage=true

# The sample under NativeAOT (no trim or AOT warnings allowed):
dotnet publish samples/Patina.Samples -c Release -r linux-x64 -p:PatinaAot=true

# Benchmarks: raw ArrayPool idioms against Patina.Runtime
dotnet run -c Release --project benchmarks/Patina.Benchmarks -- --filter "*"
```

```text
src/
  Patina.Annotations/     netstandard2.0: attributes and the Own helper (the Patina.Annotations package)
  Patina.Analyzers/       ownership model, manifest, dataflow, rules
    Manifest/bcl.patina.txt
  Patina.Generators/      incremental generator for Dispose/DisposeAsync
  Patina.CodeFixes/       IDE code fixes (separate: they need Roslyn Workspaces)
  Patina.Package/         packs analyzers, generator, and code fixes into Patina.NET.nupkg
  Patina.Runtime/         net8.0: ValueBuffer<T>, PooledBuffer<T>, PooledList<T> (the Patina.Runtime package)
  Patina.Cli/             the 'patina' command line (patina manifest), not packaged yet
tests/
  Patina.Analyzers.Tests/     rule tests (markup-based), model and manifest tests
  Patina.Corpus.Tests/        false-positive corpus: must stay at zero diagnostics
  Patina.Generators.Tests/    Verify snapshots, compile-and-run, diagnostics
  Patina.CodeFixes.Tests/     before/after for every fix, including Fix All
  Patina.Runtime.Tests/       inline and pooled paths, growth, clear-on-return, debug guards
  Patina.Cli.Tests/           manifest drafting from IL
benchmarks/
  Patina.Benchmarks/          BenchmarkDotNet: raw ArrayPool idioms vs Patina.Runtime
samples/
  Patina.Samples/             real-world-shaped code; builds with zero warnings
docs/
  Design Document.md
  rules/                      one page per diagnostic
```

## Roadmap

- **`patina` CLI:** package `patina manifest` (see above) as a `dotnet tool`, and add `patina annotate`, which applies
  the `[Owns]`/`[return: Owned]` code fixes to a codebase until nothing changes, leaving the judgment calls for review.
- **Phase 2, Patina.Runtime:** beyond the pooled buffers above, GC-free owned data (`Own<T>`, `OwnArray<T>`, `Gc<T>`) behind generation-checked handles, reusing the same analyzer.

The full design is in the [design document](https://github.com/tomlm/Patina.NET/blob/main/docs/Design%20Document.md).

## Prior art

- [IDisposableAnalyzers](https://github.com/DotNetAnalyzers/IDisposableAnalyzers): a mature heuristic analyzer for `IDisposable`.
- [Own.NET](https://github.com/PhysShell/Own.NET): research tool with a Rust analysis core, run as a CLI.
- CA2000/CA2213 in the .NET SDK.
- The Rust borrow checker, Swift `~Copyable`, and Mojo.

Patina's difference: ownership is *stated* (`[Owns]`, `Own.Move`, the manifest) and *checked* flow-sensitively, in the IDE, as a standard NuGet analyzer, and it covers pools and native memory.

## License

[MIT](https://github.com/tomlm/Patina.NET/blob/main/LICENSE) © 2026 Tom Laird-McConnell
