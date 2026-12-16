using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Patina.CodeFixes.Infrastructure;

namespace Patina.CodeFixes.Tests;

/// <summary>Fixes on code the common cases don't cover: directives, file headers, nested names, ref structs (#23).</summary>
public class FixEdgeCaseTests
{
    // ---------------------------------------------------------------------------------------------
    // Removing a release keeps the preprocessor directives around it
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task Removing_A_Second_Release_Keeps_The_Directive_Before_It() => VerifyFix<DoubleReleaseFixer>.RunAsync(
        """
        using System;
        using System.Buffers;

        class C
        {
            void M()
            {
                var arr = ArrayPool<int>.Shared.Rent(16);
                ArrayPool<int>.Shared.Return(arr);
        #if !NEVER
                ArrayPool<int>.Shared.Return({|PAT004:arr|});
                Console.WriteLine();
        #endif
            }
        }
        """,
        """
        using System;
        using System.Buffers;

        class C
        {
            void M()
            {
                var arr = ArrayPool<int>.Shared.Rent(16);
                ArrayPool<int>.Shared.Return(arr);
        #if !NEVER
                Console.WriteLine();
        #endif
            }
        }
        """,
        EquivalenceKeys.RemoveRelease);

    [Fact]
    public Task Removing_A_Second_Release_Keeps_Inactive_Code_Before_It() => VerifyFix<DoubleReleaseFixer>.RunAsync(
        """
        using System;
        using System.Buffers;

        class C
        {
            void M()
            {
                var arr = ArrayPool<int>.Shared.Rent(16);
                ArrayPool<int>.Shared.Return(arr);
        #if NEVER
                Console.WriteLine("never");
        #endif
                ArrayPool<int>.Shared.Return({|PAT004:arr|});
            }
        }
        """,
        """
        using System;
        using System.Buffers;

        class C
        {
            void M()
            {
                var arr = ArrayPool<int>.Shared.Rent(16);
                ArrayPool<int>.Shared.Return(arr);
        #if NEVER
                Console.WriteLine("never");
        #endif
            }
        }
        """,
        EquivalenceKeys.RemoveRelease);

    [Fact]
    public Task Removing_A_Second_Release_Is_Not_Offered_When_It_Is_Inside_Another_Call() => VerifyFix<DoubleReleaseFixer>.NotOfferedAsync(
        """
        using System.Buffers;
        using Patina;

        class C
        {
            static int Both(int a, int b) => a + b;

            [Releases(nameof(array))]
            static int Give(int[] array) { ArrayPool<int>.Shared.Return(array); return 0; }

            void M()
            {
                var arr = ArrayPool<int>.Shared.Rent(16);
                var other = ArrayPool<int>.Shared.Rent(16);
                ArrayPool<int>.Shared.Return(arr);
                Both(Give({|PAT004:arr|}), Give(other));
            }
        }
        """,
        EquivalenceKeys.RemoveRelease);

    // ---------------------------------------------------------------------------------------------
    // A using added to a file with none goes below the file header
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task A_Using_Added_To_A_File_Without_Usings_Goes_Below_The_Header() => VerifyFix<LeakFixer>.RunAsync(
        """
        // Licensed to Example under the MIT license.
        #define TRACE_IO

        namespace N;

        class C
        {
            void M(string p)
            {
                var {|PAT001:s|} = System.IO.File.OpenRead(p);
                s.ReadByte();
            }
        }
        """,
        """
        // Licensed to Example under the MIT license.
        #define TRACE_IO

        using Patina;

        namespace N;

        class C
        {
            void M(string p)
            {
                var s = System.IO.File.OpenRead(p);
                Own.Forget(s);
                s.ReadByte();
            }
        }
        """,
        EquivalenceKeys.Forget);

    [Fact]
    public Task A_Using_Added_To_A_File_Without_Usings_Stays_Above_A_Doc_Comment() => VerifyFix<LeakFixer>.RunAsync(
        """
        /// <summary>C.</summary>
        class C
        {
            void M(string p)
            {
                var {|PAT001:s|} = System.IO.File.OpenRead(p);
                s.ReadByte();
            }
        }
        """,
        """
        using Patina;

        /// <summary>C.</summary>
        class C
        {
            void M(string p)
            {
                var s = System.IO.File.OpenRead(p);
                Own.Forget(s);
                s.ReadByte();
            }
        }
        """,
        EquivalenceKeys.Forget);

    // ---------------------------------------------------------------------------------------------
    // PAT008: the new variable's name doesn't clash with a local declared later in a nested scope
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task Discard_Fix_Avoids_A_Name_Declared_Later_In_A_Nested_Scope() => VerifyFix<DiscardFixer>.RunAsync(
        """
        using System.IO;

        class C
        {
            void M(string path, bool x)
            {
                {|PAT008:File.OpenRead(path)|};
                if (x)
                {
                    using var fileStream = File.OpenRead(path);
                    fileStream.ReadByte();
                }
            }
        }
        """,
        """
        using System.IO;

        class C
        {
            void M(string path, bool x)
            {
                using var fileStream2 = File.OpenRead(path);
                if (x)
                {
                    using var fileStream = File.OpenRead(path);
                    fileStream.ReadByte();
                }
            }
        }
        """,
        EquivalenceKeys.UsingDiscard);

    // ---------------------------------------------------------------------------------------------
    // PAT006 on a ref struct: no ': IDisposable' (CS8343 before C# 13)
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task Implementing_Dispose_On_A_Ref_Struct_Adds_No_Interface() => VerifyFix<DisposeFixer>.RunAsync(
        """
        using System.IO;
        using Patina;

        ref struct Holder
        {
            [Owns] private Stream? {|PAT006:_a|};
        }
        """,
        """
        using System.IO;
        using Patina;

        ref struct Holder
        {
            [Owns] private Stream? _a;

            public void Dispose()
            {
                _a?.Dispose();
            }
        }
        """,
        EquivalenceKeys.ImplementDisposable);

    [Fact]
    public Task Declaring_IDisposable_Is_Not_Offered_On_A_Ref_Struct() => VerifyFix<DisposeFixer>.NotOfferedAsync(
        """
        using System.IO;
        using Patina;

        ref struct Holder
        {
            [Owns] private Stream? {|PAT006:_a|};
        }
        """,
        EquivalenceKeys.DeclareDisposable);

    // ---------------------------------------------------------------------------------------------
    // Smaller formatting fixes
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task Declaring_IDisposable_Goes_After_A_Primary_Constructor() => VerifyFix<DisposeFixer>.RunAsync(
        """
        using System.IO;
        using Patina;

        sealed class Holder(int size)
        {
            [Owns] private Stream? {|PAT006:_a|};

            public int Size => size;
        }
        """,
        """
        using System;
        using System.IO;
        using Patina;

        sealed class Holder(int size) : IDisposable
        {
            [Owns] private Stream? _a;

            public int Size => size;

            public void Dispose()
            {
                _a?.Dispose();
            }
        }
        """,
        EquivalenceKeys.ImplementDisposable);

    [Fact]
    public Task Adding_A_Release_To_An_Expression_Bodied_Dispose_Keeps_Its_Comment() => VerifyFix<DisposeFixer>.RunAsync(
        """
        using System;
        using System.IO;
        using Patina;

        sealed class Short : IDisposable
        {
            [Owns] private Stream? _a;
            [Owns] private Stream? {|PAT006:_b|};

            public void Dispose() => _a?.Dispose(); // the first one
        }
        """,
        """
        using System;
        using System.IO;
        using Patina;

        sealed class Short : IDisposable
        {
            [Owns] private Stream? _a;
            [Owns] private Stream? _b;

            public void Dispose()
            {
                _a?.Dispose();
                _b?.Dispose();
            } // the first one
        }
        """,
        EquivalenceKeys.AddRelease);
}
