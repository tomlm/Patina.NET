# `[NoGC]`: compile-time allocation checking

Mark the hot path `[NoGC]`, and Patina proves it makes no GC heap allocations, in the editor and at build time:

```csharp
[NoGC]
public static int Count(ReadOnlySpan<byte> utf8, StatsLog log)
{
    using var chars = ArrayPool<char>.Shared.New(utf8.Length);            // a pool: allowed
    var text = chars.Span[..Encoding.UTF8.GetChars(utf8, chars.Span)];    // span APIs: allowed
    int count = 0, longest = 0;
    // ... measure the words ...
    log.Write($"{count} words, the longest {longest} characters");        // formats into a pooled buffer: allowed
    return count;
}
```

It is a contract. A later change that allocates in that code (`text.ToString()`, a `List<int>`, a lambda that captures)
is a build error, with a message that says what allocates and where. The full example is
[samples/Patina.Samples/Patina/WordStats.cs](../samples/Patina.Samples/Patina/WordStats.cs).

## Zero-GC islands

`[NoGC]` doesn't make an app garbage-free, and isn't meant to. Startup, configuration, error handling and the
control plane allocate freely, as C# normally does. You mark the code that runs millions of times: the per-message,
per-frame, per-request path. That island makes no allocations once warmed up, so the GC has nothing to collect while
it runs, and Patina keeps it that way as the code changes. The rest of the app is untouched.

Mark a method, constructor, local function or accessor; a property, indexer or event (its accessors); a type (every
member it declares); or the assembly (`[assembly: NoGC]`). `[NoGC(false)]` opts a member or type out of an enclosing
`[NoGC]`.

## What counts as an allocation

Inside `[NoGC]` code, PAT051 reports:

| Allocates | Example |
| --- | --- |
| `new` of a reference type (target-typed too) | `new List<int>()`, `Node n = new();` |
| Arrays, `params` arrays, collection expressions that build an array or a class | `new int[4]`, `Log("a", "b")` to `params object[]`, `List<int> l = [1, 2];` |
| Boxing: a struct converted to `object`, an interface, `Enum` or `ValueType` | `object o = 42;`, `IComparable<int> c = n;`, a struct calling `GetHashCode` it doesn't override |
| Strings built at run time | `a + b`, `x.ToString()`, `string.Format`, `string.Join`, `$"..."` converted to `string` |
| Delegates and closures | a lambda or local function that captures (`() => count`), an instance method group (`Func<string> f = obj.ToString;`); see [Delegates](#delegates) |
| `foreach` over a class or interface enumerator | `foreach (var x in (IEnumerable<int>)items)` |
| Event subscription, `dynamic`, `with` on a record class, anonymous objects | `Changed += OnChanged;` |
| Calls to members known to allocate | LINQ, `Array.Resize`, `Task.Run`, `Activator.CreateInstance`, `ArrayPool<T>.WithLimit` |

`async` methods and iterators always allocate (a state machine, an enumerator), so `[NoGC]` on one is PAT053.

Allowed:

- **Anything inside a `throw`.** The failure path may allocate: `throw new ArgumentException($"bad {n}")` is fine.
  `catch` blocks are checked like any other code.
- **Calls to `[Conditional]` methods compiled out** of the current configuration (`Debug.WriteLine` in Release).
- **Literals and constants:** string literals, `const` strings, `"..."u8`, all-constant interpolations.
- **Lambdas that capture nothing, and static method groups:** the compiler caches the delegate (see
  [Delegates](#delegates)). A lambda or anonymous method written in `[NoGC]` code is `[NoGC]` code too, wherever the
  delegate is passed: its body is checked (`span.Sort(static (a, b) => ...)` with a `ToString()` inside is PAT051), as
  local functions are.
- **`lock`**, on an object (`Monitor`) or a `System.Threading.Lock`.
- **`foreach` over arrays, spans and strings**, and over a **struct enumerator** whose `GetEnumerator`, `MoveNext`,
  `Current` and `Dispose` are allocation-free. The built-in manifest vouches for the BCL's (`List<T>`,
  `Dictionary<TKey, TValue>` and its `Keys`/`Values`, `HashSet<T>`, `Queue<T>`, `Stack<T>`, `LinkedList<T>`,
  `ImmutableArray<T>`, `ArraySegment<T>`); an enumerator in your project is read like any other code. Another library's
  is PAT052 (once per loop) until a manifest vouches for it: one `T:` line covers an enumerator type and its members,
  next to an `M:` line for the collection's `GetEnumerator`. `SortedSet<T>`'s enumerator allocates, so it isn't listed.
- **`stackalloc`, structs, spans.**
- **Patina's allocators:** `ArrayPool<T>.New`/`TryNew`/`NewZeroed`, `ObjectPool<T>`, `Arena.New`/`NewArray`, and their
  Patina.Runtime.Native partners. They may allocate while a pool or arena grows to its working size: `[NoGC]` means
  *no allocations once warmed up*, and [Patina.Testing](#run-time-checking-and-warm-up) proves the steady state at run
  time. A generated factory (`arena.New<Node>(args)`, `pool.New(args)`, a `[NativeObject]`'s) is judged as the
  constructor it runs: allocation-free when that constructor is, initializers included.

A constructor runs more than its body: the field and property initializers of its type (unless it chains to another
with `this(...)`) and its base constructor, with its own. Allocations there are reported on the initializer, or at the
call with the path: `'Node..ctor' allocates: field initializer 'Tags': 'new()' allocates a List<int>`.

## Delegates

Creating a delegate can allocate even when its body doesn't:

| You write | Allocates? |
| --- | --- |
| `static (a, b) => a.Key - b.Key`, or a lambda that captures nothing | No: the compiler caches the delegate after its first use |
| `(a, b) => a.Key - offset`, capturing locals or parameters | A closure object and a delegate, every time the code runs: PAT051, naming each capture |
| `(a, b) => a.Key * _scale`, capturing only `this` | A delegate bound to the instance, every time |
| `items.Sort(CompareScaled)`, an instance method | A delegate, every time |
| `items.Sort(Compare)`, a static method | Cached from C# 11 on; a delegate every time before C# 11 |
| A local function converted to a delegate | Like a static method when it captures nothing (or is `static`); a closure and a delegate when it captures. Calling one directly never allocates |

A local function that captures and is also converted to a delegate keeps its captures in a class (a heap closure),
not the stack-allocated struct a directly-called local function uses: that conversion is where it is reported.

When a lambda only reads what it captures, the message suggests passing the values as state to an overload that takes
one, so the lambda can be `static`: `string.Create(length, state, static (span, s) => ...)`, `span.Sort` with a
comparer struct, `ThreadPool.UnsafeQueueUserWorkItem(callback, state, preferLocal)`.

## Interpolated strings

An interpolated string converted to `string` builds a string: PAT051. Converted to an **interpolated string handler**
(`DefaultInterpolatedStringHandler`, the handler of `span.TryWrite`, `Utf8.TryWrite`, `StringBuilder.Append`,
`Debug.Assert`, or any `[InterpolatedStringHandler]` type), it builds nothing by itself. Then Patina checks:

1. **The handler** must be allocation-free: the BCL's through the manifest, your own like any code.
2. **The method it is passed to** must be allocation-free, by the call rules below.
3. **Each hole:** a value that is `ISpanFormattable` (the numbers, `DateTime`, `Guid`, ...), `string`,
   `ReadOnlySpan<char>` or `char` formats straight into the buffer. Any other type falls back to `ToString()`, and the
   hole is PAT051.

```csharp
span.TryWrite($"{count} items at {DateTime.UtcNow:O}", out var written);   // fine
span.TryWrite($"{point}", out written);                                     // PAT051 on 'point': not ISpanFormattable
var message = $"{count} items";                                            // PAT051: builds a string
```

## Allocation-free text output

.NET 10 lets you write a logging method that takes an interpolated string with no string at all:

```csharp
public void Write(ReadOnlySpan<char> text) { ... }

public void Write(ref DefaultInterpolatedStringHandler text)
{
    try { Write(text.Text); }
    finally { text.Clear(); }
}
```

C# prefers the handler overload for `log.Write($"{count} words")`: the compiler creates a
`DefaultInterpolatedStringHandler` on the stack, which formats each hole into a buffer rented from `ArrayPool<char>`,
and passes it by `ref`. `Write` reads the text as a span, and `Clear()` returns the buffer. No string is created, and
`[NoGC]` accepts both overloads and every call to them. (`text.ToStringAndClear()` instead would build a string:
PAT051.) The sample's `StatsLog` is written this way.

## Calls

Every call from `[NoGC]` code must be known not to allocate:

- **Code in this compilation** is inferred: a method is allocation-free when its body has none of the allocations
  above and every call it makes is allocation-free in turn, through any chain of calls, recursion and mutual
  recursion included. A helper doesn't need `[NoGC]` to be called. When one allocates, the message names the path:
  *'Outer' allocates: 'Inner' allocates: 'new int[n]' allocates an array*.
- **Virtual and interface calls** are allocation-free only when the member is `[NoGC]` (or listed in a manifest),
  whichever override runs. Every override or implementation of a `[NoGC]` member is then checked as if it were
  `[NoGC]` itself (PAT054).
- **Other assemblies' code** needs `[NoGC]` on the member, or a manifest entry. An inferred fact doesn't cross an
  assembly boundary: a public method that should be callable from `[NoGC]` code elsewhere declares `[NoGC]`.
- **Delegates and function pointers** have no known target.

A call to anything else is PAT052 ("isn't known to be allocation-free"), a warning (an error in strict mode). Its
fix adds the member to the project's manifest.

## Manifests

A `*.patina.txt` manifest (see [Manifest](Manifest.md)) vouches for members you can't annotate:

```text
M:MyLib.Codec.Encode(System.ReadOnlySpan{System.Byte},System.Span{System.Byte}) nogc=true
M:MyLib.Codec.Decode nogc=true                  # every overload
T:MyLib.FastMath nogc=true                      # every member of the type, and of its nested types
M:MyLib.FastMath.Describe nogc=false            # except this one
P:MyLib.Settings.Count nogc=true                # both accessors
```

A member known to allocate stays reported even under a type entry, so `T:System.Span`1 nogc=true` doesn't clear
`Span<T>.ToArray()`.

The built-in manifest covers spans and `MemoryExtensions` (`TryWrite` included), `MemoryMarshal`, `Utf8`,
`Utf8Parser`/`Utf8Formatter`, `Base64`, the primitives' `TryFormat` and parsing, `DefaultInterpolatedStringHandler`
(except `ToString`/`ToStringAndClear`), span-based `Encoding`, `Utf8JsonReader`/`Utf8JsonWriter` (the writer over a
pooled `IBufferWriter<byte>`), `TryHashData` and `System.IO.Hashing`, `Math`, `BitOperations`, `BinaryPrimitives`,
`Vector<T>` and the hardware intrinsics, `Interlocked`/`Volatile`, `Stopwatch` timestamps, reading collections,
span-based `Stream`/`Socket`/`RandomAccess` and `System.IO.Pipelines`, `Debug.Assert`'s handler overload,
`ArrayPool<T>` `Rent`/`Return`, and the pools: Patina.Runtime's and Patina.Runtime.Native's allocators,
`Microsoft.Extensions.ObjectPool`, `SpanOwner<T>`.

## Run-time checking and warm-up

[Patina.Testing](../src/Patina.Testing) checks the same thing at run time, in a test:

```csharp
[Fact]
public void The_Hot_Path_Allocates_Nothing()
{
    var text = Encoding.UTF8.GetBytes("pooled buffers, checked at build and at run time");
    var log = new StatsLog(capacity: 128);
    void CountOnce() { log.Clear(); WordStats.Count(text, log); }

    AllocationAssert.None(warmUp: CountOnce, measured: CountOnce);
}
```

`warmUp` runs first, unmeasured, then `measured`; any bytes it allocates on the calling thread fail the test, with the
count. Warm-up matters: the first run compiles code and loads types, and pools grow to their working size. The first
`ArrayPool<T>.Shared` return on a thread allocates its per-thread storage (584 bytes), and the first time two arrays
of one size come back, its per-core stacks (5,200 bytes on a 16-core machine).

Two overloads help with the rest. `warmUpRuns` runs the warm-up more than once, for code that reaches its steady state
gradually (a cache filling over several calls). Passing the code's input as state lets both delegates be `static`
lambdas, which allocate no closure: `AllocationAssert.None(values, static v => Sum(v), static v => Sum(v))`. A box only
the optimizing JIT removes can still show after a few runs, because tiered compilation recompiles in the background: run
such a test with `DOTNET_TieredCompilation=0`.

The analyzer proves what the code *can* do; the test confirms what it *does*, including inside library code the
manifest vouches for. Use both on the paths that matter.

## What isn't checked

Some code runs outside the measured path, or outside what a compile-time check can see:

- **Static constructors and static field initializers.** `static readonly List<int> s_cache = new();` and
  `static Foo() { ... }` run once, the first time the type is used. That is a one-time cost, like JIT compilation,
  and the warm-up run of `AllocationAssert.None(warmUp, measured)` takes it out of the measurement; reporting every
  type's static setup would be noise. `[NoGC]` on a type or the assembly doesn't cover its static constructor (a
  `[NoGC]` written on the static constructor itself does).
- **What a vouched-for member does inside.** A `[NoGC]` member of another assembly, a manifest entry, and Patina's
  allocators are trusted: their bodies aren't read. The run-time check confirms them.
- **The runtime's own work:** JIT compilation, type loading, a pool's growth to its working size, and P/Invoke
  marshalling (an `extern` method has no body to read, so a call to one is PAT052 unless it is vouched for).
- **Reflection.** `MethodInfo.Invoke` and the like are calls to members not known to be allocation-free (PAT052); what
  the invoked code does isn't followed.
- **Lambda bodies written outside `[NoGC]` code.** A delegate handed in from elsewhere is invoked as a delegate, whose
  target isn't known (PAT052).

`dynamic` is checked: any use of it is PAT051.

## Rules

| Rule | Default | Fires when |
| --- | --- | --- |
| [PAT051](rules/PAT051.md) | Error | `[NoGC]` code allocates, or calls a member that does |
| [PAT052](rules/PAT052.md) | Warning | `[NoGC]` code calls a member not known to be allocation-free |
| [PAT053](rules/PAT053.md) | Error | `[NoGC]` on an async method or an iterator |
| [PAT054](rules/PAT054.md) | Error | An override or implementation of a `[NoGC]` member allocates |
