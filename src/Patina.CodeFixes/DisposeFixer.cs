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
using Patina.Analyzers;
using Patina.Analyzers.Model;
using Patina.CodeFixes.Infrastructure;
using Patina.Generation;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace Patina.CodeFixes;

/// <summary>
/// PAT006 fixes: add the missing release to Dispose; or, for a type with no Dispose at all, declare ': IDisposable' so
/// Patina generates it, or implement it by hand (releasing every [Owns] member in reverse declaration order).
/// </summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(DisposeFixer)), Shared]
public sealed class DisposeFixer : PatinaFixer
{
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create(Descriptors.PAT006_OwnedMemberNotReleased.Id);

    internal override async Task<ImmutableArray<PatinaFix>> GetFixesAsync(Document document, SyntaxNode node, Diagnostic diagnostic, CancellationToken cancellationToken)
    {
        var semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        var member = node switch
        {
            VariableDeclaratorSyntax declarator => semanticModel?.GetDeclaredSymbol(declarator, cancellationToken),
            PropertyDeclarationSyntax property => semanticModel?.GetDeclaredSymbol(property, cancellationToken),
            _ => null,
        };

        if (semanticModel is null || member?.ContainingType is not { } type || node.FirstAncestorOrSelf<TypeDeclarationSyntax>() is not { } typeDeclaration)
        {
            return ImmutableArray<PatinaFix>.Empty;
        }

        var compilation = semanticModel.Compilation;
        var fixes = ImmutableArray.CreateBuilder<PatinaFix>();
        if (diagnostic.Properties.TryGetValue(Descriptors.EntryProperty, out var entryName) && entryName is not null)
        {
            var fix = AddRelease(document, type, member, entryName, compilation);
            if (fix is not null)
            {
                fixes.Add(fix);
            }
        }
        else
        {
            var declare = DeclareDisposable(document, type, typeDeclaration, compilation);
            if (declare is not null)
            {
                fixes.Add(declare);
            }

            var implement = ImplementDisposable(document, type, typeDeclaration, compilation);
            if (implement is not null)
            {
                fixes.Add(implement);
            }
        }

        return fixes.ToImmutable();
    }

    // ---------------------------------------------------------------------------------------------
    // Add release to Dispose
    // ---------------------------------------------------------------------------------------------

    private static PatinaFix? AddRelease(Document document, INamedTypeSymbol type, ISymbol member, string entryName, Compilation compilation)
    {
        // With the Dispose(bool) pattern, managed releases belong in Dispose(bool), inside 'if (disposing)'.
        var method = FindMethod(type, "Dispose", m => m.Parameters.Length == 1 && m.Parameters[0].Type.SpecialType == SpecialType.System_Boolean)
                     ?? FindMethod(type, entryName, m => m.Parameters.IsEmpty);
        if (method is null || method.DeclaringSyntaxReferences.Length != 1
            || method.DeclaringSyntaxReferences[0].GetSyntax() is not MethodDeclarationSyntax syntax
            || document.Project.Solution.GetDocument(syntax.SyntaxTree) is not { } methodDocument)
        {
            return null;
        }

        var isAsync = syntax.Modifiers.Any(SyntaxKind.AsyncKeyword);
        if (syntax.Body is null && !(syntax.ExpressionBody is not null && method.ReturnsVoid))
        {
            return null;
        }

        var release = FixHelpers.ReleaseStatement(member.Name, MemberType(member), compilation, isAsync);
        if (release is null)
        {
            return null;
        }

        return new PatinaFix(
            $"Release '{member.Name}' in {method.Name}",
            EquivalenceKeys.AddRelease,
            c => FixHelpers.ReplaceAsync(methodDocument, syntax, InsertRelease(syntax, method, release.WithAdditionalAnnotations(Formatter.Annotation)), c));
    }

    private static MethodDeclarationSyntax InsertRelease(MethodDeclarationSyntax method, IMethodSymbol symbol, StatementSyntax release)
    {
        if (method.ExpressionBody is { } expressionBody)
        {
            // What followed the ';' (a trailing comment) moves to the new body's '}'.
            var block = Block(ExpressionStatement(expressionBody.Expression));
            method = method
                .WithExpressionBody(null)
                .WithSemicolonToken(default)
                .WithBody(block.WithCloseBraceToken(block.CloseBraceToken.WithTrailingTrivia(method.SemicolonToken.TrailingTrivia))
                    .WithAdditionalAnnotations(Formatter.Annotation));
        }

        var body = method.Body!;
        if (symbol.Parameters.Length == 1)
        {
            var disposing = symbol.Parameters[0].Name;
            var guard = body.Statements.OfType<IfStatementSyntax>().FirstOrDefault(i =>
                i.Condition is IdentifierNameSyntax { Identifier.ValueText: var name } && name == disposing && i.Statement is BlockSyntax);
            if (guard is not null)
            {
                var guarded = (BlockSyntax)guard.Statement;
                return method.ReplaceNode(guarded, guarded.AddStatements(release));
            }
        }

        // Before a trailing return, otherwise at the end.
        var statements = body.Statements;
        var at = statements.Count > 0 && statements.Last() is ReturnStatementSyntax ? statements.Count - 1 : statements.Count;
        return method.WithBody(body.WithStatements(statements.Insert(at, release)));
    }

    // ---------------------------------------------------------------------------------------------
    // Implement IDisposable
    // ---------------------------------------------------------------------------------------------

    private static PatinaFix? ImplementDisposable(Document document, INamedTypeSymbol type, TypeDeclarationSyntax declaration, Compilation compilation)
    {
        if (FindMethod(type, "Dispose", _ => true) is not null)
        {
            return null; // already implemented (for example by an earlier fix in a Fix All)
        }

        var releases = OwnedMembers(type)
            .Reverse()
            .Select(m => FixHelpers.ReleaseStatement(m.Name, MemberType(m), compilation, asyncContext: false))
            .Where(s => s is not null)
            .Cast<StatementSyntax>()
            .ToList();
        if (releases.Count == 0)
        {
            return null;
        }

        MemberDeclarationSyntax dispose;
        var updated = declaration;
        if (type.BaseType is { } baseType && FixHelpers.IsDisposable(baseType, compilation))
        {
            if (!HasOverridableDisposeBool(baseType))
            {
                return null;
            }

            dispose = MethodDeclaration(PredefinedType(Token(SyntaxKind.VoidKeyword)), "Dispose")
                .WithModifiers(TokenList(Token(SyntaxKind.ProtectedKeyword), Token(SyntaxKind.OverrideKeyword)))
                .WithParameterList(ParameterList(SingletonSeparatedList(Parameter(Identifier("disposing")).WithType(PredefinedType(Token(SyntaxKind.BoolKeyword))))))
                .WithBody(Block(
                    IfStatement(IdentifierName("disposing"), Block(releases)),
                    ExpressionStatement(InvocationExpression(
                        MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, BaseExpression(), IdentifierName("Dispose")),
                        ArgumentList(SingletonSeparatedList(Argument(IdentifierName("disposing"))))))));
        }
        else
        {
            dispose = MethodDeclaration(PredefinedType(Token(SyntaxKind.VoidKeyword)), "Dispose")
                .WithModifiers(TokenList(Token(SyntaxKind.PublicKeyword)))
                .WithBody(Block(releases));

            // A ref struct is disposed by pattern ('using' finds its Dispose), and can't list an interface before C# 13.
            if (!FixHelpers.IsDisposable(type, compilation) && !type.IsRefLikeType)
            {
                var disposable = SimpleBaseType(IdentifierName("IDisposable"));
                updated = AddBaseType(updated, disposable);
            }
        }

        var addedInterface = updated != declaration;
        updated = updated.AddMembers(dispose.WithAdditionalAnnotations(Formatter.Annotation));
        var namespaces = addedInterface ? new[] { "System" } : System.Array.Empty<string>();
        return new PatinaFix(
            $"Implement Dispose releasing the [Owns] members of '{type.Name}'",
            EquivalenceKeys.ImplementDisposable,
            c => FixHelpers.ReplaceAsync(document, declaration, updated, c, namespaces));
    }

    /// <summary>Whether a ref struct may list an interface (C# 13 and later).</summary>
    private static bool RefStructsImplementInterfaces(SyntaxTree tree)
        => tree.Options is CSharpParseOptions { LanguageVersion: var version } && (int)version >= 1300;

    internal static TypeDeclarationSyntax AddBaseType(TypeDeclarationSyntax declaration, BaseTypeSyntax baseType)
    {
        if (declaration.BaseList is { } list)
        {
            return declaration.WithBaseList(list.AddTypes(baseType));
        }

        // 'class C' + ' : IDisposable', keeping the trailing newline of what comes last before it (the primary
        // constructor's parameters, the type parameters, or the name) after the base list.
        TypeDeclarationSyntax withoutTrailing;
        SyntaxTriviaList anchorTrailing;
        if (declaration.ParameterList is { } parameters)
        {
            anchorTrailing = parameters.GetTrailingTrivia();
            withoutTrailing = declaration.WithParameterList(parameters.WithoutTrailingTrivia());
        }
        else if (declaration.TypeParameterList is { } typeParameters)
        {
            anchorTrailing = typeParameters.GetTrailingTrivia();
            withoutTrailing = declaration.WithTypeParameterList(typeParameters.WithoutTrailingTrivia());
        }
        else
        {
            anchorTrailing = declaration.Identifier.TrailingTrivia;
            withoutTrailing = declaration.WithIdentifier(declaration.Identifier.WithTrailingTrivia());
        }

        var baseList = BaseList(Token(SyntaxKind.ColonToken).WithLeadingTrivia(Space).WithTrailingTrivia(Space), SingletonSeparatedList(baseType))
            .WithTrailingTrivia(anchorTrailing);
        return withoutTrailing.WithBaseList(baseList);
    }

    // ---------------------------------------------------------------------------------------------
    // Generated Dispose
    // ---------------------------------------------------------------------------------------------

    private static PatinaFix? DeclareDisposable(Document document, INamedTypeSymbol type, TypeDeclarationSyntax declaration, Compilation compilation)
    {
        // Every declaration of the type must be in this one place, which (with its containing types) is made partial. A
        // type that is disposable through its base needs only 'partial': Patina then overrides the base's Dispose(bool).
        var inherits = FixHelpers.IsDisposable(type, compilation);
        if (type.DeclaringSyntaxReferences.Length != 1
            || type.IsRefLikeType && !RefStructsImplementInterfaces(declaration.SyntaxTree)
            || inherits && (type.BaseType is not { } baseType || !HasOverridableDisposeBool(baseType) || type.TypeKind != TypeKind.Class)
            || type.ContainingType is { } containing && containing.DeclaringSyntaxReferences.Length != 1)
        {
            return null;
        }

        var types = declaration.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().ToList();
        var outermost = types[types.Count - 1];
        var updated = outermost.ReplaceNodes(
            outermost.DescendantNodesAndSelf().OfType<TypeDeclarationSyntax>().Where(types.Contains),
            (original, rewritten) =>
            {
                var partial = GenerationFixer.WithPartial(rewritten);
                return original == declaration && !inherits ? AddBaseType(partial, SimpleBaseType(IdentifierName("IDisposable"))) : partial;
            });

        return new PatinaFix(
            inherits
                ? $"Make '{type.Name}' partial (Patina generates Dispose(bool))"
                : $"Declare '{type.Name} : IDisposable' (Patina generates Dispose)",
            EquivalenceKeys.DeclareDisposable,
            c => FixHelpers.ReplaceAsync(document, outermost, updated, c, "System"));
    }

    // ---------------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------------

    private static IMethodSymbol? FindMethod(INamedTypeSymbol type, string name, System.Func<IMethodSymbol, bool> shape)
        => type.GetMembers(name).OfType<IMethodSymbol>().FirstOrDefault(m => !m.IsStatic && shape(m) && !m.IsImplicitlyDeclared);

    private static ITypeSymbol MemberType(ISymbol member) => member is IFieldSymbol field ? field.Type : ((IPropertySymbol)member).Type;

    private static IEnumerable<ISymbol> OwnedMembers(INamedTypeSymbol type)
        => type.GetMembers()
            .Where(m => m is IFieldSymbol { IsStatic: false, IsImplicitlyDeclared: false } or IPropertySymbol { IsStatic: false, IsIndexer: false })
            .Where(OwnershipModel.IsOwnsMember)
            .OrderBy(m => m.Locations[0].SourceTree?.FilePath, System.StringComparer.Ordinal)
            .ThenBy(m => m.Locations[0].SourceSpan.Start);

    private static bool HasOverridableDisposeBool(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.GetMembers("Dispose").OfType<IMethodSymbol>().Any(m =>
                    m.Parameters.Length == 1 && m.Parameters[0].Type.SpecialType == SpecialType.System_Boolean
                    && (m.IsVirtual || m.IsOverride || m.IsAbstract) && !m.IsSealed))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// PAT013: declare <c>public partial ValueTask DisposeAsync();</c> next to the partial Dispose, or list
/// <c>IAsyncDisposable</c> next to a declared <c>IDisposable</c>, so async-disposable fields are awaited. PAT014: when the type (or a containing type) is not partial, make it partial.
/// </summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(GenerationFixer)), Shared]
public sealed class GenerationFixer : PatinaFixer
{
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create(
        Descriptors.PAT013_AsyncReleasedSynchronously.Id,
        Descriptors.PAT014_CannotGenerateDispose.Id);

    internal override async Task<ImmutableArray<PatinaFix>> GetFixesAsync(Document document, SyntaxNode node, Diagnostic diagnostic, CancellationToken cancellationToken)
    {
        var semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (semanticModel is null)
        {
            return ImmutableArray<PatinaFix>.Empty;
        }

        var fix = diagnostic.Id == Descriptors.PAT013_AsyncReleasedSynchronously.Id
            ? DeclareDisposeAsync(document, node, semanticModel, cancellationToken)
            : MakePartial(document, node, diagnostic);
        return fix is null ? ImmutableArray<PatinaFix>.Empty : ImmutableArray.Create(fix);
    }

    /// <summary>Adds the <c>partial</c> modifier, keeping the declaration's leading trivia in front.</summary>
    internal static TypeDeclarationSyntax WithPartial(TypeDeclarationSyntax declaration)
    {
        if (declaration.Modifiers.Any(SyntaxKind.PartialKeyword))
        {
            return declaration;
        }

        return declaration.Modifiers.Count == 0
            ? declaration.WithModifiers(TokenList(Token(SyntaxKind.PartialKeyword).WithLeadingTrivia(declaration.Keyword.LeadingTrivia).WithTrailingTrivia(Space)))
                .WithKeyword(declaration.Keyword.WithLeadingTrivia())
            : declaration.AddModifiers(Token(SyntaxKind.PartialKeyword).WithTrailingTrivia(Space));
    }

    private static PatinaFix? DeclareDisposeAsync(Document document, SyntaxNode node, SemanticModel semanticModel, CancellationToken cancellationToken)
    {
        var member = node.FirstAncestorOrSelf<SyntaxNode>(n => n is VariableDeclaratorSyntax or PropertyDeclarationSyntax);
        if (member is null || semanticModel.GetDeclaredSymbol(member, cancellationToken)?.ContainingType is not { } type)
        {
            return null;
        }

        // PAT013 is reported once per async field, so in a Fix All an earlier fix may already have declared it.
        var asyncDisposable = semanticModel.Compilation.GetTypeByMetadataName("System.IAsyncDisposable");
        if (type.GetMembers("DisposeAsync").OfType<IMethodSymbol>().Any(m => !m.IsStatic && m.Parameters.Length == 0 && !m.IsImplicitlyDeclared)
            || asyncDisposable is not null && type.AllInterfaces.Contains(asyncDisposable, SymbolEqualityComparer.Default))
        {
            return null;
        }

        // The partial Dispose declaration (no body), in this document.
        var dispose = type.DeclaringSyntaxReferences
            .Select(r => r.GetSyntax(cancellationToken))
            .Where(d => d.SyntaxTree == node.SyntaxTree)
            .SelectMany(d => ((TypeDeclarationSyntax)d).Members.OfType<MethodDeclarationSyntax>())
            .FirstOrDefault(m => m is { Identifier.ValueText: "Dispose", ParameterList.Parameters.Count: 0, Body: null, ExpressionBody: null }
                                 && m.Modifiers.Any(SyntaxKind.PartialKeyword));
        if (dispose is null)
        {
            // Dispose is generated from ': IDisposable': list IAsyncDisposable next to it.
            if (node.FirstAncestorOrSelf<TypeDeclarationSyntax>() is not { BaseList: not null } owner
                || !SymbolEqualityComparer.Default.Equals(semanticModel.GetDeclaredSymbol(owner, cancellationToken), type)
                || !owner.BaseList.Types.Any(t => semanticModel.GetTypeInfo(t.Type, cancellationToken).Type is { Name: "IDisposable", ContainingNamespace.Name: "System" }))
            {
                return null;
            }

            return new PatinaFix(
                "Declare 'IAsyncDisposable' (Patina generates DisposeAsync)",
                EquivalenceKeys.DeclareDisposeAsync,
                c => FixHelpers.ReplaceAsync(document, owner, DisposeFixer.AddBaseType(owner, SimpleBaseType(IdentifierName("IAsyncDisposable"))), c, "System"));
        }

        if (dispose.Parent is not TypeDeclarationSyntax container)
        {
            return null;
        }

        var accessibility = string.Join(" ", dispose.Modifiers.Where(m => !m.IsKind(SyntaxKind.PartialKeyword)).Select(m => m.ValueText));
        var text = (accessibility.Length > 0 ? accessibility + " " : "") + "partial ValueTask DisposeAsync();";
        var indentation = dispose.GetLeadingTrivia().Reverse().TakeWhile(t => t.IsKind(SyntaxKind.WhitespaceTrivia)).Reverse();
        var declaration = ParseMemberDeclaration(text)!
            .WithLeadingTrivia(indentation)
            .WithTrailingTrivia(EndOfLine(FixHelpers.NewLine(node.SyntaxTree)));

        return new PatinaFix(
            "Declare 'partial ValueTask DisposeAsync()'",
            EquivalenceKeys.DeclareDisposeAsync,
            c => FixHelpers.ReplaceAsync(document, container, container.InsertNodesAfter(dispose, new[] { declaration }), c, "System.Threading.Tasks"));
    }

    private static PatinaFix? MakePartial(Document document, SyntaxNode node, Diagnostic diagnostic)
    {
        if (!diagnostic.Properties.TryGetValue(GenerationProblem.ReasonProperty, out var reason) || reason != GenerationProblem.NotPartial
            || node.FirstAncestorOrSelf<TypeDeclarationSyntax>() is not { } declaration)
        {
            return null;
        }

        // The type and every containing type, outermost replaced once.
        var types = declaration.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().ToList();
        var outermost = types[types.Count - 1];
        return new PatinaFix(
            $"Make '{declaration.Identifier.ValueText}' partial",
            EquivalenceKeys.MakePartial,
            c => FixHelpers.ReplaceAsync(document, outermost, outermost.ReplaceNodes(
                outermost.DescendantNodesAndSelf().OfType<TypeDeclarationSyntax>().Where(types.Contains),
                (_, rewritten) => WithPartial(rewritten)), c));
    }
}
