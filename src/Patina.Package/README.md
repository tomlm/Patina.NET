[![NuGet](https://img.shields.io/nuget/v/Patina.NET.svg)](https://www.nuget.org/packages/Patina.NET)

![Logo](https://raw.githubusercontent.com/tomlm/Patina.NET/refs/heads/main/icon.png)

# Patina.NET

**Compile-time ownership checking for .NET.** A Roslyn analyzer and source generator that brings Rust-style ownership
and borrow rules to the resources .NET developers manage by hand: **disposables**, **pooled buffers**, and **native
memory**.

```shell
dotnet add package Patina.NET
```

Build your project. Streams, readers and writers, sockets, processes, HTTP responses, `CancellationTokenSource`,
timers, `SafeHandle`, `ArrayPool` rentals, and native memory are tracked immediately, along with the disposable types
declared in your own project. Most code needs no annotations.

## Why

.NET's garbage collector manages memory for you, but not everything else. Files, sockets, handles, and connections
must be released on time, and fast code goes further: it rents buffers from pools, slices `Span`s instead of copying,
and allocates native memory, all to keep the GC out of the hot path. Each of those hands a lifetime back to you, and
with it the classic C bugs: leaks, use after free, double free, and dangling views into memory that was already
returned. The compiler doesn't help, and these bugs rarely crash. They leak under load or corrupt data far from the
cause.

Rust showed that this class of bug can be stopped at compile time, at no run-time cost, with one rule: **every value
has exactly one owner, everyone else borrows it, and the owner releases it exactly once or gives it to a new owner.**
Patina brings that model to C# as an analyzer. It is not Rust's guarantee (C# can copy and alias where no analyzer can
see, and Patina stays silent rather than guess), but it catches the common mistakes where they are made, in the
editor and at build time.

## What it catches

```csharp
var s = File.OpenRead(path);            // PAT001: may leak on the early return
if (s.Length == 0) return;
s.Dispose();

var t = File.OpenRead(path);
Archive(t);                             // void Archive([Owns] Stream s): ownership is given away
t.ReadByte();                           // PAT002: used after it was given away

byte[] buf = ArrayPool<byte>.Shared.Rent(4096);
ArrayPool<byte>.Shared.Return(buf);
buf[0] = 0;                             // PAT002: used after it was released

using var log = File.OpenWrite(path);
return () => log.WriteByte(1);          // PAT021: the lambda outlives the stream
```

Every value has exactly one owner, which must release it once, or give it to a new owner, on every control-flow path.
Patina follows each owned variable through Roslyn's control-flow graph, so it tells "definitely used after release"
(an error) from "possibly" (a warning), and stays silent where it can't follow a value rather than guessing.

## Saying what you mean

Where intent is ambiguous, one attribute says it (from [Patina.Annotations](https://www.nuget.org/packages/Patina.Annotations),
included):

```csharp
public sealed partial class Session            // Dispose is generated from the [Owns] fields
{
    [Owns] private readonly Stream _transport;
    [Owns] private readonly List<Channel> _channels = new();

    public Session([Owns] Stream transport) => _transport = transport;

    [return: Owned]
    public Channel Open() { ... }

    public partial void Dispose();
}
```

`[Consuming]` marks a method that takes ownership of its receiver (`Build()`), and `[return: This]` a fluent method
whose result carries the receiver's ownership, so `new RequestBuilder().Url("x").Build()` checks with no other
annotations. `Own.Give` (which also clears the variable it gives from), `Own.Take`, `Own.Replace`, `Own.Escape`, `Own.Claim`,
and `Own.Forget` make hand-offs explicit where a signature can't.

`[NoGC]` marks a hot path that must make no GC heap allocations, and Patina proves it at build time (PAT051-PAT054).
Set `<PatinaStrict>true</PatinaStrict>` to turn every Patina warning into a build error.

## Inside the package

| Part | What it does |
| --- | --- |
| Analyzer | The ownership analysis, `[NoGC]` allocation checking, and 52 rules (PAT001–PAT054, PAT900) |
| Generators | `Dispose`/`DisposeAsync` from `[Owns]` fields (reverse order, idempotent, AOT safe); factories that run real constructors on recycled `[Recyclable]`/`[ArenaObject]` objects; handles for `[NativeObject]` structs |
| Code fixes | Add `using`, release in `finally`, mark `[Owns]`, insert `Own.Give`, generate `Dispose`, and more; all with Fix All |
| Manifest | Ownership facts for BCL APIs; add a `*.patina.txt` to describe any other library, or ship one inside it |

Requires a C# compiler from Roslyn 4.8 or later (Visual Studio 2022 17.8, .NET 8 SDK).

## Configuration

```ini
[*.cs]
patina.track_source_disposables = false   # strict opt-in: only [Owned] and manifest types
patina.track_all_disposables = true       # or: every IDisposable, including library types
dotnet_diagnostic.PAT010.severity = suggestion
```

## Related packages

- [Patina.Annotations](https://www.nuget.org/packages/Patina.Annotations): the attributes alone, for libraries that
  declare their ownership contract without making consumers run the analyzer.
- [Patina.Runtime](https://www.nuget.org/packages/Patina.Runtime): a small allocation library checked by these rules:
  arrays (`RentedArray<T>` from `ArrayPool<T>.New`), a pool of recycled objects (`ObjectPool<T>`) and arenas
  (`Arena`).
- [Patina.Testing](https://www.nuget.org/packages/Patina.Testing): `AllocationAssert.None`, the run-time check behind `[NoGC]`, for
  test projects.
- [Patina.Runtime.Native](https://www.nuget.org/packages/Patina.Runtime.Native): the same pools and arenas over native
  memory (`NativeArrayPool<T>`, `NativeArena`, `NativeObjectPool<T>`, `[NativeObject]`, `NativeHeap`, `INativeAllocator`).

Full documentation, every rule with examples, and the design: [github.com/tomlm/Patina.NET](https://github.com/tomlm/Patina.NET).
