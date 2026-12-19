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
using Patina.CodeFixes.Infrastructure;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace Patina.CodeFixes;

/// <summary>
/// PAT053: an async method or an iterator always allocates, so it can't be <c>[NoGC]</c>. Mark it <c>[NoGC(false)]</c>:
/// replace its own <c>[NoGC]</c>, or opt it out of the type's or assembly's.
/// </summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(NoGCFalseFixer)), Shared]
public sealed class NoGCFalseFixer : PatinaFixer
{
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create(Descriptors.PAT053_NoGCAlwaysAllocates.Id);

    internal override async Task<ImmutableArray<PatinaFix>> GetFixesAsync(Document document, SyntaxNode node, Diagnostic diagnostic, CancellationToken cancellationToken)
    {
        var declaration = node.FirstAncestorOrSelf<SyntaxNode>(n => n is MethodDeclarationSyntax or LocalFunctionStatementSyntax);
        var semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (declaration is null || semanticModel is null)
        {
            return ImmutableArray<PatinaFix>.Empty;
        }

        var (name, lists) = declaration switch
        {
            MethodDeclarationSyntax method => (method.Identifier.ValueText, method.AttributeLists),
            LocalFunctionStatementSyntax local => (local.Identifier.ValueText, local.AttributeLists),
            _ => (string.Empty, default),
        };

        var noGCFalse = Attribute(
            FixHelpers.PatinaName("NoGC"),
            AttributeArgumentList(SingletonSeparatedList(AttributeArgument(LiteralExpression(SyntaxKind.FalseLiteralExpression)))));
        var own = lists.SelectMany(list => list.Attributes).FirstOrDefault(attribute =>
            semanticModel.GetSymbolInfo(attribute, cancellationToken).Symbol is IMethodSymbol
            {
                ContainingType: { Name: "NoGCAttribute", ContainingNamespace: { Name: "Patina", ContainingNamespace.IsGlobalNamespace: true } },
            });

        return ImmutableArray.Create(new PatinaFix(
            $"Mark '{name}' [NoGC(false)]",
            EquivalenceKeys.NoGCFalse,
            c => own is not null
                ? FixHelpers.ReplaceAsync(document, own, noGCFalse.WithTriviaFrom(own), c)
                : FixHelpers.ReplaceAsync(document, declaration, FixHelpers.AddAttributeFirst(declaration, noGCFalse), c, "Patina")));
    }
}

/// <summary>
/// PAT028: a <c>[Consuming]</c> call on a receiver this code only borrows. A <c>[return: This]</c> chain off a local
/// starts from <c>Own.Give(local)</c>; a parameter is marked <c>[Owns]</c>, so the method takes ownership.
/// </summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(ConsumedBorrowFixer)), Shared]
public sealed class ConsumedBorrowFixer : PatinaFixer
{
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create(Descriptors.PAT028_ConsumedReceiverIsBorrowed.Id);

    internal override async Task<ImmutableArray<PatinaFix>> GetFixesAsync(Document document, SyntaxNode node, Diagnostic diagnostic, CancellationToken cancellationToken)
    {
        if (!diagnostic.Properties.TryGetValue(Descriptors.BorrowKindProperty, out var kind))
        {
            return ImmutableArray<PatinaFix>.Empty;
        }

        if (kind == Descriptors.BorrowKindChain)
        {
            var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
            if (diagnostic.AdditionalLocations.Count == 0
                || root?.FindNode(diagnostic.AdditionalLocations[0].SourceSpan, getInnermostNodeForTie: true) is not ExpressionSyntax local
                || model is null || !FixHelpers.CanGive(model.Compilation))
            {
                return ImmutableArray<PatinaFix>.Empty;
            }

            return ImmutableArray.Create(new PatinaFix(
                $"Start the chain from Own.Give({local})",
                EquivalenceKeys.InsertGive,
                c => FixHelpers.ReplaceAsync(document, local, FixHelpers.OwnCall("Give", local.WithoutTrivia()).WithTriviaFrom(local), c, "Patina")));
        }

        var semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        var fix = kind == Descriptors.BorrowKindParameter && semanticModel is not null
            ? OwnsMarker.TryCreate(document.Project.Solution, semanticModel.GetSymbolInfo(node, cancellationToken).Symbol)
            : null;
        return fix is null ? ImmutableArray<PatinaFix>.Empty : ImmutableArray.Create(fix);
    }
}
