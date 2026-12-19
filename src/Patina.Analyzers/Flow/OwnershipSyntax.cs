using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Patina.Analyzers.Flow;

/// <summary>Syntactic facts the operation tree does not expose. None of these need a semantic model.</summary>
internal static class OwnershipSyntax
{
    /// <summary>Whether the local is declared by a <c>using</c> declaration or <c>using</c> statement.</summary>
    public static bool IsUsingLocal(ISymbol symbol)
    {
        if (symbol is not ILocalSymbol local || local.DeclaringSyntaxReferences.Length == 0)
        {
            return false;
        }

        var declarator = local.DeclaringSyntaxReferences[0].GetSyntax() as VariableDeclaratorSyntax;
        return declarator?.Parent?.Parent switch
        {
            LocalDeclarationStatementSyntax statement => !statement.UsingKeyword.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.None),
            UsingStatementSyntax => true,
            _ => false,
        };
    }

    /// <summary>
    /// Whether <paramref name="reference"/> sits inside the repeated part of a loop that never assigns
    /// <paramref name="name"/>: a give there runs again on the next iteration (PAT012).
    /// </summary>
    public static bool IsInLoopWithoutAssignment(SyntaxNode reference, string name)
    {
        for (SyntaxNode? child = reference, node = reference.Parent; node is not null; child = node, node = node.Parent)
        {
            switch (node)
            {
                case AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or MemberDeclarationSyntax:
                    return false;

                case ForStatementSyntax forLoop when child == forLoop.Statement || child == forLoop.Condition || (child is ExpressionSyntax incrementor && forLoop.Incrementors.Contains(incrementor)):
                case ForEachStatementSyntax forEach when child == forEach.Statement:
                case WhileStatementSyntax whileLoop when child == whileLoop.Statement || child == whileLoop.Condition:
                case DoStatementSyntax doLoop when child == doLoop.Statement || child == doLoop.Condition:
                    return !AssignsInside(node, name);
            }
        }

        return false;
    }

    private static bool AssignsInside(SyntaxNode loop, string name)
    {
        if (loop is ForEachStatementSyntax forEach && forEach.Identifier.ValueText == name)
        {
            return true;
        }

        foreach (var node in loop.DescendantNodes())
        {
            switch (node)
            {
                case VariableDeclaratorSyntax declarator when declarator.Identifier.ValueText == name:
                case AssignmentExpressionSyntax { Left: IdentifierNameSyntax target } when target.Identifier.ValueText == name:
                case SingleVariableDesignationSyntax designation when designation.Identifier.ValueText == name:
                case ForEachStatementSyntax nested when nested.Identifier.ValueText == name:
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether calling <paramref name="constructor"/> runs no code that could throw. The constructor only stores its
    /// arguments: a primary constructor (a record's positional one), an implicit one, or one whose body is nothing but
    /// <c>Member = parameter;</c> into this type's own fields or auto-properties of the parameter's type (no conversion
    /// that could run user code), with no <c>this(...)</c> and no base arguments. Its type declares no field, property or
    /// event initializer and no static constructor, and its base's parameterless constructor is the same kind, or
    /// <c>object</c>'s. Types from metadata are unknown, so false.
    /// </summary>
    public static bool StoresOnly(IMethodSymbol constructor) => StoresOnly(constructor, 0);

    private static bool StoresOnly(IMethodSymbol constructor, int depth)
    {
        var type = constructor.ContainingType;
        if (type is null || depth > 16)
        {
            return false;
        }

        if (type.SpecialType == SpecialType.System_Object)
        {
            return true;
        }

        if (type.DeclaringSyntaxReferences.Length == 0)
        {
            return false;
        }

        if (!constructor.IsImplicitlyDeclared)
        {
            var syntax = constructor.DeclaringSyntaxReferences.Length == 1 ? constructor.DeclaringSyntaxReferences[0].GetSyntax() : null;
            var storesOnly = syntax switch
            {
                TypeDeclarationSyntax { ParameterList: not null } => true,
                ConstructorDeclarationSyntax declared => AssignsParametersOnly(declared, constructor),
                _ => false,
            };
            if (!storesOnly)
            {
                return false;
            }
        }

        foreach (var reference in type.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax() is not TypeDeclarationSyntax declaration)
            {
                return false;
            }

            if (declaration.BaseList is { } baseList)
            {
                foreach (var baseType in baseList.Types)
                {
                    if (baseType is PrimaryConstructorBaseTypeSyntax)
                    {
                        return false;
                    }
                }
            }

            foreach (var member in declaration.Members)
            {
                var runsCode = member switch
                {
                    FieldDeclarationSyntax field => !field.Modifiers.Any(Microsoft.CodeAnalysis.CSharp.SyntaxKind.ConstKeyword)
                                                    && field.Declaration.Variables.Any(v => v.Initializer is not null),
                    EventFieldDeclarationSyntax @event => @event.Declaration.Variables.Any(v => v.Initializer is not null),
                    PropertyDeclarationSyntax property => property.Initializer is not null,
                    ConstructorDeclarationSyntax ctor => ctor.Modifiers.Any(Microsoft.CodeAnalysis.CSharp.SyntaxKind.StaticKeyword),
                    _ => false,
                };
                if (runsCode)
                {
                    return false;
                }
            }
        }

        if (type.TypeKind == TypeKind.Struct)
        {
            return true;
        }

        if (type.BaseType is not { } baseClass)
        {
            return false;
        }

        foreach (var candidate in baseClass.InstanceConstructors)
        {
            if (candidate.Parameters.Length == 0)
            {
                return StoresOnly(candidate, depth + 1);
            }
        }

        return false;
    }

    /// <summary>
    /// An explicit constructor whose body only copies parameters into this type's own fields or auto-properties of the
    /// same type (<c>Value = value;</c>, <c>this.value = value;</c>), with no <c>this(...)</c> and no base arguments.
    /// </summary>
    private static bool AssignsParametersOnly(ConstructorDeclarationSyntax declaration, IMethodSymbol constructor)
    {
        if (declaration.Initializer is { } initializer
            && (initializer.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.ThisConstructorInitializer)
                || initializer.ArgumentList.Arguments.Count > 0))
        {
            return false;
        }

        if (declaration.ExpressionBody is { } arrow)
        {
            return IsParameterStore(arrow.Expression, constructor);
        }

        if (declaration.Body is not { } body)
        {
            return false;
        }

        foreach (var statement in body.Statements)
        {
            if (statement is not ExpressionStatementSyntax { Expression: var expression } || !IsParameterStore(expression, constructor))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsParameterStore(ExpressionSyntax expression, IMethodSymbol constructor)
    {
        if (expression is not AssignmentExpressionSyntax assignment
            || !assignment.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.SimpleAssignmentExpression)
            || assignment.Right is not IdentifierNameSyntax source)
        {
            return false;
        }

        var target = assignment.Left switch
        {
            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name: IdentifierNameSyntax name } => name.Identifier.ValueText,
            IdentifierNameSyntax name when constructor.Parameters.All(p => p.Name != name.Identifier.ValueText) => name.Identifier.ValueText,
            _ => null,
        };
        var parameter = constructor.Parameters.FirstOrDefault(p => p.Name == source.Identifier.ValueText);
        if (target is null || parameter is null || parameter.RefKind is RefKind.Ref or RefKind.Out)
        {
            return false;
        }

        var members = constructor.ContainingType.GetMembers(target);
        if (members.Length != 1)
        {
            return false;
        }

        var (memberType, stores) = members[0] switch
        {
            IFieldSymbol { IsStatic: false } field => (field.Type, true),
            // Not abstract, virtual or override: assigning one of those can run an override's setter.
            IPropertySymbol { IsStatic: false, IsAbstract: false, IsVirtual: false, IsOverride: false, IsExtern: false } property
                => (property.Type, IsAutoProperty(property)),
            _ => ((ITypeSymbol?)null, false),
        };
        return stores && SymbolEqualityComparer.Default.Equals(memberType, parameter.Type);
    }

    /// <summary>A property declared with accessors that have no bodies: its setter (or init) only stores to the backing field.</summary>
    private static bool IsAutoProperty(IPropertySymbol property)
        => property.DeclaringSyntaxReferences.Length == 1
           && property.DeclaringSyntaxReferences[0].GetSyntax() is PropertyDeclarationSyntax { ExpressionBody: null, AccessorList: { } accessors }
           && accessors.Accessors.All(a => a.Body is null && a.ExpressionBody is null);
}
