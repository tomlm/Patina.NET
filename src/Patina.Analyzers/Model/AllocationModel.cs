using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Patina.Analyzers.Model;

/// <summary>How a call made from <c>[NoGC]</c> code is judged.</summary>
internal enum CallVerdict : byte
{
    /// <summary>Known not to allocate: <c>[NoGC]</c>, a manifest entry, or (in this compilation) inferred from its body.</summary>
    Free,

    /// <summary>Known to allocate: a member on the allocating list, or a body in this compilation that allocates.</summary>
    Allocates,

    /// <summary>Nothing says it doesn't allocate: a library member without <c>[NoGC]</c> or a manifest entry, a virtual member without <c>[NoGC]</c>, a delegate.</summary>
    Unknown,
}

/// <summary>A call's verdict, and why: for the message of a call that allocates or isn't known not to.</summary>
internal readonly record struct CallJudgement(CallVerdict Verdict, string? Reason)
{
    public static CallJudgement Free { get; } = new(CallVerdict.Free, null);
}

/// <summary>
/// What Patina knows about GC allocations, for <c>[NoGC]</c> (PAT051-PAT054): which code is marked, and whether a call
/// is known to be allocation-free. Facts come from <c>[NoGC]</c> first, then the manifest (<c>nogc=true</c>), then the
/// list of members known to allocate, then (for code in this compilation) the method's body.
/// </summary>
internal sealed class AllocationModel
{
    private readonly OwnershipModel _model;
    private readonly ConcurrentDictionary<ISymbol, bool> _noGCCache = new(SymbolEqualityComparer.Default);
    private readonly ConcurrentDictionary<IMethodSymbol, IMethodSymbol?> _factoryConstructors = new(SymbolEqualityComparer.Default);
    private AllocationInference? _inference;

    public AllocationModel(OwnershipModel model)
    {
        _model = model;
    }

    public Compilation Compilation => _model.Compilation;

    internal OwnershipModel Ownership => _model;

    /// <summary>Infers allocation-freedom from bodies in this compilation (created on first use).</summary>
    public AllocationInference Inference
        => System.Threading.Volatile.Read(ref _inference)
           ?? System.Threading.Interlocked.CompareExchange(ref _inference, new AllocationInference(this), null)
           ?? _inference!;

    // ---------------------------------------------------------------------------------------------
    // [NoGC]
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Whether <paramref name="method"/> must be allocation-free: <c>[NoGC]</c> on it, on its property or event, on a
    /// local function's containing method, on a containing type, or on its assembly, nearest first; <c>[NoGC(false)]</c>
    /// opts out.
    /// </summary>
    public bool IsNoGC(IMethodSymbol method)
    {
        method = Normalize(method);
        if (!_noGCCache.TryGetValue(method, out var result))
        {
            result = ComputeNoGC(method);
            _noGCCache.TryAdd(method, result);
        }

        return result;
    }

    private bool ComputeNoGC(IMethodSymbol method)
    {
        if (Declared(method) is { } own)
        {
            return own;
        }

        // A static constructor runs once, the first time its type is used: a one-time cost that warm-up absorbs, like
        // static field initializers (never checked). [NoGC] on its type or assembly doesn't cover it.
        if (method.MethodKind == MethodKind.StaticConstructor)
        {
            return false;
        }

        if (method.AssociatedSymbol is { } property && Declared(property) is { } onProperty)
        {
            return onProperty;
        }

        // A local function or lambda is part of the code it is written in.
        if (method.MethodKind is MethodKind.LocalFunction or MethodKind.AnonymousFunction && method.ContainingSymbol is IMethodSymbol container)
        {
            return IsNoGC(container);
        }

        for (var type = method.ContainingType; type is not null; type = type.ContainingType)
        {
            if (Declared(type) is { } onType)
            {
                return onType;
            }
        }

        return method.ContainingAssembly is { } assembly && Declared(assembly) is true;
    }

    /// <summary>The <c>[NoGC]</c> on <paramref name="symbol"/> itself: true, false for <c>[NoGC(false)]</c>, or null.</summary>
    public static bool? Declared(ISymbol symbol)
    {
        foreach (var attribute in symbol.GetAttributes())
        {
            if (OwnershipModel.IsPatinaAttribute(attribute, PatinaNames.NoGC))
            {
                return attribute.ConstructorArguments.Length == 1 && attribute.ConstructorArguments[0].Value is bool enabled ? enabled : true;
            }
        }

        return null;
    }

    /// <summary>
    /// The <c>[NoGC]</c> member <paramref name="method"/> overrides or implements, if any: it must then be allocation-free
    /// too (PAT054).
    /// </summary>
    public IMethodSymbol? NoGCBase(IMethodSymbol method)
    {
        for (var overridden = method.OverriddenMethod; overridden is not null; overridden = overridden.OverriddenMethod)
        {
            if (IsNoGC(overridden))
            {
                return overridden;
            }
        }

        foreach (var implemented in method.ExplicitInterfaceImplementations)
        {
            if (IsNoGC(implemented))
            {
                return implemented;
            }
        }

        if (method.IsStatic || method.MethodKind is not (MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove)
            || method.ContainingType is not { } type)
        {
            return null;
        }

        var memberName = method.AssociatedSymbol?.Name ?? method.Name;
        foreach (var @interface in type.AllInterfaces)
        {
            foreach (var member in @interface.GetMembers(memberName))
            {
                var candidate = member switch
                {
                    IMethodSymbol m => m,
                    _ => null,
                };

                if (candidate is null && member is IPropertySymbol property)
                {
                    candidate = method.MethodKind == MethodKind.PropertySet ? property.SetMethod : property.GetMethod;
                }

                if (candidate is not null
                    && SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(candidate), method)
                    && IsNoGC(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    // ---------------------------------------------------------------------------------------------
    // Calls
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Judges a call to <paramref name="callee"/> from <c>[NoGC]</c> code. <paramref name="virtualDispatch"/>: the call
    /// is dispatched at run time (a virtual, abstract or interface member called through a reference that isn't known
    /// to be exactly its type), so only a <c>[NoGC]</c> or listed member is trusted.
    /// </summary>
    public CallJudgement JudgeCall(IMethodSymbol callee, bool virtualDispatch)
    {
        // Before normalizing, which replaces the collection's key type with its type parameter.
        if (BoxesKeysInDefaultComparer(callee) is { } boxing)
        {
            return new(CallVerdict.Unknown, boxing);
        }

        callee = Normalize(callee);
        if (callee.MethodKind == MethodKind.DelegateInvoke)
        {
            return new(CallVerdict.Unknown, "it invokes a delegate, whose target isn't known");
        }

        // [UnsafeAccessor] externs reach a field (no allocation) or run a constructor; a generated factory
        // (arena.New<T>(args), pool.New(args), the native ones) runs a constructor on memory its allocator hands out.
        switch (Accessor(callee))
        {
            case AccessorTarget.Field:
                return CallJudgement.Free;
            case AccessorTarget.Constructor when AccessedConstructor(callee) is { } accessed:
                return JudgeCall(accessed, virtualDispatch: false);
        }

        if (FactoryConstructor(callee) is { } constructor)
        {
            return JudgeCall(constructor, virtualDispatch: false);
        }

        if (IsNoGC(callee) || callee.IsPartialDefinition && callee.PartialImplementationPart is null)
        {
            return CallJudgement.Free; // [NoGC], or a partial method with no implementation, whose calls the compiler removes
        }

        // A manifest entry for the member wins; nogc=false on it also keeps its type's entry from covering it.
        var onMember = ManifestMember(callee);
        if (onMember is true)
        {
            return CallJudgement.Free;
        }

        if (KnownAllocating(callee) is { } allocates)
        {
            return new(CallVerdict.Allocates, allocates);
        }

        if (onMember is null && ManifestType(callee) is true)
        {
            return CallJudgement.Free;
        }

        if (IsTrivialConstructor(callee)
            || callee.MethodKind == MethodKind.Constructor && callee.ContainingType?.SpecialType == SpecialType.System_Object)
        {
            return CallJudgement.Free;
        }

        if (virtualDispatch && IsDispatched(callee))
        {
            return new(CallVerdict.Unknown, "it is virtual, and only a [NoGC] member's overrides are checked");
        }

        if (SymbolEqualityComparer.Default.Equals(callee.ContainingAssembly, Compilation.Assembly))
        {
            return Inference.Judge(callee);
        }

        return new(CallVerdict.Unknown, null);
    }

    /// <summary>
    /// A <c>Dictionary</c> or <c>HashSet</c> lookup whose key is a struct that doesn't implement <c>IEquatable&lt;T&gt;</c>:
    /// the default comparer falls back to <c>object.Equals</c> and boxes the key on every call. Unknown rather than
    /// allocating, since a comparer passed to the collection's constructor avoids it.
    /// </summary>
    private static string? BoxesKeysInDefaultComparer(IMethodSymbol callee)
    {
        if (callee.ContainingType is not { IsGenericType: true } collection
            || collection.ContainingNamespace?.ToDisplayString() != "System.Collections.Generic"
            || (collection.Name, callee.Name) is not (("Dictionary", "TryGetValue" or "ContainsKey") or ("HashSet", "Contains")))
        {
            return null;
        }

        var key = collection.TypeArguments[0];
        if (!key.IsValueType || key.TypeKind == TypeKind.Enum || key.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
            || key.AllInterfaces.Any(i => i is { Name: "IEquatable", Arity: 1 } && i.ContainingNamespace?.ToDisplayString() == "System"
                                          && SymbolEqualityComparer.Default.Equals(i.TypeArguments[0], key)))
        {
            return null;
        }

        var name = key.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        return $"the default comparer boxes a '{name}' key on every lookup; implement IEquatable<{name}>, or pass the collection a comparer";
    }

    private enum AccessorTarget
    {
        None,
        Field,
        Constructor,
    }

    /// <summary>What an <c>[UnsafeAccessor]</c> extern reaches, if <paramref name="method"/> is one.</summary>
    private static AccessorTarget Accessor(IMethodSymbol method)
    {
        if (!method.IsExtern)
        {
            return AccessorTarget.None;
        }

        foreach (var attribute in method.GetAttributes())
        {
            if (attribute.AttributeClass is not { Name: "UnsafeAccessorAttribute" } || attribute.ConstructorArguments.Length != 1
                || attribute.ConstructorArguments[0].Value is not int kind)
            {
                continue;
            }

            // UnsafeAccessorKind: Constructor = 0, Method = 1, StaticMethod = 2, Field = 3, StaticField = 4.
            string? name = null;
            foreach (var named in attribute.NamedArguments)
            {
                if (named.Key == "Name")
                {
                    name = named.Value.Value as string;
                }
            }

            return kind switch
            {
                0 => AccessorTarget.Constructor,
                1 when name == ".ctor" => AccessorTarget.Constructor,
                3 or 4 => AccessorTarget.Field,
                _ => AccessorTarget.None, // a method: judged like any other extern
            };
        }

        return AccessorTarget.None;
    }

    /// <summary>The constructor an <c>[UnsafeAccessor]</c> extern runs: on its first parameter's type (a method named <c>.ctor</c>), or its return type.</summary>
    private static IMethodSymbol? AccessedConstructor(IMethodSymbol accessor)
    {
        var onTarget = accessor.Parameters.Length > 0 && accessor.ReturnsVoid;
        var type = onTarget ? accessor.Parameters[0].Type : accessor.ReturnType;
        if (type is not INamedTypeSymbol named)
        {
            return null;
        }

        var skip = onTarget ? 1 : 0;
        foreach (var constructor in named.InstanceConstructors)
        {
            if (constructor.Parameters.Length != accessor.Parameters.Length - skip)
            {
                continue;
            }

            var match = true;
            for (var i = 0; i < constructor.Parameters.Length && match; i++)
            {
                match = SymbolEqualityComparer.Default.Equals(constructor.Parameters[i].Type.WithNullableAnnotation(NullableAnnotation.None), accessor.Parameters[i + skip].Type.WithNullableAnnotation(NullableAnnotation.None));
            }

            if (match)
            {
                return constructor;
            }
        }

        return null;
    }

    /// <summary>
    /// The constructor a Patina-generated factory runs (through its <c>[UnsafeAccessor]</c>, directly or through another
    /// generated factory), so a call to the factory is judged as a call to the constructor: the allocator part reuses
    /// memory. Null for anything else.
    /// </summary>
    public IMethodSymbol? FactoryConstructor(IMethodSymbol method)
    {
        method = Normalize(method);
        if (!_factoryConstructors.TryGetValue(method, out var constructor))
        {
            constructor = FindFactoryConstructor(method, depth: 0);
            _factoryConstructors.TryAdd(method, constructor);
        }

        return constructor;
    }

    private IMethodSymbol? FindFactoryConstructor(IMethodSymbol method, int depth)
    {
        if (depth > 3 || !IsPatinaGenerated(method)
            || !SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, Compilation.Assembly)
            || Inference.BodyOf(method) is not { } body)
        {
            return null;
        }

        foreach (var operation in body.DescendantsAndSelf())
        {
            if (operation is not IInvocationOperation { TargetMethod: var target })
            {
                continue;
            }

            target = Normalize(target);
            if (Accessor(target) == AccessorTarget.Constructor && AccessedConstructor(target) is { } accessed)
            {
                return accessed;
            }

            if (FindFactoryConstructor(target, depth + 1) is { } inner)
            {
                return inner;
            }
        }

        return null;
    }

    /// <summary>Code Patina's generators wrote: <c>[GeneratedCode("Patina", ...)]</c> on it or a containing type.</summary>
    private static bool IsPatinaGenerated(ISymbol symbol)
    {
        for (var current = symbol; current is not null; current = current.ContainingType)
        {
            foreach (var attribute in current.GetAttributes())
            {
                if (attribute.AttributeClass is { Name: "GeneratedCodeAttribute" } && attribute.ConstructorArguments.Length > 0
                    && attribute.ConstructorArguments[0].Value as string == "Patina")
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Whether calling <paramref name="method"/> can reach a different body at run time.</summary>
    public static bool IsDispatched(IMethodSymbol method)
        => method.IsVirtual || method.IsAbstract || method.IsOverride || method.ContainingType?.TypeKind == TypeKind.Interface;

    /// <summary>A parameterless struct constructor with no body and no initializers: zeroes memory.</summary>
    private static bool IsTrivialConstructor(IMethodSymbol method)
        => method.MethodKind == MethodKind.Constructor && method.IsImplicitlyDeclared && method.Parameters.IsEmpty
           && method.ContainingType is { IsValueType: true } && method.DeclaringSyntaxReferences.IsEmpty;

    /// <summary>
    /// The manifest's <c>nogc=</c> on <paramref name="method"/> itself (exact, or any overload) or on its property; null when
    /// it says nothing.
    /// </summary>
    public bool? ManifestMember(IMethodSymbol method)
    {
        var manifest = _model.Manifest;
        var id = method.OriginalDefinition.GetDocumentationCommentId();
        if (id is not null)
        {
            // The exact overload's line may carry only ownership facts: then the overload-agnostic line decides.
            if (manifest.TryGet(id, out var exact) && exact.NoGC is { } onOverload)
            {
                return onOverload;
            }

            var paren = id.IndexOf('(');
            if (paren > 0 && manifest.TryGet(id.Substring(0, paren), out var anyOverload) && anyOverload.NoGC is { } onMethod)
            {
                return onMethod;
            }
        }

        return method.AssociatedSymbol?.OriginalDefinition.GetDocumentationCommentId() is { } propertyId
               && manifest.TryGet(propertyId, out var propertyEntry) && propertyEntry.NoGC is { } onProperty
            ? onProperty
            : null;
    }

    /// <summary>The manifest's <c>nogc=</c> on the method's type or a containing type: a type entry covers every member.</summary>
    public bool? ManifestType(IMethodSymbol method)
    {
        var manifest = _model.Manifest;
        for (var type = method.ContainingType?.OriginalDefinition; type is not null; type = type.ContainingType?.OriginalDefinition)
        {
            var typeId = type.GetDocumentationCommentId();
            if (typeId is not null && manifest.TryGet(typeId, out var typeEntry) && typeEntry.NoGC is { } onType)
            {
                return onType;
            }
        }

        return null;
    }

    /// <summary>Why a call to <paramref name="method"/> allocates, when it is a member known to: else null.</summary>
    public static string? KnownAllocating(IMethodSymbol method)
    {
        var type = method.ContainingType?.OriginalDefinition;
        if (type is null)
        {
            return null;
        }

        var typeName = MetadataName(type);
        if (AllocatingMembers.Contains(typeName + "::" + method.Name) || AllocatingMembers.Contains(typeName + "::*"))
        {
            return typeName.StartsWith("System.String", StringComparison.Ordinal) || method.Name.StartsWith("ToString", StringComparison.Ordinal) || method.Name == "Format"
                ? $"'{Display(method)}' builds a new string; format into a Span<char> instead"
                : $"'{Display(method)}' allocates";
        }

        if (method.Name is "ToString" or "ToArray" or "ToList" && method.ReturnType.IsReferenceType)
        {
            return method.Name == "ToString"
                ? $"'{Display(method)}' builds a new string; format into a Span<char> with TryFormat instead"
                : $"'{Display(method)}' allocates a new collection";
        }

        return null;
    }

    /// <summary>
    /// Whether a constructor runs its type's field and property initializers: every instance constructor except one that
    /// chains to another with <c>this(...)</c> (which runs them).
    /// </summary>
    public static bool RunsInitializers(IMethodSymbol constructor)
    {
        foreach (var reference in constructor.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorDeclarationSyntax { Initializer: { } initializer }
                && initializer.ThisOrBaseKeyword.ValueText == "this")
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// A constructor declared without <c>: base(...)</c> or <c>: this(...)</c>, a primary constructor whose type names its
    /// base without arguments (<c>class D(int x) : B</c>), or a constructor not declared at all.
    /// </summary>
    public static bool CallsBaseImplicitly(IMethodSymbol constructor)
    {
        foreach (var reference in constructor.DeclaringSyntaxReferences)
        {
            return reference.GetSyntax() switch
            {
                Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorDeclarationSyntax { Initializer: null } => true,
                Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax => PrimaryConstructorBaseCall(constructor) is null,
                _ => false,
            };
        }

        return true;
    }

    /// <summary>A primary constructor's explicit base call, <c>: Base(args)</c> in its type's base list; null otherwise.</summary>
    public static Microsoft.CodeAnalysis.CSharp.Syntax.PrimaryConstructorBaseTypeSyntax? PrimaryConstructorBaseCall(IMethodSymbol constructor)
    {
        foreach (var reference in constructor.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax { ParameterList: not null, BaseList: { } bases })
            {
                foreach (var baseType in bases.Types)
                {
                    if (baseType is Microsoft.CodeAnalysis.CSharp.Syntax.PrimaryConstructorBaseTypeSyntax call)
                    {
                        return call;
                    }
                }
            }
        }

        return null;
    }

    /// <summary>
    /// The base constructor a constructor calls without saying so (no <c>: base(...)</c>, an implicit or primary
    /// constructor): the base class's parameterless one. Null for a struct or a class deriving from <c>object</c>.
    /// </summary>
    public static IMethodSymbol? ImplicitBaseConstructor(INamedTypeSymbol type)
    {
        if (type.TypeKind != TypeKind.Class || type.BaseType is not { SpecialType: not SpecialType.System_Object } baseType)
        {
            return null;
        }

        foreach (var constructor in baseType.InstanceConstructors)
        {
            if (constructor.Parameters.IsEmpty)
            {
                return constructor;
            }
        }

        return null;
    }

    /// <summary>A method whose body has a <c>yield</c> (outside nested functions): an iterator, which allocates its enumerator.</summary>
    public static bool IsIterator(IMethodSymbol method)
    {
        foreach (var reference in method.DeclaringSyntaxReferences)
        {
            foreach (var node in reference.GetSyntax().DescendantNodes(n => n is not (Microsoft.CodeAnalysis.CSharp.Syntax.AnonymousFunctionExpressionSyntax or Microsoft.CodeAnalysis.CSharp.Syntax.LocalFunctionStatementSyntax)))
            {
                if (node is Microsoft.CodeAnalysis.CSharp.Syntax.YieldStatementSyntax)
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static IMethodSymbol Normalize(IMethodSymbol method)
    {
        method = (method.ReducedFrom ?? method).OriginalDefinition;
        return method.PartialImplementationPart ?? method;
    }

    public static string MetadataName(INamedTypeSymbol type)
    {
        var name = type.MetadataName;
        for (var outer = type.ContainingType; outer is not null; outer = outer.ContainingType)
        {
            name = outer.MetadataName + "." + name;
            type = outer;
        }

        var ns = type.ContainingNamespace;
        return ns is null || ns.IsGlobalNamespace ? name : ns.ToDisplayString() + "." + name;
    }

    public static string Display(IMethodSymbol method)
    {
        var owner = method.ContainingType?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        var name = method.MethodKind switch
        {
            MethodKind.Constructor => owner + "..ctor",
            MethodKind.PropertyGet or MethodKind.PropertySet => method.AssociatedSymbol?.Name ?? method.Name,
            _ => method.Name,
        };

        return method.MethodKind is MethodKind.Constructor or MethodKind.LocalFunction || owner is null ? name : owner + "." + name;
    }

    /// <summary>
    /// Library members that allocate on the GC heap, by <c>Namespace.Type`N::Member</c> (<c>::*</c> for every member).
    /// Carried over from Keen#'s allocation checker (allocating-members.txt); any <c>ToString</c>, <c>ToArray</c> or
    /// <c>ToList</c> that returns a reference type is caught by name as well.
    /// </summary>
    private static readonly HashSet<string> AllocatingMembers = new(StringComparer.Ordinal)
    {
        // Strings: every new string is a GC object.
        "System.String::Concat", "System.String::Format", "System.String::Join", "System.String::Substring",
        "System.String::Replace", "System.String::ReplaceLineEndings", "System.String::Split", "System.String::Trim",
        "System.String::TrimStart", "System.String::TrimEnd", "System.String::Insert", "System.String::Remove",
        "System.String::PadLeft", "System.String::PadRight", "System.String::ToUpper", "System.String::ToLower",
        "System.String::ToUpperInvariant", "System.String::ToLowerInvariant", "System.String::Normalize",
        "System.String::Create", "System.String::Copy", "System.String::ToCharArray", "System.String::.ctor",
        "System.Runtime.CompilerServices.DefaultInterpolatedStringHandler::ToStringAndClear",
        "System.Text.Encoding::GetString", "System.Enum::GetName", "System.Enum::GetNames", "System.Enum::GetValues",
        "System.Enum::Format",

        // LINQ over IEnumerable<T>: enumerators, closures and buffers.
        "System.Linq.Enumerable::*", "System.Linq.Queryable::*",

        // Reflection-style creation and array helpers.
        "System.Activator::CreateInstance", "System.Array::Resize", "System.Array::CreateInstance",
        "System.Array::CreateInstanceFromArrayType", "System.Array::Clone", "System.Array::ConvertAll",
        "System.Array::FindAll", "System.Object::MemberwiseClone", "System.GC::AllocateArray",
        "System.GC::AllocateUninitializedArray", "System.Runtime.CompilerServices.RuntimeHelpers::GetSubArray",

        // Delegates.
        "System.Delegate::Combine", "System.Delegate::Remove", "System.Delegate::CreateDelegate",
        "System.Reflection.MethodInfo::CreateDelegate",

        // Tasks.
        "System.Threading.Tasks.Task::Run", "System.Threading.Tasks.Task::FromResult",
        "System.Threading.Tasks.Task::ContinueWith", "System.Threading.Tasks.Task`1::ContinueWith",

        // Pool members that allocate an owner object on every call.
        "System.Buffers.MemoryPool`1::Rent", "CommunityToolkit.HighPerformance.Buffers.MemoryOwner`1::Allocate",

        // Patina.Runtime: wrapping a pool in a limit allocates the wrapper; do it once, in setup.
        "Patina.Runtime.ArrayPoolExtensions::WithLimit",
    };
}
