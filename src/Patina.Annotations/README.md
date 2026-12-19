[![NuGet](https://img.shields.io/nuget/v/Patina.Annotations.svg)](https://www.nuget.org/packages/Patina.Annotations)

![Logo](https://raw.githubusercontent.com/tomlm/Patina.NET/refs/heads/main/icon.png)

# Patina.Annotations

**Declare who owns what in your API.** The attributes and `Own` helper of
[Patina](https://github.com/tomlm/Patina.NET), a Roslyn analyzer that checks Rust-style ownership of disposables,
pooled buffers, and native memory at compile time.

**Optional.** [Patina.NET](https://www.nuget.org/packages/Patina.NET) generates these attributes into your project as
internal types, so you don't need this package to use Patina. Reference it from a library that declares its ownership
contract without running the analyzer in its own build. Any consumer that uses Patina.NET gets that contract checked,
because the analyzer reads the attributes from referenced assemblies. When a project references this package,
Patina.NET uses its types and generates nothing.

This package has no analyzer, and no dependencies on .NET 8+; System.Runtime.CompilerServices.Unsafe on netstandard2.0.

```shell
dotnet add package Patina.Annotations
```

To check your own code as well, add `Patina.NET`, which includes the attributes.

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
```

## What's in it

- **Ownership attributes:** `[Owned]`, `[Owns]`, `[Borrowed]`, `[OwnsWhen]`, `[Releases]`, `[Consuming]`,
  `[return: This]`, `[return: AllocatedFrom]`, `[InvalidatesBorrows]`, `[NoCopy]`
- **Arena regions:** `[ArenaObject]`, `[return: RegionOf]`, `[StoredIn]`
- **Allocation checking:** `[NoGC]`
- **The `Own` helper:** `Own.Give`, `Own.Take`, `Own.Replace`, `Own.Escape`, `Own.Claim`, `Own.Forget`

## Documentation

- [Annotations](https://github.com/tomlm/Patina.NET/blob/main/docs/Annotations.md): every attribute, and examples
- [The `Own` helper](https://github.com/tomlm/Patina.NET/blob/main/docs/OwnHelper.md): `Own.Give` and the other explicit hand-offs, and why C# needs them
- [NoGC](https://github.com/tomlm/Patina.NET/blob/main/docs/NoGC.md): compile-time allocation checking
- [Patina.NET](https://github.com/tomlm/Patina.NET): the analyzer and full documentation
