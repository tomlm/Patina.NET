using System;

namespace Patina;

/// <summary>
/// The callee takes ownership of this argument only when the method returns <see cref="ReturnValue"/>; otherwise
/// the caller still owns it. Use it for try-patterns, the way <c>[NotNullWhen(true)]</c> is used for nullability:
/// <code>bool TryAdd([OwnsWhen(true)] Stream stream);</code>
/// </summary>
[AttributeUsage(AttributeTargets.Parameter, Inherited = true, AllowMultiple = false)]
public sealed class OwnsWhenAttribute : Attribute
{
    /// <summary>Creates the attribute.</summary>
    /// <param name="returnValue">The return value that means the callee took ownership.</param>
    public OwnsWhenAttribute(bool returnValue)
    {
        ReturnValue = returnValue;
    }

    /// <summary>The return value that means the callee took ownership.</summary>
    public bool ReturnValue { get; }
}
