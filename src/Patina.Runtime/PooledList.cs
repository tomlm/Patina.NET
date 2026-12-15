using System;
using System.Buffers;
using System.Runtime.CompilerServices;

namespace Patina.Runtime;

/// <summary>
/// A growable list whose storage is rented from an <see cref="ArrayPool{T}"/> (<see cref="ArrayPool{T}.Shared"/> unless
/// you pass one): growing rents a larger array and returns the old one, and <see cref="Dispose"/> returns the last.
/// Supports collection expressions: <c>using PooledList&lt;int&gt; ids = [1, 2, 3];</c>.
/// </summary>
/// <remarks>
/// <para>
/// A struct, so it allocates nothing of its own. Pass a list you keep by <see langword="ref"/>, never by value: a
/// callee that grows a copy returns the array the caller still holds. To hand it over, pass it to an
/// <c>[Owns]</c> parameter (Patina then treats the caller's variable as moved).
/// </para>
/// <para>
/// <see cref="Span"/> is valid until the list next grows or is disposed, like
/// <c>CollectionsMarshal.AsSpan(list)</c>. Patina reports a span used after <see cref="Dispose"/> (PAT002), but not
/// after an <see cref="Add"/> that grew the list.
/// </para>
/// </remarks>
/// <typeparam name="T">The element type.</typeparam>
[Owned]
[CollectionBuilder(typeof(PooledList), nameof(PooledList.Create))]
public struct PooledList<T> : IDisposable
{
    private const int MinimumCapacity = 4;

    [Owns]
    private T[]? _items;

    private int _count;
    private readonly ArrayPool<T>? _pool;
    private readonly bool _clearOnReturn;

    /// <summary>Creates an empty list, renting room for <paramref name="capacity"/> elements up front.</summary>
    /// <param name="capacity">Elements to rent room for; 0 rents nothing until the first <see cref="Add"/>.</param>
    /// <param name="pool">The pool to grow through: rent from and return to. Null for <see cref="ArrayPool{T}.Shared"/>.</param>
    /// <param name="clearOnReturn">Clear elements before every array goes back to the pool (for secrets). Types with references are always cleared.</param>
    /// <exception cref="InvalidOperationException"><paramref name="pool"/> has a limit (<see cref="ArrayPoolExtensions.WithLimit{T}"/>) and that many arrays are out.</exception>
    public PooledList(int capacity, ArrayPool<T>? pool = null, bool clearOnReturn = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        _pool = pool;
        _clearOnReturn = clearOnReturn;
        _items = capacity == 0 ? null : Rental<T>.Rent(capacity, pool);
    }

    /// <summary>Creates an empty list that rents nothing until the first <see cref="Add"/>.</summary>
    public PooledList()
        : this(0)
    {
    }

    /// <summary>The number of elements.</summary>
    public readonly int Count => _count;

    /// <summary>How many elements fit before the list grows.</summary>
    public readonly int Capacity => _items?.Length ?? 0;

    /// <summary>The elements. Valid until the list grows or is disposed.</summary>
    public readonly Span<T> Span => new(_items, 0, _count);

    /// <summary>The element at <paramref name="index"/>.</summary>
    /// <param name="index">The element's index.</param>
    public readonly ref T this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_count)
            {
                ThrowIndex();
            }

            return ref _items![index];
        }
    }

    /// <summary>Adds an element, growing the list if it is full.</summary>
    /// <param name="item">The element to add.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(T item)
    {
        var items = _items;
        var count = _count;
        if (items is not null && (uint)count < (uint)items.Length)
        {
            items[count] = item;
            _count = count + 1;
        }
        else
        {
            AddWithGrowth(item);
        }
    }

    /// <summary>Adds every element of <paramref name="items"/>.</summary>
    /// <param name="items">The elements to add.</param>
    public void AddRange(scoped ReadOnlySpan<T> items)
    {
        EnsureCapacity(_count + items.Length);
        items.CopyTo(_items.AsSpan(_count));
        _count += items.Length;
    }

    /// <summary>Removes the element at <paramref name="index"/>, shifting the ones after it down.</summary>
    /// <param name="index">The element's index.</param>
    public void RemoveAt(int index)
    {
        if ((uint)index >= (uint)_count)
        {
            ThrowIndex();
        }

        _count--;
        Array.Copy(_items!, index + 1, _items!, index, _count - index);
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            _items![_count] = default!;
        }
    }

    /// <summary>Removes every element and keeps the rented storage.</summary>
    public void Clear()
    {
        if (_items is not null && (_clearOnReturn || RuntimeHelpers.IsReferenceOrContainsReferences<T>()))
        {
            Array.Clear(_items, 0, _count);
        }

        _count = 0;
    }

    /// <summary>Makes room for at least <paramref name="capacity"/> elements.</summary>
    /// <param name="capacity">The number of elements the list must hold without growing.</param>
    public void EnsureCapacity(int capacity)
    {
        if (capacity > Capacity)
        {
            Grow(capacity);
        }
    }

    /// <summary>Copies the elements into a new array the caller keeps (not a rental).</summary>
    /// <returns>A new array with the elements.</returns>
    public readonly T[] ToArray() => Span.ToArray();

    /// <summary>Lets <c>foreach</c> run over the elements.</summary>
    /// <returns>An enumerator over <see cref="Span"/>.</returns>
    public readonly Span<T>.Enumerator GetEnumerator() => Span.GetEnumerator();

    /// <summary>
    /// Moves this PooledList out and leaves this variable empty (<c>default</c>), whose <see cref="Dispose"/> then does
    /// nothing. It works on a <c>using</c> variable, which C# won't pass to <c>Own.Move(ref x)</c>:
    /// <c>using var x = ...; if (keep) Keep(x.Move());</c> hands it on, and otherwise the <c>using</c> releases it.
    /// </summary>
    /// <returns>The value this variable held; its new owner releases it.</returns>
    [return: Moved]
    public PooledList<T> Move()
    {
        var moved = this;
        this = default;
        return moved;
    }

    /// <summary>Returns the storage to the pool and empties the list.</summary>
    public void Dispose()
    {
        if (_items is { } items)
        {
            _items = null;
            Rental<T>.Return(items, _count, _clearOnReturn, _pool);
        }

        _count = 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void AddWithGrowth(T item)
    {
        Grow(_count + 1);
        _items![_count++] = item;
    }

    private void Grow(int required)
    {
        var capacity = Math.Max(Math.Max(required, MinimumCapacity), (int)Math.Min((uint)Capacity * 2, (uint)Array.MaxLength));
        var larger = Rental<T>.Rent(capacity, _pool);
        if (_items is { } old)
        {
            Array.Copy(old, larger, _count);
            _items = larger;
            Rental<T>.Return(old, _count, _clearOnReturn, _pool);
        }
        else
        {
            _items = larger;
        }
    }

    private static void ThrowIndex() => throw new ArgumentOutOfRangeException("index");
}

/// <summary>Builds <see cref="PooledList{T}"/> values from collection expressions.</summary>
public static class PooledList
{
    /// <summary>
    /// A list holding a copy of <paramref name="items"/>; what <c>PooledList&lt;int&gt; xs = [1, 2, 3];</c> calls.
    /// </summary>
    /// <param name="items">The initial elements.</param>
    /// <typeparam name="T">The element type.</typeparam>
    /// <returns>A new list the caller owns.</returns>
    [return: Owned]
    public static PooledList<T> Create<T>(ReadOnlySpan<T> items)
    {
        var list = new PooledList<T>(items.Length);
        list.AddRange(items);
        return list;
    }
}
