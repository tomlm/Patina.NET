using System;

namespace Patina;

/// <summary>
/// The code makes no GC heap allocations, and Patina proves it at compile time: a <c>new</c> of a reference type, an
/// array, boxing, a string built at run time, a capturing lambda, a <c>params</c> array, or a call to anything not known
/// to be allocation-free is a build error (PAT051-PAT054). It is a contract: a later change that allocates here fails
/// the build. Code without it is untouched, so startup and control-plane code allocate freely.
/// </summary>
/// <remarks>
/// <para>
/// On a method, constructor, local function or accessor it covers that body; on a property, indexer or event, its
/// accessors; on a type, every member it declares (and, on an interface, every implementation of its members); on the
/// assembly, every member. <c>[NoGC(false)]</c> opts a member or type out of an enclosing <c>[NoGC]</c>.
/// </para>
/// <para>
/// The failure path is exempt: anything inside a <c>throw</c>. So are Patina.Runtime's allocators
/// (<c>ArrayPool&lt;T&gt;.New</c>, <c>ObjectPool&lt;T&gt;.New</c>, <c>Arena</c>), which may allocate while they grow to their
/// working size: <c>[NoGC]</c> means no allocations once warmed up, which Patina.Testing's <c>AllocationAssert.None</c>
/// checks at run time.
/// </para>
/// <para>
/// A method with <c>[NoGC]</c> is allocation-free for its callers in any assembly; without it, only code in the same
/// assembly sees what its body implies. A virtual or interface member called from <c>[NoGC]</c> code must itself be
/// <c>[NoGC]</c>, and every override or implementation of it is checked.
/// </para>
/// </remarks>
[AttributeUsage(
    AttributeTargets.Assembly | AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Interface
    | AttributeTargets.Method | AttributeTargets.Constructor | AttributeTargets.Property | AttributeTargets.Event,
    Inherited = false,
    AllowMultiple = false)]
public sealed class NoGCAttribute : Attribute
{
    /// <summary>Marks the code allocation-free.</summary>
    public NoGCAttribute()
        : this(true)
    {
    }

    /// <summary>Marks the code allocation-free, or with <see langword="false"/>, opts it out of an enclosing <c>[NoGC]</c>.</summary>
    /// <param name="enabled">Whether the code must be allocation-free.</param>
    public NoGCAttribute(bool enabled)
    {
        Enabled = enabled;
    }

    /// <summary>Whether the code must be allocation-free; <see langword="false"/> opts out of an enclosing <c>[NoGC]</c>.</summary>
    public bool Enabled { get; }
}
