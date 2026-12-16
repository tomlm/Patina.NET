using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;

namespace Patina.Analyzers.Model;

/// <summary>
/// Per-compilation ownership facts: which types are tracked and what each method does with ownership.
/// Facts come from Patina attributes first, then the ownership manifest, then default conventions.
/// Results are cached per symbol; the model is safe to use concurrently.
/// </summary>
internal sealed class OwnershipModel
{
    // Factories by name, for a tracked return type: Create/Open/Rent/Build/Clone, and Execute (DbCommand.ExecuteReader) and
    // Begin (DbConnection.BeginTransaction, EF's BeginTransaction), whose results are new each call.
    private static readonly string[] s_ownedFactoryPrefixes = { "Create", "Open", "Rent", "Build", "Clone", "Execute", "Begin" };

    // One cache per DisposableTracking level.
    private readonly ConcurrentDictionary<ITypeSymbol, bool>[] _trackedCaches =
    {
        new(SymbolEqualityComparer.Default), new(SymbolEqualityComparer.Default), new(SymbolEqualityComparer.Default),
    };

    private readonly ConcurrentDictionary<IMethodSymbol, MethodOwnership>[] _methodCaches =
    {
        new(SymbolEqualityComparer.Default), new(SymbolEqualityComparer.Default), new(SymbolEqualityComparer.Default),
    };

    private readonly OwnershipInference?[] _inference = new OwnershipInference?[3];

    /// <summary>The lock every inference engine of this compilation solves under.</summary>
    internal object InferenceGate { get; } = new();

    private readonly ConcurrentDictionary<SyntaxTree, SemanticModel> _semanticModels = new();
    private readonly ConcurrentDictionary<ITypeSymbol, bool> _arenaTypes = new(SymbolEqualityComparer.Default);

    /// <summary>
    /// A semantic model for a tree of this compilation, shared by the inference engines, which read the bodies of
    /// methods no analyzer callback hands over.
    /// </summary>
    internal SemanticModel SemanticModelFor(SyntaxTree tree)
        => _semanticModels.GetOrAdd(tree, t =>
#pragma warning disable RS1030 // Inference reads the bodies of other methods in the compilation, which no analyzer callback hands over.
            Compilation.GetSemanticModel(t));
#pragma warning restore RS1030

    /// <summary>An <c>[ArenaObject]</c> class or struct, or a pointer to one: a value that lives in an arena's region.</summary>
    public bool IsArenaObject(ITypeSymbol? type)
    {
        if (type is IPointerTypeSymbol pointer)
        {
            type = pointer.PointedAtType;
        }

        if (type is not INamedTypeSymbol named)
        {
            return false;
        }

        named = named.OriginalDefinition;
        if (_arenaTypes.TryGetValue(named, out var result))
        {
            return result;
        }

        result = HasPatinaAttribute(named.GetAttributes(), PatinaNames.ArenaObject);
        _arenaTypes.TryAdd(named, result);
        return result;
    }

    /// <summary>A method as declared: an extension method's reduced form, or a constructed generic one, as its definition.</summary>
    public static IMethodSymbol Definition(IMethodSymbol method) => (method.ReducedFrom ?? method).OriginalDefinition;

    /// <summary>A method's <see cref="Definition"/>, and for a partial method its implementation part, whose body is the one to read.</summary>
    public static IMethodSymbol Normalize(IMethodSymbol method)
    {
        method = Definition(method);
        return method.PartialImplementationPart ?? method;
    }

    /// <summary>The type's own instance <c>[Owns]</c> fields and properties, as original definitions, in declaration order.</summary>
    public static ImmutableArray<ISymbol> OwnsMembers(INamedTypeSymbol type)
    {
        var members = ImmutableArray.CreateBuilder<ISymbol>();
        foreach (var member in type.GetMembers())
        {
            switch (member)
            {
                case IFieldSymbol { IsStatic: false, IsImplicitlyDeclared: false } field when IsOwnsMember(field):
                case IPropertySymbol { IsStatic: false, IsIndexer: false } property when IsOwnsMember(property):
                    members.Add(member.OriginalDefinition);
                    break;
            }
        }

        return members.ToImmutable();
    }

    private AllocationModel? _allocations;

    /// <summary>What Patina knows about GC allocations, for <c>[NoGC]</c> (created on first use).</summary>
    public AllocationModel Allocations
        => Volatile.Read(ref _allocations)
           ?? Interlocked.CompareExchange(ref _allocations, new AllocationModel(this), null)
           ?? _allocations!;

    /// <summary>What Patina infers from method bodies, under one tracking mode (created on first use).</summary>
    public OwnershipInference GetInference(DisposableTracking tracking)
    {
        var index = (int)tracking;
        return Volatile.Read(ref _inference[index])
               ?? Interlocked.CompareExchange(ref _inference[index], new OwnershipInference(this, tracking), null)
               ?? _inference[index]!;
    }
    private readonly ConcurrentDictionary<INamedTypeSymbol, bool> _awareCache = new(SymbolEqualityComparer.Default);
    private readonly ConcurrentDictionary<ITypeSymbol, bool> _nonCopyableCache = new(SymbolEqualityComparer.Default);
    private readonly ConcurrentDictionary<ITypeParameterSymbol, bool> _noCopyCache = new(SymbolEqualityComparer.Default);

    private readonly INamedTypeSymbol? _disposable;
    private readonly INamedTypeSymbol? _asyncDisposable;
    private readonly INamedTypeSymbol? _taskOfT;
    private readonly INamedTypeSymbol? _valueTaskOfT;
    private readonly INamedTypeSymbol? _enumerable;

    private OwnershipModel(Compilation compilation, OwnershipManifest manifest, ImmutableArray<ManifestError> manifestErrors)
    {
        Compilation = compilation;
        Manifest = manifest;
        ManifestErrors = manifestErrors;
        _disposable = compilation.GetSpecialType(SpecialType.System_IDisposable);
        _asyncDisposable = compilation.GetTypeByMetadataName("System.IAsyncDisposable");
        _taskOfT = compilation.GetTypeByMetadataName("System.Threading.Tasks.Task`1");
        _valueTaskOfT = compilation.GetTypeByMetadataName("System.Threading.Tasks.ValueTask`1");
        _enumerable = compilation.GetSpecialType(SpecialType.System_Collections_IEnumerable);
    }

    public Compilation Compilation { get; }

    public OwnershipManifest Manifest { get; }

    /// <summary>Problems found in user-supplied <c>*.patina.txt</c> files.</summary>
    public ImmutableArray<ManifestError> ManifestErrors { get; }

    public static OwnershipModel Create(Compilation compilation, ImmutableArray<AdditionalText> additionalFiles, CancellationToken cancellationToken)
    {
        var manifest = OwnershipManifest.BuiltIn;
        var errors = new List<ManifestError>();
        List<ManifestEntry>? userEntries = null;
        foreach (var file in additionalFiles.IsDefault ? ImmutableArray<AdditionalText>.Empty : additionalFiles)
        {
            if (!OwnershipManifest.IsManifestPath(file.Path))
            {
                continue;
            }

            var text = file.GetText(cancellationToken);
            if (text is null)
            {
                continue;
            }

            userEntries ??= new List<ManifestEntry>();
            userEntries.AddRange(OwnershipManifest.Parse(text, file.Path, errors));
        }

        if (userEntries is not null)
        {
            manifest = manifest.With(userEntries);
            foreach (var entry in userEntries)
            {
                if (ManifestValidation.UnresolvedMember(entry.Id, compilation) is { } problem)
                {
                    errors.Add(new ManifestError(entry.Path!, entry.Span, problem));
                }
            }
        }

        return new OwnershipModel(compilation, manifest, errors.ToImmutableArray());
    }

    // ---------------------------------------------------------------------------------------------
    // Types
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Whether values of <paramref name="type"/> are tracked: <c>[Owned]</c> types (and their subtypes and
    /// implementations), manifest types with <c>tracked=true</c>, and, depending on <paramref name="tracking"/>,
    /// disposable types declared in source or every <c>IDisposable</c>/<c>IAsyncDisposable</c>. The nearest explicit fact on the base-type
    /// chain wins, so <c>MemoryStream</c> can opt out even though <c>Stream</c> is tracked.
    /// </summary>
    public bool IsTracked(ITypeSymbol? type, DisposableTracking tracking = DisposableTracking.OptIn)
    {
        if (type is null)
        {
            return false;
        }

        var cache = _trackedCaches[(int)tracking];
        if (cache.TryGetValue(type, out var tracked))
        {
            return tracked;
        }

        tracked = ComputeTracked(type, tracking);
        cache.TryAdd(type, tracked);
        return tracked;
    }

    private bool ComputeTracked(ITypeSymbol type, DisposableTracking tracking)
    {
        if (type is ITypeParameterSymbol typeParameter)
        {
            foreach (var constraint in typeParameter.ConstraintTypes)
            {
                if (IsTracked(constraint, tracking))
                {
                    return true;
                }
            }

            return false;
        }

        if (type is not INamedTypeSymbol named)
        {
            return false;
        }

        for (var current = named; current is not null; current = current.BaseType)
        {
            if (TryGetExplicitTracked(current, out var explicitTracked))
            {
                return explicitTracked;
            }
        }

        foreach (var @interface in named.AllInterfaces)
        {
            if (TryGetExplicitTracked(@interface, out var explicitTracked) && explicitTracked)
            {
                return true;
            }
        }

        return tracking switch
        {
            DisposableTracking.All => IsDisposable(named),
            DisposableTracking.Source => IsDisposable(named) && IsDeclaredInSource(named),
            _ => false,
        };
    }

    /// <summary>
    /// A type that holds nothing of its own beyond what its constructor takes ownership of (manifest
    /// <c>wrapper=true</c>, nearest on the base-type chain): <c>StreamReader</c>, <c>BinaryReader</c>.
    /// </summary>
    public bool IsWrapper(ITypeSymbol? type)
    {
        for (var current = type as INamedTypeSymbol; current is not null; current = current.BaseType)
        {
            var id = current.OriginalDefinition.GetDocumentationCommentId();
            if (id is not null && Manifest.TryGet(id, out var entry) && entry.Wrapper is { } wrapper)
            {
                return wrapper;
            }
        }

        return false;
    }

    private bool TryGetExplicitTracked(INamedTypeSymbol type, out bool tracked)
    {
        var definition = type.OriginalDefinition;
        if (HasPatinaAttribute(definition.GetAttributes(), PatinaNames.Owned))
        {
            tracked = true;
            return true;
        }

        var id = definition.GetDocumentationCommentId();
        if (id is not null && Manifest.TryGet(id, out var entry) && entry.Tracked is { } value)
        {
            tracked = value;
            return true;
        }

        tracked = false;
        return false;
    }

    /// <summary>
    /// Declared in the current compilation (or derived from a type that is). You wrote it, so a <c>new</c> of it in
    /// your code is an ownership signal; library types still need <c>[Owned]</c> or the manifest.
    /// </summary>
    private static bool IsDeclaredInSource(INamedTypeSymbol type)
    {
        for (var current = type.OriginalDefinition; current is not null; current = current.BaseType?.OriginalDefinition)
        {
            foreach (var location in current.Locations)
            {
                if (location.IsInSource)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Whether the type is, or implements, <c>IDisposable</c> or <c>IAsyncDisposable</c>.</summary>
    public bool IsDisposable(ITypeSymbol type)
    {
        if (IsDisposableInterface(type))
        {
            return true;
        }

        foreach (var @interface in type.AllInterfaces)
        {
            if (IsDisposableInterface(@interface))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsDisposableInterface(ITypeSymbol type)
        => SymbolEqualityComparer.Default.Equals(type, _disposable)
           || (_asyncDisposable is not null && SymbolEqualityComparer.Default.Equals(type, _asyncDisposable));

    // ---------------------------------------------------------------------------------------------
    // Methods
    // ---------------------------------------------------------------------------------------------

    /// <summary>Resolves how <paramref name="method"/> treats ownership of its return value, receiver, and arguments.</summary>
    public MethodOwnership GetMethodOwnership(IMethodSymbol method, DisposableTracking tracking = DisposableTracking.OptIn)
    {
        var definition = Definition(method);
        var cache = _methodCaches[(int)tracking];
        if (cache.TryGetValue(definition, out var ownership))
        {
            return ownership;
        }

        ownership = ComputeMethodOwnership(definition, tracking);

        // An inferable method computed mid-solve used provisional facts: correct for the solve, not for the cache.
        if (GetInference(tracking) is not { IsSolvingOnCurrentThread: true } inference || !inference.IsInferable(definition))
        {
            cache.TryAdd(definition, ownership);
        }

        return ownership;
    }

    private MethodOwnership ComputeMethodOwnership(IMethodSymbol method, DisposableTracking tracking)
    {
        var manifestEntries = GetManifestEntries(method);
        var effectiveReturnType = GetEffectiveReturnType(method, out var awaited);

        var inferred = GetInference(tracking).Get(method);
        var returns = ComputeReturnOwnership(method, manifestEntries, effectiveReturnType, tracking, inferred);
        var releasesReceiver = ComputeReleasesReceiver(method, manifestEntries);

        var parameters = ImmutableArray.CreateBuilder<ParameterOwnership>(method.Parameters.Length);
        foreach (var parameter in method.Parameters)
        {
            parameters.Add(ComputeParameterOwnership(method, parameter, manifestEntries, inferred));
        }

        var returnsReceiver = IsReturnsReceiver(method) || inferred is { ReturnsReceiver: true };
        return new MethodOwnership(
            returnsReceiver ? ReturnOwnership.Borrowed : returns,
            awaited && returns != ReturnOwnership.Borrowed && !returnsReceiver,
            releasesReceiver,
            parameters.MoveToImmutable(),
            IsDeclaredBorrowed(method, manifestEntries),
            IsAllocatedFrom(method, out var allocatorParameter),
            !method.IsStatic && HasMethodAttribute(method, PatinaNames.InvalidatesBorrows),
            consumesReceiver: !returnsReceiver && IsConsuming(method),
            returnsReceiver: returnsReceiver,
            allocatedFromParameter: allocatorParameter);
    }

    /// <summary>
    /// An instance method declared <c>[Consuming]</c>, on itself, a method it overrides, or an interface method it
    /// implements: calling it gives the receiver to the method.
    /// </summary>
    public static bool IsConsuming(IMethodSymbol method)
        => !method.IsStatic && method.MethodKind is MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation && HasContractAttribute(method, PatinaNames.Consuming);

    /// <summary>
    /// An instance method declared <c>[return: This]</c>, on itself, a method it overrides, or an interface method it
    /// implements: the result is the receiver, with the receiver's ownership.
    /// </summary>
    public static bool IsReturnsReceiver(IMethodSymbol method)
        => !method.IsStatic && !method.ReturnsVoid && method.MethodKind is MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation
           && HasContractAttribute(method, PatinaNames.ReturnsReceiver);

    /// <summary>
    /// The nearest declaration of a receiver contract above <paramref name="method"/>: a method it overrides, or an
    /// interface method it implements, that carries the attribute. <see langword="null"/> when there is none.
    /// </summary>
    public static IMethodSymbol? FindInheritedContract(IMethodSymbol method, string name)
    {
        for (var current = method.OverriddenMethod; current is not null; current = current.OverriddenMethod)
        {
            if (HasPatinaAttribute(ContractAttributes(current, name), name))
            {
                return current;
            }
        }

        foreach (var implemented in ImplementedInterfaceMethods(method))
        {
            if (HasPatinaAttribute(ContractAttributes(implemented, name), name))
            {
                return implemented;
            }
        }

        return null;
    }

    private static bool HasContractAttribute(IMethodSymbol method, string name)
        => HasPatinaAttribute(ContractAttributes(method, name), name) || FindInheritedContract(method, name) is not null;

    /// <summary>
    /// Where a receiver contract is written: <c>[return: This]</c> on the return value, <c>[Consuming]</c> on the method.
    /// </summary>
    public static ImmutableArray<AttributeData> ContractAttributes(IMethodSymbol method, string name)
        => name == PatinaNames.ReturnsReceiver ? method.GetReturnTypeAttributes() : method.GetAttributes();

    /// <summary>
    /// The interface methods <paramref name="method"/> implements, explicitly or implicitly: for a property or event
    /// accessor, the interface's matching accessors.
    /// </summary>
    public static IEnumerable<IMethodSymbol> ImplementedInterfaceMethods(IMethodSymbol method)
    {
        if (!method.ExplicitInterfaceImplementations.IsEmpty)
        {
            foreach (var explicitImplementation in method.ExplicitInterfaceImplementations)
            {
                yield return explicitImplementation;
            }

            yield break;
        }

        if (method.ContainingType is not { } type || method.DeclaredAccessibility != Accessibility.Public
            || method.MethodKind is not (MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove))
        {
            yield break;
        }

        var name = method.AssociatedSymbol?.Name ?? method.Name;
        foreach (var @interface in type.AllInterfaces)
        {
            foreach (var member in @interface.GetMembers(name))
            {
                var candidate = member switch
                {
                    IMethodSymbol m => m,
                    IPropertySymbol property => method.MethodKind == MethodKind.PropertySet ? property.SetMethod : property.GetMethod,
                    IEventSymbol @event => method.MethodKind == MethodKind.EventRemove ? @event.RemoveMethod : @event.AddMethod,
                    _ => null,
                };

                if (candidate is not null && SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(candidate), method))
                {
                    yield return candidate;
                }
            }
        }
    }

    /// <summary>
    /// A method whose return is <c>[AllocatedFrom]</c>: the value comes from the receiver (true), or, for
    /// <c>[AllocatedFrom(nameof(pool))]</c>, from the argument of the parameter whose ordinal is
    /// <paramref name="parameter"/> (-1 otherwise).
    /// </summary>
    private static bool IsAllocatedFrom(IMethodSymbol method, out int parameter)
    {
        parameter = -1;
        if (method.MethodKind == MethodKind.Constructor || method.ReturnsVoid)
        {
            return false;
        }

        foreach (var candidate in SelfAndOverridden(method))
        {
            foreach (var attribute in candidate.GetReturnTypeAttributes())
            {
                if (!IsPatinaAttribute(attribute, PatinaNames.AllocatedFrom))
                {
                    continue;
                }

                if (attribute.ConstructorArguments.Length == 1 && attribute.ConstructorArguments[0].Value is string name)
                {
                    foreach (var p in method.Parameters)
                    {
                        if (p.Name == name)
                        {
                            parameter = p.Ordinal;
                        }
                    }

                    return false;
                }

                return !method.IsStatic;
            }
        }

        return false;
    }

    private static bool HasMethodAttribute(IMethodSymbol method, string name)
    {
        foreach (var candidate in SelfAndOverridden(method))
        {
            if (HasPatinaAttribute(candidate.GetAttributes(), name))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether the return is borrowed by an explicit attribute or manifest fact (same precedence as the return rules).</summary>
    private static bool IsDeclaredBorrowed(IMethodSymbol method, List<ManifestEntry> manifestEntries)
    {
        foreach (var candidate in SelfAndOverridden(method))
        {
            var returnAttributes = candidate.GetReturnTypeAttributes();
            if (HasPatinaAttribute(returnAttributes, PatinaNames.Owned))
            {
                return false;
            }

            if (HasPatinaAttribute(returnAttributes, PatinaNames.Borrowed)
                || (candidate.AssociatedSymbol is IPropertySymbol property && HasPatinaAttribute(property.GetAttributes(), PatinaNames.Borrowed)))
            {
                return true;
            }
        }

        foreach (var entry in manifestEntries)
        {
            if (entry.Returns is { } returns)
            {
                return returns == ReturnOwnership.Borrowed;
            }
        }

        return false;
    }

    private ReturnOwnership ComputeReturnOwnership(IMethodSymbol method, List<ManifestEntry> manifestEntries, ITypeSymbol? effectiveReturnType, DisposableTracking tracking, InferredMethod? inferred)
    {
        if (method.MethodKind == MethodKind.Constructor)
        {
            return IsTracked(method.ContainingType, tracking) ? ReturnOwnership.Owned : ReturnOwnership.Borrowed;
        }

        // An owned bool or void is meaningless (for example Socket.AcceptAsync(SocketAsyncEventArgs)).
        if (effectiveReturnType is null || effectiveReturnType.SpecialType == SpecialType.System_Boolean)
        {
            return ReturnOwnership.Borrowed;
        }

        // 1. Explicit attributes win. [return: AllocatedFrom] hands over ownership too.
        foreach (var candidate in SelfAndOverridden(method))
        {
            var returnAttributes = candidate.GetReturnTypeAttributes();
            if (HasPatinaAttribute(returnAttributes, PatinaNames.Owned)
                || HasPatinaAttribute(returnAttributes, PatinaNames.AllocatedFrom))
            {
                return ReturnOwnership.Owned;
            }

            if (HasPatinaAttribute(returnAttributes, PatinaNames.Borrowed))
            {
                return ReturnOwnership.Borrowed;
            }

            if (candidate.AssociatedSymbol is IPropertySymbol property && HasPatinaAttribute(property.GetAttributes(), PatinaNames.Borrowed))
            {
                return ReturnOwnership.Borrowed;
            }
        }

        // 2. The manifest.
        foreach (var entry in manifestEntries)
        {
            if (entry.Returns is { } returns)
            {
                return returns;
            }
        }

        // 3. Inferred from the body, for a method only this compilation calls.
        if (inferred?.Returns is { } inferredReturns)
        {
            return inferredReturns;
        }

        // 4. Default conventions, only for tracked return types.
        if (!IsTracked(effectiveReturnType, tracking))
        {
            return ReturnOwnership.Borrowed;
        }

        if (method.MethodKind is MethodKind.PropertyGet or MethodKind.EventAdd or MethodKind.EventRemove)
        {
            return ReturnOwnership.Borrowed;
        }

        if (HasOwnedFactoryName(method.Name))
        {
            return ReturnOwnership.Owned;
        }

        if (method.IsStatic && !method.IsExtensionMethod && method.MethodKind == MethodKind.Ordinary)
        {
            return ReturnOwnership.Owned;
        }

        return ReturnOwnership.Borrowed;
    }

    private bool ComputeReleasesReceiver(IMethodSymbol method, List<ManifestEntry> manifestEntries)
    {
        if (method.IsStatic)
        {
            return false;
        }

        var name = method.ExplicitInterfaceImplementations.IsEmpty ? method.Name : method.ExplicitInterfaceImplementations[0].Name;
        if (method.Parameters.IsEmpty && name is "Dispose" or "DisposeAsync")
        {
            return true;
        }

        foreach (var candidate in SelfAndOverridden(method))
        {
            foreach (var attribute in candidate.GetAttributes())
            {
                if (IsPatinaAttribute(attribute, PatinaNames.Releases) && attribute.ConstructorArguments.IsEmpty)
                {
                    return true;
                }
            }
        }

        // Nearest first: the first entry that says (this=releases or this=borrows) decides.
        foreach (var entry in manifestEntries)
        {
            if (entry.ReleasesReceiver is { } releases)
            {
                return releases;
            }
        }

        return false;
    }

    private static ParameterOwnership ComputeParameterOwnership(IMethodSymbol method, IParameterSymbol parameter, List<ManifestEntry> manifestEntries, InferredMethod? inferred)
    {
        foreach (var candidate in SelfAndOverridden(method))
        {
            if (parameter.Ordinal >= candidate.Parameters.Length)
            {
                break;
            }

            var attributes = candidate.Parameters[parameter.Ordinal].GetAttributes();
            foreach (var attribute in attributes)
            {
                if (IsPatinaAttribute(attribute, PatinaNames.OwnsWhen)
                    && attribute.ConstructorArguments.Length == 1
                    && attribute.ConstructorArguments[0].Value is bool whenReturns)
                {
                    return new ParameterOwnership(ParameterOwnershipKind.OwnsWhen, whenReturns: whenReturns);
                }
            }

            if (HasPatinaAttribute(attributes, PatinaNames.Owns))
            {
                return new ParameterOwnership(ParameterOwnershipKind.Owns);
            }

            if (parameter.RefKind == RefKind.Out && HasPatinaAttribute(attributes, PatinaNames.Owned))
            {
                return new ParameterOwnership(ParameterOwnershipKind.OwnedOut);
            }

            if (HasPatinaAttribute(attributes, PatinaNames.Borrowed))
            {
                return ParameterOwnership.Borrows;
            }

            foreach (var attribute in candidate.GetAttributes())
            {
                if (IsPatinaAttribute(attribute, PatinaNames.Releases)
                    && attribute.ConstructorArguments.Length == 1
                    && attribute.ConstructorArguments[0].Value is string name
                    && name == parameter.Name)
                {
                    return new ParameterOwnership(ParameterOwnershipKind.Releases);
                }
            }
        }

        foreach (var entry in manifestEntries)
        {
            if (entry.Arguments.TryGetValue(parameter.Ordinal, out var ownership))
            {
                return ownership;
            }
        }

        // Inferred from the body ([Owns]: it releases, stores or hands on the argument; [Owned] out: it writes only owned values).
        if (inferred is not null && parameter.Ordinal < inferred.Parameters.Length)
        {
            if (inferred.Parameters[parameter.Ordinal].Owns)
            {
                return new ParameterOwnership(ParameterOwnershipKind.Owns);
            }

            if (inferred.Parameters[parameter.Ordinal].OwnedOut)
            {
                return new ParameterOwnership(ParameterOwnershipKind.OwnedOut);
            }
        }

        return ParameterOwnership.Borrows;
    }

    /// <summary>Manifest entries for the method and the methods it overrides, nearest first.</summary>
    internal List<ManifestEntry> GetManifestEntries(IMethodSymbol method)
    {
        var result = new List<ManifestEntry>();
        foreach (var candidate in SelfAndOverridden(method))
        {
            var id = candidate.OriginalDefinition.GetDocumentationCommentId();
            if (id is not null && Manifest.TryGetMethod(id, out var entry))
            {
                result.Add(entry);
            }
        }

        return result;
    }

    /// <summary>
    /// The type whose ownership the method's return conveys: <c>T</c> for <c>Task&lt;T&gt;</c> and
    /// <c>ValueTask&lt;T&gt;</c>, the return type otherwise, or <see langword="null"/> for <c>void</c>.
    /// </summary>
    public ITypeSymbol? GetEffectiveReturnType(IMethodSymbol method, out bool awaited)
    {
        awaited = false;
        if (method.MethodKind == MethodKind.Constructor)
        {
            return method.ContainingType;
        }

        if (method.ReturnsVoid)
        {
            return null;
        }

        if (method.ReturnType is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } named
            && (SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, _taskOfT)
                || SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, _valueTaskOfT)))
        {
            awaited = true;
            return named.TypeArguments[0];
        }

        return method.ReturnType;
    }

    public static bool HasOwnedFactoryName(string name)
    {
        foreach (var prefix in s_ownedFactoryPrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal)
                && (name.Length == prefix.Length || !char.IsLower(name[prefix.Length])))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether passing a value to <paramref name="parameter"/> stores it in a collection: a parameter of
    /// generic element type on a method of an <c>IEnumerable</c> type (<c>List&lt;T&gt;.Add</c>, <c>Queue&lt;T&gt;.Enqueue</c>, ...).
    /// </summary>
    public bool IsCollectionStore(IParameterSymbol parameter)
    {
        if (parameter.OriginalDefinition.Type.TypeKind != TypeKind.TypeParameter
            || parameter.ContainingSymbol is not IMethodSymbol { IsStatic: false } method
            || IsCollectionLookup(method)
            || method.ContainingType is not { } type
            || _enumerable is null)
        {
            return false;
        }

        foreach (var @interface in type.AllInterfaces)
        {
            if (SymbolEqualityComparer.Default.Equals(@interface, _enumerable))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether a type has opted into ownership modeling: it (or a base type) is <c>[Owned]</c>, or it declares an
    /// <c>[Owns]</c> field or property. Field-level rules (PAT005 on fields, PAT007 on fields) apply only to these.
    /// </summary>
    public bool IsOwnershipAware(INamedTypeSymbol? type)
    {
        if (type is null)
        {
            return false;
        }

        type = type.OriginalDefinition;
        if (_awareCache.TryGetValue(type, out var aware))
        {
            return aware;
        }

        aware = false;
        for (var current = type; current is not null && !aware; current = current.BaseType)
        {
            aware = HasPatinaAttribute(current.GetAttributes(), PatinaNames.Owned);
        }

        if (!aware)
        {
            foreach (var member in type.GetMembers())
            {
                if (member is IFieldSymbol or IPropertySymbol && IsOwnsMember(member))
                {
                    aware = true;
                    break;
                }
            }
        }

        _awareCache.TryAdd(type, aware);
        return aware;
    }

    // ---------------------------------------------------------------------------------------------
    // Non-copyable types and generics (PAT026)
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Whether values of <paramref name="type"/> must never be duplicated: an <c>[Owned]</c> type (by the attribute on the
    /// type, a base type, or an interface; types tracked only as disposables or through the manifest do not count),
    /// a <c>[NoCopy]</c> type parameter (it may stand for one), or a nullable or tuple holding one.
    /// </summary>
    public bool IsNonCopyable(ITypeSymbol? type)
    {
        if (type is null || type.TypeKind == TypeKind.Error)
        {
            return false;
        }

        if (_nonCopyableCache.TryGetValue(type, out var nonCopyable))
        {
            return nonCopyable;
        }

        nonCopyable = ComputeNonCopyable(type, depth: 0);
        _nonCopyableCache.TryAdd(type, nonCopyable);
        return nonCopyable;
    }

    private static bool ComputeNonCopyable(ITypeSymbol type, int depth)
    {
        if (depth > 8)
        {
            return false;
        }

        switch (type)
        {
            case ITypeParameterSymbol typeParameter:
                return HasPatinaAttribute(typeParameter.GetAttributes(), PatinaNames.NoCopy);

            case INamedTypeSymbol named:
                if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
                {
                    return ComputeNonCopyable(named.TypeArguments[0], depth + 1);
                }

                if (named.IsTupleType)
                {
                    foreach (var element in named.TupleElements)
                    {
                        if (ComputeNonCopyable(element.Type, depth + 1))
                        {
                            return true;
                        }
                    }

                    return false;
                }

                for (var current = named; current is not null; current = current.BaseType)
                {
                    if (HasPatinaAttribute(current.OriginalDefinition.GetAttributes(), PatinaNames.Owned))
                    {
                        return true;
                    }
                }

                foreach (var @interface in named.AllInterfaces)
                {
                    if (HasPatinaAttribute(@interface.OriginalDefinition.GetAttributes(), PatinaNames.Owned))
                    {
                        return true;
                    }
                }

                return false;

            default:
                return false;
        }
    }

    /// <summary>
    /// Whether the generic declaring <paramref name="typeParameter"/> never duplicates a value of it: the parameter is
    /// <c>[NoCopy]</c>; its generic is marked <c>nocopy=true</c> in the manifest (the built-in one marks <c>Span&lt;T&gt;</c>,
    /// <c>ReadOnlySpan&lt;T&gt;</c>, <c>Task&lt;T&gt;</c>, <c>ValueTask&lt;T&gt;</c>, and channels); it belongs to a <c>Patina.Own</c> helper;
    /// or it belongs to a generic method or delegate type whose signature uses it only as by-reference parameters
    /// (<c>ref</c>, <c>in</c>, <c>out</c>), directly or through other <c>[NoCopy]</c> type parameters.
    /// </summary>
    public bool IsNoCopy(ITypeParameterSymbol typeParameter)
    {
        typeParameter = typeParameter.OriginalDefinition;
        if (_noCopyCache.TryGetValue(typeParameter, out var safe))
        {
            return safe;
        }

        safe = ComputeNoCopy(typeParameter, new HashSet<ITypeParameterSymbol>(SymbolEqualityComparer.Default));
        _noCopyCache.TryAdd(typeParameter, safe);
        return safe;
    }

    private bool ComputeNoCopy(ITypeParameterSymbol typeParameter, HashSet<ITypeParameterSymbol> visiting)
    {
        typeParameter = typeParameter.OriginalDefinition;
        if (HasPatinaAttribute(typeParameter.GetAttributes(), PatinaNames.NoCopy))
        {
            return true;
        }

        if (!visiting.Add(typeParameter))
        {
            return true; // a recursive signature (delegate D<T>(ref T x, D<T> next)): decided by its other uses
        }

        try
        {
            if (typeParameter.DeclaringMethod is { } method)
            {
                if (GetOwnHelper(method) != OwnHelper.None)
                {
                    return true;
                }

                foreach (var entry in GetManifestEntries(method.OriginalDefinition))
                {
                    if (entry.NoCopy is { } declared)
                    {
                        return declared;
                    }
                }

                return UsedOnlyByReference(typeParameter, method, visiting);
            }

            if (typeParameter.DeclaringType is { } type)
            {
                var id = type.OriginalDefinition.GetDocumentationCommentId();
                if (id is not null && Manifest.TryGet(id, out var entry) && entry.NoCopy is { } declared)
                {
                    return declared;
                }

                return type.TypeKind == TypeKind.Delegate
                       && type.DelegateInvokeMethod is { } invoke
                       && UsedOnlyByReference(typeParameter, invoke, visiting);
            }

            return false;
        }
        finally
        {
            visiting.Remove(typeParameter);
        }
    }

    /// <summary>
    /// <c>static void Zero&lt;T&gt;(ref T state, RefAction&lt;T&gt; body)</c>: the signature never takes or returns a
    /// <typeparamref name="T"/> by value, so the method can only reach the caller's value through a reference.
    /// </summary>
    private bool UsedOnlyByReference(ITypeParameterSymbol typeParameter, IMethodSymbol method, HashSet<ITypeParameterSymbol> visiting)
    {
        if (!method.ReturnsVoid && Mentions(method.ReturnType, typeParameter, depth: 0))
        {
            return false;
        }

        foreach (var parameter in method.Parameters)
        {
            if (SymbolEqualityComparer.Default.Equals(parameter.Type, typeParameter))
            {
                if (parameter.RefKind == RefKind.None)
                {
                    return false;
                }
            }
            else if (Mentions(parameter.Type, typeParameter, depth: 0) && !OnlyInNoCopyPositions(parameter.Type, typeParameter, visiting, depth: 0))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether every occurrence of <paramref name="typeParameter"/> in <paramref name="type"/> is a type argument for a <c>[NoCopy]</c> type parameter.</summary>
    private bool OnlyInNoCopyPositions(ITypeSymbol type, ITypeParameterSymbol typeParameter, HashSet<ITypeParameterSymbol> visiting, int depth)
    {
        if (depth > 8 || type is not INamedTypeSymbol named)
        {
            return false; // arrays, pointers: their elements can be copied out freely
        }

        for (var current = named; current is not null; current = current.ContainingType)
        {
            var arguments = current.TypeArguments;
            var parameters = current.TypeParameters;
            for (var i = 0; i < arguments.Length && i < parameters.Length; i++)
            {
                var argument = arguments[i];
                if (SymbolEqualityComparer.Default.Equals(argument, typeParameter))
                {
                    if (!ComputeNoCopy(parameters[i], visiting))
                    {
                        return false;
                    }
                }
                else if (Mentions(argument, typeParameter, depth + 1) && !OnlyInNoCopyPositions(argument, typeParameter, visiting, depth + 1))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool Mentions(ITypeSymbol type, ITypeParameterSymbol typeParameter, int depth)
    {
        if (depth > 8)
        {
            return true;
        }

        switch (type)
        {
            case ITypeParameterSymbol other:
                return SymbolEqualityComparer.Default.Equals(other, typeParameter);
            case IArrayTypeSymbol array:
                return Mentions(array.ElementType, typeParameter, depth + 1);
            case IPointerTypeSymbol pointer:
                return Mentions(pointer.PointedAtType, typeParameter, depth + 1);
            case INamedTypeSymbol named:
                for (var current = named; current is not null; current = current.ContainingType)
                {
                    foreach (var argument in current.TypeArguments)
                    {
                        if (Mentions(argument, typeParameter, depth + 1))
                        {
                            return true;
                        }
                    }
                }

                return false;
            default:
                return false;
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Fields, parameters, and the Own helper
    // ---------------------------------------------------------------------------------------------

    /// <summary>Whether a parameter is declared <c>[Owns]</c>, so the method starts out owning its value.</summary>
    /// <summary>
    /// A by-value parameter its method only borrows: not <c>[Owns]</c>, and no <c>[Releases]</c>, manifest fact or
    /// inferred fact gives the method ownership of it. A lambda's parameter never is: whoever invokes the lambda decides,
    /// and Patina can't see that contract. PAT007 (release) and PAT018 (claim) share this judgement.
    /// </summary>
    public bool IsBorrowedParameter(IParameterSymbol parameter, DisposableTracking tracking)
        => parameter.RefKind is RefKind.None or RefKind.In
           && parameter.ContainingSymbol is IMethodSymbol { MethodKind: not MethodKind.AnonymousFunction } method
           && !IsOwnsParameter(parameter)
           && GetMethodOwnership(method, tracking).GetParameter(parameter.Ordinal).Kind == ParameterOwnershipKind.Borrows;

    /// <summary>
    /// Whether a parameter is <c>[Owns]</c>: on itself, or on the method it overrides or the interface method it implements,
    /// unless a nearer declaration says <c>[Borrowed]</c> or <c>[OwnsWhen]</c>.
    /// </summary>
    public static bool IsOwnsParameter(IParameterSymbol parameter)
    {
        if (HasPatinaAttribute(parameter.GetAttributes(), PatinaNames.Owns))
        {
            return true;
        }

        if (parameter.ContainingSymbol is not IMethodSymbol method)
        {
            return false;
        }

        foreach (var candidate in SelfAndOverridden(method))
        {
            if (parameter.Ordinal >= candidate.Parameters.Length)
            {
                return false;
            }

            var attributes = candidate.Parameters[parameter.Ordinal].GetAttributes();
            if (HasPatinaAttribute(attributes, PatinaNames.Owns))
            {
                return true;
            }

            if (HasPatinaAttribute(attributes, PatinaNames.Borrowed) || HasPatinaAttribute(attributes, PatinaNames.OwnsWhen))
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>Whether a field or property is declared <c>[Owns]</c>.</summary>
    public static bool IsOwnsMember(ISymbol member)
    {
        if (HasPatinaAttribute(member.GetAttributes(), PatinaNames.Owns))
        {
            return true;
        }

        return member is IFieldSymbol { AssociatedSymbol: IPropertySymbol property }
               && HasPatinaAttribute(property.GetAttributes(), PatinaNames.Owns);
    }

    /// <summary>Collection methods that take an element only to find it: <c>Contains(x)</c>, <c>IndexOf(x)</c>, <c>Remove(x)</c>.</summary>
    private static bool IsCollectionLookup(IMethodSymbol method)
        => method.Name is "Contains" or "ContainsKey" or "ContainsValue" or "IndexOf" or "LastIndexOf" or "Remove" or "BinarySearch";

    /// <summary>
    /// Collection methods that take elements out: values lent to the collection may be released by whoever
    /// removed them, so Patina stops judging them.
    /// </summary>
    public static bool IsCollectionRemoval(IMethodSymbol method)
        => method.Name is "Remove" or "RemoveAt" or "RemoveAll" or "RemoveRange" or "RemoveWhere" or "RemoveFirst" or "RemoveLast"
            or "Clear" or "TryRemove" or "Dequeue" or "TryDequeue" or "Pop" or "TryPop";

    /// <summary>
    /// An <c>[Owns]</c> field or property holding a collection of disposables: the containing object owns the
    /// elements (see <see cref="Patina.Generation.OwnedCollection"/>). Not an array named with <c>[Owns(Pool = ...)]</c>.
    /// </summary>
    public static bool IsOwnedCollection(ISymbol member)
    {
        var type = member switch
        {
            IFieldSymbol field => field.Type,
            IPropertySymbol { IsIndexer: false } property => property.Type,
            _ => null,
        };

        if (type is null || !IsOwnsMember(member))
        {
            return false;
        }

        var owns = member.GetAttributes().Concat(member is IFieldSymbol { AssociatedSymbol: IPropertySymbol backing } ? backing.GetAttributes() : Enumerable.Empty<AttributeData>())
            .FirstOrDefault(a => a.AttributeClass?.Name == PatinaNames.Owns);
        if (owns is not null && owns.NamedArguments.Any(a => a.Key == "Pool"))
        {
            return false;
        }

        return Patina.Generation.OwnedCollection.TryGetElements(type, out _, out _);
    }

    /// <summary>Recognizes <c>Patina.Own.Give/Take/Escape/Forget</c>, including user-defined copies of <c>Own</c>.</summary>
    public static OwnHelper GetOwnHelper(IMethodSymbol method)
    {
        var type = method.ContainingType;
        if (type is null || type.Name != "Own" || !IsPatinaNamespace(type.ContainingNamespace) || !method.IsStatic)
        {
            return OwnHelper.None;
        }

        return method.Name switch
        {
            "Give" => OwnHelper.Give,
            "Take" => OwnHelper.Take,
            "Escape" => OwnHelper.Escape,
            "Claim" => OwnHelper.Claim,
            "Forget" => OwnHelper.Forget,
            _ => OwnHelper.None,
        };
    }

    // ---------------------------------------------------------------------------------------------
    // Attribute matching (by name, so users may declare their own copies, as with nullable attributes)
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Where a method's contract can be written, nearest first: the method, the methods it overrides, then the interface
    /// methods any of them implements. An implementation of <c>void Take([Owns] Stream s)</c> takes ownership too.
    /// </summary>
    internal static IEnumerable<IMethodSymbol> SelfAndOverridden(IMethodSymbol method)
    {
        var chain = new List<IMethodSymbol>();
        for (var current = method; current is not null; current = current.OverriddenMethod)
        {
            chain.Add(current);
            yield return current;
        }

        HashSet<IMethodSymbol>? seen = null;
        foreach (var member in chain)
        {
            foreach (var implemented in ImplementedInterfaceMethods(member))
            {
                if ((seen ??= new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default)).Add(implemented))
                {
                    yield return implemented;
                }
            }
        }
    }

    public static bool HasPatinaAttribute(ImmutableArray<AttributeData> attributes, string name)
    {
        foreach (var attribute in attributes)
        {
            if (IsPatinaAttribute(attribute, name))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsPatinaAttribute(AttributeData attribute, string name)
    {
        var type = attribute.AttributeClass;
        return type is not null && type.Name == name && IsPatinaNamespace(type.ContainingNamespace);
    }

    private static bool IsPatinaNamespace(INamespaceSymbol? ns)
        => ns is { Name: "Patina" } && ns.ContainingNamespace is { IsGlobalNamespace: true };
}

/// <summary>Metadata names of the Patina annotations.</summary>
internal static class PatinaNames
{
    public const string Owned = "OwnedAttribute";
    public const string Borrowed = "BorrowedAttribute";
    public const string Owns = "OwnsAttribute";
    public const string Releases = "ReleasesAttribute";
    public const string OwnsWhen = "OwnsWhenAttribute";
    public const string AllocatedFrom = "AllocatedFromAttribute";
    public const string InvalidatesBorrows = "InvalidatesBorrowsAttribute";
    public const string NoCopy = "NoCopyAttribute";
    public const string Consuming = "ConsumingAttribute";
    public const string ReturnsReceiver = "ThisAttribute";
    public const string ArenaObject = "ArenaObjectAttribute";
    public const string RegionOf = "RegionOfAttribute";
    public const string StoredIn = "StoredInAttribute";
    public const string NoGC = "NoGCAttribute";
}
