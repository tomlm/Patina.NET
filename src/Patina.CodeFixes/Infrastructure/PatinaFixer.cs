using System;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;

namespace Patina.CodeFixes.Infrastructure;

/// <summary>One fix Patina offers for a diagnostic.</summary>
internal sealed class PatinaFix
{
    public PatinaFix(string title, string equivalenceKey, Func<CancellationToken, Task<Solution>> apply)
    {
        Title = title;
        EquivalenceKey = equivalenceKey;
        Apply = apply;
    }

    public string Title { get; }

    public string EquivalenceKey { get; }

    public Func<CancellationToken, Task<Solution>> Apply { get; }
}

/// <summary>
/// Base for Patina's code fixes. A fixer works from the syntax node at the diagnostic, not from the
/// diagnostic's span, so <see cref="SequentialFixAllProvider"/> can re-find each target after earlier fixes
/// moved the text.
/// </summary>
public abstract class PatinaFixer : CodeFixProvider
{
    public sealed override FixAllProvider GetFixAllProvider() => SequentialFixAllProvider.Instance;

    public sealed override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return;
        }

        foreach (var diagnostic in context.Diagnostics)
        {
            var node = root.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true);
            var fixes = await GetFixesAsync(context.Document, node, diagnostic, context.CancellationToken).ConfigureAwait(false);
            foreach (var fix in fixes)
            {
                context.RegisterCodeFix(CodeAction.Create(fix.Title, fix.Apply, fix.EquivalenceKey), diagnostic);
            }
        }
    }

    /// <summary>The fixes available for <paramref name="node"/>, computed against the current <paramref name="document"/>.</summary>
    internal abstract Task<ImmutableArray<PatinaFix>> GetFixesAsync(Document document, SyntaxNode node, Diagnostic diagnostic, CancellationToken cancellationToken);
}
