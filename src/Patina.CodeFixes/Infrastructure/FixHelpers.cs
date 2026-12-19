using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;
using Patina.Analyzers.Model;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace Patina.CodeFixes.Infrastructure;

internal static class FixHelpers
{
    /// <summary>A Patina name (<c>Own</c>, <c>Owns</c>, <c>Owned</c>); callers pass "Patina" to <see cref="ReplaceAsync"/> so the using is added.</summary>
    public static IdentifierNameSyntax PatinaName(string name) => IdentifierName(name);

    /// <summary>
    /// Removes <paramref name="attribute"/>: from its list when the list has others, otherwise the whole list (keeping the
    /// declaration's leading trivia, a doc comment or indentation, when the list came first).
    /// </summary>
    public static Task<Solution> RemoveAttributeAsync(Document document, AttributeSyntax attribute, CancellationToken cancellationToken)
    {
        if (attribute.Parent is not AttributeListSyntax list)
        {
            return Task.FromResult(document.Project.Solution);
        }

        if (list.Attributes.Count > 1)
        {
            return ReplaceAsync(document, list, list.WithAttributes(list.Attributes.Remove(attribute)), cancellationToken);
        }

        if (list.Parent is not MemberDeclarationSyntax member)
        {
            return Task.FromResult(document.Project.Solution);
        }

        var first = member.GetFirstToken() == list.GetFirstToken();
        if (first)
        {
            var removed = member.RemoveNode(list, SyntaxRemoveOptions.KeepNoTrivia)!;
            return ReplaceAsync(document, member, removed.WithLeadingTrivia(list.GetLeadingTrivia()), cancellationToken);
        }

        // A later list: its directives (an '#if' around it) move to the token after it.
        var index = member.AttributeLists.IndexOf(list);
        var next = list.GetLastToken().GetNextToken();
        var kept = Directives(list.GetLeadingTrivia());
        var withDirectives = kept.Count == 0 ? member : member.ReplaceToken(next, next.WithLeadingTrivia(kept.AddRange(next.LeadingTrivia)));
        return ReplaceAsync(document, member, withDirectives.RemoveNode(withDirectives.AttributeLists[index], SyntaxRemoveOptions.KeepNoTrivia)!, cancellationToken);
    }

    /// <summary>
    /// Removes <paramref name="statement"/> from <paramref name="block"/>. The preprocessor directives in front of it, and
    /// the inactive code between them, move to what follows; its comments and indentation go with it. Null when the
    /// statement holds directives of its own, which removing it would unbalance.
    /// </summary>
    public static BlockSyntax? RemoveStatement(BlockSyntax block, StatementSyntax statement)
    {
        var leading = statement.GetLeadingTrivia();
        if (statement.DescendantTrivia().Count(t => t.IsDirective) != leading.Count(t => t.IsDirective))
        {
            return null;
        }

        var kept = Directives(leading);
        var index = block.Statements.IndexOf(statement);
        var statements = block.Statements.RemoveAt(index);
        if (kept.Count == 0)
        {
            return block.WithStatements(statements);
        }

        if (index < statements.Count)
        {
            var following = statements[index];
            return block.WithStatements(statements.Replace(following, following.WithLeadingTrivia(kept.AddRange(following.GetLeadingTrivia()))));
        }

        return block.WithStatements(statements)
            .WithCloseBraceToken(block.CloseBraceToken.WithLeadingTrivia(kept.AddRange(block.CloseBraceToken.LeadingTrivia)));
    }

    /// <summary>The directives in <paramref name="trivia"/>, with the inactive code between them and the indentation of an indented directive.</summary>
    private static SyntaxTriviaList Directives(SyntaxTriviaList trivia)
    {
        var kept = new System.Collections.Generic.List<SyntaxTrivia>();
        for (var i = 0; i < trivia.Count; i++)
        {
            var t = trivia[i];
            if (t.IsDirective || t.IsKind(SyntaxKind.DisabledTextTrivia)
                || t.IsKind(SyntaxKind.WhitespaceTrivia) && i + 1 < trivia.Count && trivia[i + 1].IsDirective)
            {
                kept.Add(t);
            }
        }

        return TriviaList(kept);
    }

    /// <summary><c>Own.{helper}(expression)</c>.</summary>
    public static InvocationExpressionSyntax OwnCall(string helper, ExpressionSyntax argument)
        => InvocationExpression(
            MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, PatinaName("Own"), IdentifierName(helper)),
            ArgumentList(SingletonSeparatedList(Argument(argument))));

    /// <summary>
    /// Whether a fix may write <c>Own.Give</c>: false where the compilation's <c>Own.Give</c> is <c>[Obsolete]</c>, which
    /// the generated copy is on a target that can't clear the caller's variable (netstandard without
    /// System.Runtime.CompilerServices.Unsafe, .NET 8+ before C# 12). There it would be a compile error.
    /// </summary>
    public static bool CanGive(Compilation compilation)
        => compilation.GetTypeByMetadataName("Patina.Own") is not { } own
           || !own.GetMembers("Give").Any(member => member.GetAttributes().Any(a => a.AttributeClass is
           {
               Name: "ObsoleteAttribute",
               ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true },
           }));

    /// <summary>The document's line ending ("\r\n" or "\n").</summary>
    public static string NewLine(SyntaxTree tree) => tree.GetText().ToString().Contains("\r\n") ? "\r\n" : "\n";

    /// <summary>
    /// Replaces a node, adds any missing <c>using</c> directives for <paramref name="namespaces"/>, and formats the
    /// nodes marked with <see cref="Formatter.Annotation"/> using the document's own line endings.
    /// </summary>
    public static async Task<Solution> ReplaceAsync(Document document, SyntaxNode oldNode, SyntaxNode newNode, CancellationToken cancellationToken, params string[] namespaces)
    {
        var root = (await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false))!.ReplaceNode(oldNode, newNode);
        var compilation = await document.Project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
        var newLine = NewLine(root.SyntaxTree);
        foreach (var ns in namespaces)
        {
            root = EnsureUsing(root, ns, compilation, newLine);
        }

        var updated = document.WithSyntaxRoot(root);
#pragma warning disable CS0618 // OptionSet-based formatting is the API available in Roslyn 4.8.
        var options = document.Project.Solution.Options.WithChangedOption(FormattingOptions.NewLine, LanguageNames.CSharp, newLine);
        updated = await Formatter.FormatAsync(updated, Formatter.Annotation, options, cancellationToken).ConfigureAwait(false);
#pragma warning restore CS0618
        return updated.Project.Solution;
    }

    /// <summary>Adds <c>using {ns};</c> after the file's usings unless the file, a namespace in it, or a global using already imports it.</summary>
    private static SyntaxNode EnsureUsing(SyntaxNode root, string ns, Compilation? compilation, string newLine)
    {
        if (root is not CompilationUnitSyntax unit)
        {
            return root;
        }

        bool Imports(UsingDirectiveSyntax u) => u.Alias is null && u.StaticKeyword.IsKind(SyntaxKind.None) && u.Name?.ToString() == ns;
        if (unit.Usings.Any(Imports)
            || unit.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>().Any(n => n.Usings.Any(Imports) || n.Name.ToString() == ns || n.Name.ToString().StartsWith(ns + ".", System.StringComparison.Ordinal))
            || (compilation?.SyntaxTrees.Any(t => t.GetRoot() is CompilationUnitSyntax other && other.Usings.Any(u => u.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword) && Imports(u))) ?? false))
        {
            return root;
        }

        var directive = UsingDirective(ParseName(ns))
            .WithUsingKeyword(Token(SyntaxKind.UsingKeyword).WithTrailingTrivia(Space))
            .WithTrailingTrivia(EndOfLine(newLine));
        if (unit.Usings.Count == 0)
        {
            directive = directive.WithTrailingTrivia(EndOfLine(newLine), EndOfLine(newLine));
            if (unit.Externs.Count > 0)
            {
                return unit.WithUsings(SingletonList(directive));
            }

            // The file header (a licence comment, #define) stays above the new using; what belongs to the first
            // declaration (its doc comment) stays with it.
            var firstToken = unit.GetFirstToken(includeZeroWidth: true);
            var leading = firstToken.LeadingTrivia;
            var split = HeaderLength(leading);
            if (split > 0)
            {
                directive = directive.WithLeadingTrivia(leading.Take(split));
                unit = unit.ReplaceToken(firstToken, firstToken.WithLeadingTrivia(leading.Skip(split)));
            }

            return unit.WithUsings(SingletonList(directive));
        }

        // Keep the conventional order: System namespaces first, then alphabetical.
        static (int, string) Order(string name) => (name == "System" || name.StartsWith("System.", System.StringComparison.Ordinal) ? 0 : 1, name);
        var usings = unit.Usings;
        var index = 0;
        while (index < usings.Count
               && (usings[index].Alias is not null || !usings[index].StaticKeyword.IsKind(SyntaxKind.None) || usings[index].GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword)
                   || Order(usings[index].Name?.ToString() ?? "").CompareTo(Order(ns)) < 0))
        {
            index++;
        }

        if (index == 0)
        {
            // Take over the first using's leading trivia (a file header, for example).
            var first = usings[0];
            directive = directive.WithLeadingTrivia(first.GetLeadingTrivia());
            usings = usings.Replace(first, first.WithoutLeadingTrivia());
        }

        return unit.WithUsings(usings.Insert(index, directive));
    }

    /// <summary>
    /// How much of a file's leading trivia is its header: everything up to the last blank line or <c>#define</c>/
    /// <c>#undef</c> (which must stay before any using). 0 when there is none, so the using goes first.
    /// </summary>
    private static int HeaderLength(SyntaxTriviaList leading)
    {
        var split = 0;
        var lineHasContent = false;
        for (var i = 0; i < leading.Count; i++)
        {
            var t = leading[i];
            if (t.IsKind(SyntaxKind.EndOfLineTrivia))
            {
                if (!lineHasContent)
                {
                    split = i + 1; // a blank line
                }

                lineHasContent = false;
            }
            else if (t.IsDirective)
            {
                // A directive carries its own line ending.
                if (t.IsKind(SyntaxKind.DefineDirectiveTrivia) || t.IsKind(SyntaxKind.UndefDirectiveTrivia))
                {
                    split = i + 1;
                }

                lineHasContent = false;
            }
            else if (!t.IsKind(SyntaxKind.WhitespaceTrivia))
            {
                lineHasContent = true;
            }
        }

        return split;
    }

    public static async Task<OwnershipModel> GetModelAsync(Document document, CancellationToken cancellationToken)
    {
        var compilation = await document.Project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
        return OwnershipModel.Create(compilation!, document.Project.AnalyzerOptions.AdditionalFiles, cancellationToken);
    }

    public static bool Implements(ITypeSymbol type, Compilation compilation, string metadataName)
    {
        var target = compilation.GetTypeByMetadataName(metadataName);
        return target is not null
               && (SymbolEqualityComparer.Default.Equals(type, target) || type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, target)));
    }

    public static bool IsDisposable(ITypeSymbol type, Compilation compilation) => Implements(type, compilation, "System.IDisposable");

    public static bool IsAsyncDisposable(ITypeSymbol type, Compilation compilation) => Implements(type, compilation, "System.IAsyncDisposable");

    /// <summary>
    /// The statement that releases <paramref name="name"/>: an awaited <c>DisposeAsync()</c> in an async method
    /// when the type supports it, otherwise <c>Dispose()</c> (null-conditional for reference types). Null when
    /// the type has no release method Patina can write.
    /// </summary>
    public static StatementSyntax? ReleaseStatement(string name, ITypeSymbol type, Compilation compilation, bool asyncContext)
    {
        var target = IdentifierName(name);
        var isReference = type.IsReferenceType || type is ITypeParameterSymbol;
        if (asyncContext && IsAsyncDisposable(type, compilation))
        {
            var awaited = ExpressionStatement(AwaitExpression(InvocationExpression(
                MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, target, IdentifierName("DisposeAsync")))));
            return isReference && type.NullableAnnotation != NullableAnnotation.NotAnnotated
                ? IfStatement(
                    IsPatternExpression(IdentifierName(name), UnaryPattern(Token(SyntaxKind.NotKeyword), ConstantPattern(LiteralExpression(SyntaxKind.NullLiteralExpression)))),
                    awaited)
                : awaited;
        }

        if (!IsDisposable(type, compilation))
        {
            return null;
        }

        ExpressionSyntax call = isReference
            ? ConditionalAccessExpression(target, InvocationExpression(MemberBindingExpression(IdentifierName("Dispose"))))
            : InvocationExpression(MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, target, IdentifierName("Dispose")));
        return ExpressionStatement(call);
    }

    /// <summary>Puts <c>[attribute]</c> first on a declaration, inline, keeping the declaration's leading trivia in front of it.</summary>
    public static TNode AddAttributeFirst<TNode>(TNode declaration, AttributeSyntax attribute)
        where TNode : SyntaxNode
    {
        // Explicit (non-elastic) trivia, so code-action cleanup leaves the attribute inline.
        var leading = declaration.GetLeadingTrivia();
        var list = AttributeList(SingletonSeparatedList(attribute)).NormalizeWhitespace().WithLeadingTrivia(leading).WithTrailingTrivia(Space);
        var bare = declaration.WithoutLeadingTrivia();
        return bare switch
        {
            FieldDeclarationSyntax field => (TNode)(SyntaxNode)field.WithAttributeLists(field.AttributeLists.Insert(0, list)),
            PropertyDeclarationSyntax property => (TNode)(SyntaxNode)property.WithAttributeLists(property.AttributeLists.Insert(0, list)),
            ParameterSyntax parameter => (TNode)(SyntaxNode)parameter.WithAttributeLists(parameter.AttributeLists.Insert(0, list)),
            MethodDeclarationSyntax method => (TNode)(SyntaxNode)method.WithAttributeLists(method.AttributeLists.Insert(0, list)),
            LocalFunctionStatementSyntax local => (TNode)(SyntaxNode)local.WithAttributeLists(local.AttributeLists.Insert(0, list)),
            _ => declaration,
        };
    }

    /// <summary>Whether the enclosing function is <c>async</c>.</summary>
    public static bool IsInAsyncFunction(SyntaxNode node)
    {
        foreach (var ancestor in node.Ancestors())
        {
            switch (ancestor)
            {
                case MethodDeclarationSyntax method:
                    return method.Modifiers.Any(SyntaxKind.AsyncKeyword);
                case LocalFunctionStatementSyntax local:
                    return local.Modifiers.Any(SyntaxKind.AsyncKeyword);
                case AnonymousFunctionExpressionSyntax lambda:
                    return lambda.AsyncKeyword.IsKind(SyntaxKind.AsyncKeyword);
                case MemberDeclarationSyntax:
                    return false;
            }
        }

        return false;
    }

    /// <summary>The <c>[Owns]</c> attribute for a member or parameter.</summary>
    public static AttributeSyntax OwnsAttribute() => Attribute(PatinaName("Owns"));
}
