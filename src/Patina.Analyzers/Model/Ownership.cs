using System.Collections.Immutable;

namespace Patina.Analyzers.Model;

/// <summary>What a caller receives from a method's return value.</summary>
internal enum ReturnOwnership : byte
{
    /// <summary>A borrow (or an untracked value): the caller must not release it.</summary>
    Borrowed,

    /// <summary>
    /// The caller owns the value and must release it or give it away. A pool rental is owned too (the manifest's
    /// <c>returns=rental</c>); which pool it goes back to is <c>PoolIdentity</c>'s concern.
    /// </summary>
    Owned,
}

/// <summary>What a method does with the value passed to one of its parameters.</summary>
internal enum ParameterOwnershipKind : byte
{
    /// <summary>The callee only uses the value for the duration of the call.</summary>
    Borrows,

    /// <summary>The callee takes ownership; the caller's variable is given away.</summary>
    Owns,

    /// <summary>The callee releases the value: disposes it, or returns a rental to its pool (<c>releases-rental</c>).</summary>
    Releases,

    /// <summary>Ownership passes unless the named boolean argument is <see langword="true"/>.</summary>
    OwnsUnless,

    /// <summary>Ownership passes only if the named boolean argument is <see langword="true"/>.</summary>
    OwnsIf,

    /// <summary>Ownership passes only when the method returns <see cref="ParameterOwnership.WhenReturns"/> (<c>[OwnsWhen(bool)]</c>).</summary>
    OwnsWhen,

    /// <summary>
    /// An <c>out</c> parameter whose value the caller receives ownership of (<c>[Owned] out</c>, manifest <c>argN=owned</c>);
    /// for a method returning <see langword="bool"/>, only when it returns true.
    /// </summary>
    OwnedOut,
}

/// <summary>Ownership behavior of one parameter.</summary>
internal readonly struct ParameterOwnership
{
    public static readonly ParameterOwnership Borrows = new(ParameterOwnershipKind.Borrows);

    public ParameterOwnership(ParameterOwnershipKind kind, string? conditionParameter = null, bool whenReturns = false)
    {
        Kind = kind;
        ConditionParameter = conditionParameter;
        WhenReturns = whenReturns;
    }

    public ParameterOwnershipKind Kind { get; }

    /// <summary>For <see cref="ParameterOwnershipKind.OwnsUnless"/> and <see cref="ParameterOwnershipKind.OwnsIf"/>, the controlling parameter.</summary>
    public string? ConditionParameter { get; }

    /// <summary>For <see cref="ParameterOwnershipKind.OwnsWhen"/>, the return value that means ownership passed.</summary>
    public bool WhenReturns { get; }
}

/// <summary>The resolved ownership behavior of a method, from attributes, the manifest, and default conventions.</summary>
internal sealed class MethodOwnership
{
    public MethodOwnership(
        ReturnOwnership returns,
        bool returnIsAwaited,
        bool releasesReceiver,
        ImmutableArray<ParameterOwnership> parameters,
        bool returnDeclaredBorrowed = false,
        bool allocatedFromReceiver = false,
        bool invalidatesBorrows = false,
        bool consumesReceiver = false,
        bool returnsReceiver = false,
        int allocatedFromParameter = -1)
    {
        AllocatedFromParameter = allocatedFromParameter;
        Consuming = consumesReceiver;
        ReturnsReceiver = returnsReceiver;
        AllocatedFromReceiver = allocatedFromReceiver;
        InvalidatesBorrows = invalidatesBorrows;
        Returns = returns;
        ReturnIsAwaited = returnIsAwaited;
        ReleasesReceiver = releasesReceiver;
        Parameters = parameters;
        ReturnDeclaredBorrowed = returnDeclaredBorrowed;
    }

    /// <summary>
    /// The return is borrowed by explicit declaration (<c>[return: Borrowed]</c>, a <c>[Borrowed]</c> property, or a
    /// manifest <c>returns=borrowed</c>), not merely by convention. Claiming such a value contradicts the API (PAT018).
    /// </summary>
    public bool ReturnDeclaredBorrowed { get; }

    /// <summary>
    /// The return is <c>[AllocatedFrom]</c>: the caller owns a value allocated from the receiver, which must outlive
    /// it (PAT025).
    /// </summary>
    public bool AllocatedFromReceiver { get; }

    /// <summary>
    /// For <c>[return: AllocatedFrom(nameof(pool))]</c>: the ordinal of the parameter whose argument is the allocator
    /// (PAT025 judges the value against it, as against a receiver); -1 otherwise.
    /// </summary>
    public int AllocatedFromParameter { get; }

    /// <summary>
    /// The method is <c>[InvalidatesBorrows]</c>: every view into the receiver becomes invalid, but the receiver is
    /// not released (an arena's <c>Reset()</c>).
    /// </summary>
    public bool InvalidatesBorrows { get; }

    /// <summary>
    /// The method is <c>[Consuming]</c>: calling it gives the receiver to the method, which becomes responsible
    /// for it. Never set together with <see cref="ReturnsReceiver"/> (that combination is PAT031; <c>[return: This]</c> wins).
    /// </summary>
    public bool Consuming { get; }


    /// <summary>
    /// The method is <c>[return: This]</c>: the result is the receiver, owned when the receiver is an owned temporary
    /// and a borrow of it otherwise. <see cref="Returns"/> is then <see cref="ReturnOwnership.Borrowed"/>; the call
    /// site decides.
    /// </summary>
    public bool ReturnsReceiver { get; }

    /// <summary>Ownership of the returned value.</summary>
    public ReturnOwnership Returns { get; }

    /// <summary>
    /// True when the method returns <c>Task&lt;T&gt;</c> or <c>ValueTask&lt;T&gt;</c>, so <see cref="Returns"/>
    /// applies to the awaited result rather than to the task itself.
    /// </summary>
    public bool ReturnIsAwaited { get; }

    /// <summary>Calling the method releases its receiver (<c>Dispose</c>, <c>Close</c>, <c>[Releases]</c>).</summary>
    public bool ReleasesReceiver { get; }

    /// <summary>Per-parameter ownership, indexed by parameter ordinal.</summary>
    public ImmutableArray<ParameterOwnership> Parameters { get; }

    public ParameterOwnership GetParameter(int ordinal)
        => ordinal >= 0 && ordinal < Parameters.Length ? Parameters[ordinal] : ParameterOwnership.Borrows;
}

/// <summary>Which <c>IDisposable</c> types are tracked beyond <c>[Owned]</c> and manifest types.</summary>
internal enum DisposableTracking : byte
{
    /// <summary>Only <c>[Owned]</c> and manifest types.</summary>
    OptIn,

    /// <summary>Also every disposable type declared in the current compilation (the default).</summary>
    Source,

    /// <summary>Every <c>IDisposable</c>/<c>IAsyncDisposable</c> (<c>patina.track_all_disposables = true</c>).</summary>
    All,
}

/// <summary>The explicit ownership operations on <c>Patina.Own</c>.</summary>
internal enum OwnHelper : byte
{
    None,
    Give,
    Take,
    Escape,
    Claim,
    Forget,
}
