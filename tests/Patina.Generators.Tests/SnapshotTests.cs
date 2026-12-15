using System.Threading.Tasks;
using static VerifyXunit.Verifier;

namespace Patina.Generators.Tests;

/// <summary>Snapshots of the generated source. Every case must also compile with no warnings.</summary>
public class SnapshotTests
{
    private const string Usings = """
        using System;
        using System.Buffers;
        using System.IO;
        using System.Threading.Tasks;
        using Microsoft.Win32.SafeHandles;
        using Patina;

        """;

    [Fact]
    public Task Sealed() => Verify(GeneratorHarness.GenerateAndCompile(Usings + """
        namespace Pty;

        [Owned]
        public sealed partial class PtySession : IDisposable
        {
            [Owns] readonly SafeFileHandle _handle;
            [Owns] readonly Stream _stream;
            readonly TextWriter _log; // not [Owns]: never disposed

            public PtySession([Owns] SafeFileHandle handle, [Owns] Stream stream, TextWriter log)
            {
                _handle = handle;
                _stream = stream;
                _log = log;
            }

            public partial void Dispose();
        }
        """));

    [Fact]
    public Task OnDisposing_Hook() => Verify(GeneratorHarness.GenerateAndCompile(Usings + """
        public sealed partial class Hooked : IDisposable
        {
            [Owns] readonly Stream _stream = Stream.Null;
            public partial void Dispose();
            partial void OnDisposing();
            partial void OnDisposing() => Console.WriteLine("disposing");
        }
        """));

    [Fact]
    public Task Unsealed() => Verify(GeneratorHarness.GenerateAndCompile(Usings + """
        public partial class Connection : IDisposable
        {
            [Owns] readonly Stream _stream = Stream.Null;
            [Owns] readonly SafeFileHandle? _handle = null;
            public partial void Dispose();
        }
        """));

    [Fact]
    public Task Derived_From_Disposable() => Verify(GeneratorHarness.GenerateAndCompile(Usings + """
        public partial class Base : IDisposable
        {
            [Owns] readonly Stream _baseStream = Stream.Null;
            public partial void Dispose();
        }

        [Owned]
        public sealed partial class Derived : Base
        {
            [Owns] readonly Stream _derivedStream = Stream.Null;
        }
        """));

    [Fact]
    public Task Structs() => Verify(GeneratorHarness.GenerateAndCompile(Usings + """
        public partial struct Lease : IDisposable
        {
            [Owns] Stream? _stream;
            public Lease([Owns] Stream stream) { _stream = stream; }
            public partial void Dispose();
        }

        public readonly partial struct Frozen : IDisposable
        {
            [Owns] readonly Stream _stream;
            public Frozen([Owns] Stream stream) { _stream = stream; }
            public partial void Dispose();
        }
        """));

    [Fact]
    public Task Owned_Struct() => Verify(GeneratorHarness.GenerateAndCompile(Usings + """
        [Owned]
        public partial struct Frame : IDisposable, IAsyncDisposable
        {
            [Owns] Stream? _body;
            [Owns] readonly Stream? _header;
            public Frame([Owns] Stream body, [Owns] Stream header) { _body = body; _header = header; }
        }

        [Owned]
        public partial struct Custom : IDisposable, IAsyncDisposable
        {
            [Owns] Stream? _body;
            public Custom([Owns] Stream body) { _body = body; }

            [return: Moved]
            public Custom Move() => Own.Take(ref this);
        }
        """));

    [Fact]
    public Task Async() => Verify(GeneratorHarness.GenerateAndCompile(Usings + """
        public sealed partial class Both : IDisposable, IAsyncDisposable
        {
            [Owns] readonly Stream _stream = Stream.Null;
            [Owns] readonly SafeFileHandle? _handle = null;
            public partial void Dispose();
            public partial ValueTask DisposeAsync();
        }

        [Owned]
        public partial class Unsealed : IDisposable, IAsyncDisposable
        {
            [Owns] readonly Stream _stream = Stream.Null;
        }
        """));

    [Fact]
    public Task Owned_Collections() => Verify(GeneratorHarness.GenerateAndCompile(Usings + """
        using System.Collections.Generic;

        public sealed partial class Registry : IDisposable, IAsyncDisposable
        {
            [Owns] readonly List<Stream> _streams = new();
            [Owns] readonly Dictionary<string, Stream> _byName = new();
            [Owns] readonly Stream?[] _slots = new Stream?[4];
            public partial void Dispose();
            public partial ValueTask DisposeAsync();
        }
        """));

    [Fact]
    public Task Pool_Rental() => Verify(GeneratorHarness.GenerateAndCompile(Usings + """
        public sealed partial class Buffers : IDisposable
        {
            readonly ArrayPool<char> _pool = ArrayPool<char>.Create();
            [Owns] readonly byte[] _bytes = ArrayPool<byte>.Shared.Rent(16);
            [Owns(Pool = nameof(_pool))] readonly char[] _chars;
            public Buffers() { _chars = _pool.Rent(16); }
            public partial void Dispose();
        }
        """));

    [Fact]
    public Task Native_Memory() => Verify(GeneratorHarness.GenerateAndCompile(Usings + """
        public sealed unsafe partial class Native : IDisposable
        {
            [Owns] readonly void* _block = System.Runtime.InteropServices.NativeMemory.Alloc(16);
            [Owns] readonly nint _handle = (nint)System.Runtime.InteropServices.NativeMemory.Alloc(16);
            [Owns] readonly Stream _stream = Stream.Null;
            public partial void Dispose();
        }

        public unsafe partial class NativeBase : IDisposable
        {
            [Owns] readonly void* _block = System.Runtime.InteropServices.NativeMemory.Alloc(16);
            public partial void Dispose();
        }
        """));

    [Fact]
    public Task Custom_Release() => Verify(GeneratorHarness.GenerateAndCompile(Usings + """
        public sealed class Channel { public void Close() { } }

        public sealed partial class Custom : IDisposable
        {
            [Owns(Release = nameof(Channel.Close))] readonly Channel _channel = new();
            [Owns(Release = nameof(FreeHandle))] readonly int _handle = 42;
            static void FreeHandle(int handle) { }
            public partial void Dispose();
        }
        """));

    [Fact]
    public Task Generic_And_Nested() => Verify(GeneratorHarness.GenerateAndCompile(Usings + """
        namespace Outer.Space;

        public partial class Container
        {
            public sealed partial class Holder<T> : IDisposable where T : IDisposable
            {
                [Owns] readonly T _value;
                public Holder([Owns] T value) { _value = value; }
                public partial void Dispose();
            }
        }
        """));
}
