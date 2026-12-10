// Legacy-style code with disposable types declared in the project itself (tracked by default since
// patina.track_source_disposables). Idiomatic patterns that are correct as written.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Corpus.Legacy;

public sealed class TimingScope : IDisposable
{
    private readonly string _name;
    private readonly Stopwatch _watch = Stopwatch.StartNew();

    public TimingScope(string name) => _name = name;

    public void Dispose() => Console.WriteLine($"{_name}: {_watch.ElapsedMilliseconds} ms");
}

public sealed class Connection : IDisposable
{
    public static Connection Open(string name) => new(name);

    private Connection(string name) => Name = name;

    public string Name { get; }

    public int Execute(string sql) => sql.Length;

    public void Dispose()
    {
    }
}

public sealed class UnitOfWork : IDisposable
{
    private readonly Connection _connection;

    public UnitOfWork(string name) => _connection = Connection.Open(name);

    public int Save() => _connection.Execute("commit");

    public void Dispose() => _connection.Dispose();
}

public sealed class Subscription : IDisposable
{
    private Action? _unsubscribe;

    public Subscription(Action unsubscribe) => _unsubscribe = unsubscribe;

    public void Dispose() => Interlocked.Exchange(ref _unsubscribe, null)?.Invoke();
}

public sealed class EventHub
{
    private readonly List<Action<string>> _handlers = new();

    public IDisposable Subscribe(Action<string> handler)
    {
        _handlers.Add(handler);
        return new Subscription(() => _handlers.Remove(handler));
    }
}

public sealed class Service
{
    public int Run()
    {
        using (new TimingScope("run"))
        {
            using var work = new UnitOfWork("db");
            return work.Save();
        }
    }

    public async Task<int> RunAsync()
    {
        using var scope = new TimingScope("async");
        await Task.Yield();
        using var connection = Connection.Open("db");
        return connection.Execute("select 1");
    }

    public static UnitOfWork Begin(string name)
    {
        var work = new UnitOfWork(name);
        return work;
    }

    public int Guarded(string name)
    {
        var work = new UnitOfWork(name);
        try
        {
            return work.Save();
        }
        finally
        {
            work.Dispose();
        }
    }

    public void Listen(EventHub hub)
    {
        using var subscription = hub.Subscribe(message => Console.WriteLine(message));
        Console.WriteLine("listening");
    }

    public string ReadAll(string path)
    {
        using var reader = new StreamReader(path);
        return reader.ReadToEnd();
    }
}
