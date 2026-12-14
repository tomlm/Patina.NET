using System;
using System.Diagnostics.CodeAnalysis;

namespace Patina;

/// <summary>
/// Explicit ownership operations. Each method is (nearly) an identity at runtime; the Patina analyzer
/// gives them meaning at compile time.
/// </summary>
public static class Own
{
    /// <summary>Explicit move. Returns <paramref name="value"/>; the analyzer marks the source as moved.</summary>
    /// <typeparam name="T">The value's type.</typeparam>
    /// <param name="value">The owned value to move.</param>
    /// <returns><paramref name="value"/>, now owned by whoever receives it.</returns>
    public static T Move<[MoveSafe] T>(T value) => value;

    /// <summary>
    /// Clearing move: returns the value in <paramref name="location"/> and resets the variable to
    /// <see langword="default"/>. Patina marks the variable moved: reading it afterwards is reported, as after
    /// <see cref="Move{T}(T)"/>, until it is assigned again. Dropping what is left (<c>x?.Dispose()</c>, or
    /// <c>x.Dispose()</c> on a struct) does nothing and is not reported, so a scope-end drop in a <c>finally</c> stays
    /// quiet on paths where the value was moved.
    /// </summary>
    /// <typeparam name="T">The value's type.</typeparam>
    /// <param name="location">The variable to move from; set to <see langword="default"/>.</param>
    /// <returns>The value previously stored in <paramref name="location"/>, now owned by whoever receives it.</returns>
    public static T Move<[MoveSafe] T>(ref T location)
    {
        var value = location;
        location = default!;
        return value;
    }

    /// <summary>
    /// Move that also clears the source, for fields and non-<c>using</c> locals. Works for owned structs too
    /// (<c>Own.Take(ref _buffer)</c> on an <c>OwnedBuffer&lt;T&gt;</c> field), which are reset to <see langword="default"/>.
    /// </summary>
    /// <typeparam name="T">The value's type.</typeparam>
    /// <param name="location">The location to take the value from; set to <see langword="null"/> (or <see langword="default"/>).</param>
    /// <returns>The value previously stored in <paramref name="location"/>.</returns>
    public static T Take<[MoveSafe] T>(ref T? location)
    {
        var value = location!;
        location = default;
        return value;
    }

    /// <summary>
    /// Assignment that drops what it overwrites: stores <paramref name="value"/> in <paramref name="slot"/> (a field,
    /// an array element, a <c>ref</c> local), then disposes the value the slot held before, if any. The Keen# compiler
    /// lowers every assignment to an owned field or element to this, so the old value is dropped rather than leaked.
    /// </summary>
    /// <remarks>
    /// The new value is stored first, so the slot holds it even if disposing the old one throws. Disposing is a
    /// constrained <see cref="IDisposable.Dispose"/> call: an owned struct is not boxed, and an empty slot
    /// (<see langword="null"/>, or a <see langword="default"/> struct, whose <c>Dispose</c> does nothing) drops nothing.
    /// For Patina, <paramref name="value"/> moves into the call, which releases the old value itself.
    /// </remarks>
    /// <typeparam name="T">The owned type. Never copied, only moved, hence <see cref="MoveSafeAttribute"/>.</typeparam>
    /// <param name="slot">The location to overwrite. It may be empty, as a field is in a constructor.</param>
    /// <param name="value">The new value, moved into the slot.</param>
    public static void Replace<[MoveSafe] T>([AllowNull, NotNullIfNotNull(nameof(value))] ref T slot, [Owns] T value)
        where T : IDisposable?
    {
        var old = slot;
        slot = value;
        old?.Dispose();
    }

    /// <summary>
    /// Move to an owner Patina cannot see (a background handler, a framework container, a native callback) that
    /// will release the value. Returns <paramref name="value"/> so it can be passed inline; the source is dead
    /// afterwards, so using it again is reported.
    /// </summary>
    /// <typeparam name="T">The value's type.</typeparam>
    /// <param name="value">The value whose ownership leaves.</param>
    /// <returns><paramref name="value"/>, now owned elsewhere.</returns>
    public static T Escape<[MoveSafe] T>(T value) => value;

    /// <summary>
    /// Take ownership of a value from an API that does not declare it (no <c>[return: Owned]</c>, no manifest
    /// entry). Patina tracks the result as owned. Prefer declaring ownership on the API when you can: one
    /// declaration covers every caller.
    /// </summary>
    /// <typeparam name="T">The value's type.</typeparam>
    /// <param name="value">The value whose ownership the caller takes.</param>
    /// <returns><paramref name="value"/>, now owned by the caller.</returns>
    public static T Claim<[MoveSafe] T>(T value) => value;

    /// <summary>
    /// Deliberate leak: nobody will release the value (a process-lifetime singleton, a handle the OS reclaims at
    /// exit). The value stays usable; releasing it later contradicts the intent and is reported.
    /// </summary>
    /// <typeparam name="T">The value's type.</typeparam>
    /// <param name="value">The value to leak.</param>
    public static void Forget<[MoveSafe] T>(T value)
    {
    }
}
