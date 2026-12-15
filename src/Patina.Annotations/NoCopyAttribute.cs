using System;

namespace Patina;

/// <summary>
/// On a generic type parameter: the generic type or method never copies a value of this type, so no value of it ever
/// has two owners (a collection that hands its elements over to new storage as it grows, a helper that takes and
/// returns by <c>ref</c>). Non-copyable types
/// (<c>[Owned]</c>) may be used as its type argument; for any other type parameter Patina assumes the generic copies
/// its values freely, as <c>List&lt;T&gt;</c> and LINQ do (PAT026).
/// </summary>
[AttributeUsage(AttributeTargets.GenericParameter, Inherited = false, AllowMultiple = false)]
public sealed class NoCopyAttribute : Attribute
{
}
