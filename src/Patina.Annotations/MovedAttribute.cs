using System;

namespace Patina;

/// <summary>
/// On the return value of an instance method of an <c>[Owned]</c> struct, <c>[return: Moved]</c>: the method is a
/// clearing move. It returns the receiver's value and leaves the receiver <c>default</c>, so <c>x.Move()</c> moves
/// <c>x</c> exactly as <c>Own.Move(ref x)</c> does.
/// </summary>
/// <remarks>
/// C# can't pass a <c>using</c> local by <c>ref</c>, but a struct method called on one runs on the variable itself, so
/// it can clear it. That makes <c>x.Move()</c> the way to move out of a <c>using</c> variable: the <c>using</c> then
/// disposes an empty value, which does nothing.
/// <code>
/// [return: Moved]
/// public Lease Move() { var moved = this; this = default; return moved; }
///
/// using var lease = pool.New(16);
/// if (urgent) Keep(lease.Move());   // 'lease' is empty now; the using's Dispose does nothing
/// </code>
/// Patina checks the method (PAT041): it must belong to an <c>[Owned]</c> struct, return that struct, and assign
/// <c>this = default</c> on every path.
/// </remarks>
[AttributeUsage(AttributeTargets.ReturnValue, Inherited = false, AllowMultiple = false)]
public sealed class MovedAttribute : Attribute
{
}
