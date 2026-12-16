# Native objects: `[NativeObject]`

A `NativeArena` (Patina.Runtime.Native) hands out memory that the garbage collector never sees and that never moves.
Objects built there cost no GC allocations and no collections, and a whole tree of them is freed at once by
`Reset()`. The catch, in plain C#, is that such an object is a struct reached through a pointer: `node->Left`,
`unsafe` everywhere, and nothing to stop a pointer from outliving its arena.

`[NativeObject]` removes the pointers from the code you write. Mark a `partial struct` with it, and Patina's generator
writes a handle type, `<Name>Ref`: one pointer, with forwarding members, so the code that uses the object reads like
class code.

```csharp
using Patina.Runtime.Native;

[NativeObject]
public partial struct TreeNode
{
    public TreeNodeRef Left, Right;

    public TreeNode(TreeNodeRef left, TreeNodeRef right) { Left = left; Right = right; }

    public int Check() => 1 + (Left.IsNull ? 0 : Left.Check() + Right.Check());
}

using var arena = new NativeArena();
TreeNodeRef node = arena.New<TreeNode>(left, right);   // allocated in the arena, the constructor run in place
int n = node.Left.Check();                              // no ->, no unsafe at the call site
arena.Reset();                                          // every node gone at once
```

The project needs `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>`, because the generated handle holds a pointer; your
own code doesn't need `unsafe`.

## What is generated

For `[NativeObject] partial struct TreeNode`:

| Generated | What it is |
| --- | --- |
| `TreeNodeRef` | A `readonly` struct holding one `TreeNode*`. `IsNull`, `TreeNodeRef.Null`, `==`/`!=`/`Equals`, `Pointer` (for interop) and `Value` (the object by `ref`) |
| Each field | A `ref` property: `node.Left = other` writes into native memory (`ref readonly` for a readonly field) |
| Each property and method | A forwarding member that calls the object's own: `node.Check()` is `_p->Check()`. The method's Patina attributes (`[Borrowed]`, `[Owns]`, ...) are copied, so callers through the handle see them |
| `arena.New<TreeNode>(...)` | One extension per constructor on `NativeArena`: allocates the struct and runs the constructor in place. Its result is `[return: RegionOf(nameof(arena))]`, and a handle the constructor may keep is `[StoredIn(nameof(arena))]` |
| `TreeNodeRef.Construct(ref arena, ...)` | The same for code generic over the arena: `where TArena : struct, IArena, INativeAllocator` |
| `Self` (on `TreeNode`) | `this` as a handle, inside the struct's own methods. Valid because native memory never moves; only for an object reached through a handle, not for a copy on the stack |

Public and internal members are forwarded. A member named like one of the handle's own (`IsNull`, `Value`, ...) isn't,
and neither are generic methods, `ref` returns or indexers. A forwarder carries the method's Patina attributes
(`[NoGC]`, `[Consuming]`, `[return: Owned]`, and its parameters'), so code in another assembly sees them too.

A constructor with no parameters has no `arena.New<T>()` extension, because `arena.New<T>()` with no arguments is the
arena's own method (zeroed memory, no constructor). It gets `TreeNodeRef.Construct(ref arena)` and, for a poolable
struct, `pool.New()`. A struct with only fields gets them too, for its implicit constructor; those write `default`.

Make handles with these factories. A handle made from any other pointer (its pointer constructor is `internal`) has
no header: its Debug checks, and a poolable handle's `Dispose`, throw instead of reading memory that isn't there.

## What Patina checks

The handle and the struct are `[ArenaObject]`s: they live in the arena's region (see
[Arena regions](Annotations.md#arena-regions)).

```csharp
static TreeNodeRef s_kept;

using var arena = new NativeArena();
var node = arena.New<TreeNode>(TreeNodeRef.Null, TreeNodeRef.Null);
s_kept = node;                      // PAT032: the handle escapes its arena
arena.Reset();
node.Check();                       // PAT035: used after Reset()
```

In Debug builds, every member access through a handle also checks the arena's generation: after `Reset()` or `Dispose()` it throws `StaleArenaObjectException`, even where the analyzer can't follow
the handle. The allocation then carries a small header; Release builds have no header and no check
(`[Conditional("DEBUG")]`).

| Rule | Fires when |
| --- | --- |
| [PAT043](rules/PAT043.md) | `[NativeObject]` on something the generator can't take: not a `partial struct`, nested, generic, a `ref struct`, unsafe code not allowed, or the handle's name already taken |
| [PAT044](rules/PAT044.md) | The struct has a managed field (a class, string, array...), which can't live in native memory |
| [PAT045](rules/PAT045.md) (Info) | A field holds another native object by value, where its handle was probably meant |
| [PAT046](rules/PAT046.md) | A native object allocated from a managed `Arena`, whose memory can move |

## Pools: `NativeObjectPool<T>`

A native object from an arena lives in the arena's region and goes when the arena resets. For objects that come and go
one at a time, declare `IDisposable` on the struct, as a `[Recyclable]` class does to come from an `ObjectPool<T>`: it
becomes poolable, and the generator writes `pool.New(args)` and `pool.TryNew(args, out var h)` for each constructor.

```csharp
[NativeObject]
public partial struct Particle : IDisposable      // poolable: no Dispose to write
{
    public int X, Velocity, Life;
    public Particle(int x, int velocity, int life) { X = x; Velocity = velocity; Life = life; }
}

using var pool = new NativeObjectPool<Particle>(capacity: 64);   // slots allocated up front; single-threaded
using var p = pool.New(0, 1, 10);                                 // a slot, zeroed, the constructor run in place
p.X += p.Velocity;
// p.Dispose() returns the slot; the next New reuses it

var q = NativeObjectPool<Particle>.Shared.New(0, 2, 5);           // thread-safe, one pool per type
q.Dispose();                                                      // from any thread
```

- **The handle owns its slot.** Disposing it returns the slot and clears the handle, so a second `Dispose` of the same
  handle does nothing. Pool objects are owned values: Patina reports a leak (PAT001), a use after `Dispose` (PAT002) and
  a double dispose (PAT004). They aren't region-bound, so PAT032 and PAT035 don't apply.
- **A limit.** `new NativeObjectPool<T>(capacity)` hands out at most its capacity, or less with `.WithLimit(n)`: at the
  limit `New` throws and `TryNew` returns false. `RentedCount()` says how many are out. `Shared` has no limit: it
  allocates a slot when its caches are empty.
- **From an arena too.** A poolable struct can still come from a `NativeArena`; disposing that handle does nothing, and
  the arena frees it with everything else.
- **The cost.** Each poolable object carries a 16-byte header before it (its pool, and whether it is out), also in an
  arena. Arena-only types (no `IDisposable`) have no header.
- **Debug guards.** A returned slot is poisoned, returning one twice (through a copy of the handle) throws, a handle used
  after its object went back throws `ObjectDisposedException`, and disposing a pool with objects out throws.

The [Particles sample](../samples/Patina.Samples/Patina/Particles.cs) compares it with a hand-written free list.

## Performance

A handle is one pointer, and its members are inlined: in Release builds `node.Left.Check()` compiles to pointer
arithmetic and a call. The factories run the constructor directly on the allocated memory (through a generated
`[UnsafeAccessor]`), without building the struct on the stack and copying it.

Two things are worth knowing on hot paths, measured with NativeAOT on binary-trees:

- **Pass the arena by `ref` through recursive code.** `BottomUpTree(ref NativeArena arena, ...)` was about 13% faster
  than the same method taking `in NativeArena`. A `using` variable can't be passed by `ref`, so release such an arena
  in a `finally` instead, as [the benchmark](../benchmarks/BinaryTrees.CSharpNative/Program.cs) does.
- **`[module: SkipLocalsInit]`** saves zeroing the handle temporaries of every recursive call.

In [`[NoGC]`](NoGC.md) code, a factory call (`arena.New<Node>(...)`, `pool.New(...)`) is judged as the constructor it
runs: allocation-free when the constructor is.

## The benchmark

Hand-written C# would use the same shape, an unmanaged struct through a pointer, with `p->M` at every use; the handle
writes that for you. The benchmark, binary-trees written with `[NativeObject]`, is
[benchmarks/BinaryTrees.CSharpNative](../benchmarks/BinaryTrees.CSharpNative/Program.cs).
