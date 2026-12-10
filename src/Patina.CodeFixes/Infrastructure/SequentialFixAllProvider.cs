using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;

namespace Patina.CodeFixes.Infrastructure;

/// <summary>
/// Fix All for Patina's fixers. Every target node is annotated up front; fixes are then applied one at a time,
/// each recomputed against the current solution and re-finding its target by annotation. This keeps fixes that
/// touch the same code (several fields released in one Dispose, several 'using var _' in one block) correct.
/// </summary>
internal sealed class SequentialFixAllProvider : FixAllProvider
{
    public static readonly SequentialFixAllProvider Instance = new();

    public override IEnumerable<FixAllScope> GetSupportedFixAllScopes()
        => new[] { FixAllScope.Document, FixAllScope.Project, FixAllScope.Solution };

    public override async Task<CodeAction?> GetFixAsync(FixAllContext fixAllContext)
    {
        if (fixAllContext.CodeFixProvider is not PatinaFixer fixer || fixAllContext.CodeActionEquivalenceKey is not { } key)
        {
            return null;
        }

        var documents = fixAllContext.Scope switch
        {
            FixAllScope.Document when fixAllContext.Document is { } document => new[] { document },
            FixAllScope.Project => fixAllContext.Project.Documents.ToArray(),
            FixAllScope.Solution => fixAllContext.Solution.Projects.SelectMany(p => p.Documents).ToArray(),
            _ => System.Array.Empty<Document>(),
        };

        var diagnostics = new List<(Document Document, ImmutableArray<Diagnostic> Diagnostics)>();
        foreach (var document in documents)
        {
            var found = await fixAllContext.GetDocumentDiagnosticsAsync(document).ConfigureAwait(false);
            if (!found.IsEmpty)
            {
                diagnostics.Add((document, found));
            }
        }

        if (diagnostics.Count == 0)
        {
            return null;
        }

        return CodeAction.Create(
            "Fix all " + fixAllContext.DiagnosticIds.FirstOrDefault() + " occurrences",
            cancellationToken => FixAllAsync(fixer, key, fixAllContext.Solution, diagnostics, cancellationToken),
            key);
    }

    private static async Task<Solution> FixAllAsync(
        PatinaFixer fixer,
        string key,
        Solution solution,
        List<(Document Document, ImmutableArray<Diagnostic> Diagnostics)> work,
        CancellationToken cancellationToken)
    {
        var targets = new List<(DocumentId Document, SyntaxAnnotation Annotation, Diagnostic Diagnostic)>();
        foreach (var (document, diagnostics) in work)
        {
            var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            if (root is null)
            {
                continue;
            }

            var annotations = new Dictionary<SyntaxNode, List<SyntaxAnnotation>>();
            foreach (var diagnostic in diagnostics.OrderBy(d => d.Location.SourceSpan.Start))
            {
                var node = root.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true);
                var annotation = new SyntaxAnnotation("Patina.FixAll");
                if (!annotations.TryGetValue(node, out var list))
                {
                    list = new List<SyntaxAnnotation>();
                    annotations.Add(node, list);
                }

                list.Add(annotation);
                targets.Add((document.Id, annotation, diagnostic));
            }

            root = root.ReplaceNodes(annotations.Keys, (original, rewritten) => rewritten.WithAdditionalAnnotations(annotations[original]));
            solution = solution.WithDocumentSyntaxRoot(document.Id, root);
        }

        foreach (var (documentId, annotation, diagnostic) in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var document = solution.GetDocument(documentId);
            var root = document is null ? null : await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            var node = root?.GetAnnotatedNodes(annotation).FirstOrDefault();
            if (node is null)
            {
                continue;
            }

            var fixes = await fixer.GetFixesAsync(document!, node, diagnostic, cancellationToken).ConfigureAwait(false);
            var fix = fixes.FirstOrDefault(f => f.EquivalenceKey == key);
            if (fix is not null)
            {
                solution = await fix.Apply(cancellationToken).ConfigureAwait(false);
            }
        }

        return solution;
    }
}
