using System;

namespace Patina;

/// <summary>
/// On a generic type parameter: the generic type or method never duplicates a value of this type, it only moves it
/// (a collection that moves elements on growth, a helper that takes and returns by <c>ref</c>). Move-only types
/// (<c>[Owned]</c>) may be used as its type argument; for any other type parameter Patina assumes the generic copies
/// its values freely, as <c>List&lt;T&gt;</c> and LINQ do (PAT026).
/// </summary>
[AttributeUsage(AttributeTargets.GenericParameter, Inherited = false, AllowMultiple = false)]
public sealed class MoveSafeAttribute : Attribute
{
}
