using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Patina.Generators;

/// <summary>
/// Writes the ownership attributes (<c>[Owned]</c>, <c>[Owns]</c>, ...) and the <c>Own</c> helper into the project as
/// internal, <c>[Embedded]</c> types in the <c>Patina</c> namespace, so using Patina needs no package dependency. A
/// library's internal attributes still reach its consumers: they are in its metadata, and the analyzer matches them by
/// name.
/// </summary>
/// <remarks>
/// Post-initialization output, because Patina's other generators find their types by these attributes and a generator
/// sees no other generator's output except this. Post-initialization runs before there is a compilation to inspect, so
/// what depends on the project is decided by Patina.NET.Annotations.targets, through preprocessor symbols in the code:
/// <list type="bullet">
/// <item><c>PATINA_NO_GENERATED_ANNOTATIONS</c>: nothing is generated (Patina.Annotations is referenced, or
/// <c>PatinaGenerateAnnotations=false</c>).</item>
/// <item><c>PATINA_NO_UNSAFE</c>, <c>PATINA_GIVE_NEEDS_CSHARP12</c>: <c>Own.Give</c> can't be written for this target, so
/// calling it is a compile error that says why.</item>
/// </list>
/// </remarks>
[Generator(LanguageNames.CSharp)]
public sealed class AnnotationsGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
        => context.RegisterPostInitializationOutput(static output =>
        {
            output.AddSource(AnnotationsEmitter.EmbeddedAttributeHintName, SourceText.From(AnnotationsEmitter.EmbeddedAttribute(), System.Text.Encoding.UTF8));
            foreach (var type in AnnotationsEmitter.Types)
            {
                output.AddSource(AnnotationsEmitter.HintName(type), SourceText.From(AnnotationsEmitter.Emit(type), System.Text.Encoding.UTF8));
            }
        });
}
