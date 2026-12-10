using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;
using Patina.Analyzers;
using Patina.CodeFixes.Infrastructure;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace Patina.CodeFixes;

/// <summary>PAT004: remove the second release when it is a statement of its own.</summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(DoubleReleaseFixer)), Shared]
public sealed class DoubleReleaseFixer : PatinaFixer
{
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create(Descriptors.PAT004_DoubleRelease.Id);

    internal override Task<ImmutableArray<PatinaFix>> GetFixesAsync(Document document, SyntaxNode node, Diagnostic diagnostic, CancellationToken cancellationToken)
    {
        // The whole statement must be the release: x.Dispose(); x?.Dispose(); pool.Return(x); await x.DisposeAsync();
        // Only when the value was released on every path; otherwise the "second" release is the one some paths need.
        var statement = node.FirstAncestorOrSelf<ExpressionStatementSyntax>();
        if (!diagnostic.Properties.ContainsKey(Descriptors.DefiniteProperty)
            || statement?.Parent is not BlockSyntax block || !IsReleaseStatement(statement.Expression))
        {
            return Task.FromResult(ImmutableArray<PatinaFix>.Empty);
        }

        var fix = new PatinaFix(
            $"Remove the second release of '{node}'",
            EquivalenceKeys.RemoveRelease,
            c => FixHelpers.ReplaceAsync(document, block, block.RemoveNode(statement, SyntaxRemoveOptions.KeepNoTrivia)!, c));
        return Task.FromResult(ImmutableArray.Create(fix));
    }

    private static bool IsReleaseStatement(ExpressionSyntax expression)
        => expression switch
        {
            AwaitExpressionSyntax awaited => IsReleaseStatement(awaited.Expression),
            InvocationExpressionSyntax or ConditionalAccessExpressionSyntax { WhenNotNull: InvocationExpressionSyntax } => true,
            _ => false,
        };
}

/// <summary>PAT005: mark the destination field [Owns], or hand a local off with Own.Escape.</summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(EscapeFixer)), Shared]
public sealed class EscapeFixer : PatinaFixer
{
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create(Descriptors.PAT005_EscapesToUnownedStorage.Id);

    internal override async Task<ImmutableArray<PatinaFix>> GetFixesAsync(Document document, SyntaxNode node, Diagnostic diagnostic, CancellationToken cancellationToken)
    {
        var semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (semanticModel is null)
        {
            return ImmutableArray<PatinaFix>.Empty;
        }

        var fixes = ImmutableArray.CreateBuilder<PatinaFix>();
        var mark = OwnsMarker.TryCreate(document.Project.Solution, Destination(node, semanticModel, cancellationToken));
        if (mark is not null)
        {
            fixes.Add(mark);
        }

        if (node is IdentifierNameSyntax identifier && semanticModel.GetSymbolInfo(identifier, cancellationToken).Symbol is ILocalSymbol local)
        {
            // Escape before the statement that hands it off; for a lambda capture, before the statement creating the lambda.
            var anchor = (SyntaxNode)identifier;
            var declaredAt = local.DeclaringSyntaxReferences.FirstOrDefault()?.Span ?? default;
            foreach (var lambda in identifier.Ancestors().OfType<AnonymousFunctionExpressionSyntax>())
            {
                if (!lambda.Span.Contains(declaredAt))
                {
                    anchor = lambda;
                }
            }

            if (anchor == identifier)
            {
                // Inline: list.Add(Own.Escape(s)).
                fixes.Add(new PatinaFix(
                    $"Hand '{local.Name}' off with Own.Escape",
                    EquivalenceKeys.Escape,
                    c => FixHelpers.ReplaceAsync(document, identifier, FixHelpers.OwnCall("Escape", identifier.WithoutTrivia()).WithTriviaFrom(identifier), c, "Patina")));
            }
            else
            {
                // A lambda keeps it: escape before the statement that creates the lambda.
                var statement = anchor.AncestorsAndSelf().OfType<StatementSyntax>().FirstOrDefault(s => s.Parent is BlockSyntax);
                if (statement?.Parent is BlockSyntax block)
                {
                    fixes.Add(new PatinaFix(
                        $"Hand '{local.Name}' off with Own.Escape",
                        EquivalenceKeys.Escape,
                        c =>
                        {
                            var escape = ExpressionStatement(FixHelpers.OwnCall("Escape", IdentifierName(local.Name))).WithAdditionalAnnotations(Formatter.Annotation);
                            return FixHelpers.ReplaceAsync(document, block, block.WithStatements(block.Statements.Insert(block.Statements.IndexOf(statement), escape)), c, "Patina");
                        }));
                }
            }
        }

        return fixes.ToImmutable();
    }

    /// <summary>
    /// The field or property the value is stored into, if any: the member itself, or for a collection of
    /// disposables (<c>_byId[id] = x</c>, <c>_items.Add(x)</c>) the collection member, whose [Owns] then owns the elements.
    /// </summary>
    private static ISymbol? Destination(SyntaxNode node, SemanticModel model, CancellationToken cancellationToken)
    {
        var value = node;
        while (value.Parent is ParenthesizedExpressionSyntax or CastExpressionSyntax or ConditionalExpressionSyntax or BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression })
        {
            value = value.Parent;
        }

        return value.Parent switch
        {
            AssignmentExpressionSyntax { Left: ElementAccessExpressionSyntax element } assignment when assignment.Right == value
                => Collection(element.Expression),
            AssignmentExpressionSyntax assignment when assignment.Right == value => model.GetSymbolInfo(assignment.Left, cancellationToken).Symbol,
            ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax call } } }
                => Collection(call.Expression),
            EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax declarator } => model.GetDeclaredSymbol(declarator, cancellationToken) as IFieldSymbol,
            EqualsValueClauseSyntax { Parent: PropertyDeclarationSyntax property } => model.GetDeclaredSymbol(property, cancellationToken),
            _ => null,
        };

        ISymbol? Collection(ExpressionSyntax collection)
        {
            var symbol = model.GetSymbolInfo(collection, cancellationToken).Symbol;
            var type = symbol switch
            {
                IFieldSymbol field => field.Type,
                IPropertySymbol { IsIndexer: false } property => property.Type,
                _ => null,
            };

            return type is not null && Patina.Generation.OwnedCollection.TryGetElements(type, out _, out _) ? symbol : null;
        }
    }
}

/// <summary>PAT007: the method or type actually takes ownership, so say so with [Owns].</summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(BorrowFixer)), Shared]
public sealed class BorrowFixer : PatinaFixer
{
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create(Descriptors.PAT007_BorrowedValueReleased.Id);

    internal override async Task<ImmutableArray<PatinaFix>> GetFixesAsync(Document document, SyntaxNode node, Diagnostic diagnostic, CancellationToken cancellationToken)
    {
        var semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        var symbol = semanticModel?.GetSymbolInfo(node, cancellationToken).Symbol;
        var fix = OwnsMarker.TryCreate(document.Project.Solution, symbol);
        return fix is null ? ImmutableArray<PatinaFix>.Empty : ImmutableArray.Create(fix);
    }
}

/// <summary>PAT008: keep a discarded owned result in a 'using' variable.</summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(DiscardFixer)), Shared]
public sealed class DiscardFixer : PatinaFixer
{
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create(Descriptors.PAT008_OwnershipDiscarded.Id);

    internal override async Task<ImmutableArray<PatinaFix>> GetFixesAsync(Document document, SyntaxNode node, Diagnostic diagnostic, CancellationToken cancellationToken)
    {
        if (node is not ExpressionSyntax value)
        {
            return ImmutableArray<PatinaFix>.Empty;
        }

        // File.OpenRead(p);  or  _ = File.OpenRead(p);
        var statement = value.Parent switch
        {
            ExpressionStatementSyntax s => s,
            AssignmentExpressionSyntax { Left: IdentifierNameSyntax { Identifier.ValueText: "_" }, Parent: ExpressionStatementSyntax s } assignment
                when assignment.Right == value => s,
            _ => null,
        };

        if (statement?.Parent is not (BlockSyntax or GlobalStatementSyntax))
        {
            return ImmutableArray<PatinaFix>.Empty;
        }

        var semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        var type = semanticModel?.GetTypeInfo(value, cancellationToken).Type;
        if (semanticModel is null || type is null)
        {
            return ImmutableArray<PatinaFix>.Empty;
        }

        var compilation = semanticModel.Compilation;
        var awaitUsing = !FixHelpers.IsDisposable(type, compilation);
        if (awaitUsing && !(FixHelpers.IsAsyncDisposable(type, compilation) && FixHelpers.IsInAsyncFunction(statement)))
        {
            return ImmutableArray<PatinaFix>.Empty;
        }

        // Name the variable after its type. Not '_': a local named '_' would capture later '_ = ...' discards in scope.
        var baseName = VariableName(type);
        var name = baseName;
        for (var i = 2; semanticModel.LookupSymbols(statement.SpanStart, name: name).Any(); i++)
        {
            name = baseName + i;
        }

        var declaration = LocalDeclarationStatement(VariableDeclaration(
                IdentifierName(Identifier(TriviaList(), SyntaxKind.VarKeyword, "var", "var", TriviaList(Space))),
                SingletonSeparatedList(VariableDeclarator(Identifier(name).WithTrailingTrivia(Space))
                    .WithInitializer(EqualsValueClause(Token(SyntaxKind.EqualsToken).WithTrailingTrivia(Space), value.WithoutTrivia())))))
            .WithUsingKeyword(Token(SyntaxKind.UsingKeyword).WithTrailingTrivia(Space))
            .WithSemicolonToken(statement.SemicolonToken);
        if (awaitUsing)
        {
            declaration = declaration.WithAwaitKeyword(Token(SyntaxKind.AwaitKeyword).WithTrailingTrivia(Space));
        }

        declaration = declaration.WithLeadingTrivia(statement.GetLeadingTrivia());
        var fix = new PatinaFix(
            $"Keep the owned value in 'using var {name}'",
            EquivalenceKeys.UsingDiscard,
            c => FixHelpers.ReplaceAsync(document, statement, declaration, c));
        return ImmutableArray.Create(fix);
    }

    /// <summary>fileStream for FileStream, memoryOwner for IMemoryOwner&lt;T&gt;; "value" when that would be a keyword.</summary>
    private static string VariableName(ITypeSymbol type)
    {
        var name = type.Name;
        if (type.TypeKind == TypeKind.Interface && name.Length > 1 && name[0] == 'I' && char.IsUpper(name[1]))
        {
            name = name.Substring(1);
        }

        if (name.Length == 0)
        {
            return "value";
        }

        name = char.ToLowerInvariant(name[0]) + name.Substring(1);
        return SyntaxFacts.GetKeywordKind(name) == SyntaxKind.None && SyntaxFacts.GetContextualKeywordKind(name) == SyntaxKind.None ? name : "value";
    }
}

/// <summary>PAT010: make the move explicit.</summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(AliasFixer)), Shared]
public sealed class AliasFixer : PatinaFixer
{
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create(Descriptors.PAT010_ImplicitCopy.Id);

    internal override Task<ImmutableArray<PatinaFix>> GetFixesAsync(Document document, SyntaxNode node, Diagnostic diagnostic, CancellationToken cancellationToken)
    {
        if (node is not ExpressionSyntax value)
        {
            return Task.FromResult(ImmutableArray<PatinaFix>.Empty);
        }

        var fix = new PatinaFix(
            $"Write Own.Move({value})",
            EquivalenceKeys.InsertMove,
            c => FixHelpers.ReplaceAsync(document, value, FixHelpers.OwnCall("Move", value.WithoutTrivia()).WithTriviaFrom(value), c, "Patina"));
        return Task.FromResult(ImmutableArray.Create(fix));
    }
}
