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
    /// Whether calling <paramref name="constructor"/> runs no code that could throw: it is a primary constructor (a
    /// record's positional one) or an implicit one, which only store their arguments; its type declares no field,
    /// property or event initializer and no static constructor, passes no arguments to its base, and its base
    /// constructor is the same kind, or <c>object</c>'s. Types from metadata are unknown, so false.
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

        if (!constructor.IsImplicitlyDeclared
            && !(constructor.DeclaringSyntaxReferences.Length == 1
                 && constructor.DeclaringSyntaxReferences[0].GetSyntax() is TypeDeclarationSyntax { ParameterList: not null }))
        {
            return false;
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
}
