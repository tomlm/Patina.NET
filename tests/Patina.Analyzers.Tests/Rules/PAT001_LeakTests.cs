using System.Threading.Tasks;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

public class PAT001_LeakTests
{
    // ----------------------------------------------------------------------------------- straight line

    [Fact]
    public Task StraightLine_Leak_Reports() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            var {|PAT001:s|} = File.OpenRead(p);
            s.ReadByte();
        }
        """));

    [Fact]
    public Task StraightLine_Dispose_Is_Clean() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            var s = File.OpenRead(p);
            s.ReadByte();
            s.Dispose();
        }
        """));

    [Fact]
    public Task Close_Releases() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            var s = File.OpenRead(p);
            s.Close();
        }
        """));

    [Fact]
    public Task UsingDeclaration_Is_Clean() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            using var s = File.OpenRead(p);
            s.ReadByte();
        }
        """));

    [Fact]
    public Task UsingStatement_And_Nested_Using_Are_Clean() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            using (var s = File.OpenRead(p))
            using (var t = File.OpenRead(p))
            {
                s.CopyTo(t);
            }

            var u = File.OpenRead(p);
            using (u)
            {
                u.ReadByte();
            }
        }
        """));

    [Fact]
    public Task Constructor_Of_Tracked_Type_Leaks() => VerifyAnalyzerAsync(Code.Members("""
        void M()
        {
            var {|PAT001:cts|} = new System.Threading.CancellationTokenSource();
            cts.Cancel();
        }
        """));

    [Fact]
    public Task Untracked_Disposables_Are_Ignored() => VerifyAnalyzerAsync(Code.Members("""
        void M()
        {
            var ms = new MemoryStream();
            var http = new HttpClient();
            var sr = new StringReader("");
            ms.WriteByte(1);
        }
        """));

    // ----------------------------------------------------------------------------------- branches

    [Fact]
    public Task EarlyReturn_Leaks() => VerifyAnalyzerAsync(Code.Members("""
        void M(string path)
        {
            var {|PAT001:s|} = File.OpenRead(path);
            if (s.Length == 0) return;
            s.Dispose();
        }
        """));

    [Fact]
    public Task IfElse_Both_Release_Is_Clean() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p, bool c)
        {
            var s = File.OpenRead(p);
            if (c)
            {
                s.ReadByte();
                s.Dispose();
            }
            else
            {
                Sink(Own.Give(s));
            }
        }
        """));

    [Fact]
    public Task IfElse_One_Branch_Leaks() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p, bool c)
        {
            var {|PAT001:s|} = File.OpenRead(p);
            if (c)
            {
                s.Dispose();
            }
            else
            {
                s.ReadByte();
            }
        }
        """));

    [Fact]
    public Task Switch_Statement_All_Cases_Release() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p, int k)
        {
            var s = File.OpenRead(p);
            switch (k)
            {
                case 0:
                    s.Dispose();
                    break;
                case 1:
                    Sink(Own.Give(s));
                    break;
                default:
                    s.Close();
                    break;
            }
        }
        """));

    [Fact]
    public Task Switch_Statement_Missing_Case_Leaks() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p, int k)
        {
            var {|PAT001:s|} = File.OpenRead(p);
            switch (k)
            {
                case 0:
                    s.Dispose();
                    break;
                case 1:
                    break;
                default:
                    s.Dispose();
                    break;
            }
        }
        """));

    [Fact]
    public Task Switch_Expression_Producing_Owned_Value_Leaks() => VerifyAnalyzerAsync(Code.Members("""
        void M(string a, string b, int k)
        {
            Stream {|PAT001:s|} = k switch
            {
                0 => File.OpenRead(a),
                _ => File.OpenRead(b),
            };
            s.ReadByte();
        }
        """));

    [Fact]
    public Task Switch_Expression_Producing_Owned_Value_Released() => VerifyAnalyzerAsync(Code.Members("""
        void M(string a, string b, int k)
        {
            using Stream s = k switch
            {
                0 => File.OpenRead(a),
                _ => File.OpenRead(b),
            };
            s.ReadByte();
        }
        """));

    [Fact]
    public Task Ternary_Of_Owned_And_Null_Released_With_NullConditional() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p, bool c)
        {
            var s = c ? File.OpenRead(p) : null;
            s?.Dispose();
        }
        """));

    [Fact]
    public Task Goto_Retry_Is_Clean_When_Released() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
        retry:
            var s = File.OpenRead(p);
            if (s.Length == 0)
            {
                s.Dispose();
                goto retry;
            }

            s.Dispose();
        }
        """));

    [Fact]
    public Task Goto_Retry_Without_Release_Leaks_On_Overwrite() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
        retry:
            var {|PAT001:s|} = File.OpenRead(p);
            if (s.Length == 0)
            {
                goto retry;
            }

            s.Dispose();
        }
        """));

    // ----------------------------------------------------------------------------------- loops

    [Fact]
    public Task Loops_Releasing_Each_Iteration_Are_Clean() => VerifyAnalyzerAsync(Code.Members("""
        void M(string[] paths)
        {
            for (var i = 0; i < paths.Length; i++)
            {
                var s = File.OpenRead(paths[i]);
                s.Dispose();
            }

            foreach (var p in paths)
            {
                using var s = File.OpenRead(p);
                if (s.Length == 0) continue;
                s.ReadByte();
            }

            var j = 0;
            while (j < paths.Length)
            {
                var s = File.OpenRead(paths[j++]);
                if (s.Length > 10)
                {
                    s.Dispose();
                    break;
                }

                s.Dispose();
            }

            do
            {
                var s = File.OpenRead(paths[0]);
                Sink(Own.Give(s));
            }
            while (Flag());
        }
        """));

    [Fact]
    public Task Continue_Skipping_Release_Leaks() => VerifyAnalyzerAsync(Code.Members("""
        void M(string[] paths)
        {
            foreach (var p in paths)
            {
                var {|PAT001:s|} = File.OpenRead(p);
                if (s.Length == 0) continue;
                s.Dispose();
            }
        }
        """));

    [Fact]
    public Task Break_Skipping_Release_Leaks() => VerifyAnalyzerAsync(Code.Members("""
        void M(string[] paths)
        {
            for (var i = 0; i < paths.Length; i++)
            {
                var {|PAT001:s|} = File.OpenRead(paths[i]);
                if (s.Length == 0) break;
                s.Dispose();
            }
        }
        """));

    [Fact]
    public Task While_Loop_Reassigning_Live_Value_Leaks() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            Stream? s = null;
            while (Flag())
            {
                {|PAT001:s|} = File.OpenRead(p);
            }

            s?.Dispose();
        }
        """));

    // ----------------------------------------------------------------------------------- transfers

    [Fact]
    public Task Give_Return_And_Escape_Transfer_Ownership() => VerifyAnalyzerAsync(Code.Members("""
        Stream Open(string p)
        {
            var s = File.OpenRead(p);
            return s;
        }

        [Owns] Stream? _field;

        public void Dispose() => _field?.Dispose();

        void Transfers(string p)
        {
            var a = File.OpenRead(p);
            Sink(Own.Give(a));

            var c = File.OpenRead(p);
            Own.Escape(c);

            var d = File.OpenRead(p);
            Own.Forget(d);

            var e = File.OpenRead(p);
            _field = e;

            var f = File.OpenRead(p);
            var list = new List<Stream> { Own.Escape(f) };

            var g = File.OpenRead(p);
            var given = Own.Give(g);
            given.Dispose();
        }
        """));

    [Fact]
    public Task Value_Given_To_A_Local_Must_Be_Released() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            var a = File.OpenRead(p);
            var {|PAT001:b|} = Own.Give(a);
            b.ReadByte();
        }
        """));

    [Fact]
    public Task Wrapper_Taking_Ownership_Is_Given_The_Stream() => VerifyAnalyzerAsync(Code.Members("""
        string M(string p)
        {
            var s = File.OpenRead(p);
            using var reader = new StreamReader(Own.Give(s));
            return reader.ReadToEnd();
        }
        """));

    [Fact]
    public Task LeaveOpen_True_Keeps_Ownership() => VerifyAnalyzerAsync(Code.Members("""
        string M(string p)
        {
            var {|PAT001:s|} = File.OpenRead(p);
            using var reader = new StreamReader(s, Encoding.UTF8, true, 1024, leaveOpen: true);
            return reader.ReadToEnd();
        }

        string N(string p)
        {
            var s = File.OpenRead(p);
            using var reader = new StreamReader(Own.Give(s), Encoding.UTF8, true, 1024, leaveOpen: false);
            return reader.ReadToEnd();
        }

        string NonConstant(string p, bool leave)
        {
            var s = File.OpenRead(p);
            using var reader = new StreamReader(s, Encoding.UTF8, true, 1024, leaveOpen: leave);
            return reader.ReadToEnd();
        }
        """));

    [Fact]
    public Task Overwrite_While_Live_Reports_At_Assignment() => VerifyAnalyzerAsync(Code.Members("""
        void M(string a, string b)
        {
            var s = File.OpenRead(a);
            {|PAT001:s|} = File.OpenRead(b);
            s.Dispose();
        }
        """));

    [Fact]
    public Task Overwrite_With_Null_While_Live_Reports() => VerifyAnalyzerAsync(Code.Members("""
        void M(string a)
        {
            Stream? s = File.OpenRead(a);
            {|PAT001:s|} = null;
        }
        """));

    [Fact]
    public Task Owns_Parameter_Must_Be_Released() => VerifyAnalyzerAsync(Code.Members("""
        void Keep([Owns] Stream {|PAT001:s|}) => s.ReadByte();

        void Release([Owns] Stream s) => s.Dispose();

        void Forward([Owns] Stream s) => Sink(Own.Give(s));
        """));

    [Fact]
    public Task Borrowed_Parameter_Is_Not_Tracked() => VerifyAnalyzerAsync(Code.Members("""
        void M(Stream s) => s.ReadByte();
        """));

    [Fact]
    public Task Out_And_Ref_Parameters_Transfer_To_Caller() => VerifyAnalyzerAsync(Code.Members("""
        bool TryOpen(string p, out Stream? s)
        {
            s = File.OpenRead(p);
            return true;
        }

        void Replace(string p, ref Stream? s)
        {
            s?.Dispose();
            s = File.OpenRead(p);
        }
        """));

    [Fact]
    public Task Passing_A_Live_Variable_As_Out_Overwrites_It() => VerifyAnalyzerAsync(Code.Members("""
        static bool TryMake(string p, out Stream? s)
        {
            s = null;
            return false;
        }

        void M(string p)
        {
            Stream? s = File.OpenRead(p);
            TryMake(p, out {|PAT001:s|});
            s?.Dispose();
        }
        """));

    [Fact]
    public Task Passing_A_Released_Or_Empty_Variable_As_Out_Is_Clean() => VerifyAnalyzerAsync(Code.Members("""
        static bool TryMake(string p, out Stream? s)
        {
            s = null;
            return false;
        }

        void M(string p)
        {
            Stream? s = File.OpenRead(p);
            s.Dispose();
            TryMake(p, out s);

            Stream? t = null;
            TryMake(p, out t);

            TryMake(p, out var u);
        }
        """));

    [Fact]
    public Task Passing_A_Variable_Live_On_One_Path_As_Out_Is_Reported() => VerifyAnalyzerAsync(Code.Members("""
        static bool TryMake(string p, out Stream? s)
        {
            s = null;
            return false;
        }

        void M(string p, bool c)
        {
            Stream? s = null;
            if (c) s = File.OpenRead(p);
            TryMake(p, out {|PAT001:s|});
        }
        """));

    // ----------------------------------------------------------------------------------- null checks

    [Fact]
    public Task NullConditional_Dispose_Of_Maybe_Assigned_Is_Clean() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p, bool c)
        {
            Stream? s = null;
            if (c) s = File.OpenRead(p);
            s?.Dispose();
        }
        """));

    [Fact]
    public Task Null_Check_Then_Dispose_Is_Clean() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p, bool c)
        {
            Stream? s = null;
            if (c) s = File.OpenRead(p);
            if (s != null) s.Dispose();

            Stream? t = c ? File.OpenRead(p) : null;
            if (t is not null) t.Dispose();

            Stream? u = c ? File.OpenRead(p) : null;
            if (u is null) return;
            u.Dispose();
        }
        """));

    // ----------------------------------------------------------------------------------- exceptions

    [Fact]
    public Task TryFinally_Release_Is_Clean() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            var s = File.OpenRead(p);
            try
            {
                s.ReadByte();
            }
            finally
            {
                s.Dispose();
            }

            Stream? t = null;
            try
            {
                t = File.OpenRead(p);
                t.ReadByte();
            }
            finally
            {
                t?.Dispose();
            }
        }
        """));

    [Fact]
    public Task Catch_Returning_Without_Release_Leaks() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            var {|PAT001:s|} = File.OpenRead(p);
            try
            {
                s.ReadByte();
            }
            catch (IOException)
            {
                return;
            }

            s.Dispose();
        }
        """));

    [Fact]
    public Task Catch_Releasing_And_Rethrowing_Is_Clean() => VerifyAnalyzerAsync(Code.Members("""
        Stream M(string p)
        {
            Stream? s = null;
            try
            {
                s = File.OpenRead(p);
                s.ReadByte();
                return s;
            }
            catch
            {
                s?.Dispose();
                throw;
            }
        }

        void Filtered(string p)
        {
            var s = File.OpenRead(p);
            try
            {
                s.ReadByte();
            }
            catch (IOException e) when (e.HResult != 0)
            {
                s.Dispose();
                return;
            }

            s.Dispose();
        }
        """));

    [Fact]
    public Task Throw_Path_Is_Not_A_Leak() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            var s = File.OpenRead(p);
            if (s.Length == 0) throw new InvalidOperationException();
            s.Dispose();
        }
        """));

    // ----------------------------------------------------------------------------------- functions

    [Fact]
    public Task Lambda_Body_Is_Analyzed() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            Action a = () =>
            {
                var {|PAT001:s|} = File.OpenRead(p);
                s.ReadByte();
            };
            Func<int> f = () =>
            {
                using var s = File.OpenRead(p);
                return s.ReadByte();
            };
            a();
            f();
        }
        """));

    [Fact]
    public Task Lambda_Capture_Is_A_Borrow_While_The_Owner_Releases() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            var s = File.OpenRead(p);
            Func<int> read = () => s.ReadByte();
            read();
            s.Dispose();

            using var t = File.OpenRead(p);
            Action log = () => Console.WriteLine(t.Length);
            log();
        }
        """));

    [Fact]
    public Task Local_Function_Captures_Are_Not_Tracked() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            var s = File.OpenRead(p);
            Close();

            void Close() => s.Dispose();
        }
        """));

    [Fact]
    public Task Local_Function_Body_Is_Analyzed() => VerifyAnalyzerAsync(Code.Members("""
        int M(string p)
        {
            return Read();

            int Read()
            {
                var {|PAT001:s|} = File.OpenRead(p);
                return s.ReadByte();
            }
        }
        """));

    [Fact]
    public Task Iterator_Yield_Return_Gives() => VerifyAnalyzerAsync(Code.Members("""
        IEnumerable<Stream> M(string[] paths)
        {
            foreach (var p in paths)
            {
                var s = File.OpenRead(p);
                yield return s;
            }
        }

        IEnumerable<int> N(string p)
        {
            using var s = File.OpenRead(p);
            yield return s.ReadByte();
        }

        IEnumerable<int> Leaky(string p)
        {
            var {|PAT001:s|} = File.OpenRead(p);
            yield return s.ReadByte();
        }
        """));

    [Fact]
    public Task Async_Methods() => VerifyAnalyzerAsync(Code.Members("""
        async Task Clean(string p)
        {
            await using var s = File.OpenRead(p);
            await s.FlushAsync();
        }

        async Task DisposeAsyncReleases(string p)
        {
            var s = File.OpenRead(p);
            await s.FlushAsync();
            await s.DisposeAsync();
        }

        async Task Leaky(string p)
        {
            var {|PAT001:s|} = File.OpenRead(p);
            await s.FlushAsync();
        }

        async Task<string> Http(HttpClient client, string url)
        {
            var {|PAT001:response|} = await client.GetAsync(url);
            return response.ReasonPhrase ?? "";
        }

        async Task<string> HttpClean(HttpClient client, string url)
        {
            using var response = await client.GetAsync(url).ConfigureAwait(false);
            return response.ReasonPhrase ?? "";
        }
        """));

    // ----------------------------------------------------------------------------------- patterns

    [Fact]
    public Task Pattern_Matching() => VerifyAnalyzerAsync(Code.Members("""
        void TypeTest(string p)
        {
            var s = File.OpenRead(p);
            if (s is FileStream { CanRead: true })
            {
                s.ReadByte();
            }

            s.Dispose();
        }

        void DeclarationAliases(string p)
        {
            Stream s = File.OpenRead(p);
            if (s is IAsyncDisposable ad)
            {
                ad.DisposeAsync();
            }
        }
        """));

    // ----------------------------------------------------------------------------------- tracked types

    [Fact]
    public Task Generic_And_Interface_Tracked_Types() => VerifyAnalyzerAsync(Code.Members("""
        [Owned] sealed class Box<T> : IDisposable { public T? Value; public void Dispose() { } }
        [Owned] interface IResource : IDisposable { void Use(); }
        sealed class Resource : IResource { public void Use() { } public void Dispose() { } }
        static class Resources { public static IResource Create() => new Resource(); }

        void M()
        {
            var {|PAT001:box|} = new Box<int>();
            box.Value = 1;

            var {|PAT001:r|} = Resources.Create();
            r.Use();

            using var ok = new Box<string>();
            IResource fine = new Resource();
            fine.Dispose();
        }

        void Generic<T>(Func<T> factory) where T : IResource
        {
            var t = factory();
            t.Use();
        }
        """));

    [Fact]
    public Task Pool_Rental_Must_Be_Returned() => VerifyAnalyzerAsync(Code.Members("""
        void Leaky()
        {
            var {|PAT001:buf|} = ArrayPool<byte>.Shared.Rent(16);
            buf[0] = 1;
        }

        void Clean()
        {
            var buf = ArrayPool<byte>.Shared.Rent(16);
            try
            {
                buf[0] = 1;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }

        void MemoryOwner()
        {
            using var owner = MemoryPool<byte>.Shared.Rent(16);
            owner.Memory.Span[0] = 1;
        }
        """));

    [Fact]
    public Task Native_Memory_Must_Be_Freed() => VerifyAnalyzerAsync(Code.Members("""
        unsafe void Leaky()
        {
            byte* {|PAT001:p|} = (byte*)NativeMemory.Alloc(16);
            p[0] = 1;
        }

        unsafe void Clean()
        {
            byte* p = (byte*)NativeMemory.Alloc(16);
            try
            {
                p[0] = 1;
            }
            finally
            {
                NativeMemory.Free(p);
            }

            IntPtr h = Marshal.AllocHGlobal(16);
            Marshal.FreeHGlobal(h);
        }
        """));

    // ----------------------------------------------------------------------------------- configuration

    private const string PlainDisposable = """
        class Plain : System.IDisposable { public void Dispose() { } }
        class D
        {
            void M()
            {
                var [|p|] = new Plain();
                var activity = new System.Diagnostics.Activity("library type");
            }
        }
        """;

    [Fact]
    public Task Disposables_Declared_In_Source_Are_Tracked_By_Default()
        => VerifyAnalyzerAsync(PlainDisposable.Replace("[|p|]", "{|PAT001:p|}"));

    [Fact]
    public Task TrackSourceDisposables_False_Restores_Strict_Opt_In()
        => VerifyAnalyzerAsync(
            PlainDisposable.Replace("[|p|]", "p"),
            test => test.TestState.AnalyzerConfigFiles.Add(("/.editorconfig", """
                root = true

                [*.cs]
                patina.track_source_disposables = false
                """)));

    [Fact]
    public Task Manifest_Opt_Out_Wins_Over_Source_Tracking()
        => VerifyAnalyzerAsync(
            PlainDisposable.Replace("[|p|]", "p"),
            test => test.TestState.AdditionalFiles.Add(("opt-out.patina.txt", "T:Plain tracked=false")));

    [Fact]
    public Task TrackAllDisposables_Tracks_Plain_Disposables()
        => VerifyAnalyzerAsync(
            PlainDisposable.Replace("[|p|]", "{|PAT001:p|}").Replace("var activity", "var {|PAT001:activity|}"),
            test => test.TestState.AnalyzerConfigFiles.Add(("/.editorconfig", """
                root = true

                [*.cs]
                patina.track_all_disposables = true
                """)));

    [Fact]
    public Task User_Manifest_Teaches_New_Apis()
        => VerifyAnalyzerAsync(
            """
            namespace My
            {
                static class Native
                {
                    public static System.IntPtr Open() => default;
                    public static void Close(System.IntPtr handle) { }
                }

                class D
                {
                    void Leaky() { var {|PAT001:h|} = Native.Open(); }
                    void Clean() { var h = Native.Open(); Native.Close(h); }
                }
            }
            """,
            test => test.TestState.AdditionalFiles.Add(("my.patina.txt", """
                M:My.Native.Open returns=owned
                M:My.Native.Close(System.IntPtr) arg0=releases
                """)));
}

public class PinningAndNativeTests
{
    [Fact]
    public Task GCHandle_Must_Be_Freed() => VerifyAnalyzerAsync(Code.Members("""
        void Leak(object target)
        {
            var {|PAT001:handle|} = GCHandle.Alloc(target, GCHandleType.Pinned);
            Console.WriteLine(handle.AddrOfPinnedObject());
        }

        void Clean(object target)
        {
            var handle = GCHandle.Alloc(target, GCHandleType.Pinned);
            try
            {
                Console.WriteLine(handle.AddrOfPinnedObject());
            }
            finally
            {
                handle.Free();
            }
        }

        void DoubleFree(object target)
        {
            var handle = GCHandle.Alloc(target);
            handle.Free();
            {|PAT004:handle|}.Free();
        }
        """));

    [Fact]
    public Task Memory_Pin_Must_Be_Disposed() => VerifyAnalyzerAsync(Code.Members("""
        unsafe void Leak(Memory<byte> memory)
        {
            var {|PAT001:pin|} = memory.Pin();
            Console.WriteLine((nint)pin.Pointer);
        }

        unsafe void Clean(Memory<byte> memory)
        {
            using var pin = memory.Pin();
            Console.WriteLine((nint)pin.Pointer);
        }
        """));

    [Fact]
    public Task BSTR_Must_Be_Freed() => VerifyAnalyzerAsync(Code.Members("""
        void Leak(string text)
        {
            var {|PAT001:bstr|} = Marshal.StringToBSTR(text);
            Console.WriteLine(bstr);
        }

        void Clean(string text)
        {
            var bstr = Marshal.StringToBSTR(text);
            Marshal.FreeBSTR(bstr);
        }
        """));
}

public class HandleTests
{
    [Fact]
    public Task Safe_Handles_From_Factories_And_PInvoke_Are_Tracked() => VerifyAnalyzerAsync(Code.Members("""
        [DllImport("kernel32", SetLastError = true)]
        static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);

        void Factory(string path)
        {
            var {|PAT001:handle|} = File.OpenHandle(path);
            Console.WriteLine(handle.IsInvalid);
        }

        void PInvoke(string path)
        {
            var {|PAT001:handle|} = CreateFileW(path, 0, 0, IntPtr.Zero, 3, 0, IntPtr.Zero);
            Console.WriteLine(handle.IsInvalid);
        }

        void UseAfterClose(string path)
        {
            var handle = File.OpenHandle(path);
            handle.Close();
            Console.WriteLine({|PAT002:handle|}.IsInvalid);
        }
        """));

    [Fact]
    public Task Custom_Safe_Handles_And_Raw_Handle_Wrappers_Are_Tracked() => VerifyAnalyzerAsync(Code.Members("""
        sealed class DeviceHandle : SafeHandle
        {
            public DeviceHandle() : base(IntPtr.Zero, ownsHandle: true) { }
            public override bool IsInvalid => handle == IntPtr.Zero;
            protected override bool ReleaseHandle() => true;
        }

        sealed class SmartHandle : IDisposable
        {
            private IntPtr _handle;
            public SmartHandle(IntPtr handle) => _handle = handle;
            public void Dispose() => _handle = IntPtr.Zero;
        }

        void Leaks()
        {
            var {|PAT001:device|} = new DeviceHandle();
            var {|PAT001:smart|} = new SmartHandle(IntPtr.Zero);
        }

        void Clean()
        {
            using var device = new DeviceHandle();
            using var smart = new SmartHandle(IntPtr.Zero);
        }
        """));

    [Fact]
    public Task Raw_IntPtr_Handles_Need_A_Declaration() => VerifyAnalyzerAsync(Code.Members("""
        static IntPtr OpenRaw() => IntPtr.Zero;
        [return: Owned] static IntPtr OpenDeclared() => IntPtr.Zero;
        [Releases(nameof(handle))] static void CloseRaw(IntPtr handle) { }

        void Untracked()
        {
            var raw = OpenRaw();        // just a number to Patina
        }

        void Declared()
        {
            var {|PAT001:raw|} = OpenDeclared();
        }

        void DeclaredAndClosed()
        {
            var raw = OpenDeclared();
            CloseRaw(raw);
            CloseRaw({|PAT004:raw|});
        }
        """));

    [Fact]
    public Task Collection_Expressions_Of_Owned_Types_Are_Owned() => VerifyAnalyzerAsync(Code.Members("""
        static void Leaks()
        {
            Bag {|PAT001:bag|} = [1, 2];
            bag.Count();
        }

        static void Released()
        {
            using Bag bag = [1, 2];
            bag.Count();
        }

        static int NotTracked()
        {
            List<int> plain = [1, 2];
            return plain.Count;
        }

        static int Count(Bag bag) => bag.Count();
        static int Discarded() => Count({|PAT008:[1, 2]|});

        static Bag s_bag = {|PAT005:[1]|};
        }

        [Owned, System.Runtime.CompilerServices.CollectionBuilder(typeof(BagBuilder), nameof(BagBuilder.Create))]
        sealed class Bag : IDisposable, IEnumerable<int>
        {
            public int Count() => 0;
            public void Dispose() { }
            public IEnumerator<int> GetEnumerator() => null!;
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => null!;
        }

        static class BagBuilder
        {
            [return: Owned]
            public static Bag Create(ReadOnlySpan<int> items) => new Bag();
        """));
}
