using System;

namespace Patina;

/// <summary>
/// On the return value of an instance method of an <c>[Owned]</c> struct, <c>[return: Given]</c>: the method is a
/// clearing give. It returns the receiver's value and leaves the receiver <c>default</c>, so <c>x.Give()</c> gives
/// <c>x</c> away exactly as <c>Own.Give(ref x)</c> does.
/// </summary>
/// <remarks>
/// C# can't pass a <c>using</c> local by <c>ref</c>, but a struct method called on one runs on the variable itself, so
/// it can clear it. That makes <c>x.Give()</c> the way to give away a <c>using</c> variable: the <c>using</c> then
/// disposes an empty value, which does nothing.
/// <code>
/// [return: Given]
/// public Lease Give() { var given = this; this = default; return given; }
///
/// using var lease = pool.New(16);
/// if (urgent) Keep(lease.Give());   // 'lease' is empty now; the using's Dispose does nothing
/// </code>
/// Patina checks the method (PAT041): it must belong to an <c>[Owned]</c> struct, return that struct, and assign
/// <c>this = default</c> on every path.
/// </remarks>
[AttributeUsage(AttributeTargets.ReturnValue, Inherited = false, AllowMultiple = false)]
public sealed class GivenAttribute : Attribute
{
}
