using System.Collections.Generic;
using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Patina.Analyzers;
using Patina.Analyzers.Rules;
using Patina.CodeFixes.Infrastructure;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace Patina.CodeFixes;

/// <summary>
/// PAT042: adds the ownership attributes a public member's body implies, as Patina infers them for private members:
/// <c>[Owns]</c>, <c>[Borrowed]</c> or <c>[StoredIn]</c> on parameters, and <c>[return: Owned]</c>,
/// <c>[return: Borrowed]</c>, <c>[return: RegionOf]</c> or <c>[return: This]</c> on the result. Fix All supported.
/// </summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(InferenceFixer)), Shared]
public sealed class InferenceFixer : PatinaFixer
{
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create(Descriptors.PAT042_UndeclaredOwnership.Id);

    internal override Task<ImmutableArray<PatinaFix>> GetFixesAsync(Document document, SyntaxNode node, Diagnostic diagnostic, CancellationToken cancellationToken)
    {
        if (!diagnostic.Properties.TryGetValue(InferenceRules.AttributesProperty, out var encoded) || string.IsNullOrEmpty(encoded)
            || node.AncestorsAndSelf().OfType<BaseMethodDeclarationSyntax>().FirstOrDefault() is not { } method)
        {
            return Task.FromResult(ImmutableArray<PatinaFix>.Empty);
        }

        var updated = Apply(method, encoded!.Split('|'));
        return Task.FromResult(ImmutableArray.Create(new PatinaFix(
            "Add inferred ownership attributes",
            EquivalenceKeys.AddInferredOwnership,
            c => FixHelpers.ReplaceAsync(document, method, updated, c, "Patina"))));
    }

    private static BaseMethodDeclarationSyntax Apply(BaseMethodDeclarationSyntax method, IEnumerable<string> entries)
    {
        var returnAttributes = new List<AttributeSyntax>();
        foreach (var entry in entries)
        {
            var parts = entry.Split(':');
            if (parts[0] == "param" && parts.Length >= 3)
            {
                var parameter = method.ParameterList.Parameters.FirstOrDefault(p => p.Identifier.ValueText == parts[2]);
                if (parameter is null)
                {
                    continue;
                }

                var attribute = parts[1] switch
                {
                    "StoredIn" when parts.Length > 3 && parts[3].Length > 0 => Named("StoredIn", parts[3]),
                    var name => Attribute(IdentifierName(name)),
                };
                method = method.ReplaceNode(parameter, FixHelpers.AddAttributeFirst(parameter, attribute));
            }
            else if (parts[0] == "return" && parts.Length >= 2)
            {
                returnAttributes.Add(parts[1] == "RegionOf" && parts.Length > 2 && parts[2].Length > 0
                    ? Named("RegionOf", parts[2])
                    : Attribute(IdentifierName(parts[1])));
            }
        }

        if (returnAttributes.Count == 0)
        {
            return method;
        }

        // [return: A, B] on its own line above the method, with the method's indentation.
        var leading = method.GetLeadingTrivia();
        var indentation = leading.LastOrDefault(t => t.IsKind(SyntaxKind.WhitespaceTrivia));
        var list = AttributeList(
                AttributeTargetSpecifier(Token(SyntaxKind.ReturnKeyword)),
                SeparatedList(returnAttributes))
            .NormalizeWhitespace()
            .WithLeadingTrivia(leading)
            .WithTrailingTrivia(LineEnding(method));
        var rest = method.WithoutLeadingTrivia().WithLeadingTrivia(indentation == default ? TriviaList() : TriviaList(indentation));
        return rest.WithAttributeLists(rest.AttributeLists.Insert(0, list));
    }

    /// <summary>The document's own line ending, so the new line matches the rest of the file.</summary>
    private static SyntaxTrivia LineEnding(SyntaxNode node)
    {
        foreach (var trivia in node.SyntaxTree.GetRoot().DescendantTrivia())
        {
            if (trivia.IsKind(SyntaxKind.EndOfLineTrivia))
            {
                return trivia;
            }
        }

        return EndOfLine("\n");
    }

    private static AttributeSyntax Named(string name, string parameter)
        => Attribute(
            IdentifierName(name),
            AttributeArgumentList(SingletonSeparatedList(AttributeArgument(
                InvocationExpression(IdentifierName("nameof"), ArgumentList(SingletonSeparatedList(Argument(IdentifierName(parameter)))))))));
}
