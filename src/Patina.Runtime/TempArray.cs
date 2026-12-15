using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Patina.Runtime;

/// <summary>
/// Scratch space of exactly <see cref="Length"/> elements, the one-line form of "stackalloc if small, else rent":
/// <c>using var chars = new TempArray&lt;char&gt;(n);</c>. Up to 512 bytes of elements without references live inline in
/// the struct (on the stack); anything larger, or any <typeparamref name="T"/> that holds references, is rented from an
/// <see cref="ArrayPool{T}"/> (<see cref="ArrayPool{T}.Shared"/> unless you pass one) and returned to it by
/// <see cref="Dispose"/>.
/// </summary>
/// <remarks>
/// <see cref="Span"/> is tied to the array variable by the compiler, so it cannot be returned or stored. Patina
/// checks the rest: a leak (PAT001), use after <see cref="Dispose"/> (PAT002), disposing twice (PAT004), and an
/// implicit copy (PAT010), which would return the same rental twice.
/// </remarks>
/// <typeparam name="T">The element type.</typeparam>
[Owned]
public ref struct TempArray<T>
{
    private InlineStorage _inline;

    [Owns]
    private T[]? _rented;

    // The pool a rental goes back to; null when the elements are inline.
    private ArrayPool<T>? _pool;

    private int _length;
    private readonly bool _clearOnReturn;

    /// <summary>Creates an array of exactly <paramref name="length"/> elements.</summary>
    /// <remarks>
    /// A constructor rather than an <see cref="ArrayPool{T}"/> extension like <see cref="ArrayPoolExtensions.New{T}"/>:
    /// returning this <c>ref struct</c> from a method copies its 512 bytes of inline storage, which made creating one
    /// three to four times slower (benchmarks/Patina.Benchmarks).
    /// </remarks>
    /// <param name="length">The number of elements.</param>
    /// <param name="pool">Where a rental comes from and goes back to; null for <see cref="ArrayPool{T}.Shared"/>.</param>
    /// <param name="clearOnReturn">Clear the elements on <see cref="Dispose"/> (for secrets). Rentals of types with references are always cleared.</param>
    public TempArray(int length, ArrayPool<T>? pool = null, bool clearOnReturn = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        _length = length;
        _clearOnReturn = clearOnReturn;
        Unsafe.SkipInit(out _inline); // written through Span before it is read; zeroing 512 bytes would cost more than the rental
        if (length > InlineCapacity)
        {
            _pool = pool ?? ArrayPool<T>.Shared;
            _rented = Rental<T>.Rent(length, _pool);
        }
    }

    /// <summary>
    /// How many elements fit inline: 512 bytes' worth when <typeparamref name="T"/> holds no references (256
    /// <see cref="char"/>s, 512 <see cref="byte"/>s), otherwise 0. A JIT-time constant.
    /// </summary>
    public static int InlineCapacity
        => RuntimeHelpers.IsReferenceOrContainsReferences<T>() ? 0 : InlineStorage.Bytes / Unsafe.SizeOf<T>();

    /// <summary>The number of elements.</summary>
    public readonly int Length => _length;

    /// <summary>Whether the elements live inline rather than in a rented array.</summary>
    public readonly bool IsInline => _rented is null;

    /// <summary>The elements. Valid until <see cref="Dispose"/>; empty afterwards.</summary>
    [UnscopedRef]
    public readonly Span<T> Span
    {
        get
        {
            if (_rented is { } rented)
            {
                return new Span<T>(rented, 0, _length);
            }

            return MemoryMarshal.CreateSpan(ref Unsafe.As<InlineStorage, T>(ref Unsafe.AsRef(in _inline)), _length);
        }
    }

    /// <summary>The element at <paramref name="index"/>.</summary>
    /// <param name="index">The element's index.</param>
    [UnscopedRef]
    public readonly ref T this[int index] => ref Span[index];

    /// <summary>
    /// Gives this TempArray away and leaves this variable empty (<c>default</c>), whose <see cref="Dispose"/> then does
    /// nothing. It works on a <c>using</c> variable, which C# won't pass to <c>Own.Give(ref x)</c>:
    /// <c>using var x = ...; if (keep) Keep(x.Give());</c> hands it on, and otherwise the <c>using</c> releases it.
    /// </summary>
    /// <returns>The value this variable held; its new owner releases it.</returns>
    [return: Given]
    public TempArray<T> Give()
    {
        var given = this;
        this = default;
        return given;
    }

    /// <summary>Returns the rental, if there is one, and empties the array.</summary>
    public void Dispose()
    {
        if (_rented is { } rented)
        {
            _rented = null;
            Rental<T>.Return(rented, _length, _clearOnReturn, _pool);
            _pool = null;
        }
        else if (_clearOnReturn)
        {
            Span.Clear();
        }

        _length = 0;
    }

    /// <summary>Lets <c>foreach</c> run over the elements.</summary>
    /// <returns>An enumerator over <see cref="Span"/>.</returns>
    [UnscopedRef]
    public readonly Span<T>.Enumerator GetEnumerator() => Span.GetEnumerator();
}

/// <summary>512 bytes, 8-byte aligned: inline storage for <see cref="TempArray{T}"/>.</summary>
[InlineArray(Count)]
internal struct InlineStorage
{
    public const int Count = 64;
    public const int Bytes = Count * sizeof(ulong);

    private ulong _element;
}
