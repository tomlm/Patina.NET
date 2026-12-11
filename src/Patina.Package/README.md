[![NuGet](https://img.shields.io/nuget/v/Patina.NET.svg)](https://www.nuget.org/packages/Patina.NET)

![Logo](https://raw.githubusercontent.com/tomlm/Patina.NET/refs/heads/main/icon.png)

# Patina.NET

**Compile-time ownership checking for .NET.** A Roslyn analyzer and source generator that brings Rust-style move and
borrow rules to the resources .NET developers manage by hand: **disposables**, **pooled buffers**, and **native
memory**.

```shell
dotnet add package Patina.NET
```

Build your project. Streams, readers and writers, sockets, processes, HTTP responses, `CancellationTokenSource`,
timers, `SafeHandle`, `ArrayPool` rentals, and native memory are tracked immediately, along with the disposable types
declared in your own project. Most code needs no annotations.

## What it catches

```csharp
var s = File.OpenRead(path);            // PAT001: may leak on the early return
if (s.Length == 0) return;
s.Dispose();

var t = File.OpenRead(path);
Archive(t);                             // void Archive([Owns] Stream s): ownership moves
t.ReadByte();                           // PAT002: used after it was moved

byte[] buf = ArrayPool<byte>.Shared.Rent(4096);
ArrayPool<byte>.Shared.Return(buf);
buf[0] = 0;                             // PAT002: used after it was released

using var log = File.OpenWrite(path);
return () => log.WriteByte(1);          // PAT021: the lambda outlives the stream
```

Every value has exactly one owner, which must release it once, or move it to a new owner, on every control-flow path.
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

`Own.Move`, `Own.Take`, `Own.Escape`, `Own.Claim`, and `Own.Forget` make hand-offs explicit where a signature can't.

## Inside the package

| Part | What it does |
| --- | --- |
| Analyzer | The ownership analysis and rules PAT001–PAT024 |
| Generator | `Dispose`/`DisposeAsync` from `[Owns]` fields: reverse order, idempotent, AOT safe |
| Code fixes | Add `using`, release in `finally`, mark `[Owns]`, insert `Own.Move`, generate `Dispose`, and more; all with Fix All |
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
- [Patina.Runtime](https://www.nuget.org/packages/Patina.Runtime): `ValueBuffer<T>`, `PooledBuffer<T>`, and
  `PooledList<T>`, pooled buffers in one line, checked by these rules.

Full documentation, every rule with examples, and the design: [github.com/tomlm/Patina.NET](https://github.com/tomlm/Patina.NET).
