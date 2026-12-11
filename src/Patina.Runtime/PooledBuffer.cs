using System;

namespace Patina.Runtime;

/// <summary>
/// A rental from <see cref="System.Buffers.ArrayPool{T}.Shared"/> with exactly <see cref="Length"/> usable elements,
/// the one-line form of rent/try/finally/return: <c>using var buffer = new PooledBuffer&lt;byte&gt;(size);</c>.
/// Unlike <see cref="ValueBuffer{T}"/> it can cross <c>await</c>, hand out <see cref="Memory"/>, and live in an
/// <c>[Owns]</c> field (an <c>[Owned(AutoDispose = true)]</c> type releases it).
/// </summary>
/// <remarks>
/// A struct: copying one shares the rental. Patina treats a copy as a move (PAT010), so only one copy is ever
/// disposed; to hand a buffer over, pass it to an <c>[Owns]</c> parameter. <see cref="Span"/>, <see cref="Memory"/>
/// and <see cref="Segment"/> are views: using one after <see cref="Dispose"/> is PAT002, and letting one escape a
/// buffer that is disposed here is PAT021.
/// </remarks>
/// <typeparam name="T">The element type.</typeparam>
[Owned]
public struct PooledBuffer<T> : IDisposable
{
    [Owns]
    private T[]? _array;

    private int _length;
    private readonly bool _clearOnReturn;

    /// <summary>Rents a buffer of exactly <paramref name="length"/> usable elements.</summary>
    /// <param name="length">The number of elements. Zero rents nothing.</param>
    /// <param name="clearOnReturn">Clear the elements on <see cref="Dispose"/> (for secrets). Types with references are always cleared.</param>
    public PooledBuffer(int length, bool clearOnReturn = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        _length = length;
        _clearOnReturn = clearOnReturn;
        _array = length == 0 ? null : Rental<T>.Rent(length);
    }

    /// <summary>The number of usable elements; 0 after <see cref="Dispose"/>.</summary>
    public readonly int Length => _length;

    /// <summary>Whether the buffer has no elements (including after <see cref="Dispose"/>).</summary>
    public readonly bool IsEmpty => _length == 0;

    /// <summary>The elements. Valid until <see cref="Dispose"/>.</summary>
    public readonly Span<T> Span => new(_array, 0, _length);

    /// <summary>The elements, for asynchronous APIs. Valid until <see cref="Dispose"/>.</summary>
    public readonly Memory<T> Memory => new(_array, 0, _length);

    /// <summary>The elements, for APIs that take an array, offset and count. Valid until <see cref="Dispose"/>.</summary>
    public readonly ArraySegment<T> Segment => _array is null ? ArraySegment<T>.Empty : new(_array, 0, _length);

    /// <summary>The element at <paramref name="index"/>.</summary>
    /// <param name="index">The element's index.</param>
    public readonly ref T this[int index] => ref Span[index];

    /// <summary>Lets <c>foreach</c> run over the elements.</summary>
    /// <returns>An enumerator over <see cref="Span"/>.</returns>
    public readonly Span<T>.Enumerator GetEnumerator() => Span.GetEnumerator();

    /// <summary>Returns the rental to the pool and empties this buffer.</summary>
    public void Dispose()
    {
        if (_array is { } array)
        {
            _array = null;
            Rental<T>.Return(array, _length, _clearOnReturn);
        }

        _length = 0;
    }
}
