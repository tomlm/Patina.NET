using System;
using System.ComponentModel;

namespace Patina.Runtime.Native;

/// <summary>
/// On a <c>partial struct</c>: an object that lives in native memory and is used like a class, through a handle.
/// Patina's generator (in the Patina.NET package) writes <c>&lt;Name&gt;Ref</c>, a struct holding one pointer, whose
/// members forward to the object's (fields as <c>ref</c> properties, properties and methods as calls), so code reads
/// like class code with no pointers and no <c>unsafe</c> at the call site:
/// <code>
/// [NativeObject]
/// public partial struct TreeNode
/// {
///     public TreeNodeRef Left, Right;
///     public TreeNode(TreeNodeRef left, TreeNodeRef right) { Left = left; Right = right; }
///     public int Check() => 1 + (Left.IsNull ? 0 : Left.Check() + Right.Check());
/// }
///
/// using var arena = new NativeArena();
/// TreeNodeRef node = arena.New&lt;TreeNode&gt;(left, right);   // allocated in the arena, constructor run in place
/// int n = node.Left.Check();
/// </code>
/// </summary>
/// <remarks>
/// <para>The struct must be <c>partial</c>, unmanaged (no reference-type fields: PAT044), non-generic and top-level, and the
/// project needs <c>&lt;AllowUnsafeBlocks&gt;true&lt;/AllowUnsafeBlocks&gt;</c> for the generated code (PAT043).</para>
/// <para>The handle is an <c>[ArenaObject]</c>: it lives in the arena's region, so Patina reports one that escapes it (PAT032)
/// or is used after the arena's <c>Reset()</c> (PAT035). In Debug builds every member access through a handle also checks
/// the arena's generation, and throws <see cref="StaleArenaObjectException"/> after a reset; Release builds have no
/// header and no check. Allocate native objects from a native arena: a managed <see cref="Arena"/>'s memory can move
/// (PAT046).</para>
/// <para>Inside the struct's own methods, the generated <c>Self</c> property is <c>this</c> as a handle, valid because
/// native memory never moves. A constructor with no parameters has no generated factory: <c>arena.New&lt;T&gt;()</c>
/// is the arena's own method, which returns zeroed memory without running a constructor.</para>
/// </remarks>
[AttributeUsage(AttributeTargets.Struct, Inherited = false, AllowMultiple = false)]
public sealed class NativeObjectAttribute : Attribute
{
}

/// <summary>
/// Implemented by the generator on every <c>[NativeObject]</c> struct: it lets the generated factories,
/// <c>arena.New&lt;T&gt;(...)</c>, be told apart by type. Not for use in code.
/// </summary>
/// <typeparam name="TSelf">The native object's own struct.</typeparam>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface INativeObject<TSelf>
    where TSelf : unmanaged, INativeObject<TSelf>
{
}
