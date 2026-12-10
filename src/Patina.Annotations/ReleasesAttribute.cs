using System;

namespace Patina;

/// <summary>
/// Calling the method releases a value. Without arguments the receiver is released (for example
/// <c>Close()</c> or <c>Shutdown()</c>). With a parameter name (<c>[Releases(nameof(buffer))]</c>) the
/// matching argument is released (for example a custom pool's <c>Return</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = true, AllowMultiple = true)]
public sealed class ReleasesAttribute : Attribute
{
    /// <summary>The method releases its receiver.</summary>
    public ReleasesAttribute()
    {
    }

    /// <summary>The method releases the argument passed to <paramref name="parameterName"/>.</summary>
    /// <param name="parameterName">The name of the released parameter; use <c>nameof</c>.</param>
    public ReleasesAttribute(string parameterName)
    {
        ParameterName = parameterName;
    }

    /// <summary>The released parameter, or <see langword="null"/> when the receiver is released.</summary>
    public string? ParameterName { get; }
}
