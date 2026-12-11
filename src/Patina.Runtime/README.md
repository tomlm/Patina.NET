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

## Why

Pooling is how .NET avoids allocating in hot paths, but a rented array is a manual-memory-management problem
dressed up as an array: the compiler doesn't know it has to go back, that it is longer than you asked for, or that
it belongs to someone else once returned. Each of these is a real bug that ships, and each is quiet: no exception,
just wrong data later, somewhere else.

### 1. `Rent` gives you more than you asked for

`ArrayPool<T>.Rent(100)` returns an array of at least 100 elements, often 128. Code that uses the array's length
reads past the data into whatever the last renter left there.

```csharp
// Bug: hashes 128 bytes, 28 of them garbage from a previous renter
byte[] buffer = ArrayPool<byte>.Shared.Rent(100);
FillHeader(buffer.AsSpan(0, 100));
var hash = SHA256.HashData(buffer);
```

```csharp
// Patina.Runtime: Span, Memory and Length are exactly what you asked for
using var buffer = new PooledBuffer<byte>(100);
FillHeader(buffer.Span);
var hash = SHA256.HashData(buffer.Span);
```

### 2. Using the array after it went back

Once returned, the array belongs to the next renter. A span or `Memory` kept past the `finally`, or a buffer used
after an early `Return`, reads (or writes) someone else's data.

```csharp
// Bug: 'payload' points into an array the pool may already have handed out again
ReadOnlyMemory<byte> payload;
byte[] buffer = ArrayPool<byte>.Shared.Rent(size);
try { payload = buffer.AsMemory(0, Read(buffer)); }
finally { ArrayPool<byte>.Shared.Return(buffer); }
await SendAsync(payload);
```

```csharp
// Patina.Runtime + Patina
using var buffer = new PooledBuffer<byte>(size);
Memory<byte> payload = buffer.Memory[..Read(buffer.Span)];
buffer.Dispose();
await SendAsync(payload);                       // PAT002: 'payload' points into 'buffer', which was released
```

`ValueBuffer<T>` goes further: its `Span` is tied to the variable by the compiler, so it cannot be returned or
stored at all.

### 3. Returning twice

A second `Return` puts the same array in the pool twice, so two later renters share it and overwrite each other.
It happens with an early return in one branch and the `finally` in another, or with a struct copied and disposed
twice.

```csharp
// Bug: on the error path the array is returned twice
byte[] buffer = ArrayPool<byte>.Shared.Rent(size);
try
{
    if (!TryParse(buffer)) { ArrayPool<byte>.Shared.Return(buffer); return false; }
    return true;
}
finally { ArrayPool<byte>.Shared.Return(buffer); }
```

With the types, there is one `Dispose` (usually the `using`), and Patina reports a second one (PAT004) or a copy that
would release the same rental (PAT010). In Debug builds the debug guards also throw on a double return at run time,
even through copies the analyzer can't see.

### 4. Growing by hand

A buffer that grows needs rent-larger, copy, return-old, swap, in that order, with the right counts. Return the new
array instead of the old, copy the capacity instead of the count, or forget the old array, and you have a leak or a
corruption that only shows under load.

```csharp
// Bug: the old array is never returned, and 'items' is swapped before the copy
int[] larger = ArrayPool<int>.Shared.Rent(items.Length * 2);
items = larger;
items.AsSpan(0, count).CopyTo(larger);
```

```csharp
// Patina.Runtime: growth is the list's job
using var items = new PooledList<int>();
items.Add(value);
```

### 5. Forgetting it on some path

Without `try`/`finally`, an exception or early `return` skips the `Return`. The pool doesn't break; it just stops
pooling, and the allocations you meant to avoid come back. With the types the release is a `using`, and Patina
reports a buffer that isn't released on every path (PAT001).

### 6. Secrets and object references left in the pool

The pool doesn't clear arrays. A buffer that held a password or key stays readable by the next renter, and an array
of references keeps every object in it alive until someone overwrites it.

```csharp
using var key = new ValueBuffer<byte>(32, clearOnReturn: true);   // zeroed before it goes back
using var names = new PooledList<string>();                       // references are always cleared
```

### 7. `await` and fields

`stackalloc` and `Span` can't cross an `await`, and a rented array stored in a field needs disposal plumbing. A
`PooledBuffer<T>` crosses `await` through `Memory`, and as an `[Owns]` field of an `[Owned(AutoDispose = true)]` type
it is returned by a generated `Dispose`:

```csharp
[Owned(AutoDispose = true)]
sealed partial class FrameReader
{
    [Owns] private PooledBuffer<byte> _frame = new(64 * 1024);    // returned when the reader is disposed

    public async ValueTask<int> ReadAsync(Stream stream) => await stream.ReadAsync(_frame.Memory);
}
```

None of this costs anything: the types are the same idioms with the bookkeeping moved inside, and they allocate
nothing on the fast path (see [Performance](#performance)).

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
