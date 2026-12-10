// Objects that own a collection of disposables: registries, caches, connection pools. Correct as written.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Patina;

namespace Corpus.OwnedCollections;

public sealed class Database : IDisposable
{
    public Database(string id) => Id = id;

    public string Id { get; }

    public void Start() { }

    public void Dispose() { }
}

/// <summary>Opens databases on demand and keeps them until disposed; snapshots under a lock to dispose.</summary>
public sealed class Catalog : IDisposable
{
    private readonly object _lifetime = new();
    [Owns] private readonly ConcurrentDictionary<string, Database> _databases = new();
    [Owns] private readonly CancellationTokenSource _closing = new();
    private bool _disposed;

    public Database Open(string id)
    {
        if (_databases.TryGetValue(id, out var existing))
        {
            return existing;
        }

        var db = new Database(id);
        lock (_lifetime)
        {
            if (!_disposed)
            {
                _databases[id] = db;
                db.Start();
                return db;
            }
        }

        db.Dispose();
        throw new ObjectDisposedException(nameof(Catalog));
    }

    public Database OpenOnce(string id)
    {
        var db = new Database(id);
        if (!_databases.TryAdd(id, db))
        {
            db.Dispose();
            return _databases[id];
        }

        return db;
    }

    public void Close(string id)
    {
        if (_databases.TryRemove(id, out var db))
        {
            db.Dispose();
        }
    }

    public void Dispose()
    {
        Database[] open;
        lock (_lifetime)
        {
            _disposed = true;
            open = [.. _databases.Values];
            _databases.Clear();
        }

        _closing.Cancel();
        _closing.Dispose();
        foreach (var db in open)
        {
            db.Dispose();
        }
    }
}

/// <summary>A pool that hands out borrows of streams it owns.</summary>
public sealed class StreamPool : IAsyncDisposable
{
    [Owns] private readonly List<Stream> _all = new();
    private readonly Queue<Stream> _idle = new();      // borrows of streams in _all

    public Stream Get(string path)
    {
        if (_idle.Count > 0)
        {
            return _idle.Dequeue();
        }

        var stream = File.OpenRead(path);
        _all.Add(stream);
        return stream;
    }

    public void Release(Stream stream) => _idle.Enqueue(stream);

    public async ValueTask DisposeAsync()
    {
        foreach (var stream in _all.ToList())
        {
            await stream.DisposeAsync();
        }

        _all.Clear();
        _idle.Clear();
    }
}

/// <summary>A fixed set of slots, released through a helper.</summary>
public sealed class Slots : IDisposable
{
    [Owns] private readonly Stream?[] _slots = new Stream?[4];

    public void Put(int index, string path)
    {
        var stream = File.OpenRead(path);
        _slots[index]?.Dispose();
        _slots[index] = stream;
        stream.ReadByte();
    }

    public void Dispose() => ReleaseAll();

    private void ReleaseAll()
    {
        foreach (var stream in _slots)
        {
            stream?.Dispose();
        }
    }
}
