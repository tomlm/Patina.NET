using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Patina.Analyzers.Flow;

/// <summary>
/// A normalized pool identity: the pool type that declares the rent/return pair, a key for the instance, and
/// display text. Only identities Patina is sure of are produced: a static member (<c>ArrayPool&lt;byte&gt;.Shared</c>),
/// or a field or local initialized right there with a fresh pool (<c>ArrayPool&lt;T&gt;.Create()</c>, <c>.WithLimit(n)</c>, <c>new</c>) or
/// with a static <c>Shared</c> member. Everything else (parameters, method results, fields set elsewhere) is unknown.
/// </summary>
internal readonly struct PoolIdentity
{
    private PoolIdentity(string poolType, string key, string display)
    {
        PoolType = poolType;
        Key = key;
        Display = display;
    }

    /// <summary>The type declaring the method (after following overrides), so only rent/return pairs of one pool type compare.</summary>
    public string PoolType { get; }

    public string Key { get; }

    public string Display { get; }

    public static PoolIdentity? Of(IInvocationOperation invocation)
    {
        var method = invocation.TargetMethod;
        while (method.OverriddenMethod is { } overridden)
        {
            method = overridden;
        }

        // An extension on a pool (pool.New(n), pool.TryNew(n, out var a)): the pool is the first argument, and its type the pool type.
        var extension = invocation.Instance is null && method.IsExtensionMethod && invocation.Arguments.Length > 0
                        && method.Parameters[0].Type is INamedTypeSymbol;
        var poolType = extension
            ? ((INamedTypeSymbol)method.Parameters[0].Type).OriginalDefinition.ToDisplayString()
            : method.ContainingType.OriginalDefinition.ToDisplayString();
        var receiver = OperationHelpers.Unwrap(extension ? invocation.Arguments[0].Value : invocation.Instance);
        switch (receiver)
        {
            case IPropertyReferenceOperation { Instance: null } property:
                return Static(poolType, property.Property);

            case IFieldReferenceOperation { Instance: null } field:
                return Static(poolType, field.Field);

            case IFieldReferenceOperation { Instance: IInstanceReferenceOperation } field:
                return FromInitializer(poolType, field.Field, "this." + field.Field.Name, field.Field.Name);

            case IPropertyReferenceOperation { Instance: IInstanceReferenceOperation, Arguments.Length: 0 } property:
                return FromInitializer(poolType, property.Property, "this." + property.Property.Name, property.Property.Name);

            case ILocalReferenceOperation local:
                return FromInitializer(poolType, local.Local, "local." + local.Local.Name, local.Local.Name);

            default:
                return null;
        }
    }

    private static PoolIdentity Static(string poolType, ISymbol member)
    {
        var display = member.ContainingType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) + "." + member.Name;
        return new PoolIdentity(poolType, "static." + TypeKey(member.ContainingType) + "." + member.Name, display);
    }

    /// <summary>Type text without nullable annotations ('var' locals are inferred as nullable).</summary>
    private static string TypeKey(ITypeSymbol type) => type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString();

    /// <summary>A field, property, or local is identified by its own initializer, seen in its declaration.</summary>
    private static PoolIdentity? FromInitializer(string poolType, ISymbol symbol, string key, string display)
    {
        if (symbol.DeclaringSyntaxReferences.Length != 1)
        {
            return null;
        }

        var initializer = symbol.DeclaringSyntaxReferences[0].GetSyntax() switch
        {
            VariableDeclaratorSyntax declarator => declarator.Initializer?.Value,
            PropertyDeclarationSyntax property => property.Initializer?.Value,
            _ => null,
        };

        switch (initializer)
        {
            // = ArrayPool<byte>.Shared: the same pool as the static member.
            case MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Shared" } shared
                when symbol is IFieldSymbol or ILocalSymbol or IPropertySymbol:
                var type = symbol switch
                {
                    IFieldSymbol f => f.Type,
                    ILocalSymbol l => l.Type,
                    IPropertySymbol p => p.Type,
                    _ => null,
                };
                return type is null
                    ? null
                    : new PoolIdentity(poolType, "static." + TypeKey(type) + ".Shared", shared.ToString());

            // = ArrayPool<byte>.Create(...), = ArrayPool<byte>.Shared.WithLimit(n), = new MyPool(): a pool of its own.
            case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Create" or "WithLimit" } }:
            case BaseObjectCreationExpressionSyntax:
                return new PoolIdentity(poolType, key, display);

            default:
                return null;
        }
    }
}
