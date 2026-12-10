using System.Collections.Generic;
using System.Collections.Immutable;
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

        context.RegisterSourceOutput(models, static (output, all) =>
        {
            // One model per [Owns] member was built; emit each type once.
            var emitted = new HashSet<string>();
            foreach (var model in all)
            {
                if (model is not null && emitted.Add(model.HintName))
                {
                    output.AddSource(model.HintName, SourceText.From(DisposeEmitter.Emit(model), System.Text.Encoding.UTF8));
                }
            }
        });
    }
}
