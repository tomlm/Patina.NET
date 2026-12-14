// netstandard2.0 has no nullable-analysis attributes; the compiler recognizes these internal copies by name.
namespace System.Diagnostics.CodeAnalysis;

/// <summary>Null is allowed as an input even if the type disallows it.</summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Parameter | AttributeTargets.Property, Inherited = false)]
internal sealed class AllowNullAttribute : Attribute
{
}

/// <summary>The output is non-null if the named parameter is non-null.</summary>
[AttributeUsage(AttributeTargets.Parameter | AttributeTargets.Property | AttributeTargets.ReturnValue, AllowMultiple = true, Inherited = false)]
internal sealed class NotNullIfNotNullAttribute : Attribute
{
    /// <summary>Takes the name of the parameter the output's nullness follows.</summary>
    /// <param name="parameterName">The parameter name.</param>
    public NotNullIfNotNullAttribute(string parameterName) => ParameterName = parameterName;

    /// <summary>The parameter the output's nullness follows.</summary>
    public string ParameterName { get; }
}
