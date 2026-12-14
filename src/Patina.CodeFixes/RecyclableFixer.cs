using System.Collections.Immutable;
using System.Composition;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Patina.Analyzers;
using Patina.Analyzers.Rules;
using Patina.CodeFixes.Infrastructure;

namespace Patina.CodeFixes;

/// <summary>
/// PAT039: <c>arena.NewObject&lt;Node&gt;()</c> becomes <c>arena.New&lt;Node&gt;()</c>, and <c>pool.NewObject()</c> becomes
/// <c>pool.New()</c>: the generated factories that run the constructor. Offered only when the class has a constructor
/// that takes no arguments; for any other, which arguments to pass is the author's call.
/// </summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(RecyclableFixer)), Shared]
public sealed class RecyclableFixer : PatinaFixer
{
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create(Descriptors.PAT039_NewObjectSkipsConstructor.Id);

    internal override Task<ImmutableArray<PatinaFix>> GetFixesAsync(Document document, SyntaxNode node, Diagnostic diagnostic, CancellationToken cancellationToken)
    {
        if (!diagnostic.Properties.ContainsKey(RecyclableRules.FixProperty)
            || node.FirstAncestorOrSelf<InvocationExpressionSyntax>() is not { Expression: MemberAccessExpressionSyntax access } invocation)
        {
            return Task.FromResult(ImmutableArray<PatinaFix>.Empty);
        }

        var name = access.Name switch
        {
            GenericNameSyntax generic => (SimpleNameSyntax)generic.WithIdentifier(SyntaxFactory.Identifier("New").WithTriviaFrom(generic.Identifier)),
            var simple => SyntaxFactory.IdentifierName("New").WithTriviaFrom(simple),
        };
        var replacement = invocation.WithExpression(access.WithName(name));
        var fix = new PatinaFix(
            $"Use '{replacement}', which runs the constructor",
            EquivalenceKeys.UseRecyclableFactory,
            c => FixHelpers.ReplaceAsync(document, invocation, replacement, c));
        return Task.FromResult(ImmutableArray.Create(fix));
    }
}
