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
    /// <summary>
    /// On a <c>partial</c> type with <see cref="OwnsAttribute"/> fields: generate <c>Dispose</c> (and
    /// <c>DisposeAsync</c> when an owned field is async-disposable) and add the matching interfaces. Owned
    /// fields are released in reverse declaration order. Use this instead of declaring
    /// <c>public partial void Dispose();</c>, for example on a type derived from a disposable base.
    /// </summary>
    public bool GenerateDispose { get; set; }
}
