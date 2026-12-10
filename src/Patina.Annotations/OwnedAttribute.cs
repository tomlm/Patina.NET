using System;

namespace Patina;

/// <summary>
/// On a type: values of this type are tracked by Patina and must be released exactly once.
/// On a return value (<c>[return: Owned]</c>): the caller receives ownership of the returned value.
/// </summary>
[AttributeUsage(
    AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Interface | AttributeTargets.ReturnValue,
    Inherited = true,
    AllowMultiple = false)]
public sealed class OwnedAttribute : Attribute
{
}
