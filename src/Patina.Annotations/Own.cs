using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Patina;

/// <summary>
/// Explicit ownership operations. Each method is (nearly) an identity at runtime; the Patina analyzer
/// gives them meaning at compile time.
/// </summary>
public static class Own
{
    /// <summary>
    /// Gives a value away: returns the value in <paramref name="value"/> and clears the variable it came from, so the
    /// variable is empty afterwards. The one way to hand an owned value on explicitly:
    /// <code>
    /// using var buf = frames.New(4096);
    /// if (urgent) { queue.Enqueue(Own.Give(buf)); continue; }   // buf is now empty
    /// Process(buf.Span);                                         // the using returns buf only if it's still here
    /// </code>
    /// </summary>
    /// <remarks>
    /// The parameter is <c>in</c>, so C# passes a reference to the caller's variable itself, with or without <c>in</c> at
    /// the call site, and also for a <c>using</c> variable (which C# won't pass by <c>ref</c>, CS1657). It is <c>in</c> for
    /// the call site's sake, not a promise: Give writes through it. The method clears that
    /// variable, so a <c>using</c> later disposes an empty value, which does nothing. Patina marks the variable given away:
    /// using it again is reported (PAT002/PAT003), but disposing what is left (its <c>using</c>, <c>x?.Dispose()</c>) and
    /// assigning it a new value are quiet. Given a property or a method's result, there is no variable to clear: the
    /// value is simply handed on.
    /// </remarks>
    /// <typeparam name="T">The value's type.</typeparam>
    /// <param name="value">The variable to give from; set to <see langword="default"/>.</param>
    /// <returns>The value it held, now owned by whoever receives it.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T Give<[NoCopy] T>(in T value)
    {
        ref var slot = ref System.Runtime.CompilerServices.Unsafe.AsRef(in value);   // the caller's variable itself
        var taken = slot;
        slot = default!;
        return taken;
    }

    /// <summary>
    /// Takes a value out and clears the source, for fields and non-<c>using</c> locals. Works for owned structs too
    /// (<c>Own.Take(ref _buffer)</c> on a <c>RentedArray&lt;T&gt;</c> field), which are reset to <see langword="default"/>.
    /// </summary>
    /// <typeparam name="T">The value's type.</typeparam>
    /// <param name="location">The location to take the value from; set to <see langword="null"/> (or <see langword="default"/>).</param>
    /// <returns>The value previously stored in <paramref name="location"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T Take<[NoCopy] T>(ref T? location)
    {
        var value = location!;
        location = default;
        return value;
    }

    /// <summary>
    /// Assignment that drops what it overwrites: stores <paramref name="value"/> in <paramref name="slot"/> (a field,
    /// an array element, a <c>ref</c> local), then disposes the value the slot held before, if any, so it is dropped
    /// rather than leaked.
    /// </summary>
    /// <remarks>
    /// The new value is stored first, so the slot holds it even if disposing the old one throws. Disposing is a
    /// constrained <see cref="IDisposable.Dispose"/> call: an owned struct is not boxed, and an empty slot
    /// (<see langword="null"/>, or a <see langword="default"/> struct, whose <c>Dispose</c> does nothing) drops nothing.
    /// For Patina, <paramref name="value"/> is given to the call, which releases the old value itself.
    /// </remarks>
    /// <typeparam name="T">The owned type. Never copied, hence <see cref="NoCopyAttribute"/>.</typeparam>
    /// <param name="slot">The location to overwrite. It may be empty, as a field is in a constructor.</param>
    /// <param name="value">The new value, given to the slot.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Replace<[NoCopy] T>([AllowNull, NotNullIfNotNull(nameof(value))] ref T slot, [Owns] T value)
        where T : IDisposable?
    {
        var old = slot;
        slot = value;
        old?.Dispose();
    }

    /// <summary>
    /// Gives a value to an owner Patina cannot see (a background handler, a framework container, a native callback) that
    /// will release the value. Returns <paramref name="value"/> so it can be passed inline; the source is dead
    /// afterwards, so using it again is reported.
    /// </summary>
    /// <typeparam name="T">The value's type.</typeparam>
    /// <param name="value">The value whose ownership leaves.</param>
    /// <returns><paramref name="value"/>, now owned elsewhere.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T Escape<[NoCopy] T>(T value) => value;

    /// <summary>
    /// Take ownership of a value from an API that does not declare it (no <c>[return: Owned]</c>, no manifest
    /// entry). Patina tracks the result as owned. Prefer declaring ownership on the API when you can: one
    /// declaration covers every caller.
    /// </summary>
    /// <typeparam name="T">The value's type.</typeparam>
    /// <param name="value">The value whose ownership the caller takes.</param>
    /// <returns><paramref name="value"/>, now owned by the caller.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T Claim<[NoCopy] T>(T value) => value;

    /// <summary>
    /// Deliberate leak: nobody will release the value (a process-lifetime singleton, a handle the OS reclaims at
    /// exit). The value stays usable; releasing it later contradicts the intent and is reported. Returns
    /// <paramref name="value"/> so it can be written inline, as in a field initializer:
    /// <c>private readonly CancellationTokenSource _closing = Own.Forget(new CancellationTokenSource());</c>
    /// </summary>
    /// <typeparam name="T">The value's type.</typeparam>
    /// <param name="value">The value to leak.</param>
    /// <returns><paramref name="value"/>, now owned by nobody.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T Forget<[NoCopy] T>(T value) => value;
}
