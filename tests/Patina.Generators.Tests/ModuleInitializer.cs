using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using VerifyTests;

namespace Patina.Generators.Tests;

internal static class ModuleInitializer
{
    [ModuleInitializer]
    public static void Initialize()
    {
        VerifySourceGenerators.Initialize();
        VerifyXunit.Verifier.UseProjectRelativeDirectory("Snapshots");

        // [GeneratedCode("Patina", "<version>")] carries the package version: scrub it, so a version bump isn't a
        // snapshot change.
        VerifierSettings.AddScrubber(builder =>
        {
            var scrubbed = Regex.Replace(builder.ToString(), @"""Patina"", ""\d+(\.\d+){1,3}""", @"""Patina"", ""{version}""");
            builder.Clear().Append(scrubbed);
        });
    }
}
