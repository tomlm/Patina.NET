using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Patina.Runtime;

/// <summary>
/// Debug-only checks behind the <c>Patina.Runtime.DebugGuards</c> feature switch (MSBuild
/// <c>PatinaRuntimeDebugGuards=true</c>, or <c>AppContext.SetSwitch</c> before the first rental). When on, arrays are
/// poisoned before they go back to the pool and returning one twice throws. When off, <see cref="IsEnabled"/> is a
/// <c>static readonly</c> the JIT folds to <see langword="false"/>, and a trimmed app drops the guard code entirely.
/// </summary>
public static class DebugGuards
{
    /// <summary>The feature switch name.</summary>
    public const string SwitchName = "Patina.Runtime.DebugGuards";

    /// <summary>The byte returned arrays of unmanaged elements are filled with when the guards are on.</summary>
    public const byte PoisonByte = 0xDD;

    private static readonly bool s_enabled = AppContext.TryGetSwitch(SwitchName, out var enabled) && enabled;

    // Arrays this library returned and has not rented again. Weak keys: the pool may drop an array at any time.
    private static readonly ConditionalWeakTable<object, object> s_returned = new();
    private static readonly object s_marker = new();

    /// <summary>Whether the guards are on for this process. Fixed at first use.</summary>
    public static bool IsEnabled
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => s_enabled;
    }

    internal static void OnRent(object array)
    {
        lock (s_returned)
        {
            s_returned.Remove(array);
        }
    }

    internal static void OnReturn<T>(T[] array)
    {
        lock (s_returned)
        {
            if (s_returned.TryGetValue(array, out _))
            {
                throw new InvalidOperationException(
                    $"A {typeof(T).Name}[{array.Length}] was returned to the pool twice. A copy of a pooled buffer was disposed after the original (see Patina rule PAT010).");
            }

            s_returned.Add(array, s_marker);
        }

        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            Array.Clear(array);
        }
        else
        {
            MemoryMarshal.CreateSpan(ref Unsafe.As<T, byte>(ref MemoryMarshal.GetArrayDataReference(array)), array.Length * Unsafe.SizeOf<T>())
                .Fill(PoisonByte);
        }
    }
}
