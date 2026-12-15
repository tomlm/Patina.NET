using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Patina.Runtime;

/// <summary>
/// Debug-only checks behind the allocators, for what static analysis can't see, all behind the one
/// <c>Patina.Runtime.DebugGuards</c> feature switch (MSBuild <c>PatinaRuntimeDebugGuards=true</c>, or
/// <c>AppContext.SetSwitch</c> before the first allocation). When on:
/// <list type="bullet">
///   <item>memory going back to a pool or an arena is poisoned (filled with <see cref="PoisonByte"/>, or cleared when it
///   holds references), so a stale read shows up as obvious garbage;</item>
///   <item>an array returned to <see cref="System.Buffers.ArrayPool{T}.Shared"/> twice (through a copy of an
///   <see cref="PooledArray{T}"/>, a <see cref="PooledList{T}"/> or a <see cref="TempArray{T}"/>) throws;</item>
///   <item>disposing a pool with buffers still out (<see cref="BufferPool{T}"/>, Patina.Runtime.Native's <c>NativeArrayPool&lt;T&gt;</c>)
///   throws.</item>
/// </list>
/// One switch covers the managed allocators here and the native ones in Patina.Runtime.Native.
/// </summary>
/// <remarks>
/// When off, <see cref="IsEnabled"/> is a <c>static readonly</c> the JIT folds to <see langword="false"/>, and a trimmed
/// app drops the guard code entirely. The Patina.Runtime package turns the switch on in Debug builds.
/// </remarks>
public static class DebugGuards
{
    /// <summary>The feature switch name.</summary>
    public const string SwitchName = "Patina.Runtime.DebugGuards";

    /// <summary>The byte freed memory of unmanaged elements is filled with when the guards are on.</summary>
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

        Poison(array);
    }

    /// <summary>
    /// Fills <paramref name="array"/> with <see cref="PoisonByte"/>, or clears it when <typeparamref name="T"/> holds
    /// references (bytes can't be written over references; clearing drops them instead).
    /// </summary>
    internal static void Poison<[MoveSafe] T>(T[] array)
    {
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            Array.Clear(array);
            return;
        }

        MemoryMarshal.CreateSpan(ref Unsafe.As<T, byte>(ref MemoryMarshal.GetArrayDataReference(array)), checked(array.Length * Unsafe.SizeOf<T>()))
            .Fill(PoisonByte);
    }
}
