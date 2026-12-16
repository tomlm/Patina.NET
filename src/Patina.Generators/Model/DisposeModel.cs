namespace Patina.Generation;

/// <summary>How one [Owns] member is released by generated code.</summary>
internal enum ReleaseKind
{
    /// <summary><c>member.Dispose()</c> (awaited <c>DisposeAsync()</c> in async disposal when available).</summary>
    Dispose,

    /// <summary>Async-disposable only: awaited in async disposal, blocked on in sync disposal (PAT013).</summary>
    AsyncOnly,

    /// <summary><c>pool.Return(member)</c> for a pooled array.</summary>
    PoolReturn,

    /// <summary><c>NativeMemory.Free(member)</c>; the type also gets a finalizer.</summary>
    NativeFree,

    /// <summary><c>member.Release()</c>: a method on the member's type named by <c>[Owns(Release = ...)]</c>.</summary>
    CustomOnMember,

    /// <summary><c>Release(member)</c>: a method of the owning type named by <c>[Owns(Release = ...)]</c>.</summary>
    CustomOnOwner,

    /// <summary>
    /// A collection of disposables: each element is released (<c>foreach (var item in member) item?.Dispose();</c>).
    /// <see cref="OwnedMemberModel.NullCheck"/> and <see cref="OwnedMemberModel.IsAsyncDisposable"/> describe the
    /// element; <see cref="OwnedMemberModel.ReleaseMethod"/> is its synchronous release call.
    /// </summary>
    Elements,
}

/// <summary>How a member's value is tested before release.</summary>
internal enum NullCheck
{
    /// <summary>A non-nullable value type: call directly.</summary>
    None,

    /// <summary>A reference type or <c>Nullable&lt;T&gt;</c>: <c>member?.M()</c>.</summary>
    Conditional,

    /// <summary>A type parameter or array: <c>if (member is not null) ...</c>.</summary>
    IsNotNull,
}

/// <summary>One [Owns] member, in declaration order.</summary>
/// <param name="ElementSource">For <see cref="ReleaseKind.Elements"/>: what to enumerate after the member (".Values" for a dictionary).</param>
/// <param name="GuardMember">For <see cref="ReleaseKind.Elements"/>: the collection itself may be null.</param>
internal sealed record OwnedMemberModel(
    string Name,
    ReleaseKind Kind,
    NullCheck NullCheck,
    bool IsAsyncDisposable,
    bool IsNativeInteger,
    string? ReleaseMethod,
    string? PoolExpression,
    string? ElementSource = null,
    bool GuardMember = false,
    bool IsWritable = false);

/// <summary>A containing type that the generated partial must re-open.</summary>
internal sealed record ContainerModel(string Keyword, string Name);

/// <summary>Everything the emitter needs for one type. Strings and arrays only, so it is cache-friendly.</summary>
/// <param name="ReturnToPool">
/// For a <c>[Recyclable]</c> class that is the first in its hierarchy to get a generated Dispose: the class, whose
/// <c>ObjectPool&lt;T&gt;.ReturnToPool(this)</c> ends the disposal (after the [Owns] members and any base Dispose).
/// </param>
internal sealed record DisposeTypeModel(
    string HintName,
    string? Namespace,
    EquatableArray<ContainerModel> Containers,
    string Keyword,
    string Name,
    bool IsStruct,
    bool IsReadOnlyStruct,
    bool IsSealed,
    bool HasDisposableBase,
    bool HasAsyncDisposableBase,
    bool GenerateDispose,
    string? DisposePartialAccessibility,
    bool GenerateDisposeAsync,
    string? DisposeAsyncPartialAccessibility,
    string? DisposeBoolAccessibility,
    bool IsRecordClass,
    bool AddDisposableInterface,
    bool AddAsyncDisposableInterface,
    bool DeclareOnDisposing,
    bool EmitIsDisposed,
    bool EmitThrowIfDisposed,
    EquatableArray<OwnedMemberModel> Members,
    string Version,
    string? ReturnToPool = null)
{
    /// <summary>Structs get no idempotence flag (see DisposeModelBuilder).</summary>
    public bool HasFlag => !IsStruct;

    public bool HasNativeMembers
    {
        get
        {
            foreach (var member in Members)
            {
                if (member.Kind == ReleaseKind.NativeFree)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// The standard pattern (public Dispose calling a virtual or overriding Dispose(bool)): unsealed classes,
    /// and any class that chains to a disposable base.
    /// </summary>
    public bool UsesDisposePattern => !IsSealed || HasDisposableBase;

    /// <summary>The async pattern (DisposeAsyncCore): unsealed classes, and classes with an async-disposable base.</summary>
    public bool UsesDisposeAsyncPattern => !IsSealed || HasAsyncDisposableBase;

    /// <summary>Only classes with native memory get a finalizer.</summary>
    public bool HasFinalizer => !IsStruct && HasNativeMembers;
}
