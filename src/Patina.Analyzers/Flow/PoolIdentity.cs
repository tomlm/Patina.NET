using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Patina.Analyzers.Flow;

/// <summary>
/// A normalized pool identity: the pool type that declares the rent/return pair, a key for the instance, and
/// display text. Only identities Patina is sure of are produced: a static member (<c>ArrayPool&lt;byte&gt;.Shared</c>),
/// or a field, property or local initialized right there with a fresh pool (<c>ArrayPool&lt;T&gt;.Create()</c>, <c>.WithLimit(n)</c>,
/// <c>new</c>) or with a static member, and never assigned again. Everything else (parameters, method results, members
/// set elsewhere) is unknown.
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

    public static PoolIdentity? Of(IInvocationOperation invocation, Compilation compilation)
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
                return FromInitializer(poolType, field.Field, "this." + field.Field.Name, field.Field.Name, compilation);

            case IPropertyReferenceOperation { Instance: IInstanceReferenceOperation, Arguments.Length: 0 } property:
                return FromInitializer(poolType, property.Property, "this." + property.Property.Name, property.Property.Name, compilation);

            case ILocalReferenceOperation local:
                return FromInitializer(poolType, local.Local, "local." + local.Local.Name, local.Local.Name, compilation);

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

    /// <summary>
    /// A field, property, or local is identified by its own initializer, seen in its declaration, as long as nothing
    /// assigns it again: <c>= Pools.Shared</c> is that static member, <c>= ArrayPool&lt;T&gt;.Create()</c> a pool of its own.
    /// </summary>
    private static PoolIdentity? FromInitializer(string poolType, ISymbol symbol, string key, string display, Compilation compilation)
    {
        if (symbol.DeclaringSyntaxReferences.Length != 1)
        {
            return null;
        }

        var declaration = symbol.DeclaringSyntaxReferences[0].GetSyntax();
        var initializer = declaration switch
        {
            VariableDeclaratorSyntax declarator => declarator.Initializer?.Value,
            PropertyDeclarationSyntax property => property.Initializer?.Value,
            _ => null,
        };

        if (initializer is null || MayBeAssignedElsewhere(symbol, declaration, compilation))
        {
            return null;
        }

        switch (initializer)
        {
            // = ArrayPool<byte>.Create(...), = ArrayPool<byte>.Shared.WithLimit(n), = new MyPool(): a pool of its own.
            case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Create" or "WithLimit" } }:
            case BaseObjectCreationExpressionSyntax:
                return new PoolIdentity(poolType, key, display);

            // = ArrayPool<byte>.Shared, = Pools.Other: the same pool as that static member.
            case MemberAccessExpressionSyntax or IdentifierNameSyntax:
                return SemanticModelFor(compilation, initializer.SyntaxTree).GetSymbolInfo(initializer).Symbol switch
                {
                    IFieldSymbol { IsStatic: true } field => Static(poolType, field),
                    IPropertySymbol { IsStatic: true, Parameters.Length: 0 } property => Static(poolType, property),
                    _ => null,
                };

            default:
                return null;
        }
    }

    /// <summary>
    /// Whether the pool variable may hold another pool than its initializer's: it is written again in its scope (the
    /// method for a local, the type for a member), or it is a member another type could write.
    /// </summary>
    private static bool MayBeAssignedElsewhere(ISymbol symbol, SyntaxNode declaration, Compilation compilation)
    {
        System.Collections.Generic.IEnumerable<SyntaxNode> scopes;
        switch (symbol)
        {
            case ILocalSymbol:
                scopes = new[] { declaration.FirstAncestorOrSelf<MemberDeclarationSyntax>() ?? declaration.SyntaxTree.GetRoot() };
                break;

            case IFieldSymbol field when field.IsConst:
                return false;

            case IFieldSymbol field when !field.IsReadOnly && field.DeclaredAccessibility != Accessibility.Private:
            case IPropertySymbol { SetMethod: { DeclaredAccessibility: not Accessibility.Private } }:
                return true;

            case IFieldSymbol or IPropertySymbol:
                scopes = symbol.ContainingType.DeclaringSyntaxReferences.Select(r => r.GetSyntax());
                break;

            default:
                return true;
        }

        foreach (var scope in scopes)
        {
            SemanticModel? model = null;
            foreach (var identifier in scope.DescendantNodes().OfType<IdentifierNameSyntax>())
            {
                if (identifier.Identifier.ValueText != symbol.Name || !IsWrite(identifier))
                {
                    continue;
                }

                model ??= SemanticModelFor(compilation, scope.SyntaxTree);
                if (SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(identifier).Symbol?.OriginalDefinition, symbol.OriginalDefinition))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Whether a name is written: assigned (also in a deconstruction), passed by <c>ref</c>/<c>out</c>, or aliased by <c>ref</c>.</summary>
    private static bool IsWrite(IdentifierNameSyntax identifier)
    {
        ExpressionSyntax current = identifier.Parent is MemberAccessExpressionSyntax access && access.Name == identifier ? access : identifier;
        while (current.Parent is ArgumentSyntax { Parent: TupleExpressionSyntax tuple })
        {
            current = tuple;
        }

        return current.Parent switch
        {
            AssignmentExpressionSyntax assignment => assignment.Left == current,
            ArgumentSyntax argument => argument.RefKindKeyword.IsKind(SyntaxKind.RefKeyword) || argument.RefKindKeyword.IsKind(SyntaxKind.OutKeyword),
            PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax or RefExpressionSyntax => true,
            _ => false,
        };
    }

#pragma warning disable RS1030 // A pool member's initializer and writes may be in another tree than the analyzed body.
    private static SemanticModel SemanticModelFor(Compilation compilation, SyntaxTree tree) => compilation.GetSemanticModel(tree);
#pragma warning restore RS1030
}
