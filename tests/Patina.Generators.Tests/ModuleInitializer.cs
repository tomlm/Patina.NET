using System.Runtime.CompilerServices;
using VerifyTests;

namespace Patina.Generators.Tests;

internal static class ModuleInitializer
{
    [ModuleInitializer]
    public static void Initialize()
    {
        VerifySourceGenerators.Initialize();
        VerifyXunit.Verifier.UseProjectRelativeDirectory("Snapshots");
    }
}
