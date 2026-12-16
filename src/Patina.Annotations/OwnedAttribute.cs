using System;

namespace Patina;

/// <summary>
/// On a type: values of this type are tracked by Patina and must be released exactly once. A <c>partial</c> owned type
/// that lists <c>IDisposable</c> (or <c>IAsyncDisposable</c>) in its declaration and writes no <c>Dispose</c> of its own
/// gets one generated, releasing its <see cref="OwnsAttribute"/> members in reverse declaration order.
/// On a return value (<c>[return: Owned]</c>): the caller receives ownership of the returned value.
/// On an <c>out</c> parameter (<c>[Owned] out Stream? s</c>): the caller receives ownership of what the method writes to
/// it, as it does a returned value. For a method that returns <see langword="bool"/>, only when it returns true.
/// </summary>
[AttributeUsage(
    AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Interface | AttributeTargets.ReturnValue | AttributeTargets.Parameter,
    Inherited = true,
    AllowMultiple = false)]
public sealed class OwnedAttribute : Attribute
{
}
