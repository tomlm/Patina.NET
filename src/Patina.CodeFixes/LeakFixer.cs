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
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Operations;
using Patina.Analyzers;
using Patina.Analyzers.Flow;
using Patina.Analyzers.Model;
using Patina.CodeFixes.Infrastructure;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace Patina.CodeFixes;

/// <summary>
/// PAT001 fixes for a leaking local: add <c>using</c>; wrap the rest of the scope in try/finally (when the value
/// is given away on some path, those hand-offs become <c>Own.Give(x)</c> so the finally only releases what is still
/// owned); or mark a deliberate leak with <c>Own.Forget</c>. Neither of the first two is offered when the value may leave
/// in a way the fix can't follow.
/// </summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(LeakFixer)), Shared]
public sealed class LeakFixer : PatinaFixer
{
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create(Descriptors.PAT001_MayLeak.Id);

    internal override async Task<ImmutableArray<PatinaFix>> GetFixesAsync(Document document, SyntaxNode node, Diagnostic diagnostic, CancellationToken cancellationToken)
    {
        if (!diagnostic.Properties.ContainsKey(Descriptors.ExitProperty)
            || node is not VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Variables.Count: 1, Parent: LocalDeclarationStatementSyntax statement } } declarator
            || statement.UsingKeyword.IsKind(SyntaxKind.UsingKeyword))
        {
            return ImmutableArray<PatinaFix>.Empty;
        }

        var semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (semanticModel?.GetDeclaredSymbol(declarator, cancellationToken) is not ILocalSymbol local)
        {
            return ImmutableArray<PatinaFix>.Empty;
        }

        var compilation = semanticModel.Compilation;
        var disposable = FixHelpers.IsDisposable(local.Type, compilation);
        var asyncOnly = !disposable && FixHelpers.IsAsyncDisposable(local.Type, compilation) && FixHelpers.IsInAsyncFunction(statement);
        var given = diagnostic.Properties.ContainsKey(Descriptors.GivenProperty);
        var fixes = ImmutableArray.CreateBuilder<PatinaFix>();

        // A 'using' fits only when every use leaves the value here: borrows and releases, or, for a value given away,
        // only Own.Give(x), which empties the variable the 'using' disposes. A value that leaves any other way (through
        // 'c ? x : y', a tuple, a pattern variable) would be disposed under its new owner.
        var usingFits = (disposable || asyncOnly)
            && statement.Parent is BlockSyntax or GlobalStatementSyntax
            && UsesFit(
                statement,
                local,
                semanticModel,
                await FixHelpers.GetModelAsync(document, cancellationToken).ConfigureAwait(false),
                given ? static use => use is Use.Borrow or Use.Given : static use => use is not Use.Unsupported,
                checkCaptures: given,
                cancellationToken);

        if (usingFits && !IsWritten(statement, local, semanticModel, cancellationToken))
        {
            fixes.Add(new PatinaFix(
                asyncOnly ? $"Declare '{local.Name}' with 'await using'" : $"Declare '{local.Name}' with 'using'",
                EquivalenceKeys.AddUsing,
                c => FixHelpers.ReplaceAsync(document, statement, AddUsing(statement, asyncOnly), c)));
        }

        if (disposable && local.Type.IsReferenceType && statement.Parent is BlockSyntax block)
        {
            var model = await FixHelpers.GetModelAsync(document, cancellationToken).ConfigureAwait(false);
            var wrapped = TryWrapInTryFinally(block, statement, local, semanticModel, model, cancellationToken);
            if (wrapped is not null)
            {
                fixes.Add(new PatinaFix(
                    $"Release '{local.Name}' in a finally block",
                    EquivalenceKeys.TryFinally,
                    c => FixHelpers.ReplaceAsync(document, block, wrapped, c, "Patina")));
            }
        }

        if (statement.Parent is BlockSyntax forgetBlock)
        {
            fixes.Add(new PatinaFix(
                $"Mark '{local.Name}' as a deliberate leak (Own.Forget)",
                EquivalenceKeys.Forget,
                c =>
                {
                    var forget = ExpressionStatement(FixHelpers.OwnCall("Forget", IdentifierName(local.Name))).WithAdditionalAnnotations(Formatter.Annotation);
                    var index = forgetBlock.Statements.IndexOf(statement);
                    return FixHelpers.ReplaceAsync(document, forgetBlock, forgetBlock.WithStatements(forgetBlock.Statements.Insert(index + 1, forget)), c, "Patina");
                }));
        }

        return fixes.ToImmutable();
    }

    private static LocalDeclarationStatementSyntax AddUsing(LocalDeclarationStatementSyntax statement, bool await)
    {
        var leading = statement.GetLeadingTrivia();
        var updated = statement.WithoutLeadingTrivia().WithUsingKeyword(Token(SyntaxKind.UsingKeyword).WithTrailingTrivia(Space));
        updated = await
            ? updated.WithAwaitKeyword(Token(SyntaxKind.AwaitKeyword).WithTrailingTrivia(Space))
            : updated;
        return updated.WithLeadingTrivia(leading);
    }

    /// <summary>
    /// Every use of the local is one <paramref name="allowed"/> accepts. With <paramref name="checkCaptures"/>, a use in
    /// a lambda or local function rules it out too (a value given away may still be used there).
    /// </summary>
    private static bool UsesFit(
        LocalDeclarationStatementSyntax statement,
        ILocalSymbol local,
        SemanticModel semanticModel,
        OwnershipModel model,
        System.Func<Use, bool> allowed,
        bool checkCaptures,
        CancellationToken cancellationToken)
    {
        foreach (var identifier in Scope(statement).DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (identifier.Identifier.ValueText != local.Name
                || !SymbolEqualityComparer.Default.Equals(semanticModel.GetSymbolInfo(identifier, cancellationToken).Symbol, local))
            {
                continue;
            }

            if (identifier.Ancestors().Any(a => a is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
            {
                if (checkCaptures)
                {
                    return false;
                }

                continue;
            }

            if (semanticModel.GetOperation(identifier, cancellationToken) is not { } reference
                || !allowed(Classify(reference, model)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Where the local can be used: its block, or for a top-level statement every top-level statement (each sits in a
    /// <see cref="GlobalStatementSyntax"/> of its own).
    /// </summary>
    private static SyntaxNode Scope(LocalDeclarationStatementSyntax statement)
        => statement.Parent is GlobalStatementSyntax { Parent: { } unit } ? unit : statement.Parent!;

    /// <summary>'using' locals are read-only, so any later write rules the fix out.</summary>
    private static bool IsWritten(LocalDeclarationStatementSyntax statement, ILocalSymbol local, SemanticModel model, CancellationToken cancellationToken)
    {
        foreach (var identifier in Scope(statement).DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (identifier.Identifier.ValueText != local.Name
                || !SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(identifier, cancellationToken).Symbol, local))
            {
                continue;
            }

            switch (identifier.Parent)
            {
                case AssignmentExpressionSyntax assignment when assignment.Left == identifier:
                case ArgumentSyntax argument when !argument.RefKindKeyword.IsKind(SyntaxKind.None) && !argument.RefKindKeyword.IsKind(SyntaxKind.InKeyword):
                case PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax:
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Wraps the statements after the declaration in <c>try { ... } finally { x?.Dispose(); }</c>. Every place the
    /// rest hands the value off (returns, stores, releases) becomes <c>Own.Give(x)</c>, which clears <c>x</c>, so the
    /// finally only releases a value the method still owns; an <c>Own.Give(x)</c> already there stays. Null when a use cannot be rewritten
    /// safely (writes to x, ref/out arguments, lambda captures, [OwnsWhen] arguments).
    /// </summary>
    internal static BlockSyntax? TryWrapInTryFinally(
        BlockSyntax block,
        LocalDeclarationStatementSyntax statement,
        ILocalSymbol local,
        SemanticModel semanticModel,
        OwnershipModel model,
        CancellationToken cancellationToken)
    {
        // An owned struct (RentedArray<T>) cannot be '?.'-disposed or made nullable without changing its type.
        if (local.Type.IsValueType)
        {
            return null;
        }

        var index = block.Statements.IndexOf(statement);
        var rest = block.Statements.Skip(index + 1).ToList();
        if (rest.Count == 0)
        {
            return null;
        }

        var replacements = new Dictionary<SyntaxNode, SyntaxNode>();
        foreach (var identifier in rest.SelectMany(s => s.DescendantNodesAndSelf()).OfType<IdentifierNameSyntax>())
        {
            if (identifier.Identifier.ValueText != local.Name
                || !SymbolEqualityComparer.Default.Equals(semanticModel.GetSymbolInfo(identifier, cancellationToken).Symbol, local))
            {
                continue;
            }

            if (identifier.Ancestors().Any(a => a is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
            {
                return null;
            }

            if (semanticModel.GetOperation(identifier, cancellationToken) is not { } reference)
            {
                return null;
            }

            switch (Classify(reference, model))
            {
                case Use.Borrow:
                case Use.Given:
                    break;
                case Use.Transfer when FixHelpers.CanGive(semanticModel.Compilation):
                    replacements[identifier] = FixHelpers.OwnCall("Give", IdentifierName(local.Name)).WithTriviaFrom(identifier);
                    break;
                default:
                    return null;
            }
        }

        var rewritten = rest.Select(s => s.ReplaceNodes(
            replacements.Keys.Where(k => s.Span.Contains(k.Span) && s.SyntaxTree == k.SyntaxTree),
            (original, _) => replacements[original])).ToList();

        var release = ExpressionStatement(ConditionalAccessExpression(IdentifierName(local.Name), InvocationExpression(MemberBindingExpression(IdentifierName("Dispose")))));
        var tryStatement = TryStatement(Block(rewritten), default, FinallyClause(Block(release)))
            .WithAdditionalAnnotations(Formatter.Annotation);

        var statements = block.Statements.Take(index).Append(statement).Append(tryStatement);
        return block.WithStatements(List(statements));
    }

    private enum Use
    {
        Borrow,
        Transfer,
        Given, // Own.Give(x): already clears x
        Unsupported,
    }

    /// <summary>
    /// How the rest of the scope uses the local, judged like the analyzer judges it. Only uses known to leave the value
    /// here are borrows; anything else (the value flowing on through '?:', '??', a tuple, a collection, a pattern
    /// variable or a method group) is unsupported, so no fix disposes a value that has left.
    /// </summary>
    private static Use Classify(IOperation reference, OwnershipModel model)
    {
        var consumer = OperationHelpers.GetConsumer(reference, out var child);
        switch (consumer)
        {
            case IArgumentOperation argument:
                if (argument.Parent is IInvocationOperation helper && OwnershipModel.GetOwnHelper(helper.TargetMethod) is var own && own != OwnHelper.None)
                {
                    return own switch
                    {
                        OwnHelper.Give => Use.Given,
                        OwnHelper.Escape or OwnHelper.Forget or OwnHelper.Claim => Use.Transfer,
                        _ => Use.Unsupported,
                    };
                }

                if (argument.Parameter is not { } parameter || parameter.RefKind is RefKind.Ref or RefKind.Out
                    || parameter.ContainingSymbol is not IMethodSymbol method)
                {
                    return Use.Unsupported;
                }

                switch (model.GetMethodOwnership(method).GetParameter(parameter.Ordinal).Kind)
                {
                    case ParameterOwnershipKind.OwnsWhen:
                        return Use.Unsupported;
                    case ParameterOwnershipKind.Borrows:
                        return model.IsCollectionStore(parameter) || parameter.OriginalDefinition.Type.TypeKind == TypeKind.TypeParameter
                            ? Use.Transfer
                            : Use.Borrow;
                    default:
                        return Use.Transfer; // owns, conditional owns, releases
                }

            case IInvocationOperation invocation when invocation.Instance == child:
                return model.GetMethodOwnership(invocation.TargetMethod).ReleasesReceiver ? Use.Transfer : Use.Borrow;

            case IConditionalAccessOperation access when access.Operation == child:
                return access.WhenNotNull is IInvocationOperation { Instance: IConditionalAccessInstanceOperation } call
                       && model.GetMethodOwnership(call.TargetMethod).ReleasesReceiver
                    ? Use.Transfer
                    : Use.Borrow;

            case IReturnOperation:
            case IVariableInitializerOperation:
                return Use.Transfer;

            case ISimpleAssignmentOperation assignment:
                return assignment.Value == child ? Use.Transfer : Use.Unsupported;

            case ICompoundAssignmentOperation or IIncrementOrDecrementOperation or IDeconstructionAssignmentOperation:
                return Use.Unsupported;

            // A release: 'using (x) { ... }'.
            case IUsingOperation @using when @using.Resources == child:
                return Use.Transfer;

            // Reads through the value, which stays here.
            case IPropertyReferenceOperation property when property.Instance == child:
            case IFieldReferenceOperation field when field.Instance == child:
            case IEventReferenceOperation @event when @event.Instance == child:
            case IBinaryOperation:
            case IIsTypeOperation:
            case IInterpolationOperation:
            case INameOfOperation:
            case ILockOperation:
            case IForEachLoopOperation loop when loop.Collection == child:
                return Use.Borrow;

            // 'x is null', 'x is Stream { CanRead: true }': a borrow. 'x is FileStream f' makes an alias that may leave.
            case IIsPatternOperation pattern:
                return pattern.Pattern.Syntax.DescendantNodesAndSelf().OfType<SingleVariableDesignationSyntax>().Any()
                    ? Use.Unsupported
                    : Use.Borrow;

            default:
                return Use.Unsupported;
        }
    }
}

/// <summary>
/// PAT009: a <c>using</c> local is handed off (returned, stored, given to an owner) without <c>Own.Give</c>, so the
/// <c>using</c> would dispose a value someone else now owns. The first fix wraps the hand-off in <c>Own.Give(x)</c>,
/// which empties the variable so the <c>using</c> releases nothing. The second drops the <c>using</c> and releases the
/// value in a <c>finally</c> instead, where every hand-off becomes <c>Own.Give(x)</c>: the finally then releases it
/// only on the paths that kept it.
/// </summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(UsingGiveFixer)), Shared]
public sealed class UsingGiveFixer : PatinaFixer
{
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create(Descriptors.PAT009_GiveAwayUsing.Id);

    internal override async Task<ImmutableArray<PatinaFix>> GetFixesAsync(Document document, SyntaxNode node, Diagnostic diagnostic, CancellationToken cancellationToken)
    {
        var semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (semanticModel?.GetSymbolInfo(node, cancellationToken).Symbol is not ILocalSymbol local || node is not ExpressionSyntax reference)
        {
            return ImmutableArray<PatinaFix>.Empty;
        }

        var fixes = ImmutableArray.CreateBuilder<PatinaFix>();
        if (FixHelpers.CanGive(semanticModel.Compilation))
        {
            fixes.Add(new PatinaFix(
                $"Wrap in Own.Give({local.Name})",
                EquivalenceKeys.InsertGive,
                c => FixHelpers.ReplaceAsync(document, reference, FixHelpers.OwnCall("Give", reference.WithoutTrivia()).WithTriviaFrom(reference), c, "Patina")));
        }

        if (local.Type.IsReferenceType
            && local.DeclaringSyntaxReferences.Length == 1
            && local.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is VariableDeclaratorSyntax
            {
                Parent: VariableDeclarationSyntax { Variables.Count: 1, Parent: LocalDeclarationStatementSyntax { Parent: BlockSyntax block } statement },
            }
            && statement.UsingKeyword.IsKind(SyntaxKind.UsingKeyword)
            && !statement.AwaitKeyword.IsKind(SyntaxKind.AwaitKeyword)
            && FixHelpers.IsDisposable(local.Type, semanticModel.Compilation))
        {
            var model = await FixHelpers.GetModelAsync(document, cancellationToken).ConfigureAwait(false);
            var wrapped = LeakFixer.TryWrapInTryFinally(block, statement, local, semanticModel, model, cancellationToken);
            if (wrapped is not null)
            {
                // The declaration keeps its place in the block; it just stops being a 'using'.
                var index = block.Statements.IndexOf(statement);
                var declaration = (LocalDeclarationStatementSyntax)wrapped.Statements[index];
                var plain = declaration
                    .WithUsingKeyword(default)
                    .WithLeadingTrivia(declaration.GetLeadingTrivia());
                wrapped = wrapped.WithStatements(wrapped.Statements.Replace(declaration, plain));
                fixes.Add(new PatinaFix(
                    $"Release '{local.Name}' in a finally block instead of 'using'",
                    EquivalenceKeys.UsingToFinally,
                    c => FixHelpers.ReplaceAsync(document, block, wrapped, c, "Patina")));
            }
        }

        return fixes.ToImmutable();
    }
}
