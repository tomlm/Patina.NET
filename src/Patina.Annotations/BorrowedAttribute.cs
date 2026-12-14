using System;

namespace Patina;

/// <summary>
/// Marks an explicit borrow. On a parameter or field it documents that the value is used but not owned.
/// On a return value (<c>[return: Borrowed]</c>) it tells callers they receive a borrow, overriding the
/// factory-name convention (<c>Create*</c>, <c>Open*</c>, ...).
/// On a parameter of an <see cref="ArenaObjectAttribute"/> type it is a promise Patina checks: the method uses the
/// argument (and may return it) but never keeps it, so an arena object may be passed to it (PAT032).
/// </summary>
[AttributeUsage(
    AttributeTargets.Parameter | AttributeTargets.Field | AttributeTargets.Property | AttributeTargets.ReturnValue,
    Inherited = true,
    AllowMultiple = false)]
public sealed class BorrowedAttribute : Attribute
{
}
