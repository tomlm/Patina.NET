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
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace Patina.CodeFixes;

/// <summary>
/// PAT006 fixes: add the missing release to Dispose; or, for a type with no Dispose at all, implement
/// IDisposable (releasing every [Owns] member in reverse declaration order) or let Patina generate it.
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
            var implement = ImplementDisposable(document, type, typeDeclaration, compilation);
            if (implement is not null)
            {
                fixes.Add(implement);
            }

            var generate = GenerateDispose(document, type, typeDeclaration);
            if (generate is not null)
            {
                fixes.Add(generate);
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
            method = method
                .WithExpressionBody(null)
                .WithSemicolonToken(default)
                .WithBody(Block(ExpressionStatement(expressionBody.Expression)).WithAdditionalAnnotations(Formatter.Annotation));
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
            if (!FixHelpers.IsDisposable(type, compilation))
            {
                var disposable = SimpleBaseType(IdentifierName("IDisposable"));
                updated = AddBaseType(updated, disposable);
            }
        }

        updated = updated.AddMembers(dispose.WithAdditionalAnnotations(Formatter.Annotation));
        return new PatinaFix(
            $"Implement Dispose releasing the [Owns] members of '{type.Name}'",
            EquivalenceKeys.ImplementDisposable,
            c => FixHelpers.ReplaceAsync(document, declaration, updated, c, "System"));
    }

    private static TypeDeclarationSyntax AddBaseType(TypeDeclarationSyntax declaration, BaseTypeSyntax baseType)
    {
        if (declaration.BaseList is { } list)
        {
            return declaration.WithBaseList(list.AddTypes(baseType));
        }

        // 'class C' + ' : IDisposable', keeping the identifier's trailing newline after the base list.
        var anchorTrailing = declaration.TypeParameterList is { } typeParameters
            ? typeParameters.GetTrailingTrivia()
            : declaration.Identifier.TrailingTrivia;
        var withoutTrailing = declaration.TypeParameterList is { } tp
            ? declaration.WithTypeParameterList(tp.WithoutTrailingTrivia())
            : declaration.WithIdentifier(declaration.Identifier.WithTrailingTrivia());
        var baseList = BaseList(Token(SyntaxKind.ColonToken).WithLeadingTrivia(Space).WithTrailingTrivia(Space), SingletonSeparatedList(baseType))
            .WithTrailingTrivia(anchorTrailing);
        return withoutTrailing.WithBaseList(baseList);
    }

    // ---------------------------------------------------------------------------------------------
    // Generated Dispose
    // ---------------------------------------------------------------------------------------------

    private static PatinaFix? GenerateDispose(Document document, INamedTypeSymbol type, TypeDeclarationSyntax declaration)
    {
        // Every declaration of the type must be in one place we can make partial, and containing types must already be partial.
        if (type.DeclaringSyntaxReferences.Length != 1
            || declaration.Ancestors().OfType<TypeDeclarationSyntax>().Any(t => !t.Modifiers.Any(SyntaxKind.PartialKeyword)))
        {
            return null;
        }

        var updated = GenerationFixer.WithPartial(declaration);

        var autoDispose = Attribute(
            FixHelpers.PatinaName("Owned"),
            AttributeArgumentList(SingletonSeparatedList(AttributeArgument(LiteralExpression(SyntaxKind.TrueLiteralExpression))
                .WithNameEquals(NameEquals(IdentifierName("AutoDispose"))))));

        // Replace an existing bare [Owned]; otherwise add [Owned(AutoDispose = true)] on its own line.
        var existing = updated.AttributeLists.SelectMany(l => l.Attributes).FirstOrDefault(a =>
            a.Name.ToString() is "Owned" or "OwnedAttribute" or "Patina.Owned" or "Patina.OwnedAttribute" or "global::Patina.Owned");
        if (existing is not null)
        {
            if (existing.ArgumentList is { Arguments.Count: > 0 })
            {
                return null;
            }

            updated = updated.ReplaceNode(existing, autoDispose.WithTriviaFrom(existing));
        }
        else
        {
            var leading = updated.GetLeadingTrivia();
            var indentation = leading.LastOrDefault(t => t.IsKind(SyntaxKind.WhitespaceTrivia));
            var list = AttributeList(SingletonSeparatedList(autoDispose))
                .WithLeadingTrivia(leading)
                .WithTrailingTrivia(EndOfLine(FixHelpers.NewLine(declaration.SyntaxTree)));
            updated = updated.WithoutLeadingTrivia();
            updated = updated.WithAttributeLists(updated.AttributeLists.Insert(0, list));
            if (updated.AttributeLists.Count > 1)
            {
                // Indent whatever followed the new attribute like the declaration was.
                var second = updated.AttributeLists[1];
                updated = updated.ReplaceNode(second, second.WithLeadingTrivia(indentation));
            }
            else
            {
                updated = updated.WithModifiers(updated.Modifiers.Count == 0
                    ? updated.Modifiers
                    : updated.Modifiers.Replace(updated.Modifiers[0], updated.Modifiers[0].WithLeadingTrivia(indentation)));
                if (updated.Modifiers.Count == 0)
                {
                    updated = updated.WithKeyword(updated.Keyword.WithLeadingTrivia(indentation));
                }
            }
        }

        return new PatinaFix(
            $"Let Patina generate Dispose for '{type.Name}'",
            EquivalenceKeys.AutoDispose,
            c => FixHelpers.ReplaceAsync(document, declaration, updated, c, "Patina"));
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
/// PAT013: declare <c>public partial ValueTask DisposeAsync();</c> next to the partial Dispose, so async-disposable
/// fields are awaited. PAT014: when the type (or a containing type) is not partial, make it partial.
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

        // The partial Dispose declaration (no body), in this document.
        var dispose = type.DeclaringSyntaxReferences
            .Select(r => r.GetSyntax(cancellationToken))
            .Where(d => d.SyntaxTree == node.SyntaxTree)
            .SelectMany(d => ((TypeDeclarationSyntax)d).Members.OfType<MethodDeclarationSyntax>())
            .FirstOrDefault(m => m is { Identifier.ValueText: "Dispose", ParameterList.Parameters.Count: 0, Body: null, ExpressionBody: null }
                                 && m.Modifiers.Any(SyntaxKind.PartialKeyword));
        if (dispose?.Parent is not TypeDeclarationSyntax container)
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
        if (!diagnostic.GetMessage().Contains("not partial")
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
