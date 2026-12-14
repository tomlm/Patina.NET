using Microsoft.CodeAnalysis;

namespace Patina.Analyzers;

/// <summary>The Patina diagnostic catalog. Rule pages live in docs/rules/PATnnn.md.</summary>
internal static class Descriptors
{
    public const string Category = "Ownership";

    /// <summary>PAT001 property: "true" when the value is moved or handed off on some path (prefer try/finally to 'using').</summary>
    public const string MovedProperty = "Patina.Moved";

    /// <summary>PAT001 property: "true" for a leak at function exit (the location is the declaration).</summary>
    public const string ExitProperty = "Patina.Exit";

    /// <summary>PAT004 property: "true" when the value was released on every path (removing this release is safe).</summary>
    public const string DefiniteProperty = "Patina.Definite";

    /// <summary>PAT006 property: the Dispose entry point that misses the member, or absent when the type has none.</summary>
    public const string EntryProperty = "Patina.Entry";

    /// <summary>On PAT011: the expression of the pool the value was rented from.</summary>
    public const string PoolProperty = "Patina.Pool";

    private const string HelpRoot = "https://github.com/tomlm/Patina.NET/blob/main/docs/rules/";

    public static readonly DiagnosticDescriptor PAT001_MayLeak = Create(
        "PAT001",
        "Owned value may leak",
        "'{0}' may leak: the value it owns is not released, moved, or returned on every path",
        DiagnosticSeverity.Warning,
        "An owned local is still Live on some path to method exit, or is overwritten while Live. Release it with 'using', move it with Own.Move, or mark a deliberate leak with Own.Forget.");

    public static readonly DiagnosticDescriptor PAT002_UseAfterMoveOrRelease = Create(
        "PAT002",
        "Use after move or release",
        "'{0}' is used after it was {1}",
        DiagnosticSeverity.Error,
        "The variable is read after its value was moved to a new owner or released on every path that reaches this use.");

    public static readonly DiagnosticDescriptor PAT003_PossibleUseAfterMoveOrRelease = Create(
        "PAT003",
        "Possible use after move or release",
        "'{0}' may be used after it was {1}",
        DiagnosticSeverity.Warning,
        "The variable is read after its value was moved to a new owner or released on some path that reaches this use.");

    public static readonly DiagnosticDescriptor PAT004_DoubleRelease = Create(
        "PAT004",
        "Double release",
        "'{0}' may already have been released",
        DiagnosticSeverity.Error,
        "The value is released again after it was already released on some path. For pooled buffers this corrupts the pool.");

    public static readonly DiagnosticDescriptor PAT005_EscapesToUnownedStorage = Create(
        "PAT005",
        "Owned value escapes to unowned storage",
        "'{0}' escapes to {1}, which does not own it; mark the destination [Owns] or use Own.Escape",
        DiagnosticSeverity.Warning,
        "An owned value is stored in a field, static, collection, or boxed copy that is not marked [Owns], or is captured by a lambda that keeps it, so nothing is responsible for releasing it.");

    public static readonly DiagnosticDescriptor PAT006_OwnedMemberNotReleased = Create(
        "PAT006",
        "Owned field not released",
        "'{0}' is [Owns], but {1}",
        DiagnosticSeverity.Warning,
        "A type that owns a field or property must release it on every path of Dispose/DisposeAsync (directly or through a method of the type that Dispose calls), and must have a Dispose method at all.");

    public static readonly DiagnosticDescriptor PAT007_BorrowedValueReleased = Create(
        "PAT007",
        "Borrowed value released",
        "'{0}' is borrowed, so this method must not release it; mark it [Owns] if it takes ownership",
        DiagnosticSeverity.Warning,
        "Unannotated parameters and non-[Owns] fields are borrows: the caller or another object still owns them and will release them again.");

    public static readonly DiagnosticDescriptor PAT008_OwnershipDiscarded = Create(
        "PAT008",
        "Ownership discarded",
        "The owned value from '{0}' is discarded without being released",
        DiagnosticSeverity.Warning,
        "The result of an owned-returning call is ignored, used once as a temporary, or passed to a parameter that only borrows it, so nothing releases it. Keep it in a 'using' variable.");

    public static readonly DiagnosticDescriptor PAT009_MoveOutOfUsing = Create(
        "PAT009",
        "Move out of a using variable",
        "'{0}' is declared with 'using' and will be disposed at the end of its scope, but ownership moves out of that scope here",
        DiagnosticSeverity.Error,
        "Returning, storing, or handing a 'using' local to a new owner that outlives the scope gives away a value that is about to be disposed. Remove 'using' and dispose it on the paths that keep it.");

    public static readonly DiagnosticDescriptor PAT010_ImplicitCopy = Create(
        "PAT010",
        "Implicit copy of owned value",
        "'{0}' moves ownership implicitly; write Own.Move({0}) to make the move explicit",
        DiagnosticSeverity.Warning,
        "Assigning an owned local to another variable, or passing it to a parameter that takes ownership, moves the value. Own.Move makes the move visible at the call site.");

    public static readonly DiagnosticDescriptor PAT011_WrongPool = Create(
        "PAT011",
        "Rental returned to a different pool",
        "'{0}' was rented from '{1}' but is returned to '{2}'",
        DiagnosticSeverity.Error,
        "A pooled buffer must go back to the pool it came from; returning it elsewhere corrupts both pools.");

    public static readonly DiagnosticDescriptor PAT012_MoveInLoop = Create(
        "PAT012",
        "Owned value moved inside a loop",
        "'{0}' is moved inside a loop but assigned outside it, so a later iteration moves a value it no longer owns",
        DiagnosticSeverity.Error,
        "A move in a loop body of a variable assigned outside the loop runs again on the next iteration, after ownership has already left.");

    public static readonly DiagnosticDescriptor PAT013_AsyncReleasedSynchronously = Create(
        "PAT013",
        "Async-disposable owned field released synchronously",
        "'{0}' is async-disposable but the generated Dispose releases it synchronously; declare 'public partial ValueTask DisposeAsync();' to release it asynchronously",
        DiagnosticSeverity.Info,
        "Only Dispose is generated for this type, so an [Owns] field that supports DisposeAsync is disposed synchronously.");

    public static readonly DiagnosticDescriptor PAT014_CannotGenerateDispose = Create(
        "PAT014",
        "Generated Dispose cannot be produced",
        "Patina cannot generate {0} for '{1}': {2}",
        DiagnosticSeverity.Error,
        "A type asked for generated disposal (a partial Dispose/DisposeAsync declaration or [Owned(AutoDispose = true)]) but is not partial, has no [Owns] fields, or cannot chain to its base type.");

    public static readonly DiagnosticDescriptor PAT015_InvalidReleaseMember = Create(
        "PAT015",
        "Invalid release member",
        "[Owns({1} = \"{2}\")] on '{0}' must name {3}",
        DiagnosticSeverity.Error,
        "The Pool or Release named on an [Owns] field does not exist or has the wrong shape, so the generated Dispose cannot release the field.");

    public static readonly DiagnosticDescriptor PAT016_NoReleaseMethod = Create(
        "PAT016",
        "Owned field has no known release method",
        "Generated Dispose cannot release '{0}' of type '{1}': {2}",
        DiagnosticSeverity.Warning,
        "The [Owns] field's type is not IDisposable, IAsyncDisposable, a pooled array, or native memory, and no [Owns(Release = ...)] method is named, so generated disposal skips it.");

    public static readonly DiagnosticDescriptor PAT017_ForgottenReleased = Create(
        "PAT017",
        "Forgotten value released",
        "'{0}' was marked with Own.Forget (never released), but it is released here; remove the release or the Own.Forget",
        DiagnosticSeverity.Warning,
        "Own.Forget declares a deliberate leak: the value stays usable and nobody releases it. Releasing it afterwards contradicts that.");

    public static readonly DiagnosticDescriptor PAT018_ContradictoryClaim = Create(
        "PAT018",
        "Ownership claimed from an owner",
        "Own.Claim cannot take '{0}': {1}",
        DiagnosticSeverity.Warning,
        "Own.Claim asserts that an API handed over ownership without declaring it. Claiming a value that is declared borrowed, a borrowed parameter, or a field contradicts what Patina knows: something else still owns it, so releasing the claimed value would release it twice.");

    public static readonly DiagnosticDescriptor PAT019_UnverifiedAssertion = Create(
        "PAT019",
        "Unverified ownership assertion",
        "Unverified ownership assertion: {0}",
        DiagnosticSeverity.Info,
        "Marks every ownership assertion Patina takes on trust: Own.Claim, and Own.Move into a parameter that does not declare ownership. Not a bug; raise the severity to review or forbid them, as a Rust codebase audits 'unsafe'.");

    public static readonly DiagnosticDescriptor PAT021_ViewOutlivesOwner = Create(
        "PAT021",
        "Borrow outlives its owner",
        "'{0}' is released while {1} has escaped (returned, stored, or run later) and may still use it",
        DiagnosticSeverity.Warning,
        "A Span, Memory, ArraySegment, or pointer into an owned buffer, or a lambda that captured an owned value, was handed somewhere that can outlive this method (returned, stored, subscribed, or run later without being awaited), and then the owner was released or returned to its pool. Whoever holds the view or runs the lambda now uses something that is gone.");

    public static readonly DiagnosticDescriptor PAT023_StoredValueGivenAway = Create(
        "PAT023",
        "Value held by an owner released or moved",
        "'{0}' was stored in {1}, which owns it now, so it must not be {2} here",
        DiagnosticSeverity.Warning,
        "Storing a value in an [Owns] field or [Owns] collection of this object hands ownership to the object; the variable keeps a borrow, usable while the object holds the value. Releasing it, or handing it to another owner, releases it twice: here, and again when the object is disposed. Take it out of the owner first.");

    public static readonly DiagnosticDescriptor PAT024_OwnedStructCopiedToBorrower = Create(
        "PAT024",
        "Owned struct copied into a borrowing parameter",
        "'{0}' is copied into '{1}', which can change its copy; if the copy grows or is cleared there, '{0}' keeps pointing at storage that was given back. Pass it by ref, or with [Owns] to hand it over.",
        DiagnosticSeverity.Info,
        "An owned struct shares its storage with every copy. Passing one by value (or in) to a parameter that only borrows it gives the callee a copy; if the struct has members that change it, such as PooledList<T>.Add growing into a new rental and returning the old one, the callee can return storage the caller still uses. Pass it by ref, or hand it over with an [Owns] parameter.");

    public static readonly DiagnosticDescriptor PAT025_AllocationOutlivesAllocator = Create(
        "PAT025",
        "Allocation outlives its allocator",
        "'{0}' is released while {1}",
        DiagnosticSeverity.Warning,
        "A value returned by an [AllocatedFrom] method (a pool's New()) lives in memory its allocator owns. Releasing the allocator while the value is still live, or after the value was returned, stored, or handed to another owner, leaves the value pointing into freed memory. Release the value first: 'using' declarations are disposed in reverse order, so declare the allocator before what is allocated from it.");

    public static readonly DiagnosticDescriptor PAT026_OwnedTypeInCopyingGeneric = Create(
        "PAT026",
        "Owned type passed to a copying generic",
        "'{0}' is {1}, but '{2}' may copy its '{3}'; use a generic whose type parameter is [MoveSafe]",
        DiagnosticSeverity.Warning,
        "Generic code assumes it can copy a value of a type parameter freely: List<T> copies elements when it grows, Dictionary<TKey, TValue> on rehash, LINQ into its iterators. An [Owned] type used there gets a second owner. Use a generic that declares the type parameter [MoveSafe] (it only moves values), or pass the value by ref.");

    public static readonly DiagnosticDescriptor PAT027_InvalidConsumesThis = Create(
        "PAT027",
        "Invalid [ConsumesThis] method",
        "[ConsumesThis] on '{0}' has no effect: {1}",
        DiagnosticSeverity.Error,
        "[ConsumesThis] moves the receiver into an instance method. A static method has no receiver, and a method of a type Patina does not track ([Owned], disposable, or a manifest type) has no owner to move from.");

    public static readonly DiagnosticDescriptor PAT028_ConsumedReceiverIsBorrowed = Create(
        "PAT028",
        "[ConsumesThis] called on a borrowed receiver",
        "'{0}' consumes its receiver ([ConsumesThis]), but {1}",
        DiagnosticSeverity.Warning,
        "A [ConsumesThis] method takes ownership of its receiver, so the receiver must be owned here: an owned local, a temporary, or a field moved out first with Own.Take. A parameter this method only borrows, a field still held by its object, 'this' in a method that borrows it, or the result of a [ReturnsThis] call on a variable (a borrow of that variable) still belongs to someone else, who will use or release it again.");

    public static readonly DiagnosticDescriptor PAT029_ReturnsThisViolated = Create(
        "PAT029",
        "[ReturnsThis] method does not return its receiver",
        "[ReturnsThis] method '{0}' {1}",
        DiagnosticSeverity.Error,
        "A [ReturnsThis] method must be an instance method whose return type is its containing type (or a base type or interface of it), and every return must be 'return this;' or '=> this'. Callers rely on the result being the receiver: an owned temporary stays owned through the call, and a variable's result is only a borrow.");

    public static readonly DiagnosticDescriptor PAT030_ReturnsThisNotSatisfied = Create(
        "PAT030",
        "Override does not satisfy [ReturnsThis]",
        "'{0}' {1} '{2}', which is [ReturnsThis], but returns '{3}'; mark it [ReturnsThis] and return 'this' on every path",
        DiagnosticSeverity.Error,
        "An override or interface implementation of a [ReturnsThis] method is called through the base declaration, so callers treat its result as the receiver. It must return 'this' on every path; mark it [ReturnsThis] to state the contract where it is implemented.");

    public static readonly DiagnosticDescriptor PAT031_ConsumesThisAndReturnsThis = Create(
        "PAT031",
        "[ConsumesThis] and [ReturnsThis] on the same method",
        "'{0}' is marked both [ConsumesThis] and [ReturnsThis]; a method that returns its receiver hands ownership straight back, so remove [ConsumesThis]",
        DiagnosticSeverity.Error,
        "[ConsumesThis] says the method takes ownership of its receiver, and [ReturnsThis] says it returns the receiver to the caller with the ownership it had. Both cannot hold; Patina applies [ReturnsThis] and ignores [ConsumesThis].");

    public static readonly DiagnosticDescriptor PAT032_ArenaObjectEscapes = Create(
        "PAT032",
        "Arena object escapes its region",
        "{0} belongs to {1} and can't {2}",
        DiagnosticSeverity.Error,
        "An [ArenaObject] value lives in its arena's region: the block that owns the arena (or the try block whose finally resets it), the lifetime of the instance that owns a class-scoped arena, or, for a parameter, its caller's region. Arena objects can be shared freely, but they can't leave their arena: storing one in a static, in a heap object, or in an object from an outer region, returning it past its region, passing it to a parameter that may keep it, or letting a lambda that may run later capture it leaves a reference to memory the arena reuses or frees. Objects from an inner region may point to objects from an outer one, never the reverse.");

    public static readonly DiagnosticDescriptor PAT033_ArenaObjectUsedAfterAwait = Create(
        "PAT033",
        "Borrowed arena object used after await",
        "{0} belongs to {1} and is used after the 'await' on line {2}: the caller may reset or release its arena while this method is suspended. Use it before the first 'await', or allocate from an arena this method owns",
        DiagnosticSeverity.Error,
        "An async method returns to its caller at its first 'await' that doesn't complete synchronously. The caller then goes on, and may reset or dispose the arena that an [ArenaObject] parameter (or 'this') came from before the method resumes. Arenas the method owns itself stay alive across its awaits.");

    public static readonly DiagnosticDescriptor PAT034_InvalidRegionAnnotation = Create(
        "PAT034",
        "Invalid region annotation",
        "{0}",
        DiagnosticSeverity.Error,
        "[return: RegionOf] and [StoredIn] name the receiver (no argument) or a parameter of the method (nameof(parameter)). A static method has no receiver, and a name that matches no parameter ties the value to nothing.");

    public static readonly DiagnosticDescriptor PAT035_ArenaObjectUsedAfterReset = Create(
        "PAT035",
        "Arena object used after its arena was reset",
        "{0} belongs to {1} and is used after '{2}' on line {3} freed it. Use it before the reset, or allocate it again after",
        DiagnosticSeverity.Error,
        "A call to an [InvalidatesBorrows] method of an arena (its Reset()), or its release (Dispose()), ends the arena's region early: every object allocated from it before the call is freed and may be handed out again. Using such an object afterwards reads memory that now belongs to something else. The check follows the code's order within a method, including a loop's next iteration.");

    public static readonly DiagnosticDescriptor PAT900_InvalidManifestEntry = Create(
        "PAT900",
        "Invalid ownership manifest entry",
        "Ownership manifest entry ignored: {0}",
        DiagnosticSeverity.Warning,
        "A line in a *.patina.txt ownership manifest could not be parsed, so Patina ignores it.");

    private static DiagnosticDescriptor Create(string id, string title, string message, DiagnosticSeverity severity, string description)
        => new(id, title, message, Category, severity, isEnabledByDefault: true, description: description, helpLinkUri: HelpRoot + id + ".md");
}
