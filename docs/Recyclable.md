# Recycled objects with real constructors: `[Recyclable]`

An `Arena` and a `ObjectPool<T>` hand out the same objects again and again: after warm-up, allocating from them makes
no GC allocations. The catch is construction. A constructor can't be run on an object that already exists, so the
low-level entry points, `arena.NewObject<T>()` and `pool.NewObject()`, return an object as its last user left it and
leave the caller to set every field by hand. `readonly` fields, field initializers and constructor checks don't work
that way.

`[Recyclable]` fixes that, and so does `[ArenaObject]` on a class, which implies it. Mark a `partial` class, and
Patina's generator writes factories that take an object from the allocator, reset its fields, and run the class's
**real constructor** on it:

```csharp
using Patina;
using Patina.Runtime;

[ArenaObject]                               // lives in arenas
public partial class Node
{
    public readonly int Key;
    public Node? Next;
    public List<int> Tags = new();          // field initializers re-run too: they're part of the constructor

    public Node(int key, Node? next = null) { Key = key; Next = next; }
}

[Recyclable]                                // reused through a pool
public sealed partial class Message : IDisposable
{
    public int Id;
    public Message(int id) => Id = id;
}

using var arena = new Arena();
var n = arena.New<Node>(1);                 // a recycled Node (or a new one while the arena grows), built by Node(int, Node?)

using var m = ObjectPool<Message>.Shared.New(2);   // the same, from a pool; disposing it returns it
```

Ordinary `new Node(1)` still works and allocates on the GC heap.

## `[ArenaObject]` or `[Recyclable]`

A class that lives in arenas wants two things: the recycling above, and the region checks that keep its objects from
outliving their arena. `[ArenaObject]` on a class gives both, so it needs no `[Recyclable]` beside it. `[Recyclable]`
alone is for a class you reuse through `ObjectPool<T>`, whose objects are each owned by whoever took them.

| You write | Meaning |
| --- | --- |
| `[ArenaObject] partial class Node` | Lives in arenas: the generated recycling plumbing **and** the region checks |
| `[Recyclable] partial class Message` | Reusable through `ObjectPool<T>`; each object individually owned; no region checks |
| `[ArenaObject, Recyclable]` | Allowed but redundant: PAT050 (Info), whose fix removes `[Recyclable]` |
| `[ArenaObject] struct` (native arena objects) | No recycling: it isn't a class |

Use one class for each role. An `[ArenaObject]` class in an `ObjectPool<T>` is PAT049 (Warning): a pooled object isn't
bound to an arena, so the region checks would report escapes that aren't there.

The constructor runs through `[UnsafeAccessor(UnsafeAccessorKind.Method, Name = ".ctor")]` (.NET 8 and later), which the
runtime binds directly: no reflection, the cost of an ordinary call, and it works with NativeAOT and trimming. The
generator ships in the [Patina.NET](https://www.nuget.org/packages/Patina.NET) package; the attribute and the
allocators are in Patina.Runtime.

## What you get

Per `[Recyclable]` class, for each `public` or `internal` constructor (with the constructor's accessibility):

| Call | What it does |
| --- | --- |
| `arena.New<Node>(args)` | An object from the `Arena`: reset, then `Node(args)`. Lives until the arena's `Reset()` or `Dispose()`. |
| `pool.New(args)` | An object from the `ObjectPool<Node>` (or `ObjectPool<Node>.Shared`): reset, then `Node(args)`. The caller owns it. |
| `NodeRecycling.Construct(ref arena, args)` | The same as `arena.New<Node>(args)`, for code generic over `IArena` (`where TArena : struct, IArena`). Managed arenas only: a `NativeArena` holds no managed objects. |

`arena.New<Node>()` with no arguments is the factory too: C# drops `Arena.New<T>() where T : unmanaged` for a class.
The class also gets `IRecyclable<Node>` (its blank objects come from `RuntimeHelpers.GetUninitializedObject`, so no
constructor runs until a factory runs one) and `ThrowIfStale()`, the debug check described below.

The arena and pool arrive as `in` parameters: a `using var` arena or pool works (C# can't pass a `using` variable by
`ref`), and so does `ObjectPool<Node>.Shared`, which returns a reference. Nothing is copied.

## The reset rule

A recycled object isn't zeroed again, so before each construction the generated code sets **every instance field the
class declares** to `default`, `readonly` fields and auto-property backing fields included. Then the constructor runs,
with its field initializers. A field the constructor doesn't assign is therefore `default` on reuse, exactly as for a
new object, never the last user's value.

What a reused object still costs: a field initializer that allocates (`List<int> Tags = new()`) allocates on every
construction, as it does with `new`. Keep allocating initializers out of classes you recycle in hot loops, or reuse
what the old object held in the constructor.

## Base classes

A `[Recyclable]` class may derive from:

- another `[Recyclable]` class: its reset runs first, and its constructor runs through the derived constructor's
  `: base(...)`, as usual; or
- a class that declares no instance fields (an abstract class with abstract members, `object`).

A base class with fields of its own that isn't `[Recyclable]` is an error (PAT037): nothing would reset its fields.

Each class has its own factories. Ask for the class you want: `arena.New<Circle>(2)` builds a `Circle` with a `Circle`
constructor. A subclass that isn't `[Recyclable]` has no factory (`arena.New<Sub>(1)` doesn't compile), and a call that
would bind to a base class's factory because the subclass has no constructor taking those arguments is PAT040.

**Same parameters in one hierarchy.** When a `[Recyclable]` subclass has a constructor with the same parameters as one
of its `[Recyclable]` base class's, `arena.New<Circle>(2)` is ambiguous (CS0121). Each class's arena factory is a
generic extension, `New<TSelf>(this in Arena arena, ...)`, told apart from the others only by its constraints on
`TSelf` (`IRecyclable<TSelf>` and `IRecyclable<Shape>` for `Shape`'s). A subclass implements its base class's
`IRecyclable<Shape>` too, so for `TSelf = Circle` both factories apply, with the same parameters, and C# can't choose.
Unrelated classes don't have this problem: `Node`'s and `Message`'s `(int)` factories never both apply, because neither
type implements the other's `IRecyclable<T>`. To fix it, give the subclass's constructor different parameters, or call
the subclass's factory directly: `CircleRecycling.Construct(ref arena, 2)` (pass the arena with `ref`; a `using`
variable can't be, so declare that arena without `using` and dispose it in `finally`). A Patina diagnostic that explains
the ambiguity may come later; for now the compiler's CS0121 is the error.

## Pools and Dispose

A pool object goes back to its pool when it's disposed. Declare `IDisposable` on the class and the generated `Dispose`
releases the `[Owns]` fields and then returns the object to the pool it came from (an object from an arena or the heap
goes nowhere):

```csharp
[Recyclable]
public sealed partial class Message : IDisposable
{
    [Owns] private RentedArray<byte> _body;
    public readonly int Id;

    public Message(int id, int length) { Id = id; _body = ArrayPool<byte>.Shared.New(length); }
}

using (var message = ObjectPool<Message>.Shared.New(1, 64))
{
    ...
}                                           // the body goes back to its pool, then the object to ObjectPool<Message>.Shared
```

The class needs no `[Owns]` fields for this; with none, `Dispose` only returns the object. A derived class's object is
returned to its own pool by the base class's generated `Dispose`.

A `[Recyclable]` class without `IDisposable` gets no generated `Dispose`. An arena frees its objects without disposing
anything, so such a class can't own anything either: an `[Owns]` member there is [PAT047](rules/PAT047.md). An object of
it taken from a pool goes back only through `ObjectPool<Node>.ReturnToPool(node)`.

`ObjectPool<T>` is like Microsoft.Extensions.ObjectPool's `ObjectPool<T>`, but `New(args)` runs your constructor on a
reused object, and disposing the object returns it: one way out and one way back, so an object can't be returned
twice. The two share a simple name on purpose. In a file that uses both, alias one namespace:

```csharp
using Patina.Runtime;
using MsObjectPool = Microsoft.Extensions.ObjectPool;

using var message = ObjectPool<Message>.Shared.New(1, 64);                       // Patina's
var builders = MsObjectPool.ObjectPool.Create(new MsObjectPool.StringBuilderPooledObjectPolicy());   // Microsoft's
```

## What Patina checks

The factories carry the same annotations as `NewObject`, so the existing rules see their results the same way:

- `arena.New<T>(...)` is `[return: RegionOf(nameof(arena))]`. For an `[ArenaObject]` class, Patina reports an
  object escaping its arena (PAT032) or used after `Reset()` (PAT035). Arguments the constructor may keep are
  `[StoredIn(nameof(arena))]`, so linking objects of the same arena is fine.
- `pool.New(...)` is `[return: Owned]`: the caller owns the object, which must be disposed or given away (PAT001 and the rest).
- From [`[NoGC]`](NoGC.md) code, a factory call is judged as the constructor it runs, field initializers included: the
  `Node` above can't be built there, because `Tags = new()` allocates a list on every construction
  (*'Node..ctor' allocates: field initializer 'Tags': 'new()' allocates a List&lt;int&gt;*). Give such a field its value
  from a pool, or leave it out of the hot path's types.

And the new rules:

| Rule | Fires when |
| --- | --- |
| [PAT036](rules/PAT036.md) | `[Recyclable]`, or `[ArenaObject]` on a class, on a type the generator can't take: not `partial`, abstract, static, a struct, private, or generic on .NET 8 |
| [PAT037](rules/PAT037.md) | The base class has instance fields and isn't `[Recyclable]` or an `[ArenaObject]` class |
| [PAT038](rules/PAT038.md) | No public or internal constructor |
| [PAT039](rules/PAT039.md) | `arena.NewObject<T>()` or `pool.NewObject()` on a `[Recyclable]` class, which skips its constructor |
| [PAT047](rules/PAT047.md) | An `[Owns]` member on a `[Recyclable]` class that isn't `IDisposable`, which no arena ever disposes |
| [PAT040](rules/PAT040.md) | `arena.New<Derived>(...)` binds to a base class's factory |
| [PAT049](rules/PAT049.md) | An `[ArenaObject]` class used with `ObjectPool<T>` |
| [PAT050](rules/PAT050.md) | `[Recyclable]` beside `[ArenaObject]` on a class, which already implies it |

## The debug check

In Debug builds (`DEBUG` defined), `arena.New<T>(...)` records the arena's generation in the object, and the generated
`ThrowIfStale()` throws `StaleArenaObjectException` once the arena has been reset or disposed since. C# can't check every
member access for you, so call it at the start of members that may be
reached through a stale reference. The call is `[Conditional("DEBUG")]`: Release builds have neither the field nor the
check.

```csharp
public int Length()
{
    ThrowIfStale();
    return Next is null ? 1 : 1 + Next.Length();
}
```

PAT035 is the static check; `ThrowIfStale` is the net under it, until the arena hands the object out again.

## Generic classes

A generic class works on .NET 9 and later: the generated accessors live in a class nested in it, with the same type
parameters, which is the shape the runtime requires. On .NET 8 the runtime rejects `[UnsafeAccessor]` for a generic
class's constructor, so Patina reports PAT036 there. From an arena, name the class's type arguments too:
`arena.New<Box<string>, string>("a")`. A pool infers them: `pool.New("a")`.

## When to implement `IRecyclable<T>` by hand

When the class can't be `[Recyclable]`: a generic class on .NET 8, or a class whose base has fields you don't control.
Implement `CreateBlank` and `Home`, take objects with `NewObject`, and set every field yourself. That's what the
generated code does, without the constructor.
