# Patina — Design Document

Dec 10, 2026 · @Tom Laird-McConnell

## Overview

Patina is a Roslyn analyzer package that brings compile-time ownership checking to .NET: who owns a disposable or pooled resource, when ownership moves, and whether it is released exactly once on every path. It keeps the GC and the whole NuGet ecosystem; it only adds Rust-style move and borrow rules to the resources .NET developers already manage by hand.

The name is the joke and the pitch: a patina is the protective layer metal grows that is not rust.

### Problems it solves

- **Disposable leaks and double-disposes.** "Who disposes this?" is ambiguous in .NET today. CA2000 and CA2213 are noisy and miss factory methods, ownership passed to constructors, and disposables stored in fields.
- **Pooled buffer misuse.** `ArrayPool<T>.Rent` without `Return`, use after `Return`, double `Return`, and returning to the wrong pool corrupt data far from the bug.
- **Native lifetimes.** `NativeMemory.Alloc`, `Marshal.AllocHGlobal`, `SafeHandle`, and `IMemoryOwner<T>` are C-style lifetimes with no compiler help.

### Goals

1. Catch leaks, use-after-move, use-after-dispose, use-after-return, and double release at compile time.
2. Zero annotations for the common case: locals with `using`, factory calls, pool rentals.
3. Opt-in annotations (`[Owns]`, `[Borrowed]`, `[return: Owned]`) where intent is ambiguous.
4. Low noise: every diagnostic must be a real bug or a real ambiguity, with a code fix where possible.
5. Ship as one NuGet package; no runtime dependency in Phase 1.

### Non-goals

- Replacing the garbage collector or changing the runtime.
- Soundness against `unsafe` code, reflection, or `Unsafe.As`.
- Analyzing inside referenced library IL. Library behavior comes from an ownership manifest.
- Tracking every `IDisposable` by default. Tracked types are opt-in or manifest-listed, so existing codebases are not flooded.
- Phase 2 (`Own<T>` native ownership runtime) is designed here but built only after Phase 1 ships.

## Prior art

No existing tool combines explicit move/borrow semantics, flow-sensitive analysis, and IDE delivery as a NuGet analyzer; the closest tools each cover part of it.

| Tool | What it is | Overlap with Patina | What Patina adds |
| --- | --- | --- | --- |
| [IDisposableAnalyzers](https://github.com/DotNetAnalyzers/IDisposableAnalyzers) | Mature Roslyn analyzer on NuGet, rules IDISP001–IDISP026 | Dispose created, dispose member, don't dispose injected, don't use disposed instance | Explicit ownership model and annotations instead of heuristics; pools, `IMemoryOwner`, native memory |
| [Own.NET](https://github.com/PhysShell/Own.NET) | Early research tool: Roslyn fact extractor plus a Rust analysis core, run as a CLI or GitHub Action; no tagged release | Leaks, use after release, double release, move/borrow conflicts, pooled-buffer misuse | In-IDE diagnostics and code fixes; field and closure escape analysis; shipped as a standard NuGet analyzer |
| CA2000 / CA2213 (.NET SDK) | Built-in code-quality rules | Dispose before losing scope; disposable fields | Low-noise, flow-sensitive analysis; ownership transfer through parameters, returns, and factories |
| RS0042 `[NonCopyable]` (Roslyn repo, internal) | Flags copies of marked structs | Implicit-copy detection | Same idea generalized as PAT010 for owned values |
| Rust borrow checker, Mojo, Swift `~Copyable` | Language-level ownership | The model Patina borrows from | Brings it to existing C# without a new language or runtime |

### Guidance for the implementer

- Before building milestone 3, read IDisposableAnalyzers' source, tests, and closed issues. Its false-positive history is the best available corpus of real-world disposal edge cases; port relevant cases into Patina's false-positive corpus.
- Do not copy its heuristics. Patina's differentiator is that ownership is stated (`[Owns]`, `Own.Move`, manifest) and checked, not guessed.
- Track Own.NET's rule set for ideas, especially its buffer storage policy rules (OWN015–OWN024) and event-subscription leaks, as candidates for future Patina rules.

## Ownership model

Every tracked value has exactly one owner at a time; everyone else only borrows it. The owner must release it exactly once, or move it to a new owner, on every control-flow path.

### Terms

| Term | Meaning | C# surface |
| --- | --- | --- |
| Tracked value | A value whose lifetime Patina checks | See "What is tracked" below |
| Owner | The single local, field, or parameter responsible for releasing it | `using var`, `[Owns]` field, `[Owns]` parameter |
| Borrow | Temporary use that must not release or store the value | Any unannotated parameter; `in`, `ref`, `scoped` |
| Move | Transfer of ownership; the source is dead afterward | `Patina.Move(x)`, passing to an `[Owns]` parameter, `return x` |
| Release | Ends the lifetime | `Dispose()`, `DisposeAsync()`, `ArrayPool.Return`, `NativeMemory.Free`, `IMemoryOwner.Dispose` |
| Rental | A tracked value borrowed from a pool that must go back to the same pool | `ArrayPool<T>.Rent` result |

### What is tracked

1. Types marked `[Owned]` (class or struct implementing `IDisposable` / `IAsyncDisposable`).
2. Arrays returned by `ArrayPool<T>.Rent` (tracked as rentals, keyed to the pool expression).
3. `IMemoryOwner<T>` from `MemoryPool<T>.Rent`.
4. Pointers from `NativeMemory.Alloc*` and `Marshal.AllocHGlobal` / `AllocCoTaskMem`.
5. Any type or API listed in the ownership manifest (built-in or user-supplied).
6. Disposable types declared in the current compilation (and their subclasses), by default: the project wrote the type and `new`s it, so the value is owned. `patina.track_source_disposables = false` restores strict opt-in; a manifest `tracked=false` line opts out one type.
7. Optionally, every `IDisposable`, including library types, when `patina.track_all_disposables = true` in `.editorconfig`.

### Default conventions

These defaults make most code annotation-free. Explicit attributes always win.

- **Constructors and `new`** return an owned value to the caller.
- **Methods** named `Create*`, `Open*`, `Rent*`, `Build*`, `Clone*`, or returning a tracked type from a static factory return owned values.
- **Properties, indexers, and instance methods** not matching those names return borrowed values.
- **Parameters** are borrows unless marked `[Owns]` or listed in the manifest as taking ownership.
- **Fields** of tracked types are borrows unless marked `[Owns]`. An `[Owns]` field makes the containing type an owner and obligates its `Dispose` to release the field. `[Owns]` on a collection of disposables (`List<T>`, `Dictionary<K, V>`, arrays) owns every element, and `Dispose` releases them with a `foreach`.
- **`return x`** of an owned local moves ownership to the caller.

### Per-variable states

The flow analysis tracks each owned local through these states. They combine as flags at control-flow joins, so a value can be "maybe moved" or "maybe released".

| State | Meaning | Allowed next |
| --- | --- | --- |
| Unassigned | Declared, no tracked value yet | Assign |
| Live | Owns a tracked value | Use, borrow, move, release |
| Moved | Ownership left this variable | Reassign only |
| Released | Disposed, returned, or freed | Reassign only |
| Escaped | Stored somewhere Patina cannot follow | Nothing reported; ownership assumed transferred |
| Lent | Stored in an `[Owns]` member or collection of this object, which owns it now | Use, return (a borrow); release or move is PAT023 |

At method exit, any variable that is Live on some path is a leak. Any use of a variable that is Moved or Released on some path is an error.

## Public API

The API is a handful of attributes plus one static helper class, all in namespace `Patina`, shipped in a `netstandard2.0` assembly with no dependencies. The analyzer finds them by metadata name, so users may also define their own copies (as with nullable attributes).

### Attributes

| Attribute | Targets | Meaning |
| --- | --- | --- |
| `[Owned]` | class, struct, interface | Values of this type are tracked |
| `[return: Owned]` | method, delegate | Caller receives ownership of the return value |
| `[return: Borrowed]` | method, property | Caller receives a borrow; overrides the factory-name convention |
| `[Owns]` | parameter | Callee takes ownership; caller's variable is moved |
| `[Owns]` | field, auto-property | Containing type owns the value and must release it in `Dispose` |
| `[Borrowed]` | parameter, field | Explicit borrow; documents intent and silences inference |
| `[Releases]` | method | Calling this method releases the receiver (e.g. `Close()`, `Shutdown()`) |
| `[Releases(nameof(param))]` | method | Calling this method releases the named argument (e.g. a custom pool's `Return`) |
| `[OwnsWhen(bool)]` | parameter | Callee takes ownership only when the method returns the given bool (try-patterns), like `[NotNullWhen(true)]` |

### `Own` helper class

```csharp
namespace Patina;

public static class Own
{
    // Explicit move. Identity at runtime; the analyzer marks the source as Moved.
    public static T Move<T>(T value) => value;

    // Move that also clears the source, for fields and non-using locals.
    public static T Take<T>(ref T? location) where T : class
    { var v = location!; location = null; return v; }

    // Move to an owner Patina can't see (a background handler, a framework container, a native
    // callback). The source is dead afterwards, like Move; the result is not owned by the caller.
    public static T Escape<T>(T value) => value;

    // Take ownership from an API that doesn't declare it (the source-side counterpart of Escape,
    // like Rust's Box::from_raw). The result is tracked as owned.
    public static T Claim<T>(T value) => value;

    // Deliberate leak, e.g. process-lifetime singletons. The value stays usable; releasing it
    // afterwards contradicts the intent (PAT017).
    public static void Forget<T>(T value) { }
}
```

### Example: annotated user code

```csharp
using Patina;

[Owned]
public sealed class PtySession : IDisposable
{
    [Owns] private readonly SafeFileHandle _handle;
    [Owns] private readonly Stream _stream;
    private readonly ILogger _log;                        // borrowed: not ours to dispose

    public PtySession([Owns] SafeFileHandle handle, ILogger log)
    {
        _handle = handle;
        _stream = new PtyStream(handle);                  // PtyStream borrows the handle
        _log = log;
    }

    public void Dispose()
    {
        _stream.Dispose();
        _handle.Dispose();                                // without either line, PAT006: an [Owns] field is never released
    }
}

public static class Pty
{
    [return: Owned]
    public static PtySession Open(string cmd, ILogger log)
    {
        var handle = Native.OpenPty(cmd);                 // manifest: returns owned
        return new PtySession(Own.Move(handle), log);     // moved into the session
    }
}

void Run(ILogger log)
{
    using var session = Pty.Open("bash", log);
    byte[] buf = ArrayPool<byte>.Shared.Rent(4096);
    try
    {
        Pump(session, buf);                               // both borrowed
    }
    finally
    {
        ArrayPool<byte>.Shared.Return(buf);
    }
    buf[0] = 0;                                           // PAT002: used after Return
}
```

## Diagnostics catalog

Phase 1 ships the twelve core rules below (later additions are listed in [docs/rules](rules/README.md)), prefix `PAT`, category `Ownership`. Severities are defaults; every rule is configurable through `.editorconfig`.

| ID | Title | Default | Fires when | Code fix |
| --- | --- | --- | --- | --- |
| PAT001 | Owned value may leak | Warning | An owned local is Live on some path to method exit | Add `using`; wrap in try/finally; add `Own.Forget` |
| PAT002 | Use after move or release | Error | A variable is read while definitely Moved or Released | None |
| PAT003 | Possible use after move or release | Warning | A variable is read while Moved or Released on some paths | None |
| PAT004 | Double release | Error | Release on a variable already Released on some path | Remove the second release |
| PAT005 | Owned value escapes to unowned storage | Warning | Owned value stored in a non-`[Owns]` field, static, collection, captured by a lambda, or boxed | Add `[Owns]` to the field; use `Own.Escape` |
| PAT006 | Owned field not released | Warning | Type has an `[Owns]` field not released on every path of `Dispose`/`DisposeAsync`, or has `[Owns]` fields but no `Dispose` | Add release call to `Dispose`; implement `IDisposable` |
| PAT007 | Borrowed value released | Warning | A method releases a value it only borrowed (unannotated parameter, borrowed field) | Mark the parameter `[Owns]` |
| PAT008 | Ownership discarded | Warning | Return value of an owned-returning call is ignored | Add `using var _ = …` |
| PAT009 | Move out of a `using` variable | Error | `Own.Move`, `[Owns]` argument, or `return` applied to a `using` local, which would be disposed anyway | Remove `using` and dispose on the other paths |
| PAT010 | Implicit copy of owned value | Warning | `var b = a;` or argument passing that aliases an owned local without `Own.Move` | Insert `Own.Move` |
| PAT011 | Rental returned to a different pool | Error | `Return` called on a pool expression that differs from the `Rent` pool | None |
| PAT012 | Owned value moved inside a loop | Error | A move in a loop body of a variable assigned outside the loop | None |

### Examples

Each snippet below is independent.

```csharp
var s = File.OpenRead(path);
if (s.Length == 0) return;                 // PAT001: 's' is not released on this path
s.Dispose();

var s = File.OpenRead(path);
using var r = new StreamReader(Own.Move(s)); // ok: manifest says StreamReader(Stream) takes ownership
s.ReadByte();                              // PAT002: 's' used after move

var arr = ArrayPool<int>.Shared.Rent(16);
if (flag) ArrayPool<int>.Shared.Return(arr);
ArrayPool<int>.Shared.Return(arr);         // PAT004: possible double release

_cache.Add(File.OpenRead(path));           // PAT005: owned value stored in List<Stream>

using var conn = Open();
return conn;                               // PAT009: returning a using variable

void Close(Stream s) => s.Dispose();       // PAT007: 's' is borrowed
```

## Analyzer architecture

Patina is a forward dataflow analysis over Roslyn's `ControlFlowGraph`, run once per method body, with interprocedural behavior supplied by annotations and the manifest rather than by analyzing callees.

### Pipeline

1. **Compilation start.** Resolve the `Patina.*` attribute symbols, pool types, and well-known release methods. Load the built-in manifest plus any `AdditionalFiles` named `*.patina.txt`. Build an `OwnershipModel` cache keyed by `ISymbol` (`SymbolEqualityComparer.Default`). If nothing is resolvable, register nothing.
2. **Symbol actions.** For each named type, compute its `[Owns]` fields and check PAT006 by running the flow analysis on its `Dispose`/`DisposeAsync` body.
3. **Operation-block actions.** For each method, constructor, accessor, local function, and lambda body, build `ControlFlowGraph.Create(...)` and run the dataflow below. Lambdas and local functions are analyzed as separate graphs; captures of owned locals are PAT005.
4. **Report.** Diagnostics are deduplicated per (rule, location) and reported once the fixed point is reached.

### Dataflow

- **Domain.** `ImmutableDictionary<ILocalSymbol | IParameterSymbol, OwnState>` where `OwnState` is a `[Flags]` enum: `Unassigned = 1, Live = 2, Moved = 4, Released = 8, Escaped = 16`.
- **Join.** Bitwise OR per variable. `Live | Moved` means "maybe moved".
- **Transfer.** Walk each block's operations in order:
  - Assignment of an owned-producing expression (constructor, `[return: Owned]` call, manifest owned return, `Rent`) → `Live`. If the target was `Live`, report PAT001 for the overwritten value.
  - `Own.Move(x)`, `return x`, or `x` passed to an `[Owns]` / manifest-owning parameter → `Moved`.
  - Release call on `x` (`Dispose`, `[Releases]`, manifest release, `Return(x)`) → `Released`; PAT004 if already `Released` on any path.
  - Store into `[Owns]` field → `Moved`. Store anywhere else → `Escaped` + PAT005.
  - Any other read of `x` → PAT002 if state is exactly `Moved`/`Released`, PAT003 if it contains them.
- **Exit.** At the exit block, any variable containing `Live` reports PAT001 at its declaration.
- **Exceptions.** The CFG's try/finally regions model `using` lowering, so `using var` needs no special case: the finally block's `Dispose` call releases the variable. Calls that may throw are treated as edges to the enclosing catch/finally per Roslyn's CFG; Patina does not add implicit exception edges beyond those.
- **Loops.** The worklist iterates to a fixed point; the lattice height is 5, so convergence is fast. PAT012 fires when a back edge carries `Moved` into a block that moves again.
- **Async.** `await using` and `DisposeAsync()` are treated as releases. `await` is not a special control-flow node.

### Pools

A rental remembers the pool it came from as a normalized expression key: a static member access (`ArrayPool<byte>.Shared`) or the symbol of a field or local holding the pool. `Return` on a different key reports PAT011. Unknown keys (method calls, ternaries) are accepted without PAT011.

### Ownership manifest

The manifest describes library APIs Patina cannot see into. It is a line-oriented text file using documentation comment IDs, embedded in the analyzer and extendable through `AdditionalFiles`.

```text
# returns=owned | borrowed | rental
# argN=owns | borrows | releases | releases-rental | owns-unless:<paramName>
# tracked=true | false
M:System.IO.File.OpenRead(System.String) returns=owned
M:System.IO.StreamReader.#ctor(System.IO.Stream) arg0=owns
M:System.IO.StreamReader.#ctor(System.IO.Stream,System.Text.Encoding,System.Boolean,System.Int32,System.Boolean) arg0=owns-unless:leaveOpen
M:System.Buffers.ArrayPool`1.Rent(System.Int32) returns=rental
M:System.Buffers.ArrayPool`1.Return(`0[],System.Boolean) arg0=releases-rental
T:System.Net.Http.HttpClient tracked=false
T:System.Threading.Tasks.Task tracked=false
```

`owns-unless:leaveOpen` means ownership moves only when that argument is the constant `false` (or omitted with a `false` default). A non-constant argument is treated as an escape, so it never produces a false positive.

The built-in manifest covers the BCL types people actually leak: streams, readers and writers, `Process`, `Socket`, `HttpResponseMessage`, `CancellationTokenSource`, `Timer`, `SemaphoreSlim`, `SafeHandle` subclasses, pools, `NativeMemory`, and `Marshal` allocation.

### Performance budget

- Under 5% added build time on a 500k-line solution.
- No allocation-heavy LINQ in transfer functions; reuse builders via pooled `ImmutableDictionary.Builder`.
- Skip methods with no tracked values: a cheap syntax pre-scan for `new`, `Rent`, factory calls, and tracked types gates CFG construction.

## Code fixes

Phase 1 ships seven code fixes, each a `CodeFixProvider` with Fix All support (document, project, solution).

| Fix | For | Action |
| --- | --- | --- |
| Add `using` | PAT001, PAT008 | Convert `var x = …` to `using var x = …`; for a discarded result, `using var _ = …` |
| Wrap in try/finally | PAT001 | When `x` is moved on some paths, wrap the remaining scope in try/finally with `x?.Dispose()` and convert moves to `Own.Take(ref x)` |
| Add release to `Dispose` | PAT006 | Append `_field?.Dispose();` (or `await _field.DisposeAsync()` in `DisposeAsync`) |
| Implement `IDisposable` | PAT006 | Add the interface and a `Dispose` releasing every `[Owns]` field in reverse declaration order |
| Mark field `[Owns]` | PAT005 | Add `[Owns]` to the target field |
| Mark parameter `[Owns]` | PAT007 | Add `[Owns]` to the parameter; callers then get PAT001/PAT010 as appropriate |
| Insert `Own.Move` | PAT010 | Wrap the aliasing expression in `Own.Move(…)` |

Fixes must preserve trivia and formatting, add `using Patina;` when needed, and never change behavior beyond the release or annotation they add.

## Patina.Runtime: pooled buffers (Phase 1.5)

Phase 1.5 ships a small managed runtime library, `Patina.Runtime`, before the native Phase 2 types. It turns the two most common pooled-buffer idioms into one-liners that the Phase 1 analyzer checks with no special cases.

### Motivation

The BCL's own hot paths repeat two patterns (see `tests/Patina.Corpus.Tests/Corpus/BclPooledBuffers.cs`):

```csharp
// stackalloc-or-rent
char[]? rented = null;
Span<char> chars = n <= 256 ? stackalloc char[256] : (rented = ArrayPool<char>.Shared.Rent(n));
try { /* use chars[..n] */ }
finally { if (rented is not null) ArrayPool<char>.Shared.Return(rented); }

// rent / try / finally / return
byte[] buffer = ArrayPool<byte>.Shared.Rent(size);
try { /* use buffer */ }
finally { ArrayPool<byte>.Shared.Return(buffer); }
```

Both are seven or more lines of ceremony, and both are easy to get subtly wrong: returning to the wrong pool, using the array after the `finally`, forgetting that `Rent` can return a larger array, or handing out a `Span` that outlives the rental. With `Patina.Runtime` they become:

```csharp
using var chars = new TempArray<char>(n);   // inline up to 512 bytes, rented above
using var buffer = PooledArray<byte>.Rent(size);
using PooledList<int> ids = [1, 2, 3];        // growable, pooled
```

### Types

`Patina.Runtime` targets net8.0, is NativeAOT- and trim-compatible, uses no reflection, and allocates nothing on the fast path. Patina.NET does not depend on it; it is a separate package that references `Patina.Annotations`.

| Type | Kind | What it is |
| --- | --- | --- |
| `TempArray<T>` | `[Owned] ref struct` | Exactly `Length` elements. Inline storage when `T` holds no references and the size fits in 512 bytes; otherwise rented from `ArrayPool<T>.Shared`. `Span`, `Length`, `Dispose`. |
| `PooledArray<T>` | `[Owned] struct` | A rented array of exactly `Length` usable elements. `Span`, `Memory`, `Segment`, `Length`, `Dispose`. Storable in `[Owns]` fields; the `Dispose` Patina generates for a type declaring `IDisposable` releases it. When `T` is disposable it owns the elements too, and lends them only as a `Span`. |
| `PooledList<T>` | `[Owned] struct` | A growable list over rented arrays. Growth returns the old array. `[CollectionBuilder]`, so `using PooledList<int> xs = [1, 2, 3];` works. `Add`, `AddRange`, indexer, `Span`, `Clear`, `RemoveAt`, `ToArray`, `foreach`, `Dispose`. |

All three accept a `clearOnReturn` option: the rental is cleared before it goes back to the pool (always for reference-containing `T`, so the pool does not root objects).

**Inline capacity.** `TempArray<T>` stores small buffers in an `[InlineArray(64)]` of `ulong`: 512 bytes, 8-byte aligned, whatever `T` is. 512 bytes is the threshold the BCL uses for its own `stackalloc` fast paths (256 `char`s, 512 `byte`s), is safely below every platform's stack budget, and covers typical formatting, parsing, and small I/O scratch space. Measuring in bytes rather than elements keeps the stack cost fixed: a `TempArray<long>` does not cost 8× a `TempArray<byte>`. Only types without references can live there (the GC cannot see references inside a `ulong` array), so `TempArray<string>` always rents. Both conditions are JIT-time constants, so the branch costs nothing.

**`Span` cannot escape `TempArray<T>`.** `TempArray<T>.Span` is a `readonly` member marked `[UnscopedRef]`: the compiler ties the span's lifetime to the buffer variable, so `return buffer.Span;` is a compile error even on the rented path. Patina still checks the span *within* the method (a span used after `Dispose` is PAT002).

**Debug guards.** The `Patina.Runtime.DebugGuards` feature switch is on by default in Debug builds of projects that reference the package (its `buildTransitive` targets set it), and off otherwise; MSBuild `PatinaRuntimeDebugGuards=true|false` overrides that, and `AppContext.SetSwitch` before first use works too. It turns on:
- poisoning: arrays are filled with a recognizable pattern (`0xDD` bytes for unmanaged `T`, `default` otherwise) before they return to the pool, so a stale `Span` or array reads garbage instead of plausible data;
- double-return detection: arrays this library returned are remembered until it rents them again; returning one twice throws `InvalidOperationException`.

The switch is read into a `static readonly bool`, which the JIT folds to a constant, and `ILLink.Substitutions.xml` makes the trimmer remove the guarded code when the switch is off. Release builds pay nothing.

### How the existing rules cover them

No new attributes, move helpers, dataflow, or rules. Each type is `[Owned]` with a `Dispose` (and `[Owns(Pool = …)]` on its own rental fields), so:

| Rule | Example |
| --- | --- |
| PAT001 leak | `var b = PooledArray<byte>.Rent(n);` never disposed |
| PAT002 use after release | `b.Dispose(); b.Span[0] = 1;`, or a `Span` taken before `Dispose` and used after |
| PAT003/PAT004 double release | `b.Dispose(); b.Dispose();` |
| PAT005 escape | storing a buffer into a non-owning field |
| PAT006 owned member | an `[Owns] PooledArray<T>` field a hand-written `Dispose` forgets |
| PAT009 using-move | `using var b = …; Sink(Own.Move(b));` |
| PAT010 implicit copy | `var c = b;` copies the struct, which would return the array twice |
| PAT021 view outlives owner | `using var b = …; return b.Memory;` |
| PAT024 struct copied into a borrower (new, Info) | `Collect(list)` where `Collect(PooledList<int> copy)` may grow its copy |

The one model change is general, not specific to these types: **a collection expression whose type is tracked creates a new owned value**, exactly like `new`. Without it `PooledList<int> xs = [1, 2, 3];` without `using` would not be seen as owned. (The analyzer builds against Roslyn 4.8, which has no `ICollectionExpressionOperation`, so it recognizes the expression by its syntax.)

Writing the corpus for these types also found a general false positive, now fixed: a view reassigned through a conditional (`rest = c ? default : rest[1..]`) was treated as escaping, so releasing its owner reported PAT021. A conditional whose branches all view the same variable now views it.

### Usage patterns that never move out of a `using`

- **The buffer stays here:** `using var b = new TempArray<byte>(n);`. This is the common case.
- **The buffer is handed to a callee that takes `[Owns]`:** don't declare it with `using`. Declare it plainly and pass it; the parameter's `[Owns]` is the move:

  ```csharp
  var chunk = PooledArray<byte>.Rent(size);
  Fill(chunk.Span);
  Consume(chunk);   // void Consume([Owns] PooledArray<byte> chunk)
  ```

  If something can throw between creation and hand-off, release it on that path with `try { … Consume(chunk); } catch { chunk.Dispose(); throw; }`, or create it as late as possible.
- **The buffer becomes a field:** assign it straight to an `[Owns]` field of a partial type that declares `IDisposable` (Patina generates its `Dispose`).
- **Pass a `PooledList<T>` you keep by `ref`** (`void Fill(ref PooledList<int> xs)`), never by value: a callee that grows a copy returns the array the caller still holds. Patina cannot see through a by-value struct copy into a borrowing parameter. C# does not allow a `using` variable to be passed by `ref` (CS1657), so a list a callee grows is declared plainly and released in `finally`:

  ```csharp
  PooledList<int> ids = [];
  try { Collect(ref ids); Send(ids.Span); }
  finally { ids.Dispose(); }
  ```
- **`TempArray<T>` moves only into an `[Owns]` parameter.** A `ref struct` cannot be a type argument on .NET 8, so `Own.Move(buffer)` does not compile; neither does moving it out of a `using`, so PAT009 cannot arise for it.

### Limitations

- These are structs: a by-value copy shares the rental. Patina catches copies into locals (PAT010), hand-offs, and (PAT024, Info) a mutable owned struct such as `PooledList<T>` passed by value to a borrowing parameter of its type. It does not follow copies through `object` or generic parameters.
- `TempArray<T>`'s inline storage is for unmanaged `T` only.
- `PooledList<T>.Span` (and a `ref` from its indexer) is invalidated by an `Add` that grows the list, as with `CollectionsMarshal.AsSpan`. Patina knows `Dispose` invalidates views, but no annotation says a method may reallocate, so a span used after growth is not reported.
- `Own.Move<T>` has no `allows ref struct` (Patina.Annotations targets netstandard2.0), so it cannot take a `TempArray<T>`.
- The debug double-return check only sees arrays that went through `Patina.Runtime`.
- `TempArray<T>` carries 512 bytes of inline storage even when it rents. C# zeroes locals by default, so the rented path costs that zeroing (about 30 ns) unless the calling assembly uses `[SkipLocalsInit]`; then it matches the raw idiom.

## Phase 2: Patina.Runtime

Phase 2 adds GC-free owned data: unmanaged structs living in native memory behind generation-checked handles, with destructors emitted by a source generator. It reuses the Phase 1 analyzer unchanged, because `Own<T>` is simply an `[Owned]` type.

### Types

| Type | Analog | Notes |
| --- | --- | --- |
| `Own<T>` | `unique_ptr`, `Box` | Single owner of a `T : unmanaged, IDroppable<T>` in a native block |
| `OwnArray<T>` | `unique_ptr<T[]>`, `Box<[T]>` | Owned native array; `AsSpan()` borrows |
| `Shared<T>` | `shared_ptr`, `Arc` | Atomic refcount; `Clone()` is an explicit owned copy |
| `Weak<T>` | `weak_ptr` | `TryGet(out ref T)`; generation check detects a freed target |
| `Gc<T>` | `gcroot<T>` | Owned `GCHandle` to a managed object, so owned data can point into the GC world |
| `GcBox<T>` | `gc(move x)` | Promotion: a class with a finalizer that drops the value; `own.ToGc()` returns one |

### Generation-checked handles

`using var` locals are readonly, so `Move()` cannot clear the source handle. Instead each native block carries a generation word; `Move()` increments it and returns a handle with the new generation. A stale handle's `Dispose` is a no-op and its `Value` access throws.

```csharp
public readonly unsafe struct Own<T> : IDisposable where T : unmanaged, IDroppable<T>
{
    readonly Block<T>* _p;
    readonly uint _gen;

    public ref T Value { get { Check(); return ref _p->Value; } }

    public Own<T> Move()
    {
        Check();
        _p->Gen++;
        return new Own<T>(_p, _p->Gen);
    }

    public void Dispose()
    {
        if (_p != null && _p->Gen == _gen)
        {
            T.Drop(ref _p->Value);
            Block<T>.Free(_p);
        }
    }

    void Check() { if (_p->Gen != _gen) ThrowHelper.UseAfterMove(); }
}
```

Blocks come from a size-class slab allocator that never returns pages to the OS while handles may exist, so the generation word stays readable after free (the approach Vale uses). Freeing a block bumps its generation. `PATINA_UNCHECKED` compiles `Check()` out for release builds that trust the analyzer.

### Source generator

For every `[Owned] partial struct`, the generator emits `IDroppable<T>.Drop(ref T self)`, releasing `Own<>`, `OwnArray<>`, `Shared<>`, and `Gc<>` fields in reverse declaration order. A user-written `partial void OnDrop()` runs first.

```csharp
[Owned]
public partial struct CellBuffer
{
    public int Width, Height;
    public OwnArray<Cell> Cells;
    public Gc<TerminalTheme> Theme;
}

// generated
partial struct CellBuffer : IDroppable<CellBuffer>
{
    public static void Drop(ref CellBuffer self)
    {
        self.OnDrop();
        self.Theme.Dispose();
        self.Cells.Dispose();
    }
    partial void OnDrop();
}
```

### Additional Phase 2 rules

- **PAT020:** an `[Owned]` struct has a field of a managed reference type (must be `Gc<T>`).
- **PAT021:** a `ref` from `Own<T>.Value` escapes the owner's scope (stored in a `ref` field, returned past the owner's lifetime). *Implemented in Phase 1 for views (`Span<T>`, `Memory<T>`, `ArraySegment<T>`, pointers) derived from owned buffers; Phase 2 extends it to `Own<T>.Value`.*
- **PAT022:** `Own<T>` used as a type argument to a non-owning generic (`List<Own<T>>`); use `OwnList<T>`.

## Repo layout, packaging, build

One repository, one primary NuGet package (`Patina`) in Phase 1, plus `Patina.Runtime` in Phase 2.

```text
patina/
  Patina.sln
  Directory.Build.props          # LangVersion latest, Nullable enable, TreatWarningsAsErrors, deterministic
  Directory.Packages.props       # central package management
  src/
    Patina.Annotations/          # netstandard2.0: attributes + Own helper, no dependencies
    Patina.Analyzers/            # netstandard2.0: DiagnosticAnalyzers, OwnershipModel, dataflow, manifest loader
      Manifest/bcl.patina.txt    # embedded resource
    Patina.CodeFixes/            # netstandard2.0: CodeFixProviders (references Workspaces)
    Patina.Package/              # packs the three above into Patina.nupkg
    Patina.Runtime/              # Phase 1.5: net8.0+, TempArray<T>, PooledArray<T>, PooledList<T> (Phase 2 adds Own<T>, OwnArray<T>, slab allocator)
    Patina.Generators/           # Phase 2: incremental source generator for [Owned] structs
  tests/
    Patina.Analyzers.Tests/      # xUnit + Microsoft.CodeAnalysis.CSharp.Analyzer.Testing
    Patina.CodeFixes.Tests/
    Patina.Runtime.Tests/        # Phase 1.5 runtime unit tests
  benchmarks/
    Patina.Benchmarks/           # BenchmarkDotNet: raw ArrayPool idioms vs Patina.Runtime
  samples/
    Patina.Samples/              # real-world-shaped code exercising every rule
  docs/
    rules/PAT001.md …            # one page per rule; HelpLinkUri points here
```

### Build and packaging rules

- Analyzer and code-fix projects target `netstandard2.0` and reference `Microsoft.CodeAnalysis.CSharp` 4.8 or later (VS 2022 17.8 / .NET 8 SDK baseline), with `PrivateAssets="all"`.
- Enable `EnforceExtendedAnalyzerRules` and the `Microsoft.CodeAnalysis.Analyzers` package on analyzer projects.
- Two packages. `Patina.Annotations` (netstandard2.0, no dependencies) carries the attributes and `Own`, so a library can declare its ownership contract without making consumers run the analyzer. `Patina.NET` places analyzers, the generator, and code fixes in `analyzers/dotnet/cs/` and depends on `Patina.Annotations`, so referencing it gives users both the attributes and the rules.
- Ship `AnalyzerReleases.Shipped.md` / `AnalyzerReleases.Unshipped.md` for rule tracking.
- GitHub Actions: build, test, and pack on Windows and Linux; publish to NuGet on tags.
- License MIT.

## Testing strategy

Every rule needs positive, negative, and edge-case tests before it is considered done, written with `Microsoft.CodeAnalysis.Testing` markup so the expected diagnostic location sits inside the test source.

```csharp
[Fact]
public Task UseAfterMove_Reports() => Verify.VerifyAnalyzerAsync("""
    using System.IO; using Patina;
    class C {
        void M(string p) {
            var s = File.OpenRead(p);
            Sink(Own.Move(s));
            {|PAT002:s|}.ReadByte();
        }
        void Sink([Owns] Stream s) => s.Dispose();
    }
    """);
```

### Required coverage per rule

- Straight-line code; if/else; switch statements and expressions; early return; `goto`.
- Loops: `for`, `foreach`, `while`, `do`, `break`, `continue`.
- try/catch/finally, nested `using`, `using` declarations and statements, `await using`.
- Lambdas, local functions, iterators (`yield`), and `async` methods.
- Pattern matching and null-conditional release (`x?.Dispose()`).
- Generic tracked types and tracked interfaces.

### False-positive corpus

A dedicated test project compiles a corpus of real-world code and asserts zero Patina diagnostics where the code is known correct. Seed it with idiomatic snippets from ASP.NET Core, `System.IO.Pipelines`, and the BCL's own pooled-buffer code. Any false positive found in the wild becomes a corpus test before it is fixed.

### Code fixes

Each fix gets before/after tests with `VerifyCodeFixAsync`, including Fix All, and a test proving the fixed code produces no diagnostics.

### Performance

A BenchmarkDotNet project runs the analyzer over a generated 2,000-method file and a large real repository; CI fails if analyzer time regresses by more than 20%.

## Build order

Build Phase 1 in seven milestones, in order; each ends with all tests green and a commit. Do not start Phase 2 until Phase 1 is released and the author approves it.

1. **Scaffold.** Solution, projects, central package management, CI workflow, empty analyzer that loads. *Done when:* `dotnet build` and `dotnet test` pass on Windows and Linux, and the packed `Patina.nupkg` installs into `samples/` and shows no errors.
2. **Annotations and model.** `Patina.Annotations`, symbol resolution, default conventions, manifest parser with the BCL manifest. *Done when:* unit tests classify 30+ BCL APIs correctly (owned, borrowed, owns-arg, release, rental).
3. **Dataflow core and PAT001–PAT004.** CFG construction, state lattice, worklist, leak and use-after detection. *Done when:* the required coverage list passes for these four rules and the false-positive corpus is clean.
4. **Escapes and copies: PAT005, PAT009, PAT010, PAT012.** *Done when:* lambda capture, collection add, static store, and `using`-move cases pass.
5. **Types and parameters: PAT006, PAT007, PAT008.** `[Owns]` field analysis over `Dispose`/`DisposeAsync`. *Done when:* types with 0, 1, and many owned fields, inheritance from a disposable base, and conditional disposal all behave correctly.
6. **Pools: PAT011 and rental tracking.** *Done when:* `ArrayPool`, `MemoryPool`, and a custom pool marked with `[Releases]` pass.
7. **Code fixes, docs, release.** All seven fixes with Fix All, one `docs/rules/PATnnn.md` per rule, README with a quick start, version 1.0.0 published to NuGet.
8. **`patina` CLI: manifest bootstrapper.** A `dotnet tool` (`patina manifest MyLib.dll -o mylib.patina.txt`) that drafts an ownership manifest for a third-party library from its IL. Roslyn supplies symbols and documentation IDs (so IDs match the analyzer); `System.Reflection.Metadata` supplies method bodies through each symbol's metadata token. It infers: constructors that store a disposable argument in a field their `Dispose` releases (`argN=owns`, or `owns-unless:<param>` when guarded by a flag set from a bool parameter); `returns=owned` for fresh `newobj` results and `returns=borrowed` for field loads; `argN=releases` / `releases-rental` and `this=releases` from release calls; and `tracked=true|false` from `SafeHandle`/native fields and finalizers versus flag-only `Dispose` bodies. Output is a draft for review, never fed to the analyzer automatically, with an evidence comment per line. Abstract, interface, and virtual members are skipped; implementation assemblies are required, since reference assemblies have no IL. *Done when:* precision and recall against `bcl.patina.txt` are measured and reported, and the tool drafts a usable manifest for at least one popular third-party package.

9. **Patina.Runtime pooled buffers (Phase 1.5).** Design section above, then `TempArray<T>` with unit tests, analyzer verification over it, `PooledArray<T>`, `PooledList<T>`, an optional rent/try/finally → `TempArray<T>` refactoring, sample and benchmarks, then packaging as its own `Patina.Runtime` package. *Done when:* every existing rule is shown to fire (and stay quiet) on the new types with no new rules, the corpus stays clean, and the sample publishes under NativeAOT with trimming and no warnings.

### Guidance for the implementer

- Write tests first for each rule; commit them with the rule.
- Prefer missing a diagnostic over a false positive. When the analysis cannot decide, mark the value Escaped and stay silent.
- Keep the transfer function in one file (`OwnershipTransfer.cs`) and the lattice in another (`OwnState.cs`); rules are thin reporters over the shared analysis result.
- Cache per-symbol facts in the `OwnershipModel`; never call `GetSemanticModel` inside operation callbacks.
- Follow Roslyn analyzer best practices: `EnableConcurrentExecution`, no static mutable state, `SymbolEqualityComparer.Default` everywhere.

## Open questions

- [x] Package name: shipped as `Patina.NET` (analyzers, generator, code fixes) plus `Patina.Annotations` (the attributes alone, so libraries can declare contracts without making consumers run the analyzer).
- [x] PAT001 stays Warning under `track_all_disposables`: the mode is opt-in, and `.editorconfig` can lower it per rule if a real trial shows noise.
- [x] `[Owns]` on constructor parameters is required, not inferred: it is the contract callers rely on, and inferring it from the body would let a refactor inside the constructor change every caller. The code fix adds it.
- [ ] How should ownership flow through plain `out` parameters? Try-patterns are covered by `[OwnsWhen(bool)]` and owned removals; `[Owns]` on an `out` parameter could mean "the caller receives ownership". Deferred until a real case needs it.
- [x] Manifest from attributes in referenced assemblies: the analyzer matches Patina attributes by name on any symbol, so a library that references `Patina.Annotations` and annotates its API ships its ownership contract with no manifest.
- [ ] Is `Own.Move` worth a C# language proposal (a `move` expression)? Deferred until an open-source trial supplies usage data and the bugs a `move` would catch.
- [x] Phase 1.5: `Own.Take` works on owned structs: its `class` constraint was dropped (a second overload differing only by constraint is not legal C#), and it resets the location to `default`. `Own.Take(ref _buffer)` moves a `PooledArray<T>` out of an `[Owns]` field.
- [x] Phase 1.5: PAT024 (Info) reports an owned struct with mutating members passed by value to a borrowing parameter of its own type (the `PooledList<T>` hazard). Info because many such calls only read; teams can raise it.
- [x] Phase 1.5: a bare `Task.Run(...)` statement counts as running later, like `_ = Task.Run(...)`.
- [x] Phase 1.5: `Patina.Runtime` shares `PatinaVersion` with the other packages (the publish workflow assumes one version); split only if it ships on its own schedule.
- [x] Phase 1.5: no refactoring from rent/try/finally/return to `PooledArray<T>` for now: `Rent` returns a longer array, so code that reads `.Length` or passes the array to `byte[]` APIs would change meaning; a safe rewrite needs every use to be span-shaped.
- [x] Phase 1.5: the debug guards default on in Debug builds through the package's `buildTransitive` targets.
- [x] Phase 2: `Shared<T>` stays out of the first runtime release; `Own<T>`, `OwnArray<T>`, and `Gc<T>` come first.
