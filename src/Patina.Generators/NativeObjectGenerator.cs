using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Patina.Generation;

namespace Patina.Generators;

/// <summary>
/// <c>[NativeObject]</c>: writes the handle type, its forwarding members and the arena factories for a struct that
/// lives in native memory. The analyzer reports what the generator can't take (PAT043-PAT045) from the same model.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class NativeObjectGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var models = context.SyntaxProvider.ForAttributeWithMetadataName(
                NativeObjectModelBuilder.AttributeMetadataName,
                static (node, _) => node is StructDeclarationSyntax or RecordDeclarationSyntax,
                static (attributeContext, cancellationToken) => attributeContext.TargetSymbol is INamedTypeSymbol type
                    ? NativeObjectModelBuilder.Build(type, attributeContext.SemanticModel.Compilation, problems: null, cancellationToken)
                    : null)
            .Where(static model => model is not null);

        context.RegisterSourceOutput(models, static (output, model) =>
            output.AddSource(model!.HintName, SourceText.From(NativeObjectEmitter.Emit(model), System.Text.Encoding.UTF8)));
    }
}
