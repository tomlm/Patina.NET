# Generated Dispose

Say the type is disposable and let Patina write `Dispose`, like Rust's generated `Drop`:

```csharp
[Owned]
public sealed partial class PtySession : IDisposable
{
    [Owns] readonly SafeFileHandle _handle;
    [Owns] readonly Stream _stream;
    readonly ILogger _log;                       // not [Owns]: never disposed

    partial void OnDisposing();                  // optional hook, runs first
}
```

Generated `PtySession.Patina.g.cs`:

```csharp
partial class PtySession
{
    private int _patinaDisposed;

    public void Dispose()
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

The signal is the type's own declaration:

| You write | Result |
| --- | --- |
| `: IDisposable` and no `Dispose()` member | Patina generates `Dispose()` |
| `: IAsyncDisposable` and no `DisposeAsync()` | Patina generates `DisposeAsync()` (both, if both are declared). Async-disposable fields are awaited and the rest disposed, then `GC.SuppressFinalize(this)`. |
| `public partial void Dispose();` / `public partial ValueTask DisposeAsync();` | Generated, and the interface added |
| `partial void Dispose();` (no access modifier) | Generated as a private method; no interface (a private `Dispose` can't implement one) |
| Your own `Dispose` body | Yours; nothing generated; PAT006 checks it |
| `[Owns]` members and no `IDisposable` at all | PAT006 |

Patina never adds `IDisposable` to a type by itself: a type says it's disposable in its own declaration (`: IDisposable`,
or a `public partial void Dispose();`, which is a request for the interface too), and Patina only writes the body. An *empty* `Dispose() { }` you write is your body, not a request: PAT006 reports the `[Owns]` members it
doesn't release. The declaration counts on a type with `[Owns]` members, an `[Owned]` type, or a `[Recyclable]` one; an
`[Owned]` type that declares `IDisposable` with nothing to release is PAT014. The type and every containing type must be
`partial` (PAT014 otherwise). A `[Recyclable]` class's generated `Dispose` releases its `[Owns]` members and then returns
the object to the pool it came from; see [Pools and Dispose](Recyclable.md#pools-and-dispose).

A type that declares only `IDisposable` releases an async-disposable field synchronously; PAT013 (Info) points it out,
and its fix lists `IAsyncDisposable` too.

- **Order:** `[Owns]` fields are released in reverse declaration order, after `OnDisposing()`. Across partial files, order is by file path, then position.
- **Idempotent:** an `Interlocked` flag makes the second call a no-op for classes; a struct clears each member as it releases it (see the note below).
  On a record class the flag is an object that always compares equal, so a disposed record still equals a live one with
  the same data; a `with` copy shares it, as it shares the owned members, so only one of the two releases them.
- **When a release throws:** every other release still runs: the remaining members, `base.Dispose(disposing)`, the
  return to the pool. The first exception is rethrown (with its original stack) once all of them have. The type is
  disposed either way: calling `Dispose` again does nothing.
- **Release by field type:**
  - `IDisposable` or `IMemoryOwner<T>`: `Dispose()`.
  - A collection of disposables (`List<T>`, `Dictionary<K, V>`, arrays, ...): every element, `foreach (var item in field) item?.Dispose();` (awaited in `DisposeAsync` when the elements are async-disposable).
  - Pooled array: `pool.Return(field)`, using `[Owns(Pool = nameof(_pool))]`, or `ArrayPool<T>.Shared` by default.
  - `void*` or `nint`: `NativeMemory.Free`, plus a finalizer. This is the only case that gets one. On a `[Recyclable]`
    class, `Dispose` suppresses the finalizer before the object goes back to its pool, and the pool's next user gets it
    back (`GC.ReRegisterForFinalize`).
  - Anything else: `[Owns(Release = nameof(Close))]`, naming a method on the field's type or a method of the owner that takes the field.
- **Inheritance:**
  - Sealed types get a plain `Dispose()`.
  - Unsealed types get the standard pattern: `Dispose()` calling `protected virtual Dispose(bool)`, plus `DisposeAsyncCore()`.
  - Types derived from a disposable base override `Dispose(bool)` and call `base.Dispose(disposing)` last. Such a type
    is `IDisposable` already, so on a `partial` class its `[Owns]` members alone ask for the override: there is nothing
    to restate (restating `: IDisposable` is allowed and does the same). Patina generates it only when the base has an
    overridable `Dispose(bool)` to chain to (or gets a generated one); otherwise PAT006 asks for a hand-written `Dispose`.
    Overriding `Dispose(bool)` yourself means you dispose by hand.
- **Safe output:** no reflection and no IL weaving, so the output is AOT and trim safe. It emits `#nullable enable` and `[GeneratedCode("Patina", …)]`.

> **Structs** get no idempotence flag: adding a field to a partial struct makes the compiler warn about field
> ordering in your own declaration, and readonly structs can't set one anyway. Instead, a mutable struct's `Dispose`
> takes each member's value out before releasing it (`var v = this._f; this._f = default; v?.Dispose();`), so a second
> `Dispose` finds nothing left to release. Readonly members, and every member of a readonly struct, can't be cleared and
> are released as they are. `DisposeAsync` doesn't clear: an async struct method runs on a copy of the struct.
>
> A generated `Dispose` does nothing on a `default` struct, so `using var frame = ...; Keep(Own.Give(frame));` hands
> the value on and leaves `frame` empty, and the `using` releases nothing; see
> [Giving a value away](OwnHelper.md#owngive-hand-it-on-and-empty-the-variable).

The analyzer reports problems with a generation request (PAT013–PAT016) using the same model the generator uses, so the diagnostics always match what gets generated.
