using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Patina;

namespace Patina.Runtime;

/// <summary>
/// Like Microsoft.Extensions.ObjectPool's <c>ObjectPool&lt;T&gt;</c>, but <c>New(args)</c> runs your constructor on a
/// reused object, and disposing the object returns it. A <c>[Recyclable]</c> class that declares <c>IDisposable</c> gets
/// both: <c>using var m = ObjectPool&lt;Message&gt;.Shared.New(1, 64);</c>. After warm-up, taking and disposing objects
/// makes no GC allocations.
/// </summary>
/// <remarks>
/// <para>
/// <b>One way out, one way back.</b> There is no <c>Get</c> and no <c>Return(obj)</c>: an object comes out through
/// <c>New(args)</c> (generated per constructor by <c>[Recyclable]</c>), and goes back through its own <c>Dispose</c>,
/// which can run once. So an object can't be returned twice, and Patina checks it like any owned value.
/// </para>
/// <para>
/// <b>Not an arena.</b> An arena frees everything at once and its objects can't leave it. A pool object is an ordinary
/// owned value: it moves (into a queue, to another method, to another thread), and returns on its own when it is
/// disposed, wherever that is. Its <c>[Owns]</c> members are released first.
/// </para>
/// <para>
/// <b><see cref="Shared"/></b> is one thread-safe pool per class, designed like <see cref="System.Buffers.ArrayPool{T}.Shared"/>:
/// each thread keeps a few objects of its own, and a bounded store behind a lock holds the rest, so
/// <c>ObjectPool&lt;Message&gt;.Shared.New(...)</c> works anywhere and an object may be disposed on a different thread
/// from the one that took it. A pool created with <c>new ObjectPool&lt;T&gt;(capacity)</c> is single-threaded and is
/// itself an owned value.
/// </para>
/// <para>
/// <b>Bounded.</b> A pool keeps at most its capacity of returned objects; an object returned to a full pool, or to a
/// disposed one, is left to the GC. An object outliving its pool is therefore harmless.
/// </para>
/// <para>
/// It shares its simple name with <c>Microsoft.Extensions.ObjectPool.ObjectPool&lt;T&gt;</c> on purpose; in a file that
/// uses both, alias one (<c>using MsObjectPool = Microsoft.Extensions.ObjectPool;</c>).
/// </para>
/// </remarks>
/// <typeparam name="T">A <c>[Recyclable]</c> class (or one implementing <see cref="IRecyclable{TSelf}"/> by hand).</typeparam>
[Owned]
public struct ObjectPool<[MoveSafe] T> : IObjectPool<T>, IDisposable
    where T : class, IRecyclable<T>
{
    /// <summary>The returned objects a pool keeps by default.</summary>
    public const int DefaultCapacity = 64;

    [Owns]
    private static ObjectPool<T> s_shared = new(new ObjectPoolState<T>(SharedCapacity(), shared: true));

    private ObjectPoolState<T>? _state;

    /// <summary>Creates a single-threaded pool that keeps up to <see cref="DefaultCapacity"/> returned objects.</summary>
    /// <remarks>
    /// Declared explicitly: for a struct, <c>new ObjectPool&lt;T&gt;()</c> would otherwise skip a constructor whose
    /// parameters are all optional and produce a pool with no state.
    /// </remarks>
    public ObjectPool()
        : this(DefaultCapacity)
    {
    }

    /// <summary>Creates a single-threaded pool that keeps up to <paramref name="capacity"/> returned objects.</summary>
    public ObjectPool(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _state = new ObjectPoolState<T>(capacity, shared: false);
    }

    private ObjectPool(ObjectPoolState<T> state)
    {
        _state = state;
    }

    /// <summary>
    /// The process-wide, thread-safe pool of <typeparamref name="T"/>: per-thread caches in front of a bounded store.
    /// It never drops; disposing it does nothing. Returned by reference so it can be passed as <c>ref</c> to generic
    /// code (<c>M(ref ObjectPool&lt;T&gt;.Shared)</c>).
    /// </summary>
    public static ref ObjectPool<T> Shared => ref s_shared;

    /// <summary>Whether the pool can hand out objects (false for a default or disposed pool).</summary>
    public readonly bool IsAllocated => _state is { Disposed: false };

    /// <summary>The returned objects the pool keeps, at most.</summary>
    public readonly int Capacity => _state?.Capacity ?? 0;

    /// <summary>
    /// The returned objects the pool holds now, ready to hand out again. For <see cref="Shared"/>, those in the shared
    /// store and the calling thread's cache.
    /// </summary>
    public readonly int Idle => _state?.Idle ?? 0;

    /// <summary>
    /// Hands out an object: a returned one, as its last user left it, or a new one from
    /// <see cref="IRecyclable{TSelf}.CreateBlank"/>. The caller owns it and sets every field before using it: for a
    /// <see cref="RecyclableAttribute"/> class, use the generated <c>pool.New(args)</c>, which runs its constructor on the
    /// object (Patina reports <c>NewObject</c> on one, PAT039); the Keen# compiler's lowering of <c>new(pool) C(args)</c>
    /// runs the constructor on it. Its drop returns it here.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The pool is disposed.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [return: Owned]
    public readonly T NewObject()
    {
        var state = _state;
        if (state is null || state.Disposed)
        {
            ThrowDisposed();
        }

        var item = state.Take() ?? T.CreateBlank();
        item.Home = state;
        return item;
    }

    /// <summary>
    /// Gives an object back to the pool that handed it out: the last step of a pooled class's drop, after its cleanup.
    /// Does nothing for an object that didn't come from a pool (or was already returned), and lets the GC have an object
    /// whose pool is full or disposed.
    /// </summary>
    /// <remarks>
    /// The object may be of a class derived from <typeparamref name="T"/> that came from its own pool (a <c>[Recyclable]</c>
    /// base's generated <c>Dispose</c> returns a derived object): it goes back to that pool.
    /// </remarks>
    public static void ReturnToPool([Borrowed] T item)
    {
        switch (item.Home)
        {
            case ObjectPoolState<T> home:
                item.Home = null;
                home.Return(item);
                return;

            case IObjectPoolHome other:
                item.Home = null;
                other.Return(item);
                return;
        }
    }

    /// <summary>
    /// Moves this ObjectPool out and leaves this variable empty (<c>default</c>), whose <see cref="Dispose"/> then does
    /// nothing. It works on a <c>using</c> variable, which C# won't pass to <c>Own.Move(ref x)</c>:
    /// <c>using var x = ...; if (keep) Keep(x.Move());</c> hands it on, and otherwise the <c>using</c> releases it.
    /// </summary>
    /// <returns>The value this variable held; its new owner releases it.</returns>
    [return: Moved]
    public ObjectPool<T> Move()
    {
        var moved = this;
        this = default;
        return moved;
    }

    /// <summary>
    /// Lets go of the returned objects the pool holds, for the GC to reclaim. Objects still out are dropped as usual and
    /// then left to the GC. Disposing <see cref="Shared"/> does nothing. Safe to call twice.
    /// </summary>
    public void Dispose()
    {
        var state = _state;
        if (state is null || state.IsShared)
        {
            return;
        }

        _state = null;
        state.Dispose();
    }

    private static int SharedCapacity() => Math.Max(DefaultCapacity, 16 * Environment.ProcessorCount);

    [DoesNotReturn]
    private static void ThrowDisposed() => throw new ObjectDisposedException(nameof(ObjectPool<T>));
}

/// <summary>A pool, without its class: what <see cref="ObjectPool{T}.ReturnToPool"/> finds in a derived class's object.</summary>
internal interface IObjectPoolHome
{
    void Return(object item);
}

/// <summary>
/// A pool's store of returned objects: a bounded stack. The shared pool puts a small per-thread cache in front of it and
/// takes a lock for the stack itself, as <see cref="System.Buffers.ArrayPool{T}.Shared"/> does per size.
/// </summary>
internal sealed class ObjectPoolState<[MoveSafe] T> : IObjectPoolHome
    where T : class, IRecyclable<T>
{
    /// <summary>The objects each thread's cache holds for the shared pool.</summary>
    private const int ThreadCacheSize = 8;

    [ThreadStatic]
    private static T?[]? t_cache;

    [ThreadStatic]
    private static int t_count;

    private readonly T?[] _items;
    private int _count;

    public ObjectPoolState(int capacity, bool shared)
    {
        Capacity = capacity;
        IsShared = shared;
        _items = new T?[capacity];
    }

    public int Capacity { get; }

    public bool IsShared { get; }

    public bool Disposed { get; private set; }

    public int Idle
    {
        get
        {
            if (!IsShared)
            {
                return _count;
            }

            lock (_items)
            {
                return _count + (t_cache is null ? 0 : t_count);
            }
        }
    }

    /// <summary>A returned object, or null when the pool holds none.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T? Take()
    {
        if (!IsShared)
        {
            if (_count == 0)
            {
                return null;
            }

            var item = _items[--_count];
            _items[_count] = null;
            return item;
        }

        var cache = t_cache;
        if (cache is not null && t_count > 0)
        {
            var count = --t_count;
            var cached = cache[count];
            cache[count] = null;
            return cached;
        }

        return TakeShared();
    }

    public void Return(T item)
    {
        if (Disposed)
        {
            return;
        }

        if (!IsShared)
        {
            if (_count < _items.Length)
            {
                _items[_count++] = item;
            }

            return;
        }

        var cache = t_cache ??= new T?[ThreadCacheSize];
        if (t_count < cache.Length)
        {
            cache[t_count++] = item;
            return;
        }

        lock (_items)
        {
            if (_count < _items.Length)
            {
                _items[_count++] = item;
            }
        }
    }

    void IObjectPoolHome.Return(object item) => Return((T)item);

    public void Dispose()
    {
        Disposed = true;
        Array.Clear(_items);
        _count = 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private T? TakeShared()
    {
        lock (_items)
        {
            if (_count == 0)
            {
                return null;
            }

            var item = _items[--_count];
            _items[_count] = null;
            return item;
        }
    }
}
