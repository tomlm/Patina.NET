using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Patina.Generation;

namespace Patina.Generators;

/// <summary>
/// Generated destruction: writes <c>Dispose</c>/<c>DisposeAsync</c> for partial owner types from their
/// <c>[Owns]</c> fields, releasing them in reverse declaration order (like Rust's generated Drop).
/// Diagnostics about the request (PAT013-PAT016) come from the analyzer, so this stays a pure, cacheable pipeline.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class DisposeGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var models = context.SyntaxProvider.ForAttributeWithMetadataName(
                "Patina.OwnsAttribute",
                static (node, _) => node is VariableDeclaratorSyntax or PropertyDeclarationSyntax,
                static (attributeContext, cancellationToken) => attributeContext.TargetSymbol.ContainingType is { } type
                    ? DisposeModelBuilder.Build(type, attributeContext.SemanticModel.Compilation, problems: null, cancellationToken)
                    : null)
            .Where(static model => model is not null)
            .Collect();

        // A [Recyclable] class that declares ': IDisposable' gets a Dispose that returns it to its pool, even with no
        // [Owns] fields to release.
        var recyclable = context.SyntaxProvider.ForAttributeWithMetadataName(
                RecyclableModelBuilder.AttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax,
                static (attributeContext, cancellationToken) => attributeContext.TargetSymbol is INamedTypeSymbol type
                    ? DisposeModelBuilder.Build(type, attributeContext.SemanticModel.Compilation, problems: null, cancellationToken)
                    : null)
            .Where(static model => model is not null)
            .Collect();

        // So does an [ArenaObject] class, which is recyclable without saying so.
        var arenaObjects = context.SyntaxProvider.ForAttributeWithMetadataName(
                RecyclableModelBuilder.ArenaObjectMetadataName,
                static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax,
                static (attributeContext, cancellationToken) => attributeContext.TargetSymbol is INamedTypeSymbol type
                    ? DisposeModelBuilder.Build(type, attributeContext.SemanticModel.Compilation, problems: null, cancellationToken)
                    : null)
            .Where(static model => model is not null)
            .Collect();

        // A positional record (or a primary constructor) whose parameter declares '[property: Owns]': the attribute is on
        // the property the parameter declares, which the attribute pipeline above doesn't report.
        var positional = context.SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => node is TypeDeclarationSyntax { ParameterList.Parameters: var parameters }
                                    && parameters.Any(p => p.AttributeLists.Any(l => l.Target?.Identifier.ValueText == "property")),
                static (syntaxContext, cancellationToken) => syntaxContext.SemanticModel.GetDeclaredSymbol(syntaxContext.Node, cancellationToken) is INamedTypeSymbol type
                    ? DisposeModelBuilder.Build(type, syntaxContext.SemanticModel.Compilation, problems: null, cancellationToken)
                    : null)
            .Where(static model => model is not null)
            .Collect();

        models = models.Combine(positional).Select(static (pair, _) => pair.Left.AddRange(pair.Right));

        context.RegisterSourceOutput(models.Combine(recyclable).Combine(arenaObjects), static (output, triple) =>
        {
            // One model per [Owns] member (and per [Recyclable] or [ArenaObject] type) was built; emit each type once.
            // Hint names compare without case, so types named 'Foo' and 'foo' need distinct ones.
            var emitted = new HashSet<string>(System.StringComparer.Ordinal);
            var files = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
            foreach (var model in triple.Left.Left.AddRange(triple.Left.Right).AddRange(triple.Right))
            {
                if (model is null || !emitted.Add(model.HintName))
                {
                    continue;
                }

                var hint = model.HintName;
                for (var i = 2; !files.Add(hint); i++)
                {
                    hint = model.HintName.Substring(0, model.HintName.Length - ".g.cs".Length) + "." + i + ".g.cs";
                }

                output.AddSource(hint, SourceText.From(DisposeEmitter.Emit(model), System.Text.Encoding.UTF8));
            }
        });
    }
}
