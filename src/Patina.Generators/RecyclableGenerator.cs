using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Patina.Generation;

namespace Patina.Generators;

/// <summary>
/// Recycled objects with real constructors: for each <c>[Recyclable]</c> or <c>[ArenaObject]</c> partial class, implements
/// <c>IRecyclable&lt;T&gt;</c> and writes factories (<c>arena.New&lt;T&gt;(args)</c>, <c>pool.New(args)</c>) that reset a
/// recycled object's fields and run a constructor on it through <c>[UnsafeAccessor]</c>. Diagnostics about the request
/// (PAT036-PAT038) come from the analyzer, so this stays a pure, cacheable pipeline.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class RecyclableGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var models = context.SyntaxProvider.ForAttributeWithMetadataName(
                RecyclableModelBuilder.AttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax,
                static (attributeContext, cancellationToken) => attributeContext.TargetSymbol is INamedTypeSymbol type
                    ? RecyclableModelBuilder.Build(type, attributeContext.SemanticModel.Compilation, problems: null, cancellationToken)
                    : null)
            .Where(static model => model is not null);

        // [ArenaObject] on a class implies [Recyclable]; a class with both is generated once, by the pipeline above.
        var arenaObjects = context.SyntaxProvider.ForAttributeWithMetadataName(
                RecyclableModelBuilder.ArenaObjectMetadataName,
                static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax,
                static (attributeContext, cancellationToken) => attributeContext.TargetSymbol is INamedTypeSymbol type
                                                                && !RecyclableModelBuilder.HasRecyclableAttribute(type)
                    ? RecyclableModelBuilder.Build(type, attributeContext.SemanticModel.Compilation, problems: null, cancellationToken)
                    : null)
            .Where(static model => model is not null);

        context.RegisterSourceOutput(models, static (output, model) =>
            output.AddSource(model!.HintName, SourceText.From(RecyclableEmitter.Emit(model), System.Text.Encoding.UTF8)));
        context.RegisterSourceOutput(arenaObjects, static (output, model) =>
            output.AddSource(model!.HintName, SourceText.From(RecyclableEmitter.Emit(model), System.Text.Encoding.UTF8)));
    }
}
