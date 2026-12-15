using System;

namespace Patina;

/// <summary>
/// On a type: values of this type are tracked by Patina and must be released exactly once. A <c>partial</c> owned type
/// that lists <c>IDisposable</c> (or <c>IAsyncDisposable</c>) in its declaration and writes no <c>Dispose</c> of its own
/// gets one generated, releasing its <see cref="OwnsAttribute"/> members in reverse declaration order.
/// On a return value (<c>[return: Owned]</c>): the caller receives ownership of the returned value.
/// </summary>
[AttributeUsage(
    AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Interface | AttributeTargets.ReturnValue,
    Inherited = true,
    AllowMultiple = false)]
public sealed class OwnedAttribute : Attribute
{
}
