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
and neither are generic methods, `ref` returns or indexers. A constructor with no parameters has no factory:
`arena.New<T>()` with no arguments is the arena's own method, which returns zeroed memory without running a
constructor.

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

In Debug builds, every member access through a handle also checks the arena's generation, the way Keen#'s compiled
code does: after `Reset()` or `Dispose()` it throws `StaleArenaObjectException`, even where the analyzer can't follow
the handle. The allocation then carries a small header; Release builds have no header and no check
(`[Conditional("DEBUG")]`).

| Rule | Fires when |
| --- | --- |
| [PAT043](rules/PAT043.md) | `[NativeObject]` on something the generator can't take: not a `partial struct`, nested, generic, a `ref struct`, unsafe code not allowed, or the handle's name already taken |
| [PAT044](rules/PAT044.md) | The struct has a managed field (a class, string, array...), which can't live in native memory |
| [PAT045](rules/PAT045.md) (Info) | A field holds another native object by value, where its handle was probably meant |
| [PAT046](rules/PAT046.md) | A native object allocated from a managed `Arena`, whose memory can move |

## Performance

A handle is one pointer, and its members are inlined: in Release builds `node.Left.Check()` compiles to pointer
arithmetic and a call. The factories run the constructor directly on the allocated memory (through a generated
`[UnsafeAccessor]`), without building the struct on the stack and copying it.

Two things are worth knowing on hot paths, measured with NativeAOT on binary-trees:

- **Pass the arena by `ref` through recursive code.** `BottomUpTree(ref NativeArena arena, ...)` was about 13% faster
  than the same method taking `in NativeArena`. A `using` variable can't be passed by `ref`, so release such an arena
  in a `finally` instead, as [the benchmark](../benchmarks/BinaryTrees.CSharpNative/Program.cs) does.
- **`[module: SkipLocalsInit]`** saves zeroing the handle temporaries of every recursive call.

## How it compares

Keen# lowers a `.ks` class allocated from a `NativeArena` to the same shape: an unmanaged struct used through a pointer,
with `p.M` rewritten to `p->M`. A source generator can't rewrite your code, so it adds the handle instead. The
benchmark, Keen#'s binary-trees written with `[NativeObject]`, is
[benchmarks/BinaryTrees.CSharpNative](../benchmarks/BinaryTrees.CSharpNative/Program.cs).
