using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Patina.Analyzers;
using Patina.Analyzers.Model;
using Patina.CodeFixes.Infrastructure;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace Patina.CodeFixes;

/// <summary>
/// PAT032 on an argument (or a lambda passed as one) whose parameter may keep it: mark the parameter [Borrowed] when it is
/// declared in source. Patina then checks the method keeps its promise.
/// </summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(RegionFixer)), Shared]
public sealed class RegionFixer : PatinaFixer
{
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create(Descriptors.PAT032_ArenaObjectEscapes.Id);

    internal override async Task<ImmutableArray<PatinaFix>> GetFixesAsync(Document document, SyntaxNode node, Diagnostic diagnostic, CancellationToken cancellationToken)
    {
        var semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (semanticModel is null)
        {
            return ImmutableArray<PatinaFix>.Empty;
        }

        // The diagnostic names the parameter (the analyzer judged that argument). Searching outward from the node instead
        // would, in Fix All, skip a parameter marked a moment ago and annotate the enclosing call's.
        if (!diagnostic.Properties.TryGetValue(Descriptors.BorrowableParameterProperty, out var named) || named is null
            || named.LastIndexOf('|') is var bar && bar < 0
            || !int.TryParse(named.Substring(bar + 1), out var ordinal)
            || DocumentationCommentId.GetFirstSymbolForDeclarationId(named.Substring(0, bar), semanticModel.Compilation) is not IMethodSymbol method
            || ordinal >= method.Parameters.Length)
        {
            return ImmutableArray<PatinaFix>.Empty;
        }

        var declared = method.Parameters[ordinal];
        if (HasRegionAttribute(declared)
            || declared.DeclaringSyntaxReferences.Length != 1
            || declared.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is not ParameterSyntax syntax
            || document.Project.Solution.GetDocument(syntax.SyntaxTree) is not { } target)
        {
            return ImmutableArray<PatinaFix>.Empty;
        }

        return ImmutableArray.Create(new PatinaFix(
            $"Mark '{declared.Name}' [Borrowed]",
            EquivalenceKeys.MarkBorrowed,
            c => FixHelpers.ReplaceAsync(target, syntax, FixHelpers.AddAttributeFirst(syntax, Attribute(FixHelpers.PatinaName("Borrowed"))), c, "Patina")));
    }

    private static bool HasRegionAttribute(IParameterSymbol parameter)
        => OwnershipModel.HasPatinaAttribute(parameter.GetAttributes(), PatinaNames.Borrowed)
           || OwnershipModel.HasPatinaAttribute(parameter.GetAttributes(), PatinaNames.StoredIn)
           || OwnershipModel.HasPatinaAttribute(parameter.GetAttributes(), PatinaNames.Owns);
}
