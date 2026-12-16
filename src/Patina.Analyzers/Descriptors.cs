using Microsoft.CodeAnalysis;

namespace Patina.Analyzers;

/// <summary>The Patina diagnostic catalog. Rule pages live in docs/rules/PATnnn.md.</summary>
internal static class Descriptors
{
    public const string Category = "Ownership";

    /// <summary>PAT001 property: "true" when the value is given away or handed off on some path (prefer try/finally to 'using').</summary>
    public const string GivenProperty = "Patina.Given";

    /// <summary>PAT001 property: "true" for a leak at function exit (the location is the declaration).</summary>
    public const string ExitProperty = "Patina.Exit";

    /// <summary>PAT004 property: "true" when the value was released on every path (removing this release is safe).</summary>
    public const string DefiniteProperty = "Patina.Definite";

    /// <summary>PAT006 property: the Dispose entry point that misses the member, or absent when the type has none.</summary>
    public const string EntryProperty = "Patina.Entry";

    /// <summary>
    /// On a PAT032 that a <c>[Borrowed]</c> parameter would answer: the parameter, as its method's documentation ID, '|', and
    /// its ordinal. The fix marks exactly that one, not whichever argument encloses the node.
    /// </summary>
    public const string BorrowableParameterProperty = "Patina.BorrowableParameter";

    /// <summary>On PAT011: the expression of the pool the value was rented from.</summary>
    public const string PoolProperty = "Patina.Pool";

    /// <summary>
    /// On PAT028: why the receiver is a borrow, when a fix can say what to do. <see cref="BorrowKindChain"/>: the root of a
    /// <c>[return: This]</c> chain is a local, at the diagnostic's additional location. <see cref="BorrowKindParameter"/>: a
    /// parameter that isn't <c>[Owns]</c>.
    /// </summary>
    public const string BorrowKindProperty = "Patina.Borrow";

    public const string BorrowKindChain = "chain";

    public const string BorrowKindParameter = "parameter";

    private const string HelpRoot = "https://github.com/tomlm/Patina.NET/blob/main/docs/rules/";

    public static readonly DiagnosticDescriptor PAT001_MayLeak = Create(
        "PAT001",
        "Owned value may leak",
        "'{0}' may leak: the value it owns is not released, given away, or returned on every path",
        DiagnosticSeverity.Warning,
        "An owned local is still Live on some path to method exit, or is overwritten while Live. Release it with 'using', give it away with Own.Give, or mark a deliberate leak with Own.Forget.");

    public static readonly DiagnosticDescriptor PAT002_UseAfterGiveOrRelease = Create(
        "PAT002",
        "Use after give or release",
        "'{0}' is used after it was {1}",
        DiagnosticSeverity.Error,
        "The variable is read after its value was given to a new owner or released on every path that reaches this use.");

    public static readonly DiagnosticDescriptor PAT003_PossibleUseAfterGiveOrRelease = Create(
        "PAT003",
        "Possible use after give or release",
        "'{0}' may be used after it was {1}",
        DiagnosticSeverity.Warning,
        "The variable is read after its value was given to a new owner or released on some path that reaches this use.");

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
        "A type that owns a field or property must release it on every path of Dispose/DisposeAsync (directly or through a method of the type that Dispose calls), and must have a Dispose method at all. Declaring ': IDisposable' on a partial type with no Dispose of its own makes Patina generate one that releases every [Owns] member.");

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

    public static readonly DiagnosticDescriptor PAT009_GiveAwayUsing = Create(
        "PAT009",
        "Giving away a using variable",
        "'{0}' is declared with 'using' and will be disposed at the end of its scope, but ownership leaves that scope here",
        DiagnosticSeverity.Error,
        "Returning, storing, or handing a 'using' local to a new owner that outlives the scope gives away a value that is about to be disposed. Remove 'using' and dispose it on the paths that keep it.");

    public static readonly DiagnosticDescriptor PAT010_ImplicitCopy = Create(
        "PAT010",
        "Implicit copy of owned value",
        "'{0}' {1}",
        DiagnosticSeverity.Warning,
        "Assigning an owned local to another variable, or passing it to a parameter that takes ownership, gives the value away; Own.Give makes that visible at the call site. Copying an owned struct out of an element (a ref-returning indexer or method, a span or array element) into a variable makes a second owner of one value; take a reference to it, or move it out with Own.Take.");

    public static readonly DiagnosticDescriptor PAT011_WrongPool = Create(
        "PAT011",
        "Rental returned to a different pool",
        "'{0}' was rented from '{1}' but is returned to '{2}'",
        DiagnosticSeverity.Error,
        "A pooled buffer must go back to the pool it came from; returning it elsewhere corrupts both pools.");

    public static readonly DiagnosticDescriptor PAT012_GiveInLoop = Create(
        "PAT012",
        "Owned value given away inside a loop",
        "'{0}' is given away inside a loop but assigned outside it, so a later iteration gives away a value it no longer owns",
        DiagnosticSeverity.Error,
        "Giving away, in a loop body, a variable assigned outside the loop happens again on the next iteration, after ownership has already left.");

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
        "A type asked for generated disposal (': IDisposable' or ': IAsyncDisposable' with no Dispose of its own, a partial Dispose/DisposeAsync declaration, or [Owns] members on a type derived from a disposable base) but is not partial, has nothing to release, or cannot chain to its base type.");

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
        "Marks every ownership assertion Patina takes on trust: Own.Claim, and Own.Give into a parameter that does not declare ownership. Not a bug; raise the severity to review or forbid them, as a Rust codebase audits 'unsafe'.");

    public static readonly DiagnosticDescriptor PAT021_ViewOutlivesOwner = Create(
        "PAT021",
        "Borrow outlives its owner",
        "'{0}' is released while {1} has escaped (returned, stored, or run later) and may still use it",
        DiagnosticSeverity.Warning,
        "A Span, Memory, ArraySegment, or pointer into an owned buffer, or a lambda that captured an owned value, was handed somewhere that can outlive this method (returned, stored, subscribed, or run later without being awaited), and then the owner was released or returned to its pool. Whoever holds the view or runs the lambda now uses something that is gone.");

    public static readonly DiagnosticDescriptor PAT023_StoredValueGivenAway = Create(
        "PAT023",
        "Value held by an owner released or given away",
        "'{0}' was stored in {1}, which owns it now, so it must not be {2} here",
        DiagnosticSeverity.Warning,
        "Storing a value in an [Owns] field or [Owns] collection of this object hands ownership to the object; the variable keeps a borrow, usable while the object holds the value. Releasing it, or handing it to another owner, releases it twice: here, and again when the object is disposed. Take it out of the owner first.");

    public static readonly DiagnosticDescriptor PAT024_OwnedStructCopiedToBorrower = Create(
        "PAT024",
        "Owned struct copied into a borrowing parameter",
        "'{0}' is copied into '{1}', which can change its copy; if the copy grows or is cleared there, '{0}' keeps pointing at storage that was given back. Pass it by ref, or with [Owns] to hand it over.",
        DiagnosticSeverity.Info,
        "An owned struct shares its storage with every copy. Passing one by value (or in) to a parameter that only borrows it gives the callee a copy; if the struct has members that change it, such as a list's Add growing into a new array and returning the old one to its pool, the callee can return storage the caller still uses. Pass it by ref, or hand it over with an [Owns] parameter.");

    public static readonly DiagnosticDescriptor PAT025_AllocationOutlivesAllocator = Create(
        "PAT025",
        "Allocation outlives its allocator",
        "'{0}' is released while {1}",
        DiagnosticSeverity.Warning,
        "A value returned by an [AllocatedFrom] method (a pool's New()) lives in memory its allocator owns. Releasing the allocator while the value is still live, or after the value was returned, stored, or handed to another owner, leaves the value pointing into freed memory. Release the value first: 'using' declarations are disposed in reverse order, so declare the allocator before what is allocated from it.");

    public static readonly DiagnosticDescriptor PAT026_OwnedTypeInCopyingGeneric = Create(
        "PAT026",
        "Owned type passed to a copying generic",
        "'{0}' is {1}, but '{2}' may copy its '{3}'; use a generic whose type parameter is [NoCopy]",
        DiagnosticSeverity.Warning,
        "Generic code assumes it can copy a value of a type parameter freely: List<T> copies elements when it grows, Dictionary<TKey, TValue> on rehash, LINQ into its iterators. An [Owned] type used there gets a second owner. Use a generic that declares the type parameter [NoCopy] (it never copies values), or pass the value by ref.");

    public static readonly DiagnosticDescriptor PAT027_InvalidConsuming = Create(
        "PAT027",
        "Invalid [Consuming] method",
        "[Consuming] on '{0}' has no effect: {1}",
        DiagnosticSeverity.Error,
        "[Consuming] gives the receiver to an instance method. A static method has no receiver, and a method of a type Patina does not track ([Owned], disposable, or a manifest type) has no owner to give it.");

    public static readonly DiagnosticDescriptor PAT028_ConsumedReceiverIsBorrowed = Create(
        "PAT028",
        "[Consuming] called on a borrowed receiver",
        "'{0}' takes ownership of its receiver ([Consuming]), but {1}",
        DiagnosticSeverity.Warning,
        "A [Consuming] method takes ownership of its receiver, so the receiver must be owned here: an owned local, a temporary, or a field taken out first with Own.Take. A parameter this method only borrows, a field still held by its object, 'this' in a method that borrows it, or the result of a [return: This] call on a variable (a borrow of that variable) still belongs to someone else, who will use or release it again.");

    public static readonly DiagnosticDescriptor PAT029_ReturnsReceiverViolated = Create(
        "PAT029",
        "[return: This] method does not return its receiver",
        "[return: This] method '{0}' {1}",
        DiagnosticSeverity.Error,
        "A [return: This] method must be an instance method whose return type is its containing type (or a base type or interface of it), and every return must be 'return this;' or '=> this'. Callers rely on the result being the receiver: an owned temporary stays owned through the call, and a variable's result is only a borrow.");

    public static readonly DiagnosticDescriptor PAT030_ReturnsReceiverNotSatisfied = Create(
        "PAT030",
        "Override does not satisfy [return: This]",
        "'{0}' {1} '{2}', which is [return: This], but returns '{3}'; mark it [return: This] and return 'this' on every path",
        DiagnosticSeverity.Error,
        "An override or interface implementation of a [return: This] method is called through the base declaration, so callers treat its result as the receiver. It must return 'this' on every path; mark it [return: This] to state the contract where it is implemented.");

    public static readonly DiagnosticDescriptor PAT031_ConsumingAndReturnsReceiver = Create(
        "PAT031",
        "[Consuming] and [return: This] on the same method",
        "'{0}' is marked both [Consuming] and [return: This]; a method that returns its receiver hands ownership straight back, so remove [Consuming]",
        DiagnosticSeverity.Error,
        "[Consuming] says the method takes ownership of its receiver, and [return: This] says it returns the receiver to the caller with the ownership it had. Both cannot hold; Patina applies [return: This] and ignores [Consuming].");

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

    public static readonly DiagnosticDescriptor PAT036_InvalidRecyclable = Create(
        "PAT036",
        "Invalid [Recyclable] type",
        "{0} type '{1}' {2}",
        DiagnosticSeverity.Error,
        "[Recyclable], or [ArenaObject] on a class, makes Patina generate the factories that take a recycled object from an arena or a pool and run the class's constructor on it. It applies to a concrete partial class (every containing type partial too) that code outside it can name: not a struct or ref struct (a value isn't handed out again), not an abstract or static class (the allocator creates objects of it), not a private or file-local type (the factories are top-level classes). The constructor runs through [UnsafeAccessor], which needs .NET 8, and .NET 9 for a generic class.");

    public static readonly DiagnosticDescriptor PAT037_RecyclableBaseHasFields = Create(
        "PAT037",
        "[Recyclable] base class has instance fields",
        "{0} type '{1}' derives from '{2}', which declares instance fields and isn't [Recyclable] or [ArenaObject]; mark '{2}' {0} (and partial) too, or derive from a class without fields",
        DiagnosticSeverity.Error,
        "A recycled object isn't zeroed again: before each construction the generated code sets every field the class declares to default, so a field the constructor doesn't assign doesn't keep the last user's value. It can do that for a base class only when the base is recyclable too, [Recyclable] or an [ArenaObject] class (its reset runs first). A base class with fields of its own that is neither would leave them as the last user left them.");

    public static readonly DiagnosticDescriptor PAT038_RecyclableHasNoConstructor = Create(
        "PAT038",
        "[Recyclable] type has no accessible constructor",
        "{0} type '{1}' has no public or internal constructor for the generated factories to run",
        DiagnosticSeverity.Error,
        "The generated arena.New<T>(...) and pool.New(...) factories run a constructor of the class on each recycled object, one pair per public or internal constructor, with the constructor's accessibility. A class whose constructors are all private or protected gets none.");

    public static readonly DiagnosticDescriptor PAT039_NewObjectSkipsConstructor = Create(
        "PAT039",
        "NewObject on a [Recyclable] type skips its constructor",
        "'{0}' hands out a {1} as its last user left it and skips the constructor; use '{2}'",
        DiagnosticSeverity.Warning,
        "NewObject is the allocator's low-level entry point: it returns a recycled object (or a blank one) without running any constructor, so readonly fields, field initializers and constructor checks don't run, and every field keeps the last user's value until the caller sets it. For a [Recyclable] class, the generated arena.New<T>(...) and pool.New(...) reset the fields and run a real constructor.");

    public static readonly DiagnosticDescriptor PAT040_RecyclableFactoryTypeMismatch = Create(
        "PAT040",
        "Recycled object factory called for a different class",
        "'New<{0}>' resolves to {1}'s factory, which builds a {1} with {1}'s constructor; '{0}' has no constructor taking these arguments",
        DiagnosticSeverity.Error,
        "A [Recyclable] class's arena factory, New<T>(...), is generic so that arena.New<Node>(...) reads like a constructor call. A [Recyclable] subclass satisfies its base's factory too, and when the subclass has no constructor of its own taking the same arguments, the call resolves to the base's factory, which would build a base object and fail at run time. Pass arguments that match one of the subclass's constructors.");

    public static readonly DiagnosticDescriptor PAT042_UndeclaredOwnership = Create(
        "PAT042",
        "Ownership of a public member isn't declared",
        "'{0}' doesn't declare the ownership its body implies: {1}",
        DiagnosticSeverity.Info,
        "Patina infers ownership attributes from the bodies of members only this compilation calls (private, and internal without [InternalsVisibleTo]). A public member is called from code Patina doesn't see, so its signature has to state what its body does: callers rely on it, as they rely on a Rust signature. The code fix adds the attributes the body implies.");

    public static readonly DiagnosticDescriptor PAT043_InvalidNativeObject = Create(
        "PAT043",
        "Invalid [NativeObject] type",
        "[NativeObject] '{0}' can't be generated: {1}",
        DiagnosticSeverity.Error,
        "[NativeObject] makes a struct a native object: the generator writes a handle type ('<Name>Ref') with its members, and arena factories. The struct must be a top-level, non-generic 'partial struct' (not a ref struct), the project must allow unsafe code (the handle holds a pointer), and the handle's name must be free.");

    public static readonly DiagnosticDescriptor PAT044_NativeObjectHasManagedField = Create(
        "PAT044",
        "[NativeObject] struct has a managed field",
        "[NativeObject] '{0}' can't live in native memory: field '{1}' is a '{2}', which the garbage collector has to see",
        DiagnosticSeverity.Error,
        "A native object lives in memory the garbage collector doesn't scan, so it can't hold a reference: a class, string, array or delegate, or a struct containing one. Keep the object unmanaged: hold other native objects through their handles, text as an index or a native buffer, and GC objects outside it (in a table it indexes into).");

    public static readonly DiagnosticDescriptor PAT045_NativeObjectFieldByValue = Create(
        "PAT045",
        "Native object held by value",
        "Field '{0}' holds a '{1}' by value, a copy inside this object; to refer to another native object, use its handle '{2}'",
        DiagnosticSeverity.Info,
        "A native object's struct as a field type embeds a copy of it. That is valid, but a reference to another object, the way a class field works, is its handle: '<Name>Ref'.");

    public static readonly DiagnosticDescriptor PAT046_NativeObjectFromManagedArena = Create(
        "PAT046",
        "Native object allocated from a managed arena",
        "'{0}' is a [NativeObject], but '{1}' allocates it from a managed Arena, whose memory can move; allocate it from a NativeArena",
        DiagnosticSeverity.Error,
        "A native object is reached through a pointer, which must stay valid until its arena is reset. A managed Arena keeps its values in GC arrays, which the garbage collector may move, so a pointer into one can go stale. Allocate native objects from a NativeArena (Patina.Runtime.Native), whose chunks never move.");

    public static readonly DiagnosticDescriptor PAT047_OwnsOnArenaOnlyType = Create(
        "PAT047",
        "Owned member on an arena-only type",
        "'{0}' is [Owns], but '{1}' is {2} and not IDisposable: its arena frees it without disposing anything, so '{0}' leaks",
        DiagnosticSeverity.Warning,
        "An arena frees its objects all at once by reusing their memory; it never calls Dispose on them. An [Owns] member of an [ArenaObject], or of a [Recyclable] type that isn't IDisposable, is therefore never released. Declare ': IDisposable' on a [Recyclable] type (Patina generates a Dispose that releases its [Owns] members and returns it to its pool), or don't own the value: borrow it, or keep it outside the arena object.");

    public static readonly DiagnosticDescriptor PAT048_GiveClearsReadonlyField = Create(
        "PAT048",
        "Own.Give clears a readonly field",
        "Own.Give empties the readonly field '{0}'",
        DiagnosticSeverity.Info,
        "Own.Give clears the variable it gives from, and it does so for a readonly field too: C# passes the field by 'in', and Own.Give resets it to default through that reference. That is legal, and it is what a give means, but a reader who sees 'readonly' expects the field never to change after construction. Make the field non-readonly, or keep it and suppress this note where the surprise is intended.");

    public static readonly DiagnosticDescriptor PAT049_ArenaObjectInObjectPool = Create(
        "PAT049",
        "Arena object class used with an ObjectPool",
        "'{0}' is an [ArenaObject] class, but ObjectPool<{0}> hands out objects that no arena owns; use separate types for arena and pool use",
        DiagnosticSeverity.Warning,
        "[ArenaObject] says a class lives in arenas, so Patina applies the region rules to every value of it: it can't be returned past its arena, stored somewhere that outlives it (PAT032), or used after the arena is reset (PAT035). An object from an ObjectPool<T> is owned by whoever took it, not by an arena, so those checks don't fit it and report escapes that aren't there. Declare one class for arena use ([ArenaObject]) and another for pool use ([Recyclable]), sharing code through a base class or composition if needed.");

    public static readonly DiagnosticDescriptor PAT050_RedundantRecyclable = Create(
        "PAT050",
        "Redundant [Recyclable] on an arena object class",
        "'{0}' is [ArenaObject], which on a class implies [Recyclable]; [Recyclable] can be removed",
        DiagnosticSeverity.Info,
        "On a class, [ArenaObject] gets the same generated recycling as [Recyclable] (the factories that run its constructor on a recycled object), plus the region rules. Writing both changes nothing.");

    public static readonly DiagnosticDescriptor PAT051_AllocationInNoGC = Create(
        "PAT051",
        "Allocation in [NoGC] code",
        "'{0}' is [NoGC], but {1}",
        DiagnosticSeverity.Error,
        "[NoGC] code makes no GC heap allocations: no new of a reference type, no arrays (params arrays included), no boxing, no strings built at run time (concatenation, an interpolated string converted to string, ToString(), an interpolation hole that isn't ISpanFormattable), no capturing lambdas or instance method groups, no foreach over a class or interface enumerator, and no call to a member known to allocate or whose body allocates. Anything inside a throw is allowed, and so are Patina's allocators, which only allocate while they grow to their working size.");

    public static readonly DiagnosticDescriptor PAT052_CallNotKnownAllocationFree = Create(
        "PAT052",
        "Call from [NoGC] code to a member not known to be allocation-free",
        "'{0}' {1}, but it calls '{2}', which isn't known to be allocation-free{3}",
        DiagnosticSeverity.Warning,
        "A call from [NoGC] code must be known not to allocate: the callee is [NoGC], is listed with nogc=true in a *.patina.txt manifest (the built-in one covers spans, formatting, Utf8 and much of System.Buffers), or is non-virtual code in this compilation whose body Patina reads and finds allocation-free. A virtual or interface member, a delegate, and a library member without [NoGC] or a manifest entry aren't known. Mark the member [NoGC], or add it to the project manifest.");

    public static readonly DiagnosticDescriptor PAT053_NoGCAlwaysAllocates = Create(
        "PAT053",
        "[NoGC] on code that always allocates",
        "'{0}' is [NoGC], but {1} always allocates",
        DiagnosticSeverity.Error,
        "An async method allocates its state machine and task when it suspends, and an iterator allocates its enumerator on every call, so neither can be [NoGC]. Mark it [NoGC(false)], or rewrite the hot path as a synchronous method or a struct enumerator.");

    public static readonly DiagnosticDescriptor PAT054_NoGCOverrideAllocates = Create(
        "PAT054",
        "Override or implementation of a [NoGC] member allocates",
        "'{0}' overrides or implements [NoGC] '{1}', but {2}",
        DiagnosticSeverity.Error,
        "Calls to a [NoGC] virtual or interface member are trusted not to allocate, whichever override runs, so every override and implementation must be allocation-free too. It is checked as if it were [NoGC] itself.");

    public static readonly DiagnosticDescriptor PAT055_MisplacedParameterOwnership = Create(
        "PAT055",
        "Ownership attribute on a parameter it can't apply to",
        "[{0}] on parameter '{1}' of '{2}' has no effect: {3}",
        DiagnosticSeverity.Error,
        "[Owned] on a parameter says the caller owns what the method writes to it, so it applies only to an out parameter: a parameter the method takes ownership of is [Owns]. [OwnsWhen] says when the method takes ownership of an argument, so it doesn't apply to an out parameter, which takes nothing in: a value the caller receives is [Owned] out.");

    public static readonly DiagnosticDescriptor PAT056_MemoryOfOwnedElements = Create(
        "PAT056",
        "Memory or Segment of an array that owns its elements",
        "'{0}' always throws on a RentedArray<{1}>: '{1}' is disposable, so the array owns its elements and lends them only as a Span; use .Span",
        DiagnosticSeverity.Error,
        "A RentedArray<T> of a disposable T owns its elements and releases them when it is disposed, so it lends them only as a Span<T>, which can't outlive the call. Memory and Segment throw NotSupportedException for such a T every time: a Memory<T> or an array kept past Dispose would let the elements be copied where nothing follows them.");

    public static readonly DiagnosticDescriptor PAT900_InvalidManifestEntry = Create(
        "PAT900",
        "Invalid ownership manifest entry",
        "Ownership manifest entry ignored: {0}",
        DiagnosticSeverity.Warning,
        "A line in a *.patina.txt ownership manifest could not be parsed, so Patina ignores it.");

    private static DiagnosticDescriptor Create(string id, string title, string message, DiagnosticSeverity severity, string description)
        => new(id, title, message, Category, severity, isEnabledByDefault: true, description: description, helpLinkUri: HelpRoot + id + ".md");
}
