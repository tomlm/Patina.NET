using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Patina.Generation;

/// <summary>Problems found while modeling a generated-Dispose target (reported by the analyzer, never the generator).</summary>
internal enum GenerationProblemKind
{
    /// <summary>PAT013: an async-disposable [Owns] member is released synchronously.</summary>
    AsyncReleasedSynchronously,

    /// <summary>PAT014: Dispose was requested but cannot be generated.</summary>
    CannotGenerate,

    /// <summary>PAT015: [Owns(Pool=..)] or [Owns(Release=..)] names a missing or wrongly shaped member.</summary>
    InvalidReleaseMember,

    /// <summary>PAT016: the [Owns] member's type has no known release method.</summary>
    NoReleaseMethod,

    /// <summary>PAT036: [Recyclable] on a type the generator can't take (not partial, abstract, a struct, ...).</summary>
    RecyclableInvalidType,

    /// <summary>PAT037: a [Recyclable] type's base class declares instance fields and isn't [Recyclable].</summary>
    RecyclableBaseHasFields,

    /// <summary>PAT038: a [Recyclable] type has no public or internal constructor.</summary>
    RecyclableNoConstructor,

    /// <summary>PAT043: [NativeObject] on a type the generator can't take (not a partial struct, nested, generic, ...).</summary>
    NativeObjectInvalidType,

    /// <summary>PAT044: a [NativeObject] struct has a managed field, so it can't live in native memory.</summary>
    NativeObjectManagedField,

    /// <summary>PAT045 (Info): a field holds another native object by value where its handle was probably meant.</summary>
    NativeObjectFieldByValue,
}

internal readonly struct GenerationProblem
{
    /// <summary>The diagnostic property that carries <see cref="Reason"/>, for code fixes.</summary>
    public const string ReasonProperty = "Patina.Reason";

    /// <summary>The reason for a PAT014 whose fix is to make the type (or a containing type) partial.</summary>
    public const string NotPartial = "NotPartial";

    public GenerationProblem(GenerationProblemKind kind, Location location, params string[] arguments)
        : this(kind, location, null, arguments)
    {
    }

    private GenerationProblem(GenerationProblemKind kind, Location location, string? reason, string[] arguments)
    {
        Kind = kind;
        Location = location;
        Reason = reason;
        Arguments = arguments;
    }

    public GenerationProblemKind Kind { get; }

    public Location Location { get; }

    /// <summary>A machine-readable reason (<see cref="NotPartial"/>), so a code fix doesn't have to read the message.</summary>
    public string? Reason { get; }

    public string[] Arguments { get; }

    public GenerationProblem WithReason(string reason) => new(Kind, Location, reason, Arguments);
}

/// <summary>
/// Turns a type symbol into a <see cref="DisposeTypeModel"/>. Shared by the generator (which uses the model)
/// and the analyzer (which reports the problems), so both agree on what gets generated.
/// </summary>
internal static class DisposeModelBuilder
{
    public const string GeneratedCodeTool = "Patina";

    /// <summary>
    /// Whether the type asks for generated disposal and has not written its own Dispose instead. A type asks by listing
    /// <c>IDisposable</c>/<c>IAsyncDisposable</c> in its own declaration without implementing it, by declaring a bodiless
    /// <c>partial void Dispose();</c>/<c>partial ValueTask DisposeAsync();</c>, or, deriving from a disposable base with
    /// an overridable <c>Dispose(bool)</c>, by declaring <c>[Owns]</c> members and no override.
    /// </summary>
    public static bool IsGenerationTarget(INamedTypeSymbol type)
    {
        var request = GetRequest(type);
        return request.Requested && !request.UserWroteDispose;
    }

    public static DisposeTypeModel? Build(INamedTypeSymbol type, Compilation compilation, List<GenerationProblem>? problems, CancellationToken cancellationToken)
    {
        var request = GetRequest(type);
        if (!request.Requested || request.UserWroteDispose)
        {
            return null;
        }

        var typeLocation = type.Locations.FirstOrDefault() ?? Location.None;
        var what = (request.PartialDisposeAsync is not null || request.DeclaresAsyncDisposable) && request.PartialDispose is null && !request.DeclaresDisposable
            ? "DisposeAsync"
            : "Dispose";

        // A [Recyclable] class may ask for a Dispose with nothing to release: it returns the object to its pool.
        var isRecyclable = RecyclableModelBuilder.IsRecyclable(type);
        var members = GetOwnedMembers(type);
        if (members.Count == 0 && !isRecyclable)
        {
            problems?.Add(new GenerationProblem(GenerationProblemKind.CannotGenerate, typeLocation, what, type.Name,
                request.PartialDispose is null && request.PartialDisposeAsync is null
                    ? "it has no [Owns] fields, so there is nothing to generate; implement " + what + " or remove " + (what == "Dispose" ? "IDisposable" : "IAsyncDisposable")
                    : "it has no [Owns] fields"));
            return null;
        }

        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (!IsPartial(current))
            {
                problems?.Add(new GenerationProblem(
                    GenerationProblemKind.CannotGenerate,
                    typeLocation,
                    what,
                    type.Name,
                    SymbolEqualityComparer.Default.Equals(current, type) ? "it is not partial" : $"containing type '{current.Name}' is not partial")
                    .WithReason(GenerationProblem.NotPartial));
                return null;
            }
        }

        var isStruct = type.TypeKind == TypeKind.Struct;
        var isSealed = isStruct || type.IsSealed;
        var disposable = compilation.GetSpecialType(SpecialType.System_IDisposable);
        var asyncDisposable = compilation.GetTypeByMetadataName("System.IAsyncDisposable");
        var nativeMemory = compilation.GetTypeByMetadataName("System.Runtime.InteropServices.NativeMemory");
        var arrayPool = compilation.GetTypeByMetadataName("System.Buffers.ArrayPool`1");

        // Inheritance: chain to an overridable Dispose(bool) / DisposeAsyncCore() on a disposable base.
        var hasDisposableBase = false;
        var hasAsyncDisposableBase = false;
        if (!isStruct && type.BaseType is { } baseType && Implements(baseType, disposable))
        {
            hasDisposableBase = true;
            if (request.PartialDispose is not null)
            {
                problems?.Add(new GenerationProblem(GenerationProblemKind.CannotGenerate, typeLocation, what, type.Name,
                    $"base type '{baseType.Name}' is already disposable; remove the partial Dispose declaration, and Patina overrides Dispose(bool)"));
                return null;
            }

            if (!HasOverridable(baseType, "Dispose", isBoolParameter: true) && !IsUnsealedGenerationTarget(baseType))
            {
                problems?.Add(new GenerationProblem(GenerationProblemKind.CannotGenerate, typeLocation, what, type.Name,
                    $"base type '{baseType.Name}' has no overridable Dispose(bool) to chain to"));
                return null;
            }

            hasAsyncDisposableBase = asyncDisposable is not null && Implements(baseType, asyncDisposable)
                                     && (HasOverridable(baseType, "DisposeAsyncCore", isBoolParameter: false) || IsUnsealedGenerationTarget(baseType));
        }

        if (!isSealed && DeclaresUserMethod(type, "Dispose", m => m.Parameters.Length == 1 && m.Parameters[0].Type.SpecialType == SpecialType.System_Boolean))
        {
            problems?.Add(new GenerationProblem(GenerationProblemKind.CannotGenerate, typeLocation, what, type.Name,
                "it declares Dispose(bool) itself; remove it or write Dispose by hand"));
            return null;
        }

        var memberModels = new List<OwnedMemberModel>();
        var anyAsync = false;
        foreach (var member in members)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var model = BuildMember(member, type, compilation, disposable, asyncDisposable, nativeMemory, arrayPool, problems);
            if (model is not null)
            {
                // A struct's Dispose clears what it can, so a second Dispose (a copy, a 'using' after a give) finds it empty.
                var writable = member switch
                {
                    IFieldSymbol field => !field.IsReadOnly && !field.IsConst,
                    IPropertySymbol property => property.SetMethod is { IsInitOnly: false },
                    _ => false,
                };
                memberModels.Add(model with { IsWritable = writable });
                anyAsync |= model.IsAsyncDisposable;
            }
        }

        // A disposable base: its Dispose() is the entry, so the override of Dispose(bool) is generated whatever the type
        // restates; DisposeAsyncCore() too when the base is async-disposable.
        var generateDispose = request.PartialDispose is not null || request.DeclaresDisposable || hasDisposableBase;
        var generateDisposeAsync = request.PartialDisposeAsync is not null
                                   || (request.DeclaresAsyncDisposable && asyncDisposable is not null)
                                   || hasAsyncDisposableBase;

        if (generateDisposeAsync && hasDisposableBase && !hasAsyncDisposableBase)
        {
            problems?.Add(new GenerationProblem(GenerationProblemKind.CannotGenerate, typeLocation, "DisposeAsync", type.Name,
                $"base type '{type.BaseType!.Name}' has no overridable DisposeAsyncCore() to chain to"));
            return null;
        }

        if (generateDispose && !generateDisposeAsync)
        {
            foreach (var model in memberModels)
            {
                if (model.IsAsyncDisposable)
                {
                    var symbol = members.First(m => m.Name == model.Name);
                    problems?.Add(new GenerationProblem(GenerationProblemKind.AsyncReleasedSynchronously, symbol.Locations[0], model.Name));
                }
            }
        }

        var containers = new List<ContainerModel>();
        for (var current = type.ContainingType; current is not null; current = current.ContainingType)
        {
            containers.Insert(0, new ContainerModel(Keyword(current), NameWithTypeParameters(current)));
        }

        // Structs get no idempotence flag: readonly structs cannot set one, and adding a field to a partial
        // struct makes the compiler warn about field ordering (CS0282) in the user's own declaration. A mutable
        // struct's Dispose clears each member as it releases it instead, which makes it idempotent without a flag.
        var hasFlag = !isStruct;
        return new DisposeTypeModel(
            HintName: HintName(type),
            Namespace: type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : null,
            Containers: new EquatableArray<ContainerModel>(containers.ToArray()),
            Keyword: Keyword(type),
            Name: NameWithTypeParameters(type),
            IsStruct: isStruct,
            IsReadOnlyStruct: isStruct && type.IsReadOnly,
            IsSealed: isSealed,
            HasDisposableBase: hasDisposableBase,
            HasAsyncDisposableBase: hasAsyncDisposableBase,
            GenerateDispose: generateDispose,
            DisposePartialAccessibility: request.PartialDispose is { } d ? PartialAccessibility(d) : null,
            GenerateDisposeAsync: generateDisposeAsync,
            DisposeAsyncPartialAccessibility: request.PartialDisposeAsync is { } da ? PartialAccessibility(da) : null,
            IsRecordClass: type.IsRecord && !isStruct,
            DisposeBoolAccessibility: hasDisposableBase && type.BaseType is { } overridden
                && FindOverridable(overridden, "Dispose", isBoolParameter: true) is { } baseDispose
                ? OverrideAccessibility(baseDispose, type)
                : null,
            // A private partial Dispose ('partial void Dispose();') can't implement the interface.
            AddDisposableInterface: generateDispose && !Implements(type, disposable)
                && request.PartialDispose is not { DeclaredAccessibility: not Microsoft.CodeAnalysis.Accessibility.Public },
            AddAsyncDisposableInterface: generateDisposeAsync && asyncDisposable is not null && !Implements(type, asyncDisposable),
            DeclareOnDisposing: NeedsOnDisposingDeclaration(type),
            EmitIsDisposed: hasFlag && !DeclaresUserMember(type, "IsDisposed"),
            EmitThrowIfDisposed: hasFlag && !DeclaresUserMember(type, "ThrowIfDisposed"),
            Members: new EquatableArray<OwnedMemberModel>(memberModels.ToArray()),
            Version: typeof(DisposeModelBuilder).Assembly.GetName().Version?.ToString() ?? "0.0.0.0",
            ReturnToPool: isRecyclable && !(type.BaseType is { } recyclableBase && RecyclableModelBuilder.IsRecyclable(recyclableBase) && IsGenerationTarget(recyclableBase))
                ? type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
                : null);
    }

    // ---------------------------------------------------------------------------------------------
    // Requests
    // ---------------------------------------------------------------------------------------------

    private readonly struct Request
    {
        public Request(IMethodSymbol? partialDispose, IMethodSymbol? partialDisposeAsync, bool declaresDisposable, bool declaresAsyncDisposable,
            bool inheritsDisposable, bool userWroteDispose)
        {
            PartialDispose = partialDispose;
            PartialDisposeAsync = partialDisposeAsync;
            DeclaresDisposable = declaresDisposable;
            DeclaresAsyncDisposable = declaresAsyncDisposable;
            InheritsDisposable = inheritsDisposable;
            UserWroteDispose = userWroteDispose;
        }

        public IMethodSymbol? PartialDispose { get; }

        public IMethodSymbol? PartialDisposeAsync { get; }

        /// <summary>The type's own declaration lists <c>IDisposable</c>, and it is an owner type (see <see cref="IsOwnerType"/>).</summary>
        public bool DeclaresDisposable { get; }

        /// <summary>The type's own declaration lists <c>IAsyncDisposable</c>, and it is an owner type.</summary>
        public bool DeclaresAsyncDisposable { get; }

        /// <summary>It has <c>[Owns]</c> members and a disposable base with an overridable <c>Dispose(bool)</c> to chain to.</summary>
        public bool InheritsDisposable { get; }

        public bool UserWroteDispose { get; }

        public bool Requested => PartialDispose is not null || PartialDisposeAsync is not null || DeclaresDisposable || DeclaresAsyncDisposable || InheritsDisposable;
    }

    private static Request GetRequest(INamedTypeSymbol type)
    {
        IMethodSymbol? partialDispose = null;
        IMethodSymbol? partialDisposeAsync = null;
        var userWrote = false;
        foreach (var member in type.GetMembers())
        {
            if (member is IMethodSymbol { MethodKind: MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation, IsStatic: false } other
                && other.Name is "System.IDisposable.Dispose" or "System.IAsyncDisposable.DisposeAsync"
                    or "Dispose" or "DisposeAsyncCore" && !IsPatinaGenerated(other)
                && (other.MethodKind == MethodKind.ExplicitInterfaceImplementation
                    || (other.Name == "Dispose" && other.Parameters.Length == 1 && other.Parameters[0].Type.SpecialType == SpecialType.System_Boolean && other.IsOverride)
                    || (other.Name == "DisposeAsyncCore" && other.Parameters.IsEmpty && other.IsOverride)))
            {
                // Its own explicit IDisposable.Dispose, or an override of the base's Dispose(bool) / DisposeAsyncCore().
                userWrote = true;
                continue;
            }

            if (member is not IMethodSymbol { MethodKind: MethodKind.Ordinary, IsStatic: false, Parameters.Length: 0 } method
                || method.Name is not ("Dispose" or "DisposeAsync"))
            {
                continue;
            }

            if (IsBodilessPartialDefinition(method))
            {
                // A partial definition whose implementation is ours (or missing) is a request; a user-written
                // implementation means the user disposes by hand.
                if (method.PartialImplementationPart is { } implementation && !IsPatinaGenerated(implementation))
                {
                    userWrote = true;
                }
                else if (method.Name == "Dispose")
                {
                    partialDispose = method;
                }
                else
                {
                    partialDisposeAsync = method;
                }
            }
            else if (!IsPatinaGenerated(method))
            {
                userWrote = true;
            }
        }

        // ': IDisposable' in the type's own declaration is the request, for a type Patina knows how to dispose: one with
        // [Owns] members, an [Owned] type, or a [Recyclable] one (whose Dispose returns it to its pool). The other request is
        // a 'public partial void Dispose();', for which the interface is added; Patina never adds it unasked. A type with
        // neither gets no Dispose (and PAT006 if it owns members).
        var declaresDisposable = false;
        var declaresAsyncDisposable = false;
        var hasOwnsMembers = GetOwnedMembers(type).Count > 0;
        if (type.TypeKind is TypeKind.Class or TypeKind.Struct && (hasOwnsMembers || IsOwnedType(type) || RecyclableModelBuilder.IsRecyclable(type)))
        {
            foreach (var @interface in type.Interfaces)
            {
                if (@interface is { Name: "IDisposable", Arity: 0, ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } })
                {
                    declaresDisposable = true;
                }
                else if (@interface is { Name: "IAsyncDisposable", Arity: 0, ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } })
                {
                    declaresAsyncDisposable = true;
                }
            }
        }

        // Derived from a disposable base: the type is IDisposable already, so on a partial type its [Owns] members alone ask
        // for the Dispose(bool) override, when the base has one to chain to. Otherwise PAT006 asks for a Dispose.
        var inheritsDisposable = hasOwnsMembers && type.TypeKind == TypeKind.Class && IsPartial(type) && type.BaseType is { } baseType
                                 && baseType.AllInterfaces.Any(i => i is { Name: "IDisposable", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } })
                                 && (HasOverridable(baseType, "Dispose", isBoolParameter: true) || IsUnsealedGenerationTarget(baseType));

        return new Request(partialDispose, partialDisposeAsync, declaresDisposable, declaresAsyncDisposable, inheritsDisposable, userWrote);
    }

    private static bool IsOwnedType(INamedTypeSymbol type)
        => type.GetAttributes().Any(a => a.AttributeClass is { Name: "OwnedAttribute", ContainingNamespace: { Name: "Patina", ContainingNamespace.IsGlobalNamespace: true } });

    private static bool IsBodilessPartialDefinition(IMethodSymbol method)
    {
        foreach (var reference in method.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax() is MethodDeclarationSyntax syntax
                && syntax.Modifiers.Any(m => m.ValueText == "partial")
                && syntax.Body is null
                && syntax.ExpressionBody is null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Carries <c>[GeneratedCode("Patina", ...)]</c>: emitted by this generator.</summary>
    public static bool IsPatinaGenerated(ISymbol symbol)
    {
        foreach (var attribute in symbol.GetAttributes())
        {
            if (attribute.AttributeClass is { Name: "GeneratedCodeAttribute" }
                && attribute.ConstructorArguments.Length > 0
                && attribute.ConstructorArguments[0].Value is GeneratedCodeTool)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsUnsealedGenerationTarget(INamedTypeSymbol type)
        => !type.IsSealed && type.TypeKind == TypeKind.Class && IsGenerationTarget(type)
           && (GetOwnedMembers(type).Count > 0 || RecyclableModelBuilder.IsRecyclable(type));

    // ---------------------------------------------------------------------------------------------
    // Members
    // ---------------------------------------------------------------------------------------------

    /// <summary>[Owns] instance fields and auto-properties, in declaration order across partial files (path, then position).</summary>
    private static List<ISymbol> GetOwnedMembers(INamedTypeSymbol type)
    {
        var members = new List<ISymbol>();
        foreach (var member in type.GetMembers())
        {
            switch (member)
            {
                case IFieldSymbol { IsStatic: false, IsImplicitlyDeclared: false } field when HasOwns(field):
                case IPropertySymbol { IsStatic: false, IsIndexer: false } property when HasOwns(property):
                    members.Add(member);
                    break;
            }
        }

        members.Sort((a, b) =>
        {
            var left = a.Locations.FirstOrDefault();
            var right = b.Locations.FirstOrDefault();
            var byPath = string.CompareOrdinal(left?.SourceTree?.FilePath, right?.SourceTree?.FilePath);
            return byPath != 0 ? byPath : (left?.SourceSpan.Start ?? 0).CompareTo(right?.SourceSpan.Start ?? 0);
        });
        return members;
    }

    private static AttributeData? GetOwnsAttribute(ISymbol member)
        => member.GetAttributes().FirstOrDefault(a =>
            a.AttributeClass is { Name: "OwnsAttribute", ContainingNamespace: { Name: "Patina", ContainingNamespace.IsGlobalNamespace: true } });

    private static bool HasOwns(ISymbol member) => GetOwnsAttribute(member) is not null;

    private static OwnedMemberModel? BuildMember(
        ISymbol member,
        INamedTypeSymbol owner,
        Compilation compilation,
        INamedTypeSymbol disposable,
        INamedTypeSymbol? asyncDisposable,
        INamedTypeSymbol? nativeMemory,
        INamedTypeSymbol? arrayPool,
        List<GenerationProblem>? problems)
    {
        var type = member is IFieldSymbol field ? field.Type : ((IPropertySymbol)member).Type;
        var location = member.Locations.FirstOrDefault() ?? Location.None;
        var attribute = GetOwnsAttribute(member)!;
        string? pool = null;
        string? release = null;
        foreach (var argument in attribute.NamedArguments)
        {
            if (argument.Key == "Pool")
            {
                pool = argument.Value.Value as string;
            }
            else if (argument.Key == "Release")
            {
                release = argument.Value.Value as string;
            }
        }

        var isAsync = asyncDisposable is not null && Implements(type, asyncDisposable);
        var isDisposable = Implements(type, disposable);
        var nullCheck = NullCheckFor(type);

        if (release is not null)
        {
            if (FindParameterlessMethod(type, release))
            {
                return new OwnedMemberModel(member.Name, ReleaseKind.CustomOnMember, nullCheck, false, false, release, null);
            }

            if (owner.GetMembers(release).OfType<IMethodSymbol>().Any(m => m.Parameters.Length == 1
                    && compilation.ClassifyCommonConversion(type, m.Parameters[0].Type).IsImplicit))
            {
                return new OwnedMemberModel(member.Name, ReleaseKind.CustomOnOwner, nullCheck, false, false, release, null);
            }

            problems?.Add(new GenerationProblem(GenerationProblemKind.InvalidReleaseMember, location, member.Name, "Release", release,
                $"a parameterless method on '{type.ToDisplayString()}' or a method of '{owner.Name}' taking it"));
            return null;
        }

        if (pool is null && OwnedCollection.TryGetElements(type, out var item, out var source))
        {
            // A collection of disposables: the type owns every element.
            var itemAsync = asyncDisposable is not null && Implements(item, asyncDisposable);
            var itemRelease = Implements(item, disposable) ? "Dispose()" : "DisposeAsync().AsTask().GetAwaiter().GetResult()";
            return new OwnedMemberModel(member.Name, ReleaseKind.Elements, NullCheckFor(item), itemAsync, false, itemRelease, null,
                source, type.IsReferenceType);
        }

        if (type is IArrayTypeSymbol array)
        {
            var element = array.ElementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            if (pool is null)
            {
                return arrayPool is null
                    ? NoRelease()
                    : new OwnedMemberModel(member.Name, ReleaseKind.PoolReturn, NullCheck.IsNotNull, false, false, null, $"global::System.Buffers.ArrayPool<{element}>.Shared");
            }

            var poolMember = owner.GetMembers(pool).FirstOrDefault(m => m is IFieldSymbol or IPropertySymbol);
            var poolType = poolMember switch
            {
                IFieldSymbol f => f.Type,
                IPropertySymbol p => p.Type,
                _ => null,
            };

            if (poolType is not null && arrayPool is not null && IsArrayPoolOf(poolType, arrayPool, array.ElementType))
            {
                return new OwnedMemberModel(member.Name, ReleaseKind.PoolReturn, NullCheck.IsNotNull, false, false, null, (poolMember!.IsStatic ? "" : "this.") + pool);
            }

            problems?.Add(new GenerationProblem(GenerationProblemKind.InvalidReleaseMember, location, member.Name, "Pool", pool,
                $"a field or property of '{owner.Name}' of type ArrayPool<{array.ElementType.ToDisplayString()}>"));
            return null;
        }

        if (pool is not null)
        {
            problems?.Add(new GenerationProblem(GenerationProblemKind.InvalidReleaseMember, location, member.Name, "Pool", pool, "an array field (Pool applies only to pooled arrays)"));
            return null;
        }

        if (type is IPointerTypeSymbol || type.SpecialType is SpecialType.System_IntPtr or SpecialType.System_UIntPtr)
        {
            if (nativeMemory is null || compilation.Options is not Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions { AllowUnsafe: true })
            {
                problems?.Add(new GenerationProblem(GenerationProblemKind.NoReleaseMethod, location, member.Name, type.ToDisplayString(),
                    nativeMemory is null ? "NativeMemory is not available in this target framework" : "freeing native memory requires AllowUnsafeBlocks"));
                return null;
            }

            return new OwnedMemberModel(member.Name, ReleaseKind.NativeFree, NullCheck.None, false, type is not IPointerTypeSymbol, null, null);
        }

        if (isDisposable)
        {
            return new OwnedMemberModel(member.Name, ReleaseKind.Dispose, nullCheck, isAsync, false, null, null);
        }

        if (isAsync)
        {
            return new OwnedMemberModel(member.Name, ReleaseKind.AsyncOnly, nullCheck, true, false, null, null);
        }

        return NoRelease();

        OwnedMemberModel? NoRelease()
        {
            problems?.Add(new GenerationProblem(GenerationProblemKind.NoReleaseMethod, location, member.Name, type.ToDisplayString(),
                "it is not IDisposable, IAsyncDisposable, a pooled array, or native memory; name one with [Owns(Release = ...)]"));
            return null;
        }
    }

    private static NullCheck NullCheckFor(ITypeSymbol type)
    {
        if (type is ITypeParameterSymbol)
        {
            return NullCheck.IsNotNull;
        }

        if (type.IsReferenceType || type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
        {
            return NullCheck.Conditional;
        }

        return NullCheck.None;
    }

    private static bool FindParameterlessMethod(ITypeSymbol type, string name)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.GetMembers(name).OfType<IMethodSymbol>().Any(m => !m.IsStatic && m.Parameters.All(p => p.IsOptional)))
            {
                return true;
            }
        }

        foreach (var @interface in type.AllInterfaces)
        {
            if (@interface.GetMembers(name).OfType<IMethodSymbol>().Any(m => !m.IsStatic && m.Parameters.IsEmpty))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsArrayPoolOf(ITypeSymbol poolType, INamedTypeSymbol arrayPool, ITypeSymbol element)
    {
        for (var current = poolType as INamedTypeSymbol; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, arrayPool)
                && SymbolEqualityComparer.Default.Equals(current.TypeArguments[0], element))
            {
                return true;
            }
        }

        return false;
    }

    // ---------------------------------------------------------------------------------------------
    // Type facts
    // ---------------------------------------------------------------------------------------------

    private static bool Implements(ITypeSymbol type, INamedTypeSymbol? @interface)
    {
        if (@interface is null)
        {
            return false;
        }

        if (SymbolEqualityComparer.Default.Equals(type, @interface))
        {
            return true;
        }

        if (type is ITypeParameterSymbol typeParameter)
        {
            return typeParameter.ConstraintTypes.Any(c => Implements(c, @interface));
        }

        return type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, @interface));
    }

    private static bool HasOverridable(INamedTypeSymbol type, string name, bool isBoolParameter)
        => FindOverridable(type, name, isBoolParameter) is not null;

    /// <summary>
    /// The method of that shape a derived type would override: the nearest one up the base chain, if it is virtual,
    /// abstract or an override, not sealed, and visible to a derived type. A nearer sealed override (or a non-virtual
    /// method hiding it) ends the search: nothing above it can be overridden.
    /// </summary>
    private static IMethodSymbol? FindOverridable(INamedTypeSymbol type, string name, bool isBoolParameter)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            foreach (var method in current.GetMembers(name).OfType<IMethodSymbol>())
            {
                var shape = isBoolParameter
                    ? method.Parameters.Length == 1 && method.Parameters[0].Type.SpecialType == SpecialType.System_Boolean
                    : method.Parameters.IsEmpty;
                if (!shape || method.IsStatic)
                {
                    continue;
                }

                return (method.IsVirtual || method.IsOverride || method.IsAbstract) && !method.IsSealed
                       && method.DeclaredAccessibility is Microsoft.CodeAnalysis.Accessibility.Protected or Microsoft.CodeAnalysis.Accessibility.Public or Microsoft.CodeAnalysis.Accessibility.ProtectedOrInternal
                    ? method
                    : null;
            }
        }

        return null;
    }

    /// <summary>
    /// The accessibility an override of <paramref name="overridden"/> must declare: the same, except that a
    /// <c>protected internal</c> member from another assembly is overridden as <c>protected</c>.
    /// </summary>
    private static string OverrideAccessibility(IMethodSymbol overridden, INamedTypeSymbol type)
        => overridden.DeclaredAccessibility switch
        {
            Microsoft.CodeAnalysis.Accessibility.Public => "public",
            Microsoft.CodeAnalysis.Accessibility.ProtectedOrInternal
                when SymbolEqualityComparer.Default.Equals(overridden.ContainingAssembly, type.ContainingAssembly) => "protected internal",
            _ => "protected",
        };

    /// <summary>
    /// The accessibility a partial method's implementation repeats: its declaration's, or nothing when the declaration
    /// has no access modifier ('partial void Dispose();').
    /// </summary>
    private static string PartialAccessibility(IMethodSymbol declaration)
    {
        var declared = declaration.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<MethodDeclarationSyntax>().FirstOrDefault();
        var hasModifier = declared?.Modifiers.Any(m => m.ValueText is "public" or "private" or "protected" or "internal") ?? true;
        return hasModifier ? Accessibility(declaration) : "";
    }

    /// <summary>
    /// The generated code calls <c>OnDisposing()</c>, so declare <c>partial void OnDisposing();</c> unless the
    /// user already has a defining declaration or an ordinary method by that name. An implementation-only
    /// partial (<c>partial void OnDisposing() => ...</c>) still needs our declaration.
    /// </summary>
    private static bool NeedsOnDisposingDeclaration(INamedTypeSymbol type)
    {
        foreach (var method in type.GetMembers("OnDisposing").OfType<IMethodSymbol>())
        {
            if (method.Parameters.Length != 0 || IsPatinaGenerated(method))
            {
                continue;
            }

            var isImplementationOnly = method.PartialDefinitionPart is null
                                       && method.DeclaringSyntaxReferences.All(r => r.GetSyntax() is MethodDeclarationSyntax syntax
                                           && syntax.Modifiers.Any(m => m.ValueText == "partial")
                                           && (syntax.Body is not null || syntax.ExpressionBody is not null))
                                       && !IsBodilessPartialDefinition(method);
            if (!isImplementationOnly)
            {
                return false;
            }
        }

        return true;
    }

    private static bool DeclaresUserMethod(INamedTypeSymbol type, string name, Func<IMethodSymbol, bool> shape)
        => type.GetMembers(name).OfType<IMethodSymbol>().Any(m => shape(m) && !IsPatinaGenerated(m));

    private static bool DeclaresUserMember(INamedTypeSymbol type, string name)
        => type.GetMembers(name).Any(m => !IsPatinaGenerated(m));

    internal static bool IsPartial(INamedTypeSymbol type)
        => type.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is TypeDeclarationSyntax syntax && syntax.Modifiers.Any(m => m.ValueText == "partial"));

    internal static string Keyword(INamedTypeSymbol type)
    {
        var keyword = type.TypeKind == TypeKind.Struct
            ? (type.IsRecord ? "record struct" : "struct")
            : type.TypeKind == TypeKind.Interface ? "interface" : (type.IsRecord ? "record" : "class");
        if (type.TypeKind == TypeKind.Struct)
        {
            keyword = (type.IsReadOnly ? "readonly " : "") + (type.IsRefLikeType ? "ref " : "") + "partial " + keyword;
            return keyword;
        }

        return "partial " + keyword;
    }

    internal static string NameWithTypeParameters(INamedTypeSymbol type)
        => type.TypeParameters.IsEmpty ? type.Name : $"{type.Name}<{string.Join(", ", type.TypeParameters.Select(t => t.Name))}>";

    internal static string HintName(INamedTypeSymbol type, string suffix = ".Patina.g.cs")
    {
        var name = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", "");
        var chars = name.Select(c => char.IsLetterOrDigit(c) || c == '.' || c == '_' ? c : '_').ToArray();
        return new string(chars) + suffix;
    }

    private static string Accessibility(IMethodSymbol method)
        => method.DeclaredAccessibility switch
        {
            Microsoft.CodeAnalysis.Accessibility.Public => "public",
            Microsoft.CodeAnalysis.Accessibility.Internal => "internal",
            Microsoft.CodeAnalysis.Accessibility.Protected => "protected",
            Microsoft.CodeAnalysis.Accessibility.ProtectedOrInternal => "protected internal",
            Microsoft.CodeAnalysis.Accessibility.ProtectedAndInternal => "private protected",
            _ => "private",
        };
}
