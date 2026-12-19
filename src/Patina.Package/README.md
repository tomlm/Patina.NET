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

## What's in it

| Part | What it does |
| --- | --- |
| Analyzer | The ownership analysis, `[NoGC]` allocation checking, and 54 rules (PAT001–PAT056, PAT900) |
| Generators | `Dispose`/`DisposeAsync` from `[Owns]` fields (reverse order, idempotent, AOT safe); factories that run real constructors on recycled `[Recyclable]`/`[ArenaObject]` objects; handles for `[NativeObject]` structs |
| Code fixes | Add `using`, release in `finally`, mark `[Owns]`, insert `Own.Give`, generate `Dispose`, and more; all with Fix All |
| Manifest | Ownership facts for BCL APIs; add a `*.patina.txt` to describe any other library, or ship one inside it |
| Attributes | `[Owns]`, `[Owned]`, `[OwnsWhen]`, ... and the `Own` helper, generated into your project as internal types: no dependency |

Requires a C# compiler from Roslyn 4.8 or later (Visual Studio 2022 17.8, .NET 8 SDK).

## Changes in 4.0

- **No more Patina.Annotations dependency.** Patina.NET writes the attributes and the `Own` helper into your project
  as internal types, so it is the only package you need. Remove any `Patina.Annotations` reference: your code doesn't
  change. Its final release (4.0) warns (PATINA001) until you do.
- **A development dependency:** nothing of Patina.NET reaches your package's consumers.
- **Annotations only:** `<PatinaAnalyze>false</PatinaAnalyze>` keeps the attributes and generators without the analyzer.
- **`Own.Give` on netstandard2.0 or .NET Framework** needs the `System.Runtime.CompilerServices.Unsafe` package.

[All changes](https://github.com/tomlm/Patina.NET#changes)

## Related packages

- [Patina.Runtime](https://www.nuget.org/packages/Patina.Runtime): array pools (`ArrayPool<T>.New`), object pools
  (`ObjectPool<T>`) and arenas (`Arena`) whose allocations these rules check.
- [Patina.Runtime.Native](https://www.nuget.org/packages/Patina.Runtime.Native): the same pools and arenas over native
  memory.
- [Patina.Testing](https://www.nuget.org/packages/Patina.Testing): `AllocationAssert.None`, the run-time check behind
  `[NoGC]`, for test projects.

## Documentation

- [Patina.NET](https://github.com/tomlm/Patina.NET): overview, quick start, and [rules and configuration](https://github.com/tomlm/Patina.NET#rules-and-configuration)
- [What Patina checks without annotations](https://github.com/tomlm/Patina.NET/blob/main/docs/Analysis.md)
- [Annotations](https://github.com/tomlm/Patina.NET/blob/main/docs/Annotations.md): ownership transfer, owner types
- [The `Own` helper](https://github.com/tomlm/Patina.NET/blob/main/docs/OwnHelper.md): `Own.Give` and the other explicit hand-offs, and why C# needs them
- [Generated Dispose](https://github.com/tomlm/Patina.NET/blob/main/docs/GeneratedDispose.md)
- [NoGC](https://github.com/tomlm/Patina.NET/blob/main/docs/NoGC.md): compile-time allocation checking
- [Ownership manifest](https://github.com/tomlm/Patina.NET/blob/main/docs/Manifest.md)
- [Rules](https://github.com/tomlm/Patina.NET/blob/main/docs/rules/README.md): every diagnostic, with examples and fixes
