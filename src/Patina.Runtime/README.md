[![NuGet](https://img.shields.io/nuget/v/Patina.Runtime.svg)](https://www.nuget.org/packages/Patina.Runtime)

![Logo](https://raw.githubusercontent.com/tomlm/Patina.NET/refs/heads/main/icon.png)

# Patina.Runtime

**Pooled buffers in one line, checked at compile time.** Three small types that replace the stackalloc-or-rent and
rent/try/finally/return idioms, designed to be checked by the [Patina](https://github.com/tomlm/Patina.NET) ownership
analyzer.

```shell
dotnet add package Patina.Runtime
dotnet add package Patina.NET        # the analyzer that checks them (recommended)
```

net8.0 and later. NativeAOT and trim compatible, no reflection, no allocations on the fast path.

## Before and after
Before
```csharp
// Before: stackalloc if small, rent if large, return in finally
char[]? rented = null;
Span<char> chars = utf8.Length <= 256
    ? stackalloc char[256]
    : (rented = ArrayPool<char>.Shared.Rent(utf8.Length));
try
{
    int written = Encoding.UTF8.GetChars(utf8, chars);
    return new string(chars[..written]);
}
finally
{
    if (rented is not null) ArrayPool<char>.Shared.Return(rented);
}
```

After
```csharp
using var chars = new ValueBuffer<char>(utf8.Length);
int written = Encoding.UTF8.GetChars(utf8, chars.Span);
return new string(chars.Span[..written]);
```

Allocations are tracked via patina

```csharp
using var buffer = new PooledBuffer<byte>(81920);          // an ArrayPool rental of exactly 81920 usable bytes
while ((read = await stream.ReadAsync(buffer.Memory)) > 0) { ... }

using PooledList<int> ids = [1, 2, 3];                     // growable, over pooled arrays
ids.Add(4);
```

## Types

| Type | What it is |
| --- | --- |
| `ValueBuffer<T>` | A `ref struct` of exactly `Length` elements. Up to 512 bytes of elements without references live inline (on the stack); anything larger is rented from `ArrayPool<T>.Shared`. `Span` cannot be returned or stored: the compiler refuses. |
| `PooledBuffer<T>` | A struct over an `ArrayPool<T>.Shared` rental of exactly `Length` usable elements: `Span`, `Memory`, `Segment`. Works across `await`, and as an `[Owns]` field of a type with a generated `Dispose`. |
| `PooledList<T>` | A growable list over pooled arrays. Growing rents a larger array and returns the old one. Supports collection expressions. |

All three take `clearOnReturn: true` to clear elements before they go back to the pool (for secrets); rentals of
types with references are always cleared, so the pool doesn't keep objects alive.

## What Patina checks

With [Patina.NET](https://www.nuget.org/packages/Patina.NET), these are ordinary owned types, checked by the same rules
as any disposable:

```csharp
var buffer = new PooledBuffer<byte>(n);       // PAT001: may leak (no using, no Dispose)

buffer.Dispose();
buffer.Span[0] = 1;                           // PAT002: used after it was released

var copy = buffer;                            // PAT010: both copies would return the same array

using var b = new PooledBuffer<byte>(n);
return b.Memory;                              // PAT021: the Memory outlives its buffer

static void Grow(PooledList<int> xs) => xs.Add(1);
Grow(ids);                                    // PAT024 (Info): the callee can grow a copy; pass it by ref
```

## Handing buffers around

- **Keep it here:** `using var b = new ValueBuffer<byte>(n);`
- **Hand it to a callee that keeps it:** declare it without `using` and pass it to an `[Owns]` parameter:

  ```csharp
  var chunk = new PooledBuffer<byte>(size);
  Fill(chunk.Span);
  Consume(chunk);                             // void Consume([Owns] PooledBuffer<byte> chunk)
  ```
- **Store it in a field:** an `[Owns]` field of an `[Owned(AutoDispose = true)]` type; `Own.Take(ref _field)` moves it out.
- **Let a callee grow a list:** pass it by `ref`. C# can't pass a `using` variable by `ref`, so release it in `finally`.

`PooledList<T>.Span` is valid until the list next grows, like `CollectionsMarshal.AsSpan`.

## Debug guards

In Debug builds, returned arrays are poisoned (unmanaged elements are filled with `0xDD`) and returning an array twice
throws `InvalidOperationException`. Set `<PatinaRuntimeDebugGuards>` to `true` or `false` to override. Outside Debug the
guards are off, the JIT folds the check away, and trimming removes the code.

## Performance

The types cost the same as the hand-written idioms; `PooledList<T>` is faster than `List<T>` and allocates nothing.
`ValueBuffer<T>` carries its inline storage even when it rents, which costs about 30 ns of zeroing unless the calling
assembly uses `[SkipLocalsInit]`. Benchmarks:
[benchmarks/Patina.Benchmarks](https://github.com/tomlm/Patina.NET/tree/main/benchmarks/Patina.Benchmarks).

Full documentation: [github.com/tomlm/Patina.NET](https://github.com/tomlm/Patina.NET).
