# Generated Dispose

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
