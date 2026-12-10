using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Patina.Analyzers.Model;
using Patina.Analyzers.Tests.Infrastructure;

namespace Patina.Analyzers.Tests.Model;

/// <summary>Milestone 2: the model classifies BCL APIs as owned, borrowed, owns-arg, release, or rental.</summary>
public class BclClassificationTests
{
    private static async Task<(OwnershipModel Model, Compilation Compilation)> CreateAsync()
    {
        var compilation = await TestCompilation.CreateAsync();
        return (OwnershipModel.Create(compilation, default, default), compilation);
    }

    private static IMethodSymbol Method(Compilation compilation, string id)
    {
        var symbol = DocumentationCommentId.GetFirstSymbolForDeclarationId(id, compilation);
        Assert.True(symbol is IMethodSymbol, $"Could not resolve {id}");
        return (IMethodSymbol)symbol!;
    }

    private static ITypeSymbol Type(Compilation compilation, string metadataName)
    {
        var type = compilation.GetTypeByMetadataName(metadataName);
        Assert.True(type is not null, $"Could not resolve {metadataName}");
        return type!;
    }

    // ----------------------------------------------------------------------------------- returns

    [Theory]
    [InlineData("M:System.IO.File.OpenRead(System.String)")]
    [InlineData("M:System.IO.File.OpenWrite(System.String)")]
    [InlineData("M:System.IO.File.Open(System.String,System.IO.FileMode)")]
    [InlineData("M:System.IO.File.Create(System.String)")]
    [InlineData("M:System.IO.File.OpenText(System.String)")]
    [InlineData("M:System.IO.File.CreateText(System.String)")]
    [InlineData("M:System.IO.File.AppendText(System.String)")]
    [InlineData("M:System.IO.File.OpenHandle(System.String,System.IO.FileMode,System.IO.FileAccess,System.IO.FileShare,System.IO.FileOptions,System.Int64)")]
    [InlineData("M:System.IO.FileInfo.OpenRead")]
    [InlineData("M:System.Diagnostics.Process.Start(System.String)")]
    [InlineData("M:System.Diagnostics.Process.GetCurrentProcess")]
    [InlineData("M:System.Net.Sockets.Socket.Accept")]
    [InlineData("M:System.Net.Sockets.TcpListener.AcceptTcpClient")]
    [InlineData("M:System.Threading.CancellationTokenSource.CreateLinkedTokenSource(System.Threading.CancellationToken,System.Threading.CancellationToken)")]
    [InlineData("M:System.Buffers.MemoryPool`1.Rent(System.Int32)")]
    [InlineData("M:System.Runtime.InteropServices.NativeMemory.Alloc(System.UIntPtr)")]
    [InlineData("M:System.Runtime.InteropServices.NativeMemory.AllocZeroed(System.UIntPtr)")]
    [InlineData("M:System.Runtime.InteropServices.Marshal.AllocHGlobal(System.Int32)")]
    [InlineData("M:System.Runtime.InteropServices.Marshal.AllocHGlobal(System.IntPtr)")]
    [InlineData("M:System.Runtime.InteropServices.Marshal.AllocCoTaskMem(System.Int32)")]
    [InlineData("M:System.Runtime.InteropServices.Marshal.StringToHGlobalUni(System.String)")]
    public async Task Returns_Owned(string id)
    {
        var (model, compilation) = await CreateAsync();
        var ownership = model.GetMethodOwnership(Method(compilation, id));
        Assert.Equal(ReturnOwnership.Owned, ownership.Returns);
        Assert.False(ownership.ReturnIsAwaited);
    }

    [Theory]
    [InlineData("M:System.Net.Http.HttpClient.GetAsync(System.String)")]
    [InlineData("M:System.Net.Http.HttpClient.SendAsync(System.Net.Http.HttpRequestMessage)")]
    [InlineData("M:System.Net.Http.HttpClient.PostAsync(System.String,System.Net.Http.HttpContent)")]
    [InlineData("M:System.Net.Http.HttpClient.GetStreamAsync(System.String)")]
    [InlineData("M:System.Net.Sockets.Socket.AcceptAsync")]
    [InlineData("M:System.Net.Sockets.TcpListener.AcceptTcpClientAsync")]
    public async Task Returns_Owned_When_Awaited(string id)
    {
        var (model, compilation) = await CreateAsync();
        var ownership = model.GetMethodOwnership(Method(compilation, id));
        Assert.Equal(ReturnOwnership.Owned, ownership.Returns);
        Assert.True(ownership.ReturnIsAwaited);
    }

    [Fact]
    public async Task ArrayPool_Rent_Returns_Rental()
    {
        var (model, compilation) = await CreateAsync();
        Assert.Equal(ReturnOwnership.Rental, model.GetMethodOwnership(Method(compilation, "M:System.Buffers.ArrayPool`1.Rent(System.Int32)")).Returns);
    }

    [Theory]
    [InlineData("M:System.Net.Http.HttpContent.ReadAsStreamAsync")]
    [InlineData("M:System.Net.Http.HttpContent.ReadAsStream")]
    [InlineData("M:System.Net.Sockets.TcpClient.GetStream")]
    [InlineData("M:System.Console.OpenStandardInput")]
    [InlineData("M:System.IO.Stream.Synchronized(System.IO.Stream)")]
    [InlineData("M:System.Diagnostics.Process.get_StandardOutput")]
    [InlineData("M:System.IO.StreamReader.get_BaseStream")]
    [InlineData("M:System.IO.Path.Combine(System.String,System.String)")]
    [InlineData("M:System.IO.MemoryStream.#ctor")]
    [InlineData("M:System.Net.Http.HttpClient.#ctor")]
    [InlineData("M:System.Threading.Tasks.Task.Run(System.Action)")]
    [InlineData("M:System.Net.Sockets.Socket.AcceptAsync(System.Net.Sockets.SocketAsyncEventArgs)")]
    public async Task Returns_Borrowed(string id)
    {
        var (model, compilation) = await CreateAsync();
        Assert.Equal(ReturnOwnership.Borrowed, model.GetMethodOwnership(Method(compilation, id)).Returns);
    }

    [Theory]
    [InlineData("M:System.IO.FileStream.#ctor(System.String,System.IO.FileMode)")]
    [InlineData("M:System.Threading.CancellationTokenSource.#ctor")]
    [InlineData("M:System.Threading.SemaphoreSlim.#ctor(System.Int32)")]
    [InlineData("M:System.Net.Http.HttpRequestMessage.#ctor")]
    [InlineData("M:System.Threading.Timer.#ctor(System.Threading.TimerCallback)")]
    public async Task Constructors_Of_Tracked_Types_Return_Owned(string id)
    {
        var (model, compilation) = await CreateAsync();
        Assert.Equal(ReturnOwnership.Owned, model.GetMethodOwnership(Method(compilation, id)).Returns);
    }

    // ----------------------------------------------------------------------------------- arguments

    [Theory]
    [InlineData("M:System.IO.StreamReader.#ctor(System.IO.Stream)")]
    [InlineData("M:System.IO.StreamWriter.#ctor(System.IO.Stream)")]
    [InlineData("M:System.IO.BinaryReader.#ctor(System.IO.Stream)")]
    [InlineData("M:System.IO.Compression.GZipStream.#ctor(System.IO.Stream,System.IO.Compression.CompressionMode)")]
    [InlineData("M:System.IO.BufferedStream.#ctor(System.IO.Stream)")]
    [InlineData("M:System.Net.Http.StreamContent.#ctor(System.IO.Stream)")]
    [InlineData("M:System.Net.Security.SslStream.#ctor(System.IO.Stream)")]
    public async Task Arg0_Owns(string id)
    {
        var (model, compilation) = await CreateAsync();
        Assert.Equal(ParameterOwnershipKind.Owns, model.GetMethodOwnership(Method(compilation, id)).GetParameter(0).Kind);
    }

    [Theory]
    [InlineData("M:System.IO.StreamReader.#ctor(System.IO.Stream,System.Text.Encoding,System.Boolean,System.Int32,System.Boolean)", "leaveOpen")]
    [InlineData("M:System.IO.Compression.GZipStream.#ctor(System.IO.Stream,System.IO.Compression.CompressionMode,System.Boolean)", "leaveOpen")]
    [InlineData("M:System.Net.Security.SslStream.#ctor(System.IO.Stream,System.Boolean)", "leaveInnerStreamOpen")]
    public async Task Arg0_OwnsUnless(string id, string parameter)
    {
        var (model, compilation) = await CreateAsync();
        var method = Method(compilation, id);
        var ownership = model.GetMethodOwnership(method).GetParameter(0);
        Assert.Equal(ParameterOwnershipKind.OwnsUnless, ownership.Kind);
        Assert.Equal(parameter, ownership.ConditionParameter);
        Assert.Contains(method.Parameters, p => p.Name == parameter);
    }

    [Fact]
    public async Task NetworkStream_OwnsIf_OwnsSocket()
    {
        var (model, compilation) = await CreateAsync();
        var ownership = model.GetMethodOwnership(Method(compilation, "M:System.Net.Sockets.NetworkStream.#ctor(System.Net.Sockets.Socket,System.Boolean)")).GetParameter(0);
        Assert.Equal(ParameterOwnershipKind.OwnsIf, ownership.Kind);
        Assert.Equal("ownsSocket", ownership.ConditionParameter);
    }

    [Theory]
    [InlineData("M:System.IO.Stream.CopyTo(System.IO.Stream)")]
    [InlineData("M:System.IO.Stream.Write(System.Byte[],System.Int32,System.Int32)")]
    [InlineData("M:System.Net.Sockets.NetworkStream.#ctor(System.Net.Sockets.Socket)")]
    public async Task Arg0_Borrows(string id)
    {
        var (model, compilation) = await CreateAsync();
        Assert.Equal(ParameterOwnershipKind.Borrows, model.GetMethodOwnership(Method(compilation, id)).GetParameter(0).Kind);
    }

    // ----------------------------------------------------------------------------------- releases

    [Theory]
    [InlineData("M:System.Runtime.InteropServices.NativeMemory.Free(System.Void*)")]
    [InlineData("M:System.Runtime.InteropServices.NativeMemory.AlignedFree(System.Void*)")]
    [InlineData("M:System.Runtime.InteropServices.Marshal.FreeHGlobal(System.IntPtr)")]
    [InlineData("M:System.Runtime.InteropServices.Marshal.FreeCoTaskMem(System.IntPtr)")]
    [InlineData("M:System.Runtime.InteropServices.NativeMemory.Realloc(System.Void*,System.UIntPtr)")]
    public async Task Arg0_Releases(string id)
    {
        var (model, compilation) = await CreateAsync();
        Assert.Equal(ParameterOwnershipKind.Releases, model.GetMethodOwnership(Method(compilation, id)).GetParameter(0).Kind);
    }

    [Fact]
    public async Task ArrayPool_Return_ReleasesRental()
    {
        var (model, compilation) = await CreateAsync();
        var ownership = model.GetMethodOwnership(Method(compilation, "M:System.Buffers.ArrayPool`1.Return(`0[],System.Boolean)"));
        Assert.Equal(ParameterOwnershipKind.ReleasesRental, ownership.GetParameter(0).Kind);
        Assert.Equal(ParameterOwnershipKind.Borrows, ownership.GetParameter(1).Kind);
    }

    [Fact]
    public async Task ArrayPool_Constructed_Methods_Map_To_Definition()
    {
        var (model, compilation) = await CreateAsync();
        var pool = (INamedTypeSymbol)Type(compilation, "System.Buffers.ArrayPool`1");
        var ofByte = pool.Construct(compilation.GetSpecialType(SpecialType.System_Byte));
        var rent = (IMethodSymbol)ofByte.GetMembers("Rent")[0];
        Assert.Equal(ReturnOwnership.Rental, model.GetMethodOwnership(rent).Returns);
    }

    [Theory]
    [InlineData("M:System.IO.Stream.Dispose")]
    [InlineData("M:System.IO.Stream.DisposeAsync")]
    [InlineData("M:System.IO.Stream.Close")]
    [InlineData("M:System.IO.FileStream.DisposeAsync")]
    [InlineData("M:System.IO.TextReader.Close")]
    [InlineData("M:System.IO.StreamReader.Close")]
    [InlineData("M:System.Net.Sockets.Socket.Close")]
    [InlineData("M:System.Diagnostics.Process.Close")]
    [InlineData("M:System.Threading.CancellationTokenSource.Dispose")]
    [InlineData("M:System.Runtime.InteropServices.SafeHandle.Close")]
    public async Task Releases_Receiver(string id)
    {
        var (model, compilation) = await CreateAsync();
        Assert.True(model.GetMethodOwnership(Method(compilation, id)).ReleasesReceiver);
    }

    [Theory]
    [InlineData("M:System.IO.Stream.Flush")]
    [InlineData("M:System.IO.Stream.Dispose(System.Boolean)")]
    [InlineData("M:System.Data.Common.DbConnection.Close")]
    public async Task Does_Not_Release_Receiver(string id)
    {
        var (model, compilation) = await CreateAsync();
        Assert.False(model.GetMethodOwnership(Method(compilation, id)).ReleasesReceiver);
    }

    // ----------------------------------------------------------------------------------- tracked types

    [Theory]
    [InlineData("System.IO.Stream", true)]
    [InlineData("System.IO.FileStream", true)]
    [InlineData("System.IO.StreamReader", true)]
    [InlineData("System.IO.Pipes.NamedPipeServerStream", true)]
    [InlineData("System.Diagnostics.Process", true)]
    [InlineData("System.Net.Sockets.Socket", true)]
    [InlineData("System.Net.Http.HttpResponseMessage", true)]
    [InlineData("System.Threading.CancellationTokenSource", true)]
    [InlineData("System.Threading.SemaphoreSlim", true)]
    [InlineData("System.Threading.ManualResetEvent", true)]
    [InlineData("Microsoft.Win32.SafeHandles.SafeFileHandle", true)]
    [InlineData("System.Security.Cryptography.SHA256", true)]
    [InlineData("System.Buffers.IMemoryOwner`1", true)]
    [InlineData("System.IO.MemoryStream", false)]
    [InlineData("System.IO.StringReader", false)]
    [InlineData("System.IO.StringWriter", false)]
    [InlineData("System.Net.Http.HttpClient", false)]
    [InlineData("System.Net.Http.StringContent", false)]
    [InlineData("System.Threading.Tasks.Task", false)]
    [InlineData("System.Threading.Tasks.Task`1", false)]
    [InlineData("System.String", false)]
    [InlineData("System.Text.StringBuilder", false)]
    public async Task Tracked_Types(string metadataName, bool expected)
    {
        var (model, compilation) = await CreateAsync();
        Assert.Equal(expected, model.IsTracked(Type(compilation, metadataName)));
    }

    [Fact]
    public async Task TrackAllDisposables_Tracks_Unlisted_Disposables_But_Respects_Opt_Out()
    {
        var (model, compilation) = await CreateAsync();
        var activity = Type(compilation, "System.Diagnostics.Activity");
        Assert.False(model.IsTracked(activity));
        Assert.True(model.IsTracked(activity, DisposableTracking.All));
        Assert.False(model.IsTracked(activity, DisposableTracking.Source), "library types are not source types");
        Assert.False(model.IsTracked(Type(compilation, "System.Net.Http.HttpClient"), DisposableTracking.All));
        Assert.False(model.IsTracked(Type(compilation, "System.Threading.Tasks.Task"), DisposableTracking.All));
    }
}
