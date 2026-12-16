using System.Threading.Tasks;
using Patina.CodeFixes.Infrastructure;

namespace Patina.CodeFixes.Tests;

/// <summary>PAT009, PAT011, PAT013, PAT014, PAT017, PAT018, PAT031, PAT032.</summary>
public class ContractFixTests
{
    [Fact]
    public Task Using_Given_Away_Becomes_A_Finally() => VerifyFix<UsingGiveFixer>.RunAsync(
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
                    return Own.Give(stream);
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
    public Task Struct_Handed_Out_Of_A_Using_Is_Wrapped_In_Give() => VerifyFix<UsingGiveFixer>.RunAsync(
        """
        using System;
        using Patina;

        class C
        {
            void Pump(bool urgent)
            {
                using var lease = new Lease();
                if (urgent)
                {
                    Keeper.Keep({|PAT009:lease|});
                }
            }
        }

        [Owned]
        struct Lease : IDisposable
        {
            private object? _value;

            public void Dispose() => _value = null;
        }

        static class Keeper
        {
            public static void Keep([Owns] Lease lease) => lease.Dispose();
        }
        """,
        """
        using System;
        using Patina;

        class C
        {
            void Pump(bool urgent)
            {
                using var lease = new Lease();
                if (urgent)
                {
                    Keeper.Keep(Own.Give(lease));
                }
            }
        }

        [Owned]
        struct Lease : IDisposable
        {
            private object? _value;

            public void Dispose() => _value = null;
        }

        static class Keeper
        {
            public static void Keep([Owns] Lease lease) => lease.Dispose();
        }
        """,
        EquivalenceKeys.InsertGive);

    [Fact]
    public Task Struct_Returned_From_A_Using_Is_Wrapped_In_Give() => VerifyFix<UsingGiveFixer>.RunAsync(
        """
        using System;
        using Patina;

        class C
        {
            Lease Open()
            {
                using var lease = new Lease();
                return {|PAT009:lease|};
            }
        }

        [Owned]
        struct Lease : IDisposable
        {
            private object? _value;

            public void Dispose() => _value = null;
        }

        static class Keeper
        {
            public static void Keep([Owns] Lease lease) => lease.Dispose();
        }
        """,
        """
        using System;
        using Patina;

        class C
        {
            Lease Open()
            {
                using var lease = new Lease();
                return Own.Give(lease);
            }
        }

        [Owned]
        struct Lease : IDisposable
        {
            private object? _value;

            public void Dispose() => _value = null;
        }

        static class Keeper
        {
            public static void Keep([Owns] Lease lease) => lease.Dispose();
        }
        """,
        EquivalenceKeys.InsertGive);

    [Fact]
    public Task Class_Returned_From_A_Using_Is_Wrapped_In_Give() => VerifyFix<UsingGiveFixer>.RunAsync(
        """
        using System.IO;

        class C
        {
            Stream Open(string path)
            {
                using var stream = File.OpenRead(path);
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
            Stream Open(string path)
            {
                using var stream = File.OpenRead(path);
                stream.ReadByte();
                return Own.Give(stream);
            }
        }
        """,
        EquivalenceKeys.InsertGive);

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
            public virtual int M(Stream borrowed)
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
            public virtual int M([Owns] Stream borrowed)
            {
                using var s = Own.Give(borrowed);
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

            public partial void Dispose();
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

            public partial void Dispose();
            public partial ValueTask DisposeAsync();
        }
        """,
        EquivalenceKeys.DeclareDisposeAsync);

    [Fact]
    public Task Declares_IAsyncDisposable_Next_To_A_Declared_IDisposable() => VerifyFix<GenerationFixer>.RunAsync(
        """
        using System;
        using System.IO;
        using Patina;

        public sealed partial class Session : IDisposable
        {
            [Owns] private readonly Stream {|PAT013:_stream|} = Stream.Null;
        }
        """,
        """
        using System;
        using System.IO;
        using Patina;

        public sealed partial class Session : IDisposable, IAsyncDisposable
        {
            [Owns] private readonly Stream _stream = Stream.Null;
        }
        """,
        EquivalenceKeys.DeclareDisposeAsync);

    [Fact]
    public Task Declares_DisposeAsync_Once_For_Several_Async_Fields() => VerifyFix<GenerationFixer>.RunAsync(
        """
        using System;
        using System.IO;
        using Patina;

        public sealed partial class Session : IDisposable
        {
            [Owns] private readonly Stream {|PAT013:_a|} = Stream.Null;
            [Owns] private readonly Stream {|PAT013:_b|} = Stream.Null;

            public partial void Dispose();
        }
        """,
        """
        using System;
        using System.IO;
        using System.Threading.Tasks;
        using Patina;

        public sealed partial class Session : IDisposable
        {
            [Owns] private readonly Stream _a = Stream.Null;
            [Owns] private readonly Stream _b = Stream.Null;

            public partial void Dispose();
            public partial ValueTask DisposeAsync();
        }
        """,
        EquivalenceKeys.DeclareDisposeAsync);

    [Fact]
    public Task Declares_IAsyncDisposable_Once_For_Several_Async_Fields() => VerifyFix<GenerationFixer>.RunAsync(
        """
        using System;
        using System.IO;
        using Patina;

        public sealed partial class Session : IDisposable
        {
            [Owns] private readonly Stream {|PAT013:_a|} = Stream.Null;
            [Owns] private readonly Stream {|PAT013:_b|} = Stream.Null;
        }
        """,
        """
        using System;
        using System.IO;
        using Patina;

        public sealed partial class Session : IDisposable, IAsyncDisposable
        {
            [Owns] private readonly Stream _a = Stream.Null;
            [Owns] private readonly Stream _b = Stream.Null;
        }
        """,
        EquivalenceKeys.DeclareDisposeAsync);

    [Fact]
    public Task Makes_The_Type_Partial() => VerifyFix<GenerationFixer>.RunAsync(
        """
        using System;
        using System.Threading;
        using Patina;

        public class Outer
        {
            [Owned]
            public class {|PAT014:Session|} : {|CS0535:IDisposable|}
            {
                [Owns] private readonly SemaphoreSlim _gate = new(1);
            }
        }
        """,
        """
        using System;
        using System.Threading;
        using Patina;

        public partial class Outer
        {
            [Owned]
            public partial class Session : IDisposable
            {
                [Owns] private readonly SemaphoreSlim _gate = new(1);
            }
        }
        """,
        EquivalenceKeys.MakePartial);

    [Fact]
    public Task Removes_Consuming_Sharing_A_List_With_Another_Attribute() => VerifyFix<ConsumingAndReturnsReceiverFixer>.RunAsync(
        """
        using System;
        using Patina;

        class Fluent
        {
            [{|PAT031:Consuming|}, Obsolete]
            [return: This]
            public Fluent Step() => this;
        }
        """,
        """
        using System;
        using Patina;

        class Fluent
        {
            [Obsolete]
            [return: This]
            public Fluent Step() => this;
        }
        """,
        EquivalenceKeys.RemoveConsuming);

    [Fact]
    public Task Removes_A_Consuming_List_Of_Its_Own() => VerifyFix<ConsumingAndReturnsReceiverFixer>.RunAsync(
        """
        using Patina;

        class Fluent
        {
            /// <summary>One step.</summary>
            [{|PAT031:Consuming|}]
            [return: This]
            public Fluent Step() => this;

            [return: This]
            [{|PAT031:Consuming|}]
            public Fluent Other() => this;
        }
        """,
        """
        using Patina;

        class Fluent
        {
            /// <summary>One step.</summary>
            [return: This]
            public Fluent Step() => this;

            [return: This]
            public Fluent Other() => this;
        }
        """,
        EquivalenceKeys.RemoveConsuming);

    [Fact]
    public Task Arena_Object_Passed_To_A_Parameter_That_May_Keep_It_Marks_It_Borrowed() => VerifyFix<RegionFixer>.RunAsync(
        """
        using System;
        using Patina;

        class C
        {
            public virtual int Count(Node node) => 1;

            public virtual void Run(Action action) => action();

            void M(Arena arena)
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
        sealed partial class Node
        {
        }
        """,
        """
        using System;
        using Patina;

        class C
        {
            public virtual int Count([Borrowed] Node node) => 1;

            public virtual void Run([Borrowed] Action action) => action();

            void M(Arena arena)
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
        sealed partial class Node
        {
        }
        """,
        EquivalenceKeys.MarkBorrowed);

    [Fact]
    public Task Redundant_Recyclable_Is_Removed_From_A_Shared_List() => VerifyFix<RedundantRecyclableFixer>.RunAsync(
        """
        using Patina;
        using Patina.Runtime;

        [ArenaObject, {|PAT050:Recyclable|}]
        public sealed partial class Node
        {
            public int Key;
        }
        """,
        """
        using Patina;
        using Patina.Runtime;

        [ArenaObject]
        public sealed partial class Node
        {
            public int Key;
        }
        """,
        EquivalenceKeys.RemoveRecyclable);

    [Fact]
    public Task Redundant_Recyclable_On_Its_Own_Line_Is_Removed() => VerifyFix<RedundantRecyclableFixer>.RunAsync(
        """
        using Patina;
        using Patina.Runtime;

        /// <summary>A tree node.</summary>
        [ArenaObject]
        [{|PAT050:Recyclable|}]
        public sealed partial class Node
        {
            public int Key;
        }
        """,
        """
        using Patina;
        using Patina.Runtime;

        /// <summary>A tree node.</summary>
        [ArenaObject]
        public sealed partial class Node
        {
            public int Key;
        }
        """,
        EquivalenceKeys.RemoveRecyclable);
}
