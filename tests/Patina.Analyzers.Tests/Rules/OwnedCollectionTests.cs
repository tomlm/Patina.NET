using System.Threading.Tasks;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// [Owns] on a collection of disposables: the object owns the elements. Storing a value there lends it: the object
/// owns it, the local keeps a borrow (usable and returnable, not releasable).
/// </summary>
public class OwnedCollectionTests
{
    private const string Db = """
        sealed class Db : IDisposable
        {
            public void Start() { }
            public void Dispose() { }
        }

        """;

    [Fact]
    public Task Storing_In_An_Owned_Dictionary_Then_Using_And_Returning_The_Value() => VerifyAnalyzerAsync(Code.Members(Db + """
        sealed class Catalog : IDisposable
        {
            [Owns] private readonly Dictionary<string, Db> _databases = new();

            public Db Open(string id)
            {
                var db = new Db();
                _databases[id] = db;
                db.Start();
                return db;
            }

            public void Dispose()
            {
                foreach (var db in _databases.Values)
                {
                    db.Dispose();
                }
            }
        }
        """));

    [Fact]
    public Task Every_Kind_Of_Store_Lends() => VerifyAnalyzerAsync(Code.Members("""
        sealed class Holder : IDisposable
        {
            [Owns] private readonly List<Stream> _list = new();
            [Owns] private readonly Queue<Stream> _queue = new();
            [Owns] private readonly Stack<Stream> _stack = new();
            [Owns] private readonly HashSet<Stream> _set = new();
            [Owns] private readonly Stream[] _slots = new Stream[4];
            [Owns] private static readonly List<Stream> s_all = new();

            public void M(string p)
            {
                var a = File.OpenRead(p);
                _list.Add(a);
                a.ReadByte();

                var b = File.OpenRead(p);
                _list.Insert(0, b);
                var c = File.OpenRead(p);
                _queue.Enqueue(c);
                var d = File.OpenRead(p);
                _stack.Push(d);
                var e = File.OpenRead(p);
                _set.Add(e);
                var f = File.OpenRead(p);
                _slots[0] = f;
                var g = File.OpenRead(p);
                s_all.Add(g);
                g.ReadByte();
            }

            public void Fresh(string p)
            {
                _list.Add(File.OpenRead(p));
                _slots[1] = new FileStream(p, FileMode.Open);
            }

            public void Dispose()
            {
                foreach (var s in _list) s.Dispose();
                foreach (var s in _queue) s.Dispose();
                foreach (var s in _stack.ToArray()) s?.Dispose();
                foreach (var s in _set) s.Dispose();
                foreach (var s in _slots) s?.Dispose();
            }
        }
        """));

    [Fact]
    public Task Releasing_Or_Handing_Off_A_Stored_Value_Reports_PAT023() => VerifyAnalyzerAsync(Code.Members("""
        sealed class Holder : IDisposable
        {
            [Owns] private readonly List<Stream> _items = new();
            [Owns] private readonly Dictionary<int, Stream> _byId = new();

            public void Released(string p)
            {
                var s = File.OpenRead(p);
                _items.Add(s);
                {|PAT023:s|}.Dispose();
            }

            public void HandedOff(string p)
            {
                var s = File.OpenRead(p);
                _items.Add(s);
                Sink({|PAT023:s|});
            }

            public void TwoOwners(string p)
            {
                var s = File.OpenRead(p);
                _items.Add(s);
                _byId[1] = {|PAT023:s|};
            }

            public void MaybeStored(string p, bool keep)
            {
                var s = File.OpenRead(p);
                if (keep) _items.Add(s);
                {|PAT023:s|}.Dispose();
            }

            public void Dispose()
            {
                _items.ForEach(s => s.Dispose());
                foreach (var pair in _byId) pair.Value.Dispose();
            }
        }
        """));

    [Fact]
    public Task Taking_It_Out_Of_The_Owner_First_Is_Fine() => VerifyAnalyzerAsync(Code.Members("""
        sealed class Holder : IDisposable
        {
            [Owns] private readonly List<Stream> _items = new();
            [Owns] private readonly Dictionary<int, Stream> _byId = new();
            [Owns] private Stream? _current;

            public void Removed(string p)
            {
                var s = File.OpenRead(p);
                _items.Add(s);
                _items.Remove(s);
                s.Dispose();
            }

            public void RemovedByKey(string p)
            {
                var s = File.OpenRead(p);
                _byId[1] = s;
                _byId.Remove(1);
                s.Dispose();
            }

            public void Replaced(string p)
            {
                var s = File.OpenRead(p);
                _current = s;
                _current = null;
                s.Dispose();
            }

            public void Dispose()
            {
                foreach (var (_, s) in _byId) s.Dispose();
                foreach (var s in _items) s.Dispose();
                _current?.Dispose();
            }
        }
        """));

    [Fact]
    public Task TryAdd_Stores_Only_When_It_Returns_True() => VerifyAnalyzerAsync(Code.Members("""
        sealed class Holder : IDisposable
        {
            [Owns] private readonly Dictionary<int, Stream> _byId = new();

            public void Checked(string p, int id)
            {
                var s = File.OpenRead(p);
                if (!_byId.TryAdd(id, s))
                {
                    s.Dispose();
                }
            }

            public void Unchecked(string p, int id)
            {
                var {|PAT001:s|} = File.OpenRead(p);
                if (_byId.TryAdd(id, s))
                {
                    s.ReadByte();
                }
            }

            public void Dispose()
            {
                foreach (var s in _byId.Values) s.Dispose();
            }
        }
        """));

    [Fact]
    public Task A_Using_Local_Stored_In_An_Owner_Is_PAT009() => VerifyAnalyzerAsync(Code.Members("""
        sealed class Holder : IDisposable
        {
            [Owns] private readonly List<Stream> _items = new();

            public void M(string p)
            {
                using var s = File.OpenRead(p);
                _items.Add({|PAT009:s|});
            }

            public void Dispose()
            {
                foreach (var s in _items) s.Dispose();
            }
        }
        """));

    [Fact]
    public Task Another_Objects_Owned_Collection_Takes_Ownership() => VerifyAnalyzerAsync(Code.Members("""
        sealed class Holder : IDisposable
        {
            [Owns] public List<Stream> Items { get; } = new();

            public void Dispose()
            {
                foreach (var s in Items) s.Dispose();
            }
        }

        void M(string p, Holder holder)
        {
            var s = File.OpenRead(p);
            holder.Items.Add(s);
            {|PAT002:s|}.ReadByte();
        }
        """));

    [Fact]
    public Task Dispose_Must_Release_The_Elements() => VerifyAnalyzerAsync(Code.Members("""
        sealed class Forgets : IDisposable
        {
            [Owns] private readonly List<Stream> {|PAT006:_items|} = new();

            public void Dispose()
            {
                _items.Clear();
            }
        }

        sealed class ReadsOnly : IDisposable
        {
            [Owns] private readonly Dictionary<int, Stream> {|PAT006:_byId|} = new();

            public void Dispose()
            {
                foreach (var s in _byId.Values) s.Flush();
            }
        }

        sealed class ThroughAHelper : IDisposable
        {
            [Owns] private readonly List<Stream> _items = new();

            public void Dispose() => DisposeAll();

            private void DisposeAll()
            {
                foreach (var s in _items.ToArray()) s.Dispose();
                _items.Clear();
            }
        }
        """));

    [Fact]
    public Task Releasing_A_Snapshot_Or_Clearing_After_Counts() => VerifyAnalyzerAsync(Code.Members(Db + """
        sealed class Catalog : IDisposable
        {
            private readonly object _gate = new();
            [Owns] private readonly Dictionary<string, Db> _databases = new();

            public void Dispose()
            {
                Db[] open;
                lock (_gate)
                {
                    open = [.. _databases.Values];
                    _databases.Clear();
                }

                foreach (var db in open)
                {
                    db.Dispose();
                }
            }
        }

        sealed class ClearsAfter : IDisposable
        {
            [Owns] private readonly List<Stream> _items = new();

            public void Dispose()
            {
                foreach (var s in _items) s.Dispose();
                _items.Clear();
            }
        }

        sealed class CopiesWithoutReleasing : IDisposable
        {
            [Owns] private readonly List<Stream> {|PAT006:_items|} = new();

            public void Dispose()
            {
                var open = _items.ToArray();
                foreach (var s in open) s.Flush();
            }
        }
        """));

    [Fact]
    public Task Unowned_Collections_Still_Report_PAT005() => VerifyAnalyzerAsync(Code.Members("""
        sealed class Cache
        {
            private readonly Dictionary<string, Stream> _streams = new();

            public void M(string p)
            {
                var s = File.OpenRead(p);
                _streams[p] = {|PAT005:s|};
            }
        }
        """));

    [Fact]
    public Task Looking_Up_An_Element_Is_A_Borrow() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p, List<Stream> list)
        {
            using var s = File.OpenRead(p);
            if (list.Contains(s) || list.IndexOf(s) >= 0)
            {
                list.Remove(s);
            }
        }
        """));

    [Fact]
    public Task Taking_A_Value_Out_Hands_Ownership_Back() => VerifyAnalyzerAsync(Code.Members("""
        sealed class Holder : IDisposable
        {
            [Owns] private readonly Dictionary<int, Stream> _byId = new();
            [Owns] private readonly System.Collections.Concurrent.ConcurrentDictionary<int, Stream> _shared = new();
            [Owns] private readonly Queue<Stream> _queue = new();
            [Owns] private readonly Stack<Stream> _stack = new();

            public void Removed(int id)
            {
                if (_byId.Remove(id, out var s))
                {
                    s.Dispose();
                }
            }

            public void RemovedButKept(int id)
            {
                if (_shared.TryRemove(id, out var {|PAT001:s|}))
                {
                    s.ReadByte();
                }
            }

            public void NegatedEarlyReturn(int id)
            {
                if (!_shared.TryRemove(id, out var s)) return;
                s.Dispose();
            }

            public void Dropped(int id) => _shared.TryRemove(id, {|PAT008:out _|});

            public void Dequeued() => _queue.Dequeue().Dispose();

            public void DequeuedAndDropped() => {|PAT008:_stack.Pop()|};

            public void TryDequeued()
            {
                while (_queue.TryDequeue(out var s))
                {
                    s.Dispose();
                }
            }

            public void Dispose()
            {
                foreach (var s in _byId.Values) s.Dispose();
                foreach (var s in _shared.Values) s.Dispose();
                foreach (var s in _queue) s.Dispose();
                foreach (var s in _stack) s.Dispose();
            }
        }
        """));
}
