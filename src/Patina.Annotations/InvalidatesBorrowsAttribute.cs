using System;

namespace Patina;

/// <summary>
/// Calling this instance method invalidates every borrow into the instance (spans, memory, and pointers derived from
/// it) without releasing the instance itself, as an arena's <c>Reset()</c> does. Using such a view afterwards is
/// reported (PAT002/PAT003); the instance stays usable.
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = true, AllowMultiple = false)]
public sealed class InvalidatesBorrowsAttribute : Attribute
{
}
