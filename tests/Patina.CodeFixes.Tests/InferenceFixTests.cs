using System.Threading.Tasks;
using Patina.CodeFixes.Infrastructure;

namespace Patina.CodeFixes.Tests;

/// <summary>PAT042: a public member's body implies ownership its signature doesn't declare.</summary>
public class InferenceFixTests
{
    [Fact]
    public Task Adds_Owned_To_An_Out_Parameter() => VerifyFix<InferenceFixer>.RunAsync(
        """
        using System.IO;

        public static class Files
        {
            public static bool {|PAT042:TryOpen|}(string p, out Stream? s)
            {
                s = File.OpenRead(p);
                return true;
            }
        }
        """,
        """
        using System.IO;
        using Patina;

        public static class Files
        {
            public static bool TryOpen(string p, [Owned] out Stream? s)
            {
                s = File.OpenRead(p);
                return true;
            }
        }
        """,
        EquivalenceKeys.AddInferredOwnership);

    [Fact]
    public Task Adds_The_Inferred_Attributes() => VerifyFix<InferenceFixer>.RunAsync(
        """
        using System.IO;

        public class Files
        {
            public void {|PAT042:Close|}(Stream s) => {|PAT007:s|}.Dispose();

            public Stream {|PAT042:Next|}(string path)
            {
                var stream = File.OpenRead(path);
                return stream;
            }

            public Files {|PAT042:Touch|}()
            {
                return this;
            }
        }
        """,
        """
        using System.IO;
        using Patina;

        public class Files
        {
            public void Close([Owns] Stream s) => s.Dispose();

            [return: Owned]
            public Stream Next(string path)
            {
                var stream = File.OpenRead(path);
                return stream;
            }

            [return: This]
            public Files Touch()
            {
                return this;
            }
        }
        """,
        EquivalenceKeys.AddInferredOwnership);
}
