using System.Threading.Tasks;
using Patina.CodeFixes.Infrastructure;

namespace Patina.CodeFixes.Tests;

/// <summary>PAT009, PAT011, PAT013, PAT014, PAT017, PAT018, PAT031, PAT032.</summary>
public class ContractFixTests
{
    [Fact]
    public Task Using_Moved_Out_Becomes_A_Finally() => VerifyFix<UsingMoveFixer>.RunAsync(
        """
        using System.IO;

        class C
        {
            Stream Open(string path, bool keep)
            {
                using var stream = File.OpenRead(path);
                if (!keep)
                {
                    return Stream.Null;
                }

                stream.ReadByte();
                return {|PAT009:stream|};
            }
        }
        """,
        """
        using System.IO;
        using Patina;

        class C
        {
            Stream Open(string path, bool keep)
            {
                var stream = File.OpenRead(path);
                try
                {
                    if (!keep)
                    {
                        return Stream.Null;
                    }

                    stream.ReadByte();
                    return Own.Take(ref stream);
                }
                finally
                {
                    stream?.Dispose();
                }
            }
        }
        """,
        EquivalenceKeys.UsingToFinally);

    [Fact]
    public Task Rental_Goes_Back_To_Its_Own_Pool() => VerifyFix<WrongPoolFixer>.RunAsync(
        """
        using System.Buffers;

        class C
        {
            private readonly ArrayPool<byte> _pool = ArrayPool<byte>.Create();

            void M()
            {
                var buf = _pool.Rent(16);
                buf[0] = 1;
                ArrayPool<byte>.Shared.Return({|PAT011:buf|});
            }
        }
        """,
        """
        using System.Buffers;

        class C
        {
            private readonly ArrayPool<byte> _pool = ArrayPool<byte>.Create();

            void M()
            {
                var buf = _pool.Rent(16);
                buf[0] = 1;
                _pool.Return(buf);
            }
        }
        """,
        EquivalenceKeys.ReturnToRentalPool);

    [Fact]
    public Task Release_Of_A_Forgotten_Value_Is_Removed() => VerifyFix<ForgottenReleaseFixer>.RunAsync(
        """
        using System.IO;
        using Patina;

        class C
        {
            void M(string path)
            {
                var cache = File.OpenRead(path);
                Own.Forget(cache);
                cache.ReadByte();
                {|PAT017:cache|}.Dispose();
            }
        }
        """,
        """
        using System.IO;
        using Patina;

        class C
        {
            void M(string path)
            {
                var cache = File.OpenRead(path);
                Own.Forget(cache);
                cache.ReadByte();
            }
        }
        """,
        EquivalenceKeys.RemoveForgottenRelease);

    [Fact]
    public Task Release_Of_A_Maybe_Forgotten_Value_Is_Kept() => VerifyFix<ForgottenReleaseFixer>.NotOfferedAsync(
        """
        using System.IO;
        using Patina;

        class C
        {
            void M(string path, bool keep)
            {
                var cache = File.OpenRead(path);
                if (keep) Own.Forget(cache);
                {|PAT017:cache|}.Dispose();
            }
        }
        """,
        EquivalenceKeys.RemoveForgottenRelease);

    [Fact]
    public Task Claiming_An_Owned_Field_Becomes_Take() => VerifyFix<ClaimFixer>.RunAsync(
        """
        using System;
        using System.IO;
        using Patina;

        sealed class Holder : IDisposable
        {
            [Owns] private Stream? _current;

            public Stream? Detach() => Own.Claim({|PAT018:_current|});

            public void Dispose() => _current?.Dispose();
        }
        """,
        """
        using System;
        using System.IO;
        using Patina;

        sealed class Holder : IDisposable
        {
            [Owns] private Stream? _current;

            public Stream? Detach() => Own.Take(ref _current);

            public void Dispose() => _current?.Dispose();
        }
        """,
        EquivalenceKeys.TakeField);

    [Fact]
    public Task Claiming_A_Borrowed_Parameter_Marks_It_Owns() => VerifyFix<ClaimFixer>.RunAsync(
        """
        using System.IO;
        using Patina;

        class C
        {
            static int M(Stream borrowed)
            {
                using var s = Own.Claim({|PAT018:borrowed|});
                return s.ReadByte();
            }
        }
        """,
        """
        using System.IO;
        using Patina;

        class C
        {
            static int M([Owns] Stream borrowed)
            {
                using var s = Own.Move(borrowed);
                return s.ReadByte();
            }
        }
        """,
        EquivalenceKeys.OwnsParameterInsteadOfClaim);

    [Fact]
    public Task Declares_DisposeAsync_For_Async_Fields() => VerifyFix<GenerationFixer>.RunAsync(
        """
        using System;
        using System.IO;
        using Patina;

        public sealed partial class Session : IDisposable
        {
            [Owns] private readonly Stream {|PAT013:_stream|} = Stream.Null;

            public partial void {|CS8795:Dispose|}();
        }
        """,
        """
        using System;
        using System.IO;
        using System.Threading.Tasks;
        using Patina;

        public sealed partial class Session : IDisposable
        {
            [Owns] private readonly Stream _stream = Stream.Null;

            public partial void {|CS8795:Dispose|}();
            public partial ValueTask {|CS8795:DisposeAsync|}();
        }
        """,
        EquivalenceKeys.DeclareDisposeAsync);

    [Fact]
    public Task Makes_The_Type_Partial() => VerifyFix<GenerationFixer>.RunAsync(
        """
        using System.IO;
        using Patina;

        public class Outer
        {
            [Owned(AutoDispose = true)]
            public class {|PAT014:Session|}
            {
                [Owns] private readonly Stream _stream = Stream.Null;
            }
        }
        """,
        """
        using System.IO;
        using Patina;

        public partial class Outer
        {
            [Owned(AutoDispose = true)]
            public partial class Session
            {
                [Owns] private readonly Stream _stream = Stream.Null;
            }
        }
        """,
        EquivalenceKeys.MakePartial);
    [Fact]
    public Task Removes_ConsumesThis_Sharing_A_List_With_ReturnsThis() => VerifyFix<ConsumesThisAndReturnsThisFixer>.RunAsync(
        """
        using Patina;

        class Fluent
        {
            [{|PAT031:ConsumesThis|}, ReturnsThis]
            public Fluent Step() => this;
        }
        """,
        """
        using Patina;

        class Fluent
        {
            [ReturnsThis]
            public Fluent Step() => this;
        }
        """,
        EquivalenceKeys.RemoveConsumesThis);

    [Fact]
    public Task Removes_A_ConsumesThis_List_Of_Its_Own() => VerifyFix<ConsumesThisAndReturnsThisFixer>.RunAsync(
        """
        using Patina;

        class Fluent
        {
            /// <summary>One step.</summary>
            [{|PAT031:ConsumesThis|}]
            [ReturnsThis]
            public Fluent Step() => this;

            [ReturnsThis]
            [{|PAT031:ConsumesThis|}]
            public Fluent Other() => this;
        }
        """,
        """
        using Patina;

        class Fluent
        {
            /// <summary>One step.</summary>
            [ReturnsThis]
            public Fluent Step() => this;

            [ReturnsThis]
            public Fluent Other() => this;
        }
        """,
        EquivalenceKeys.RemoveConsumesThis);

    [Fact]
    public Task Arena_Object_Passed_To_A_Parameter_That_May_Keep_It_Marks_It_Borrowed() => VerifyFix<RegionFixer>.RunAsync(
        """
        using System;
        using Patina;

        class C
        {
            static int Count(Node node) => 1;

            static void Run(Action action) => action();

            static void M(Arena arena)
            {
                var node = arena.NewObject<Node>();
                Count({|PAT032:node|});
                Run(() => Count({|PAT032:node|}));
            }
        }

        [Owned]
        sealed class Arena : IDisposable
        {
            [return: RegionOf]
            public T NewObject<T>() where T : class, new() => new T();

            public void Dispose() { }
        }

        [ArenaObject]
        sealed class Node
        {
        }
        """,
        """
        using System;
        using Patina;

        class C
        {
            static int Count([Borrowed] Node node) => 1;

            static void Run([Borrowed] Action action) => action();

            static void M(Arena arena)
            {
                var node = arena.NewObject<Node>();
                Count(node);
                Run(() => Count(node));
            }
        }

        [Owned]
        sealed class Arena : IDisposable
        {
            [return: RegionOf]
            public T NewObject<T>() where T : class, new() => new T();

            public void Dispose() { }
        }

        [ArenaObject]
        sealed class Node
        {
        }
        """,
        EquivalenceKeys.MarkBorrowed);
}
