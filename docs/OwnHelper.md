# The `Own` helper: moving values in C#

Rust moves a value when you hand it on: the old variable is dead, and nothing runs on it again. C# has no move. After
`new Pair(first, second)`, `first` still points at the object, and any cleanup you set up for it (a `using`, a
`Dispose` in a `finally`) still runs, now on an object someone else owns. The `Own` helper fills that gap, plus a few
cases where ownership crosses code Patina can't see. It is in `Patina.Annotations`, which `Patina.NET` includes.

| Helper | Use it when | Afterwards |
| --- | --- | --- |
| [`Own.Give(x)`](#owngive-hand-it-on-and-empty-the-variable) | You hand a value to a new owner, and something else (a `using`, a `finally`) would still release `x` | `x` is empty: its `using` releases nothing, and any other use is PAT002 |
| [`Own.Take(ref x)`](#owntake-take-it-out-and-keep-the-variable) | You take a value out of a variable or field that stays in use | `x` is empty, and can be assigned again |
| [`Own.Replace(ref _field, v)`](#ownreplace-overwrite-an-owned-place) | You overwrite an owned field or element | `v` is stored; the old value is disposed |
| [`Own.Claim(call())`](#apis-patina-cant-see-claim-escape-forget) | An API gives you ownership but doesn't declare it | The result is owned and checked |
| [`Own.Escape(x)`](#apis-patina-cant-see-claim-escape-forget) | Something Patina can't see will release it | `x` is dead |
| [`Own.Forget(x)`](#apis-patina-cant-see-claim-escape-forget) | Nobody will release it, on purpose | `x` stays usable and is never released |

## Why `Own.Give` exists

Say a method opens a resource, does more work that can fail, then hands the resource to an object that owns it from
then on:

```csharp
static async Task<Pair> OpenPairAsync()
{
    var first = new Resource();
    var second = await OpenSecondAsync();     // if this throws, 'first' is never disposed
    return new Pair(first, second);           // Pair([Owns] Resource first, [Owns] Resource second)
}
```

On success, `Pair` owns `first`. If `OpenSecondAsync` throws, nobody disposes `first`, so it leaks. Patina doesn't
follow an exception out of the method, so it won't report this. The usual ways to fix it:

- **Add a `using`:** `using var first = new Resource();` now disposes `first` on failure, but also on success, after
  `Pair` took it. Patina reports that hand-off as PAT009.
- **A `try`/`catch` that disposes and rethrows:** correct, but it is ceremony around one line. With two or three
  resources it becomes nested `try` blocks or a "handed off" flag per value.

`Own.Give` is the move C# lacks. It returns the value and sets the variable to `null` (`default` for a struct), so the
`using` stays in charge of every path where you still own the value, and does nothing on the path where you gave it
away:

```csharp
static async Task<Pair> OpenPairAsync()
{
    using var first = new Resource();
    var second = await OpenSecondAsync();     // throws: the using disposes first
    return new Pair(Own.Give(first), second); // succeeds: Pair owns it, and the using disposes nothing
}
```

There's no `try`, no flag, and every exit is covered: an exception, an early `return`, a `continue` in a loop.

**You don't need it** when nothing else would release the variable. Passing an ordinary local (no `using`, no
`finally`) to an `[Owns]` parameter is just `Keep(x)`: Patina already treats `x` as given away, and using it again is
PAT002. `Own.Give` matters only when cleanup would otherwise still run on the variable, or when the callee doesn't
declare `[Owns]` (see [below](#apis-patina-cant-see-claim-escape-forget)).

## `Own.Give`: hand it on and empty the variable

`Own.Give(x)` is the one way to give a value away explicitly. It returns the value and clears the variable it came
from (to `default`: null for a class), so `x` is empty afterwards. Its parameter is `in`, so C# passes a reference to
the variable itself, with or without `in` written at the call site, and it does so for a `using` variable too, which C#
won't pass by `ref`. The `using` then disposes an empty value, which does nothing:

```csharp
using var buf = frames.New(4096);
if (urgent) { queue.Enqueue(Own.Give(buf)); continue; }   // buf is now empty
Process(buf.Span);                                         // the using returns buf only if it's still here
```

It works the same for structs and classes, `using` variables and ordinary locals, parameters and fields.

- **Afterwards** `x` is given away: reading it is PAT002 (PAT003 after a conditional give) until it is assigned
  again. Disposing what is left (its `using`, `x?.Dispose()`, or `x.Dispose()` on a struct) and assigning it a new
  value are quiet. The result is owned by whoever receives it; a discarded `Own.Give(x);` is PAT008.
- **A `using` variable** given away with `Own.Give` is fine. Handing it off any other way (returning it, storing it,
  passing it straight to an `[Owns]` parameter) is PAT009, because the `using` would dispose a value someone else now
  owns. PAT009's code fix wraps the hand-off in `Own.Give(...)`. This is why `Give` takes `in` and not `ref`: C# won't
  pass a `using` variable by `ref` (CS1657), but `in` passes a reference to the variable itself, which `Give` clears.
  The parameter is `in` for the call site's sake; `Give` does write through it.
- **A `finally` works the same way.** Code that drops every owned local at the end of its scope, as generated code
  often does, stays correct on every path:

  ```csharp
  var buffer = ArrayPool<byte>.Shared.New(16);
  try
  {
      if (done) Keeper.Keep(Own.Give(buffer));      // given away on this path
      buffer[0] = 1;                                // PAT003: may be used after it was given away
  }
  finally
  {
      buffer.Dispose();                             // quiet: a no-op where it was given away, a release where it wasn't
  }
  ```

- **A field:** `Own.Give(_field)` empties the field, like `Own.Take(ref _field)`. On a `readonly` field it clears the
  field as well, which surprises readers, so PAT048 (Info) notes it.
- **A value that isn't a variable** (a property, a method's result): there is nothing to clear, and the value is simply
  handed on.
- **The type's `Dispose`** must do nothing on an empty value: a `default` struct. Patina.Runtime's owned structs do, and
  so does every `Dispose` Patina generates.

## `Own.Take`: take it out and keep the variable

`Own.Take(ref x)` takes the value out and leaves the variable empty, like Rust's `mem::take`. Afterwards `x` is empty
and usable: assign it again or leave it. It suits a field you hand on and refill:

```csharp
[Owns] private Stream? _current;

[return: Owned]
public Stream Detach() => Own.Take(ref _current);   // the caller owns it; _current is null and may be set again
```

Unlike `Give`, its parameter is `ref`, so it doesn't take a `using` variable.

## `Own.Replace`: overwrite an owned place

`Own.Replace(ref slot, value)` is assignment to an owned place, like Rust's assignment to an owned field: it stores
`value` (given to it, like any `[Owns]` argument), then disposes what the slot held, so the old value is dropped rather
than leaked. The new value is stored first, so the slot holds it even if the old value's `Dispose` throws; an empty slot
(`null`, or a `default` struct) drops nothing, and an owned struct is disposed in place, without boxing. It works on
fields, array elements and `ref` locals alike:

```csharp
[Owns] private RentedArray<byte> _frame;

public void Resize(int size) => Own.Replace(ref _frame, ArrayPool<byte>.Shared.New(size));
```

## APIs Patina can't see: `Claim`, `Escape`, `Forget`

For code Patina can't see into, such as an unannotated library or a background handler, ownership crosses the
boundary explicitly:

| You write | Meaning | Afterwards |
| --- | --- | --- |
| `var c = Own.Claim(repo.GetConnection());` | The API gave you ownership but doesn't declare it | `c` is owned: leaks, double releases, and use-after-release are checked |
| `foo(Own.Give(x))` | `foo` takes it, even if it doesn't declare `[Owns]`, and `x` is reset to `default` | `x` is given away: reading it is PAT002 until it is assigned again, but dropping what is left (its `using`, `x?.Dispose()`, or `x.Dispose()` on a struct) is quiet and discharges any path where `x` is still owned; no PAT008 for the hand-off |
| `list.Add(Own.Escape(x))` | Something Patina can't see will release it | `x` is dead: using it again is PAT002/PAT003 |
| `Own.Forget(x)` | Nobody will release it, on purpose | `x` stays usable; releasing it is PAT017 |

`Own.Claim` and `Own.Give` into an unannotated parameter are assertions Patina can't verify. When the API is
yours, prefer `[return: Owned]` or `[Owns]`, and for a library add a [manifest](Manifest.md) line: one declaration
covers every caller. A claim that contradicts what Patina knows (a declared borrow, a borrowed parameter, a field) is
PAT018.

## Auditing the assertions

Every unverified assertion is listed as PAT019 (Info): set `dotnet_diagnostic.PAT019.severity = warning` to review
them all, or `error` to forbid them, the way a Rust codebase audits `unsafe`.

## Reference

```csharp
public static class Own
{
    public static T Give<[NoCopy] T>(in T value);              // give to a new owner and clear the source (default, or null)
    public static T Take<[NoCopy] T>(ref T? location);         // take the value out and clear the source (null, or default for a struct)
    public static void Replace<[NoCopy] T>(ref T slot, [Owns] T value) where T : IDisposable?;  // store, then dispose the old value
    public static T Escape<[NoCopy] T>(T value);               // give to an owner Patina can't see; the source is dead afterward
    public static T Claim<[NoCopy] T>(T value);                // take ownership from an API that doesn't declare it
    public static void Forget<[NoCopy] T>(T value);            // deliberate leak: still usable, never released
}
```
