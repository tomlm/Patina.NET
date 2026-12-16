[![NuGet](https://img.shields.io/nuget/v/Patina.Annotations.svg)](https://www.nuget.org/packages/Patina.Annotations)

![Logo](https://raw.githubusercontent.com/tomlm/Patina.NET/refs/heads/main/icon.png)

# Patina.Annotations

**Declare who owns what in your API.** The attributes and `Own` helper of
[Patina](https://github.com/tomlm/Patina.NET), a Roslyn analyzer that checks Rust-style ownership of disposables,
pooled buffers, and native memory at compile time.

This package has no analyzer, and no dependencies on .NET 8+; System.Runtime.CompilerServices.Unsafe on netstandard2.0. Reference it from a library to state its ownership contract; any
consumer that uses [Patina.NET](https://www.nuget.org/packages/Patina.NET) gets that contract checked, because the
analyzer reads the attributes from referenced assemblies. Consumers that don't use Patina pay nothing: the
attributes are inert metadata and the `Own` methods are identities.

```shell
dotnet add package Patina.Annotations
```

To check your own code as well, add `Patina.NET` instead; it depends on this package.

## Attributes

| Attribute | Targets | Meaning |
| --- | --- | --- |
| `[Owned]` | class, struct, interface | Values of this type are tracked |
| `[Owned]` + `: IDisposable` | partial class or struct | With no `Dispose` of your own, Patina.NET generates one from the `[Owns]` fields |
| `[return: Owned]` | method | The caller receives ownership of the return value |
| `[return: Borrowed]` | method, property | The caller receives a borrow |
| `[Owns]` | parameter | The callee takes ownership; the caller's variable is given away |
| `[Owns]` | field, auto-property | The containing type owns the value and releases it in `Dispose` |
| `[Owns(Pool = …, Release = …)]` | field | How a generated `Dispose` releases this field |
| `[Borrowed]` | parameter, field | Explicit borrow |
| `[Releases]` | method | Calling it releases the receiver (`Close()`) |
| `[Releases(nameof(param))]` | method | Calling it releases the named argument (a custom pool's `Return`) |
| `[OwnsWhen(bool)]` | parameter | The callee takes ownership only when the method returns that value |
| `[return: AllocatedFrom]` | instance method | The caller owns the return value, allocated from the receiver: release it before the receiver |
| `[return: AllocatedFrom(nameof(pool))]` | method | The same, allocated from the argument passed for `pool` |
| `[InvalidatesBorrows]` | instance method | Calling it invalidates every span or pointer into the receiver without releasing it (`Reset()`) |
| `[NoGC]` | method, constructor, property, event, type, assembly | The code makes no GC heap allocations: Patina checks it at build time; `[NoGC(false)]` opts out of an enclosing `[NoGC]` |
| `[NoCopy]` | generic type parameter | The generic never copies values of this type, so `[Owned]` types may be used for it |
| `[Consuming]` | instance method | The method takes ownership of its receiver (`Build()`, `Complete()`): the caller's variable is given away |
| `[return: This]` | instance method | The method returns its receiver: owned when called on an owned temporary, a borrow otherwise |
| `[ArenaObject]` | class, struct | Instances live in an arena's region: shared freely inside it, never outliving it |
| `[return: RegionOf]` | method | The result lives in the region of the receiver, or of the named argument (`nameof(arena)`) |
| `[StoredIn]` | parameter | The method may keep the argument in its receiver, or in an object from the named argument's region |

## Declaring a library's contract

```csharp
using Patina;

public sealed class Connection : IDisposable
{
    // The connection owns the stream it is given: callers must not dispose it afterwards.
    public Connection([Owns] Stream transport) { ... }

    // The caller owns what this returns and must dispose it.
    [return: Owned]
    public Transaction BeginTransaction() { ... }

    // A borrow: the connection keeps it, the caller must not dispose it.
    public Stream Transport => _transport;

    public void Dispose() { ... }
}

public sealed class Registry
{
    // Takes the value only when it returns true (a try-pattern).
    public bool TryAdd(string key, [OwnsWhen(true)] Connection connection) { ... }
}
```

## The `Own` helper

| Call | Meaning |
| --- | --- |
| `Own.Give(x)` | Give to a new owner and clear `x` (to `default`); works on `using` variables, and `x` can be assigned again |
| `Own.Take(ref x)` | Take the value out and clear `x` (to `null`, or `default` for a struct) |
| `Own.Replace(ref slot, x)` | Store `x` in an owned field or element, then dispose what it held |
| `Own.Escape(x)` | Give to an owner Patina can't see |
| `Own.Claim(x)` | Take ownership from an API that doesn't declare it |
| `Own.Forget(x)` | Deliberate leak: still usable, never released |

Full documentation, the rules, and examples: [github.com/tomlm/Patina.NET](https://github.com/tomlm/Patina.NET).
