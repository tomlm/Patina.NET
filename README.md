[![Build and Test](https://github.com/tomlm/Patina.NET/actions/workflows/BuildAndRunTests.yml/badge.svg)](https://github.com/tomlm/Patina.NET/actions/workflows/BuildAndRunTests.yml)[![NuGet](https://img.shields.io/nuget/v/Patina.NET.svg)](https://www.nuget.org/packages/Patina.NET)

<!-- ![Logo](https://raw.githubusercontent.com/tomlm/Patina.NET/refs/heads/main/icon.png) -->

<img width="962" height="546" alt="image" src="https://github.com/user-attachments/assets/ab566398-b077-49b5-8fe3-02975f981e54" />

# Overview
**Compile-time ownership checking for .NET.** 

Patina is a Roslyn analyzer and source generator that brings Rust-style ownership and borrow rules to the resources .NET developers already manage by hand: **disposables**, **pooled buffers**, and **native memory**.

[Presentation](https://1drv.ms/p/c/8dc85127f8ce2f12/IQDlxPOIYHeETaiYexfDubagAeXxzmgSsagmzfbOJe-D3dU?e=H757bu)


---

## Why Patina

"Who is responsible for this?" is one of the most common unanswered questions in a .NET codebase.

- **Disposable leaks and double disposes.** Factory methods, ownership handed to constructors, and disposables stored in fields all blur who is responsible. CA2000 and CA2213 are noisy and miss many of these cases.
- **Pooled buffer misuse.** `ArrayPool<T>.Rent` without `Return`, use after `Return`, and double `Return` corrupt data far from the bug.
- **Native lifetimes.** `NativeMemory.Alloc`, `Marshal.AllocHGlobal`, `SafeHandle`, and `IMemoryOwner<T>` are C-style lifetimes with no compiler help.

Underneath all three is the same problem. .NET's garbage collector manages memory for you, but not everything else. Files, sockets, handles, and connections must be released on time, and fast code goes further: it rents buffers from pools, slices `Span`s instead of copying, and allocates native memory, all to keep the GC out of the hot path. Each of those hands a lifetime back to you, and with it the classic C bugs: leaks, use after free, double free, and dangling views into memory that was already returned. The compiler doesn't help, and these bugs rarely crash. They leak under load or corrupt data far from the cause.

Rust showed that this class of bug can be stopped at compile time, at no run-time cost, with one rule: **every value has exactly one owner, everyone else borrows it, and the owner releases it exactly once or gives it to a new owner.** Patina brings that model to C# as an analyzer. It is not Rust's guarantee (C# can copy and alias where no analyzer can see, and Patina stays silent rather than guess), but it catches the common mistakes where they are made, in the editor and at build time.

Patina makes ownership **stated and checked, not guessed**. Most code needs no annotations at all; where intent is ambiguous, one attribute says it.

## How it works

Every tracked value has **exactly one owner** at a time; everyone else only **borrows** it. The owner must
**release** the value exactly once, or **give** it to a new owner, on every control-flow path.

| Term | Meaning | C# surface |
| --- | --- | --- |
| **Owner** | The one local, field, or parameter responsible for releasing the value | `using var`, `[Owns]` field, `[Owns]` parameter |
| **Borrow** | Temporary use that must not release or keep the value | any unannotated parameter, a `Span` or `Memory` into a buffer |
| **Give** | Transfer of ownership; the source is dead afterward | `Own.Give(x)`, passing to an `[Owns]` parameter, `return x` |
| **Release** | Ends the lifetime | `Dispose`, `DisposeAsync`, `ArrayPool.Return`, `NativeMemory.Free`, `[Releases]` methods |

Patina follows every owned variable through Roslyn's control-flow graph, in every method, lambda, and local
function. It tells "definitely used after release" (an error) from "possibly" (a warning), and when it can't follow a
value it stays silent rather than guess.

## Quick start

```shell
dotnet add package Patina.NET
```

Build your project. It requires a C# compiler from Roslyn 4.8 or later (Visual Studio 2022 17.8, .NET 8 SDK).

Patina comes in four packages. The first works on code as it is; the others are there when you want more.

| Package | What it adds |
| --- | --- |
| **[Patina.NET](src/Patina.Package)** | The analyzer, source generators (`Dispose`, and the factories for recycled and native objects), code fixes, and the attributes and `Own` helper (generated into your project, no dependency). Checks your code with no annotations. |
| **[Patina.Runtime](src/Patina.Runtime)** | Optional: a small allocation library designed to be checked by Patina: array pools (`ArrayPool<T>.New`, which returns an owned `RentedArray<T>`), object pools (`ObjectPool<T>`) and arenas (`Arena`). |
| **[Patina.Runtime.Native](src/Patina.Runtime.Native)** | Optional: the same allocators over native memory: `NativeArrayPool<T>`, `NativeObjectPool<T>` and `NativeArena`, `[NativeObject]` structs, `NativeHeap`, and the low-level `INativeAllocator` layer. |
| **[Patina.Testing](src/Patina.Testing)** | For test projects: `AllocationAssert.None(warmUp, measured)`, the run-time check behind `[NoGC]`. |

## 1. Patina.NET - Ownership analysis 

Out of the box, Patina tracks the disposable types declared in your own project, common BCL resources (streams,
readers and writers, sockets, processes, HTTP responses, `CancellationTokenSource`, timers, `SafeHandle`, ADO.NET,
crypto), `ArrayPool` and `MemoryPool` rentals, native memory and pins, and the `Span`s and `Memory`s you slice from
them. Factory naming conventions (`Create*`, `Open*`, `Rent*`, ...) tell owned results from borrowed ones.

```csharp
var s = File.OpenRead(path);            // PAT001: 's' may leak: not released on the early return
if (s.Length == 0) return;
s.Dispose();

var t = File.OpenRead(path);
using var reader = new StreamReader(t); // StreamReader takes ownership of the stream
t.ReadByte();                           // PAT002: 't' is used after it was given away

byte[] buf = ArrayPool<byte>.Shared.Rent(256);
var span = buf.AsSpan(0, 16);
ArrayPool<byte>.Shared.Return(buf);
span[0] = 1;                            // PAT002: 'span' points into 'buf', which was released
ArrayPool<byte>.Shared.Return(buf);     // PAT004: 'buf' may already have been released

Stream Open(string path)
{
    using var conn = File.OpenRead(path);
    return conn;                        // PAT009: disposed at the end of the scope
}

var log = File.OpenWrite(path);
Task.Run(() => log.WriteByte(1));
log.Dispose();                          // PAT021: the task may still use it

void Close(Stream borrowed) => borrowed.Dispose();   // PAT007: 'borrowed' is borrowed
```

Also: double release of native memory, rentals returned to the wrong pool, owned values stored where nothing will
release them, aliasing without `Own.Give`, giving away inside loops, discarded results, and more.
**[What Patina checks without annotations →](docs/Analysis.md)**

## 2. Ownership Annotations 

When ownership crosses a boundary the defaults can't see, one attribute states it, and Patina checks both sides.
The attributes come with Patina.NET (`using Patina;`), with nothing extra to reference:

```csharp
[Owned]
public sealed partial class Session : IDisposable // no Dispose written: Patina generates it from the [Owns] fields
{
    [Owns] private readonly Stream _transport;
    [Owns] private readonly Dictionary<string, Channel> _channels = new();   // owns every element

    public Session([Owns] Stream transport) => _transport = transport;      // takes ownership

    [return: Owned]
    public Channel Open(string name) { ... }     // the caller owns the result

    public bool TryAttach(string name, [OwnsWhen(true)] Channel channel) { ... }   // keeps it only on success
}

var s = File.OpenRead(path);
using var session = new Session(s);              // 's' is given to the session
s.ReadByte();                                    // PAT002: 's' is used after it was given away
```

| Annotation | What it brings |
| --- | --- |
| `[Owns]` on a parameter | The callee takes ownership; the caller's variable is given away |
| `[Owns]` on a field or collection | The type owns it (or every element) and must release it: PAT006 checks your `Dispose`, or Patina [generates it](docs/GeneratedDispose.md) |
| `[return: Owned]` / `[return: Borrowed]` | Whether the caller owns a result, overriding the naming conventions |
| `[Owned] out` | The caller owns what the method writes to an `out` parameter (for a `bool` method, when it returns true) |
| `[OwnsWhen(bool)]` | Try-patterns: ownership is given only when the method returns that value |
| `[Releases]` | Custom release methods and pools (`Close()`, `pool.Put(buffer)`) |
| `[Owned]` | Track a type that isn't disposable, or a library type |
| `[return: AllocatedFrom]` / `[InvalidatesBorrows]` | Allocators: what a pool hands out must not outlive the pool (PAT025); an arena's `Reset()` invalidates its spans |
| `[NoCopy]` | A generic that never copies its `T`, so `[Owned]` (non-copyable) types may use it; other generics are reported (PAT026) |
| `[Consuming]` / `[return: This]` | Receiver contracts: a method that takes ownership of `this` (`Build()`, `Complete()`), and a fluent method that returns `this` with the receiver's ownership (PAT027-PAT031) |
| `[ArenaObject]` / `[return: RegionOf]` / `[StoredIn]` | Arena regions: objects from an arena are shared freely inside its region but can't leave it, through a static, a heap object, a return, a parameter that may keep them, or a task's lambda, or be used after the arena's `Reset()` (PAT032-PAT035) |
| [`Own.Give`, `Take`, `Replace`, `Escape`, `Claim`, `Forget`](docs/OwnHelper.md) | Explicit hand-offs where a signature can't say it (see [below](#the-own-helper)); PAT019 inventories the unverified ones, the way a Rust codebase audits `unsafe` |

A fluent builder needs only its receiver contracts:

```csharp
[Owned]
public sealed class RequestBuilder : IDisposable
{
    [return: This] public RequestBuilder Url(string url) { _url = url; return this; }
    [Consuming] public Request Build() { var r = new Request(_url); Dispose(); return r; }
    public void Dispose() { }
}

var request = new RequestBuilder().Url("x").Build();   // fine: the temporary flows through the chain

var b = new RequestBuilder();
b.Url("x");                                             // a borrow of b, not a second owner
b.Build();                                              // b is given to Build
b.Url("y");                                             // PAT002: 'b' is used after it was consumed by 'Build()'
```

**[Annotations →](docs/Annotations.md)** · **[The `Own` helper →](docs/OwnHelper.md)** · **[Generated Dispose →](docs/GeneratedDispose.md)**

For libraries you don't control, a one-line-per-API **[ownership manifest](docs/Manifest.md)** says the same
things, and a library can ship its manifest in its package.

### The `Own` helper

C# has no move: after you hand a value to a new owner, your variable still points at it, and a `using` you wrote for it
would dispose what the new owner now holds. `Own.Give` is the move. It hands the value on and empties the variable, so
the `using` covers every path where you still own the value (an exception, an early return) and does nothing on the
path where you gave it away:

```csharp
using var first = new Resource();
var second = await OpenSecondAsync();     // throws: the using disposes first
return new Pair(Own.Give(first), second); // succeeds: Pair owns first, and the using disposes nothing
```

| Helper | Use it when |
| --- | --- |
| `Own.Give(x)` | You hand a value on, and a `using` or `finally` would still release `x` |
| `Own.Take(ref x)` | You take a value out of a variable or field that stays in use |
| `Own.Replace(ref _field, v)` | You overwrite an owned field: the old value is disposed |
| `Own.Claim(call())` | An API gives you ownership but doesn't declare it |
| `Own.Escape(x)` / `Own.Forget(x)` | Something Patina can't see will release it / nobody will, on purpose |

**[The `Own` helper →](docs/OwnHelper.md)**

## 3. Patina.Runtime - (OPTIONAL) Classes for high performance allocations

Fast code avoids the GC by renting buffers, pooling objects and allocating from arenas, and every one of those is a
lifetime you manage by hand. Patina.Runtime replaces the rent/try/finally/return idiom, and the
hand-rolled pool, with owned types the analyzer checks like any other:

```csharp
using var buffer = ArrayPool<byte>.Shared.New(81920);   // exactly 81920 usable bytes; works across await
while ((read = await stream.ReadAsync(buffer.Memory)) > 0) { ... }

var pool = ArrayPool<byte>.Shared.WithLimit(64);        // .NET's ArrayPool, at most 64 arrays out at once
using var slot = pool.New(4096);                        // goes back to that pool; can't outlive it (PAT025)

using var arena = new Arena();                          // values and objects freed all at once by Reset()
Span<int> scratch = arena.NewArray<int>(256);
```

Exact lengths, no manual returns, zero allocations on the fast path, NativeAOT and trim safe, and debug guards that
catch double returns at run time. Patina.Runtime.Native puts the same pools and arenas over native memory.
**[Patina.Runtime →](docs/Runtime.md)** · **[Patina.Runtime.Native →](docs/NativeMemory.md)**

## 4. [NoGC] - Zero-GC islands

Mark the hot path `[NoGC]`, and Patina proves at build time that it makes no GC heap allocations: no `new` of a class,
no arrays, no boxing, no strings built at run time, no capturing lambdas, and no call to anything not known to be
allocation-free. The rest of the app allocates as usual.

```csharp
[NoGC]
public static int Count(ReadOnlySpan<byte> utf8, StatsLog log)
{
    using var chars = ArrayPool<char>.Shared.New(utf8.Length);               // pools and spans: fine
    var text = chars.Span[..Encoding.UTF8.GetChars(utf8, chars.Span)];
    var words = CountWords(text);                                            // inferred allocation-free
    log.Write($"{words} words");                                             // a handler overload: no string
    return text.ToString().Length;                                           // PAT051: builds a string
}
```

Code in the same project is inferred, so helpers need no attribute; spans, formatting, Utf8, math and Patina's
allocators are covered by the built-in manifest. `AllocationAssert.None` in Patina.Testing confirms the steady state
at run time. **[NoGC →](docs/NoGC.md)**

## Rules and configuration

Patina reports 54 rules (PAT001–PAT056 and PAT900; PAT020, PAT022 and PAT041 were never released); many have code fixes with Fix All.
**[All rules, with examples and fixes →](docs/rules/README.md)**

```ini
# .editorconfig
[*.cs]
# Disposable types declared in this project are tracked by default; set false for strict opt-in.
patina.track_source_disposables = false

# Track every IDisposable, including library types.
patina.track_all_disposables = true

# Tune any rule.
dotnet_diagnostic.PAT010.severity = suggestion
```

### Strict mode

Set `PatinaStrict` to turn every Patina warning into an error, so ownership mistakes fail the build even without
`TreatWarningsAsErrors`. It also tracks every `IDisposable` (`patina.track_all_disposables = true`).

```xml
<PropertyGroup>
  <PatinaStrict>true</PatinaStrict>
</PropertyGroup>
```

Rules that are already errors stay errors, and the Info rules (PAT013, PAT019, PAT024, PAT042, PAT045, PAT048, PAT050) keep their default. Your own
`.editorconfig` still wins, so a single rule can be relaxed (`dotnet_diagnostic.PAT010.severity = warning`).

### Annotations only

Set `PatinaAnalyze` to `false` to keep the attributes, `Own` and generated `Dispose` but leave the analyzer out of the
build: for a library that declares its ownership contract for its consumers without Patina checking its own code.
**[Where the attributes come from →](docs/Annotations.md#where-the-attributes-come-from)**

## Documentation

- [What Patina checks without annotations](docs/Analysis.md): what is tracked, the conventions, examples, and limits
  (Patina doesn't track owned values stored in array elements or behind raw pointers, so a value leaked from an array
  slot isn't reported)
- [Annotations](docs/Annotations.md): ownership transfer, owner types, owning collections, try-patterns
- [The `Own` helper](docs/OwnHelper.md): `Own.Give` and the other explicit hand-offs, and why C# needs them
- [Generated Dispose](docs/GeneratedDispose.md): `Dispose`/`DisposeAsync` written from `[Owns]` fields
- [NoGC](docs/NoGC.md): compile-time allocation checking for hot paths, and `AllocationAssert` to confirm it at run time
- [Ownership manifest](docs/Manifest.md): describing libraries, shipping a manifest, and `patina manifest`
- [Rules](docs/rules/README.md): every diagnostic, with examples and code fixes
- [Coverage](docs/coverage.md): the ownership bugs Rust prevents, and which ones Patina catches
- [Patina.Runtime](docs/Runtime.md): array pools, object pools and arenas, and debug guards
- [Pooled memory](docs/PooledMemory.md): lifetimes, the pitfalls of pooled arrays, and what Patina checks in Patina.Runtime's types
- [Recycled objects](docs/Recyclable.md): `[ArenaObject]` and `[Recyclable]` classes whose arena and pool objects are built by their real
  constructors
- [Native objects](docs/NativeObjects.md): `[NativeObject]` structs in native memory, behind generated handles, from arenas and pools
- [Patina.Runtime.Native](docs/NativeMemory.md): array pools, object pools, arenas and a heap over native memory
- [Building from source](docs/Building.md)

## Changes

### 4.0

- **No more Patina.Annotations dependency.** Patina.NET writes the attributes and the `Own` helper into your project
  as internal types, so it is the only package you need, and nothing of it ships with your assembly. Remove any
  `Patina.Annotations` reference: your code doesn't change. Its final release (4.0) keeps the same types and warns
  (PATINA001) until you do. **[Where the attributes come from →](docs/Annotations.md#where-the-attributes-come-from)**
- **Patina.NET is a development dependency,** so it never flows to your package's consumers. A library still passes
  its `[Owns]` and `[return: Owned]` contract on to them.
- **Annotations only:** `<PatinaAnalyze>false</PatinaAnalyze>` keeps the attributes, `Own` and generated `Dispose`,
  without analyzing your own code.
- **`Own.Give` on netstandard2.0 or .NET Framework** needs the `System.Runtime.CompilerServices.Unsafe` package
  (`System.Memory` brings it), which Patina.Annotations used to bring. Without it, calling `Own.Give` is a compile
  error that says so. **[More →](docs/OwnHelper.md#owngive-hand-it-on-and-empty-the-variable)**
- **A project with its own copies of the attributes** in source sets `<PatinaGenerateAnnotations>false</PatinaGenerateAnnotations>`.
- **Patina.Runtime** no longer depends on Patina.Annotations.

## Roadmap

- **`patina` CLI:** package [`patina manifest`](docs/Manifest.md) as a `dotnet tool`, and add `patina annotate`, which applies
  the `[Owns]`/`[return: Owned]` code fixes to a codebase until nothing changes, leaving the judgment calls for review.

The original implementation plan is kept for history in [docs/history](docs/history/original-design.md).

## Prior art

- [IDisposableAnalyzers](https://github.com/DotNetAnalyzers/IDisposableAnalyzers): a mature heuristic analyzer for `IDisposable`.
- [Own.NET](https://github.com/PhysShell/Own.NET): research tool with a Rust analysis core, run as a CLI.
- CA2000/CA2213 in the .NET SDK.
- The Rust borrow checker, Swift `~Copyable`, and Mojo.

Patina's difference: ownership is *stated* (`[Owns]`, `Own.Give`, the manifest) and *checked* flow-sensitively, in the IDE, as a standard NuGet analyzer, and it covers pools and native memory.

## License

[MIT](https://github.com/tomlm/Patina.NET/blob/main/LICENSE) © 2026 Tom Laird-McConnell

