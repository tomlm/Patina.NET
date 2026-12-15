using System;
using System.Buffers;
using System.Runtime.CompilerServices;

namespace Patina.Runtime;

/// <summary>Every rental and return in this library goes through here, so the debug guards see all of them.</summary>
internal static class Rental<T>
{
    [return: Owned]
    public static T[] Rent(int minimumLength, ArrayPool<T>? pool = null)
    {
        var array = (pool ?? ArrayPool<T>.Shared).Rent(minimumLength);
        if (DebugGuards.IsEnabled)
        {
            DebugGuards.OnRent(array);
        }

        return array;
    }

    /// <summary>
    /// Returns <paramref name="array"/> to <paramref name="pool"/> (<see cref="ArrayPool{T}.Shared"/> when null). The first <paramref name="used"/>
    /// elements are cleared when asked to, and always when <typeparamref name="T"/> holds references (so the pool does
    /// not keep objects alive).
    /// </summary>
    [Releases(nameof(array))]
    public static void Return(T[] array, int used, bool clear, ArrayPool<T>? pool = null)
    {
        if (clear || RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            Array.Clear(array, 0, Math.Min(used, array.Length));
        }

        if (DebugGuards.IsEnabled)
        {
            DebugGuards.OnReturn(array);
        }

        (pool ?? ArrayPool<T>.Shared).Return(array);
    }
}
