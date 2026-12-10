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
    public static T Move<T>(T value) => value;

    /// <summary>Move that also clears the source, for fields and non-<c>using</c> locals.</summary>
    /// <typeparam name="T">The value's type.</typeparam>
    /// <param name="location">The location to take the value from; set to <see langword="null"/>.</param>
    /// <returns>The value previously stored in <paramref name="location"/>.</returns>
    public static T Take<T>(ref T? location)
        where T : class
    {
        var value = location!;
        location = null;
        return value;
    }

    /// <summary>
    /// Ownership deliberately handed to something Patina cannot see (GC and finalizer, a framework
    /// container, a native callback). The analyzer stops tracking the value.
    /// </summary>
    /// <typeparam name="T">The value's type.</typeparam>
    /// <param name="value">The value whose ownership escapes.</param>
    public static void Escape<T>(T value)
    {
    }

    /// <summary>Deliberate leak, for example a process-lifetime singleton. The analyzer stops tracking the value.</summary>
    /// <typeparam name="T">The value's type.</typeparam>
    /// <param name="value">The value to leak.</param>
    public static void Forget<T>(T value)
    {
    }
}
