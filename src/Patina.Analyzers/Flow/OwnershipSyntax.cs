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
    /// <paramref name="name"/>: a move there runs again on the next iteration (PAT012).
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
}
