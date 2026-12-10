using System;

namespace Patina;

/// <summary>
/// Marks an explicit borrow. On a parameter or field it documents that the value is used but not owned.
/// On a return value (<c>[return: Borrowed]</c>) it tells callers they receive a borrow, overriding the
/// factory-name convention (<c>Create*</c>, <c>Open*</c>, ...).
/// </summary>
[AttributeUsage(
    AttributeTargets.Parameter | AttributeTargets.Field | AttributeTargets.Property | AttributeTargets.ReturnValue,
    Inherited = true,
    AllowMultiple = false)]
public sealed class BorrowedAttribute : Attribute
{
}
