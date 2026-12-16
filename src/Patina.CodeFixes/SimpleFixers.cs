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
using Patina.Analyzers.Model;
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
            || statement?.Parent is not BlockSyntax block || !IsReleaseStatement(statement, node)
            || FixHelpers.RemoveStatement(block, statement) is not { } removed)
        {
            return Task.FromResult(ImmutableArray<PatinaFix>.Empty);
        }

        var fix = new PatinaFix(
            $"Remove the second release of '{node}'",
            EquivalenceKeys.RemoveRelease,
            c => FixHelpers.ReplaceAsync(document, block, removed, c));
        return Task.FromResult(ImmutableArray.Create(fix));
    }

    /// <summary>
    /// Whether the whole statement is the release of <paramref name="released"/>: <c>x.Dispose();</c>,
    /// <c>x?.Dispose();</c>, <c>pool.Return(x);</c>, <c>await x.DisposeAsync().ConfigureAwait(false);</c>. Not when the
    /// release is an argument of another call, which removing the statement would drop too.
    /// </summary>
    internal static bool IsReleaseStatement(ExpressionStatementSyntax statement, SyntaxNode released)
    {
        var current = Up(released);

        // pool.Return(x): the value is an argument of the release itself.
        if (current.Parent is ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax call } })
        {
            current = call;
        }

        // Then only through calls on it, '?.', 'await' and parentheses, never into another call's arguments.
        while (true)
        {
            current = Up(current);
            switch (current.Parent)
            {
                case MemberAccessExpressionSyntax access when access.Expression == current
                                                             && access.Parent is InvocationExpressionSyntax invocation && invocation.Expression == access:
                    current = invocation;
                    continue;
                case ConditionalAccessExpressionSyntax conditional when conditional.Expression == current
                                                                       && conditional.WhenNotNull is InvocationExpressionSyntax:
                    current = conditional;
                    continue;
                case AwaitExpressionSyntax awaited:
                    current = awaited;
                    continue;
            }

            return current == statement.Expression && current is InvocationExpressionSyntax or ConditionalAccessExpressionSyntax or AwaitExpressionSyntax;
        }

        static SyntaxNode Up(SyntaxNode node)
        {
            while (node.Parent is ParenthesizedExpressionSyntax parenthesized)
            {
                node = parenthesized;
            }

            return node;
        }
    }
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
        // Not a name in scope here, nor one declared later in this scope (in a nested block, a lambda, a pattern),
        // which the new local would make CS0136.
        var scope = statement.Parent is GlobalStatementSyntax { Parent: { } unit } ? unit : statement.Parent;
        var declared = scope.DescendantNodes()
            .Select(n => n switch
            {
                VariableDeclaratorSyntax v => v.Identifier.ValueText,
                SingleVariableDesignationSyntax d => d.Identifier.ValueText,
                ForEachStatementSyntax f => f.Identifier.ValueText,
                CatchDeclarationSyntax c => c.Identifier.ValueText,
                ParameterSyntax p => p.Identifier.ValueText,
                LocalFunctionStatementSyntax l => l.Identifier.ValueText,
                _ => null,
            })
            .Where(n => n is not null)
            .ToImmutableHashSet();
        var baseName = VariableName(type);
        var name = baseName;
        for (var i = 2; declared.Contains(name) || semanticModel.LookupSymbols(statement.SpanStart, name: name).Any(); i++)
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

/// <summary>PAT010: make the give explicit with <c>Own.Give</c>.</summary>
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
            $"Write Own.Give({value})",
            EquivalenceKeys.InsertGive,
            c => FixHelpers.ReplaceAsync(document, value, FixHelpers.OwnCall("Give", value.WithoutTrivia()).WithTriviaFrom(value), c, "Patina"));
        return Task.FromResult(ImmutableArray.Create(fix));
    }
}

/// <summary>PAT011: return the rental to the pool it was rented from.</summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(WrongPoolFixer)), Shared]
public sealed class WrongPoolFixer : PatinaFixer
{
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create(Descriptors.PAT011_WrongPool.Id);

    internal override Task<ImmutableArray<PatinaFix>> GetFixesAsync(Document document, SyntaxNode node, Diagnostic diagnostic, CancellationToken cancellationToken)
    {
        // otherPool.Return(buf) -> rentedFrom.Return(buf)
        if (!diagnostic.Properties.TryGetValue(Descriptors.PoolProperty, out var rented) || string.IsNullOrEmpty(rented)
            || node.FirstAncestorOrSelf<ArgumentSyntax>()?.Parent?.Parent is not InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access }
            || ParseExpression(rented!) is not { ContainsDiagnostics: false } pool)
        {
            return Task.FromResult(ImmutableArray<PatinaFix>.Empty);
        }

        var fix = new PatinaFix(
            $"Return '{node}' to '{rented}'",
            EquivalenceKeys.ReturnToRentalPool,
            c => FixHelpers.ReplaceAsync(document, access.Expression, pool.WithTriviaFrom(access.Expression), c));
        return Task.FromResult(ImmutableArray.Create(fix));
    }
}

/// <summary>PAT017: a value forgotten on every path is never released, so remove the release.</summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(ForgottenReleaseFixer)), Shared]
public sealed class ForgottenReleaseFixer : PatinaFixer
{
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create(Descriptors.PAT017_ForgottenReleased.Id);

    internal override Task<ImmutableArray<PatinaFix>> GetFixesAsync(Document document, SyntaxNode node, Diagnostic diagnostic, CancellationToken cancellationToken)
    {
        // Only when it was forgotten on every path: otherwise the release is what the other paths need.
        var statement = node.FirstAncestorOrSelf<ExpressionStatementSyntax>();
        if (!diagnostic.Properties.ContainsKey(Descriptors.DefiniteProperty)
            || statement?.Parent is not BlockSyntax block || !DoubleReleaseFixer.IsReleaseStatement(statement, node)
            || FixHelpers.RemoveStatement(block, statement) is not { } removed)
        {
            return Task.FromResult(ImmutableArray<PatinaFix>.Empty);
        }

        var fix = new PatinaFix(
            $"Remove the release of forgotten '{node}'",
            EquivalenceKeys.RemoveForgottenRelease,
            c => FixHelpers.ReplaceAsync(document, block, removed, c));
        return Task.FromResult(ImmutableArray.Create(fix));
    }
}

/// <summary>
/// PAT018: say what is really meant. Claiming an [Owns] field takes it out (<c>Own.Take(ref _field)</c>);
/// claiming a borrowed parameter means the method takes ownership, so mark the parameter [Owns].
/// </summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(ClaimFixer)), Shared]
public sealed class ClaimFixer : PatinaFixer
{
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create(Descriptors.PAT018_ContradictoryClaim.Id);

    internal override async Task<ImmutableArray<PatinaFix>> GetFixesAsync(Document document, SyntaxNode node, Diagnostic diagnostic, CancellationToken cancellationToken)
    {
        if (node is not ExpressionSyntax claimed
            || claimed.Parent is not ArgumentSyntax { Parent: ArgumentListSyntax { Arguments.Count: 1, Parent: InvocationExpressionSyntax claim } }
            || await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false) is not { } semanticModel)
        {
            return ImmutableArray<PatinaFix>.Empty;
        }

        switch (semanticModel.GetSymbolInfo(claimed, cancellationToken).Symbol)
        {
            // Own.Claim(_owned) -> Own.Take(ref _owned): the field gives it up, and holds null afterwards.
            case IFieldSymbol { IsReadOnly: false, IsStatic: false, Type.IsReferenceType: true } field
                when OwnershipModel.IsOwnsMember(field)
                     && (field.NullableAnnotation == NullableAnnotation.Annotated || !semanticModel.GetNullableContext(claim.SpanStart).AnnotationsEnabled()):
                return ImmutableArray.Create(new PatinaFix(
                    $"Take '{field.Name}' out of the field (Own.Take)",
                    EquivalenceKeys.TakeField,
                    c => FixHelpers.ReplaceAsync(document, claim, TakeCall(claim, claimed).WithTriviaFrom(claim), c)));

            // Own.Claim(p) on a borrowed parameter -> [Owns] p, and Own.Give(p) where it was claimed.
            case IParameterSymbol { RefKind: RefKind.None, ContainingSymbol: IMethodSymbol { MethodKind: not MethodKind.AnonymousFunction } } parameter
                when !OwnershipModel.IsOwnsParameter(parameter)
                     && parameter.DeclaringSyntaxReferences.Length == 1
                     && parameter.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is ParameterSyntax declaration
                     && declaration.SyntaxTree == claim.SyntaxTree
                     && declaration.FirstAncestorOrSelf<MemberDeclarationSyntax>() is { } member
                     && member.Span.Contains(claim.Span):
                return ImmutableArray.Create(new PatinaFix(
                    $"Mark '{parameter.Name}' [Owns] and give it instead of claiming it",
                    EquivalenceKeys.OwnsParameterInsteadOfClaim,
                    c =>
                    {
                        var updated = member.ReplaceNodes(
                            new SyntaxNode[] { declaration, claim },
                            (original, rewritten) => original == declaration
                                ? FixHelpers.AddAttributeFirst((ParameterSyntax)rewritten, FixHelpers.OwnsAttribute())
                                : Renamed((InvocationExpressionSyntax)rewritten, "Give"));
                        return FixHelpers.ReplaceAsync(document, member, updated, c, "Patina");
                    }));

            default:
                return ImmutableArray<PatinaFix>.Empty;
        }
    }

    /// <summary><c>Own.Claim(x)</c> with another helper name, however <c>Own</c> was written.</summary>
    private static InvocationExpressionSyntax Renamed(InvocationExpressionSyntax call, string helper)
        => call.WithExpression(call.Expression switch
        {
            MemberAccessExpressionSyntax access => access.WithName(IdentifierName(helper).WithTriviaFrom(access.Name)),
            var other => IdentifierName(helper).WithTriviaFrom(other),
        });

    private static InvocationExpressionSyntax TakeCall(InvocationExpressionSyntax claim, ExpressionSyntax field)
    {
        var take = claim.Expression switch
        {
            MemberAccessExpressionSyntax access => (ExpressionSyntax)access.WithName(IdentifierName("Take")),
            _ => IdentifierName("Take"),
        };

        return InvocationExpression(take, ArgumentList(SingletonSeparatedList(
            Argument(field.WithoutTrivia()).WithRefKindKeyword(Token(SyntaxKind.RefKeyword).WithTrailingTrivia(Space)))));
    }
}

/// <summary>PAT031: a method that returns its receiver cannot also consume it; keep [return: This] and remove [Consuming].</summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(ConsumingAndReturnsReceiverFixer)), Shared]
public sealed class ConsumingAndReturnsReceiverFixer : PatinaFixer
{
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create(Descriptors.PAT031_ConsumingAndReturnsReceiver.Id);

    internal override Task<ImmutableArray<PatinaFix>> GetFixesAsync(Document document, SyntaxNode node, Diagnostic diagnostic, CancellationToken cancellationToken)
    {
        if (node.FirstAncestorOrSelf<AttributeSyntax>() is not { Parent: AttributeListSyntax list } attribute)
        {
            return Task.FromResult(ImmutableArray<PatinaFix>.Empty);
        }

        var fix = new PatinaFix(
            "Remove [Consuming] (keep [return: This])",
            EquivalenceKeys.RemoveConsuming,
            c => FixHelpers.RemoveAttributeAsync(document, attribute, c));
        return Task.FromResult(ImmutableArray.Create(fix));
    }
}

/// <summary>PAT050: <c>[Recyclable]</c> beside <c>[ArenaObject]</c> on a class, which already implies it; remove it.</summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(RedundantRecyclableFixer)), Shared]
public sealed class RedundantRecyclableFixer : PatinaFixer
{
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create(Descriptors.PAT050_RedundantRecyclable.Id);

    internal override Task<ImmutableArray<PatinaFix>> GetFixesAsync(Document document, SyntaxNode node, Diagnostic diagnostic, CancellationToken cancellationToken)
    {
        if (node.FirstAncestorOrSelf<AttributeSyntax>() is not { } attribute)
        {
            return Task.FromResult(ImmutableArray<PatinaFix>.Empty);
        }

        return Task.FromResult(ImmutableArray.Create(new PatinaFix(
            "Remove [Recyclable] ([ArenaObject] implies it)",
            EquivalenceKeys.RemoveRecyclable,
            c => FixHelpers.RemoveAttributeAsync(document, attribute, c))));
    }
}
