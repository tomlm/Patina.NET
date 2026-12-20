using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Patina.Analyzers.Flow;

namespace Patina.Analyzers.Model;

/// <summary>What a method does with an arena-object (or delegate) parameter, for the region rules (PAT032).</summary>
internal enum InferredRegion : byte
{
    /// <summary>Not a parameter the region rules care about, or declared: nothing inferred.</summary>
    None,

    /// <summary>Used, passed on to borrows, or returned, but never kept: <c>[Borrowed]</c>.</summary>
    Borrowed,

    /// <summary>Kept only in the receiver, or in an object from another parameter's region: <c>[StoredIn]</c>.</summary>
    StoredIn,

    /// <summary>Kept somewhere else, or used in a way inference can't follow: no attribute.</summary>
    Escapes,
}

/// <summary>
/// The facts inferred for one parameter. <see cref="OwnedOut"/>: an out parameter the body only ever writes owned values
/// (or null) to, so the caller owns what comes out, as if declared <c>[Owned] out</c>.
/// </summary>
internal readonly record struct InferredParameter(bool Owns, InferredRegion Region, string? StoredInTarget, bool OwnedOut = false);

/// <summary>
/// The ownership facts Patina infers for a method from its body: what it does with each parameter, and what its result
/// is. A fact that is declared (an attribute, a manifest entry) is never inferred; the declaration wins.
/// </summary>
internal sealed class InferredMethod : IEquatable<InferredMethod>
{
    public InferredMethod(ImmutableArray<InferredParameter> parameters, ReturnOwnership? returns, bool returnsReceiver, bool hasRegionOf, string? regionOf)
    {
        Parameters = parameters;
        Returns = returns;
        ReturnsReceiver = returnsReceiver;
        HasRegionOf = hasRegionOf;
        RegionOf = regionOf;
    }

    public ImmutableArray<InferredParameter> Parameters { get; }

    /// <summary><c>[return: Owned]</c> (every return is owned) or a borrow (every return is borrowed); null when mixed or unknown.</summary>
    public ReturnOwnership? Returns { get; }

    /// <summary><c>[return: This]</c>: an instance method of a class whose every return is <c>this</c>.</summary>
    public bool ReturnsReceiver { get; }

    /// <summary><c>[return: RegionOf]</c> inferred; <see cref="RegionOf"/> is the parameter's name, or null for the receiver.</summary>
    public bool HasRegionOf { get; }

    public string? RegionOf { get; }

    public bool Equals(InferredMethod? other)
        => other is not null
           && Returns == other.Returns
           && ReturnsReceiver == other.ReturnsReceiver
           && HasRegionOf == other.HasRegionOf
           && RegionOf == other.RegionOf
           && SameParameters(Parameters, other.Parameters);

    private static bool SameParameters(ImmutableArray<InferredParameter> a, ImmutableArray<InferredParameter> b)
    {
        if (a.Length != b.Length)
        {
            return false;
        }

        for (var i = 0; i < a.Length; i++)
        {
            if (!a[i].Equals(b[i]))
            {
                return false;
            }
        }

        return true;
    }

    public override bool Equals(object? obj) => Equals(obj as InferredMethod);

    public override int GetHashCode() => Parameters.Length ^ (ReturnsReceiver ? 1 : 0);
}

/// <summary>
/// Infers Patina's ownership attributes for methods whose callers are all in this compilation: private and internal
/// methods, constructors and local functions that are non-virtual, implement no interface, and have a body. Public
/// API still declares its attributes, as Rust requires signatures to (PAT042 reports what a public body implies).
/// </summary>
/// <remarks>
/// <para>Per parameter: <c>[Owns]</c> when the body releases it (<c>Dispose</c>, a <c>[Releases]</c> or <c>[Consuming]</c>
/// method, a <c>using</c> alias), gives it away with <c>Own.Give</c>, stores it in an <c>[Owns]</c> member, or passes it to an
/// owning parameter. For an arena-object or delegate parameter, <c>[Borrowed]</c> when it is only used, or
/// <c>[StoredIn]</c> when it is kept in the receiver or in an object of another parameter's region. Per method:
/// <c>[return: Owned]</c> (or a borrow) when every return agrees, <c>[return: RegionOf]</c>, and <c>[return: This]</c>.</para>
/// <para>Facts are computed together for a method and every inferable method it reaches, iterating to a fixed point:
/// a parameter starts out borrowed and not owned, and only weakens (borrowed, then stored, then escapes) or gains
/// <c>[Owns]</c>; a recursive walk over a tree that only reads its nodes stays borrowed. Results are cached per
/// compilation. One solve runs at a time; on the solving thread, requests for a method being solved return its
/// current, provisional facts, and the model doesn't cache anything computed from them.</para>
/// </remarks>
internal sealed class OwnershipInference
{
    private readonly OwnershipModel _model;
    private readonly DisposableTracking _tracking;
    private readonly bool _hasInternalsVisibleTo;
    private readonly ConcurrentDictionary<IMethodSymbol, InferredMethod> _final = new(SymbolEqualityComparer.Default);
    private readonly ConcurrentDictionary<IMethodSymbol, InferredMethod> _publicFinal = new(SymbolEqualityComparer.Default);
    private readonly ConcurrentDictionary<IMethodSymbol, bool> _inferable = new(SymbolEqualityComparer.Default);
    private readonly ConcurrentDictionary<IMethodSymbol, IOperation> _bodies = new(SymbolEqualityComparer.Default);
    private readonly FixedPointSolver<InferredMethod> _solver;

    public OwnershipInference(OwnershipModel model, DisposableTracking tracking)
    {
        _model = model;
        _tracking = tracking;
        _solver = new FixedPointSolver<InferredMethod>(model.InferenceGate, Initial, Compute, Equals, Prepare);
        foreach (var attribute in model.Compilation.Assembly.GetAttributes())
        {
            if (attribute.AttributeClass is { Name: "InternalsVisibleToAttribute" })
            {
                _hasInternalsVisibleTo = true;
                break;
            }
        }
    }

    /// <summary>Whether this thread is in the middle of a solve: ownership computed now is provisional.</summary>
    public bool IsSolvingOnCurrentThread => _solver.IsSolvingOnCurrentThread;

    /// <summary>The inferred facts of <paramref name="method"/>, or null when it isn't inferable (public, virtual, no body...).</summary>
    public InferredMethod? Get(IMethodSymbol method)
    {
        method = OwnershipModel.Normalize(method);
        return IsInferable(method) ? Solve(method, _final) : null;
    }

    /// <summary>
    /// What the body of a method implies, whatever its accessibility (for PAT042 on public members). Its callees are
    /// still inferred only where they are inferable.
    /// </summary>
    public InferredMethod? GetImplied(IMethodSymbol method)
    {
        method = OwnershipModel.Normalize(method);
        if (IsInferable(method))
        {
            return Solve(method, _final);
        }

        return HasInferableShape(method) && NeedsInference(method) ? Solve(method, _publicFinal) : null;
    }

    /// <summary>
    /// Whether every caller of <paramref name="method"/> is in this compilation and sees its body: effectively private,
    /// or internal without <c>[InternalsVisibleTo]</c>; non-virtual; implementing no interface; with a body.
    /// </summary>
    public bool IsInferable(IMethodSymbol method)
    {
        method = OwnershipModel.Normalize(method);
        if (_inferable.TryGetValue(method, out var result))
        {
            return result;
        }

        result = HasInferableShape(method) && IsEffectivelyHidden(method) && NeedsInference(method);
        _inferable.TryAdd(method, result);
        return result;
    }

    /// <summary>
    /// The analyzer hands over a body it has already bound, so inference doesn't bind it again. Kept only for a method
    /// inference may read: one it infers, or a public one PAT042 judges. Returns whether the method is one of those.
    /// </summary>
    public bool SeedBody(IMethodSymbol method, IOperation body)
    {
        method = OwnershipModel.Normalize(method);
        if (!HasInferableShape(method) || !NeedsInference(method))
        {
            return false;
        }

        _bodies.TryAdd(method, body);
        return true;
    }

    private bool HasInferableShape(IMethodSymbol method)
    {
        if (method.MethodKind is not (MethodKind.Ordinary or MethodKind.Constructor or MethodKind.LocalFunction)
            || method.IsAbstract || method.IsVirtual || method.IsOverride || method.IsExtern
            || !method.ExplicitInterfaceImplementations.IsEmpty
            || method.DeclaringSyntaxReferences.Length != 1
            || !SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, _model.Compilation.Assembly))
        {
            return false;
        }

        return method.IsStatic || !OwnershipModel.ImplementedInterfaceMethods(method).Any();
    }

    private bool IsEffectivelyHidden(IMethodSymbol method)
    {
        if (method.MethodKind == MethodKind.LocalFunction)
        {
            return true;
        }

        var level = Level(method.DeclaredAccessibility);
        for (var type = method.ContainingType; type is not null; type = type.ContainingType)
        {
            level = Math.Min(level, Level(type.DeclaredAccessibility));
        }

        return level == 0 || (level == 1 && !_hasInternalsVisibleTo);

        static int Level(Accessibility accessibility)
            => accessibility switch
            {
                Accessibility.Private => 0,
                Accessibility.Internal or Accessibility.ProtectedAndInternal => 1,
                _ => 2,
            };
    }

    /// <summary>A cheap filter before any body is bound: a parameter or result an inferred fact would change.</summary>
    private bool NeedsInference(IMethodSymbol method)
    {
        foreach (var parameter in method.Parameters)
        {
            if (parameter.RefKind == RefKind.None && (IsOwnable(parameter.Type) || IsRegionCandidate(parameter.Type))
                || parameter.RefKind == RefKind.Out && IsOwnable(parameter.Type))
            {
                return true;
            }
        }

        if (method.MethodKind == MethodKind.Constructor || method.ReturnsVoid)
        {
            return false;
        }

        return IsOwnable(method.ReturnType) || _model.IsArenaObject(method.ReturnType)
               || (method.ContainingType is { TypeKind: TypeKind.Class } && !method.IsStatic && IsReceiverType(method.ContainingType, method.ReturnType));
    }

    /// <summary>
    /// A type whose values a body may own: a tracked type, or a one-dimensional array, which is owned when it is a
    /// rental (<c>ArrayPool.Rent</c>). An array is tracked by where it came from, not by its type, so the body decides.
    /// </summary>
    private bool IsOwnable(ITypeSymbol type) => _model.IsTracked(type, _tracking) || type is IArrayTypeSymbol { Rank: 1 };

    private bool IsRegionCandidate(ITypeSymbol type) => type.TypeKind == TypeKind.Delegate || _model.IsArenaObject(type);

    // ---------------------------------------------------------------------------------------------
    // Solving
    // ---------------------------------------------------------------------------------------------

    private InferredMethod Solve(IMethodSymbol method, ConcurrentDictionary<IMethodSymbol, InferredMethod> cache)
        => _solver.Solve(method, cache, (solved, facts) =>
        {
            // A helper solved along the way is final only where it is inferable; a public one PAT042 reads is not.
            if (IsInferable(solved))
            {
                _final.TryAdd(solved, facts);
            }
        });

    /// <summary>The starting point: every parameter borrowed and not owned, nothing known about the result.</summary>
    private InferredMethod Initial(IMethodSymbol method)
    {
        var parameters = ImmutableArray.CreateBuilder<InferredParameter>(method.Parameters.Length);
        foreach (var parameter in method.Parameters)
        {
            parameters.Add(new InferredParameter(false, RegionInferable(parameter) ? InferredRegion.Borrowed : InferredRegion.None, null));
        }

        return new InferredMethod(parameters.MoveToImmutable(), null, false, false, null);
    }

    private InferredMethod Compute(IMethodSymbol method)
    {
        var body = GetBody(method);
        if (body is null)
        {
            return new InferredMethod(Escaping(Initial(method).Parameters), null, false, false, null);
        }

        var parameters = ImmutableArray.CreateBuilder<InferredParameter>(method.Parameters.Length);
        foreach (var parameter in method.Parameters)
        {
            var owns = OwnsInferable(method, parameter) && IsOwnedByBody(method, body, parameter);
            var region = InferredRegion.None;
            string? target = null;
            if (RegionInferable(parameter))
            {
                (region, target) = ClassifyRegion(method, body, parameter);
            }

            var ownedOut = OwnedOutInferable(parameter) && IsOwnedOutByBody(method, body, parameter);
            parameters.Add(new InferredParameter(owns, region, target, ownedOut));
        }

        var returns = ReturnInferable(method) ? InferReturns(method, body) : null;
        var returnsReceiver = ReturnsReceiverInferable(method) && AllReturnsAreThis(body);
        var hasRegionOf = false;
        string? regionOf = null;
        if (RegionOfInferable(method) && !AllReturnsAreThis(body)) // returning 'this' is [return: This]'s to say
        {
            hasRegionOf = TryInferRegionOf(method, body, out regionOf);
        }

        return new InferredMethod(parameters.MoveToImmutable(), returns, returnsReceiver, hasRegionOf, regionOf);
    }

    /// <summary>No body to read: every region parameter escapes, nothing else is inferred.</summary>
    private static ImmutableArray<InferredParameter> Escaping(ImmutableArray<InferredParameter> parameters)
    {
        var builder = ImmutableArray.CreateBuilder<InferredParameter>(parameters.Length);
        foreach (var parameter in parameters)
        {
            builder.Add(parameter with { Region = parameter.Region == InferredRegion.None ? InferredRegion.None : InferredRegion.Escapes });
        }

        return builder.MoveToImmutable();
    }

    /// <summary>The bound body inference reads, bound once and kept (the analyzer seeds the ones it has already bound).</summary>
    private IOperation? GetBody(IMethodSymbol method)
    {
        if (_bodies.TryGetValue(method, out var known))
        {
            return known;
        }

        var syntax = method.DeclaringSyntaxReferences[0].GetSyntax();
        var bound = _model.SemanticModelFor(syntax.SyntaxTree).GetOperation(syntax);
        var body = bound switch
        {
            ILocalFunctionOperation local => (IOperation?)local.Body ?? local.IgnoredBody,
            IMethodBodyOperation or IConstructorBodyOperation => bound,
            _ => null,
        };

        return body is null ? null : _bodies.GetOrAdd(method, body);
    }

    /// <summary>
    /// Before the solver takes its lock: binds the body of <paramref name="root"/> and of the inferable methods it calls,
    /// transitively, which are the bodies a solve of it reads. Binding is most of a solve's cost; done here, threads bind
    /// in parallel instead of one at a time inside the lock.
    /// </summary>
    private void Prepare(IMethodSymbol root)
    {
        var pending = new Stack<IMethodSymbol>();
        var seen = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        pending.Push(root);
        while (pending.Count > 0)
        {
            Cancellation.ThrowIfRequested();
            var method = pending.Pop();
            if (!seen.Add(method)
                || !SymbolEqualityComparer.Default.Equals(method, root) && _final.ContainsKey(method)
                || method.DeclaringSyntaxReferences.Length != 1
                || GetBody(method) is not { } body)
            {
                continue;
            }

            foreach (var operation in body.DescendantsAndSelf())
            {
                var callee = operation switch
                {
                    IInvocationOperation invocation => invocation.TargetMethod,
                    IObjectCreationOperation { Constructor: { } constructor } => constructor,
                    _ => null,
                };

                if (callee is not null && OwnershipModel.Normalize(callee) is var normalized && IsInferable(normalized))
                {
                    pending.Push(normalized);
                }
            }
        }
    }

    // ---------------------------------------------------------------------------------------------
    // What is declared (and so not inferred)
    // ---------------------------------------------------------------------------------------------

    private bool OwnsInferable(IMethodSymbol method, IParameterSymbol parameter)
    {
        if (parameter.RefKind != RefKind.None || parameter.IsParams)
        {
            return false;
        }

        var attributes = parameter.GetAttributes();
        if (OwnershipModel.HasPatinaAttribute(attributes, PatinaNames.Owns)
            || OwnershipModel.HasPatinaAttribute(attributes, PatinaNames.Borrowed)
            || OwnershipModel.HasPatinaAttribute(attributes, PatinaNames.OwnsWhen))
        {
            return false;
        }

        foreach (var attribute in method.GetAttributes())
        {
            if (OwnershipModel.IsPatinaAttribute(attribute, PatinaNames.Releases) && attribute.ConstructorArguments.Length == 1
                && attribute.ConstructorArguments[0].Value as string == parameter.Name)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>An out parameter of an ownable type whose ownership isn't declared ([Owned], [Borrowed], or a misplaced [OwnsWhen]).</summary>
    private bool OwnedOutInferable(IParameterSymbol parameter)
    {
        if (parameter.RefKind != RefKind.Out || !IsOwnable(parameter.Type))
        {
            return false;
        }

        var attributes = parameter.GetAttributes();
        return !OwnershipModel.HasPatinaAttribute(attributes, PatinaNames.Owned)
               && !OwnershipModel.HasPatinaAttribute(attributes, PatinaNames.Borrowed)
               && !OwnershipModel.HasPatinaAttribute(attributes, PatinaNames.OwnsWhen);
    }

    private bool RegionInferable(IParameterSymbol parameter)
    {
        if (parameter.RefKind != RefKind.None || !IsRegionCandidate(parameter.Type))
        {
            return false;
        }

        var attributes = parameter.GetAttributes();
        return !OwnershipModel.HasPatinaAttribute(attributes, PatinaNames.Borrowed)
               && !OwnershipModel.HasPatinaAttribute(attributes, PatinaNames.StoredIn)
               && !OwnershipModel.HasPatinaAttribute(attributes, PatinaNames.Owns);
    }

    private bool ReturnInferable(IMethodSymbol method)
    {
        if (method.MethodKind == MethodKind.Constructor || method.ReturnsVoid || method.IsAsync || method.ReturnsByRef || method.ReturnsByRefReadonly
            || !IsOwnable(method.ReturnType))
        {
            return false;
        }

        var returnAttributes = method.GetReturnTypeAttributes();
        return !OwnershipModel.HasPatinaAttribute(returnAttributes, PatinaNames.Owned)
               && !OwnershipModel.HasPatinaAttribute(returnAttributes, PatinaNames.Borrowed)
               && !OwnershipModel.HasPatinaAttribute(returnAttributes, PatinaNames.AllocatedFrom)
               && !OwnershipModel.HasPatinaAttribute(returnAttributes, PatinaNames.ReturnsReceiver);
    }

    private static bool ReturnsReceiverInferable(IMethodSymbol method)
        => method.MethodKind == MethodKind.Ordinary
           && !method.IsStatic && !method.ReturnsVoid && !method.IsAsync && !method.ReturnsByRef && !method.ReturnsByRefReadonly
           && method.ContainingType is { TypeKind: TypeKind.Class } type
           && IsReceiverType(type, method.ReturnType)
           && !OwnershipModel.HasPatinaAttribute(method.GetReturnTypeAttributes(), PatinaNames.ReturnsReceiver)
           && !OwnershipModel.HasPatinaAttribute(method.GetAttributes(), PatinaNames.Consuming);

    private bool RegionOfInferable(IMethodSymbol method)
        => method.MethodKind is MethodKind.Ordinary or MethodKind.LocalFunction
           && !method.ReturnsVoid && !method.IsAsync
           && _model.IsArenaObject(method.ReturnType)
           && !OwnershipModel.HasPatinaAttribute(method.GetReturnTypeAttributes(), PatinaNames.RegionOf);

    private static bool IsReceiverType(INamedTypeSymbol type, ITypeSymbol returned)
    {
        for (ITypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, returned))
            {
                return true;
            }
        }

        foreach (var @interface in type.AllInterfaces)
        {
            if (SymbolEqualityComparer.Default.Equals(@interface, returned))
            {
                return true;
            }
        }

        return false;
    }

    // ---------------------------------------------------------------------------------------------
    // [Owns]
    // ---------------------------------------------------------------------------------------------

    /// <summary>Whether the body takes ownership of <paramref name="parameter"/>: releases it, stores it in an owner, or hands it to one.</summary>
    private bool IsOwnedByBody(IMethodSymbol method, IOperation body, IParameterSymbol parameter)
    {
        foreach (var reference in References(body, parameter))
        {
            // A release on a path that always ends in a throw is cleanup on failure ('catch { p.Dispose(); throw; }'):
            // on success the caller keeps the value, so it doesn't make the parameter owning.
            if (TakesOwnership(method, reference) && !OperationHelpers.AlwaysThrowsAfter(reference))
            {
                return true;
            }
        }

        return false;
    }

    private bool TakesOwnership(IMethodSymbol method, IOperation reference)
    {
        IOperation value = reference;
        for (var depth = 0; depth < 8; depth++)
        {
            var consumer = OperationHelpers.GetConsumer(value, out var child);
            switch (consumer)
            {
                case IInvocationOperation invocation when invocation.Instance == child:
                    var receiverOwnership = _model.GetMethodOwnership(invocation.TargetMethod, _tracking);
                    return receiverOwnership.ReleasesReceiver || receiverOwnership.Consuming;

                // p?.Dispose(): the non-flow tree puts the conditional access, not the call, above p.
                case IConditionalAccessOperation access when access.Operation == child:
                    if (access.WhenNotNull is IInvocationOperation { Instance: IConditionalAccessInstanceOperation } conditionalCall)
                    {
                        var conditionalOwnership = _model.GetMethodOwnership(conditionalCall.TargetMethod, _tracking);
                        return conditionalOwnership.ReleasesReceiver || conditionalOwnership.Consuming;
                    }

                    return false;

                case IArgumentOperation { Parameter: { } callee } argument:
                    if (argument.Parent is IInvocationOperation helper)
                    {
                        switch (OwnershipModel.GetOwnHelper(helper.TargetMethod))
                        {
                            case OwnHelper.Give or OwnHelper.Take or OwnHelper.Claim:
                                value = helper;
                                continue;
                            case OwnHelper.Escape:
                                return true;
                            case OwnHelper.Forget:
                                return false;
                        }
                    }

                    if (callee.RefKind != RefKind.None || callee.ContainingSymbol is not IMethodSymbol calleeMethod)
                    {
                        return false;
                    }

                    var kind = _model.GetMethodOwnership(calleeMethod, _tracking).GetParameter(callee.Ordinal).Kind;
                    return kind is ParameterOwnershipKind.Owns or ParameterOwnershipKind.Releases;

                case ISimpleAssignmentOperation assignment when assignment.Value == child:
                    return Storage.Classify(assignment.Target, _model, out _) is StoreKind.OwnsMember or StoreKind.OwnedHere;

                case IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator }:
                    return OwnershipSyntax.IsUsingLocal(declarator.Symbol);

                case IUsingOperation:
                    return true;

                default:
                    return false;
            }
        }

        return false;
    }

    // ---------------------------------------------------------------------------------------------
    // [Borrowed] / [StoredIn]
    // ---------------------------------------------------------------------------------------------

    private (InferredRegion Region, string? Target) ClassifyRegion(IMethodSymbol method, IOperation body, IParameterSymbol parameter)
    {
        string? target = null;
        var stored = false;
        foreach (var reference in References(body, parameter))
        {
            if (!InNonEscapingLambdas(reference, body))
            {
                return (InferredRegion.Escapes, null);
            }

            switch (Use(method, reference, out var storedIn))
            {
                case InferredRegion.Escapes:
                    return (InferredRegion.Escapes, null);

                case InferredRegion.StoredIn:
                    if (stored && storedIn != target)
                    {
                        return (InferredRegion.Escapes, null);
                    }

                    stored = true;
                    target = storedIn;
                    break;
            }
        }

        return stored ? (InferredRegion.StoredIn, target) : (InferredRegion.Borrowed, null);
    }

    private InferredRegion Use(IMethodSymbol method, IOperation reference, out string? storedIn)
    {
        storedIn = null;
        IOperation value = reference;
        for (var depth = 0; depth < 16; depth++)
        {
            var consumer = OperationHelpers.GetConsumer(value, out var child);
            switch (consumer)
            {
                case null:
                case IExpressionStatementOperation:
                case IReturnOperation:
                case IIsPatternOperation:
                case IIsTypeOperation:
                case IBinaryOperation:
                case IUnaryOperation:
                case IInterpolationOperation:
                case IFieldReferenceOperation { Instance: var instance } when instance == child:
                case IPropertyReferenceOperation { Instance: var propertyInstance } when propertyInstance == child:
                case IInvocationOperation { Instance: var receiver } when receiver == child:
                case IConditionalAccessOperation { Operation: var accessed } when accessed == child:
                case IVariableInitializerOperation:
                    return InferredRegion.Borrowed; // a local alias is followed as a reference of its own

                case IConditionalOperation conditional when conditional.WhenTrue == child || conditional.WhenFalse == child:
                case ICoalesceOperation:
                case IDelegateCreationOperation:
                    value = consumer;
                    continue;

                case ISimpleAssignmentOperation assignment when assignment.Value == child:
                    return Store(method, assignment.Target, out storedIn);

                case IArgumentOperation { Parameter: { } callee } argument:
                    if (argument.Parent is IInvocationOperation helper && OwnershipModel.GetOwnHelper(helper.TargetMethod) != OwnHelper.None)
                    {
                        value = helper;
                        continue;
                    }

                    return Argument(method, argument, callee, out storedIn);

                default:
                    return InferredRegion.Escapes;
            }
        }

        return InferredRegion.Escapes;
    }

    private InferredRegion Store(IMethodSymbol method, IOperation target, out string? storedIn)
    {
        storedIn = null;
        switch (OperationHelpers.Unwrap(target))
        {
            case ILocalReferenceOperation:
                return InferredRegion.Borrowed; // an alias, followed by References

            case IMemberReferenceOperation { Member.IsStatic: false, Instance: { } instance } member
                when member is IFieldReferenceOperation or IPropertyReferenceOperation:
                switch (OperationHelpers.Unwrap(instance))
                {
                    case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } when !method.IsStatic:
                        return InferredRegion.StoredIn;
                    case IParameterReferenceOperation { Parameter: var holder } when IsOwnParameter(method, holder) && CarriesRegion(holder.Type):
                        storedIn = holder.Name;
                        return InferredRegion.StoredIn;
                    default:
                        return InferredRegion.Escapes;
                }

            default:
                return InferredRegion.Escapes;
        }
    }

    private InferredRegion Argument(IMethodSymbol method, IArgumentOperation argument, IParameterSymbol callee, out string? storedIn)
    {
        storedIn = null;
        if (callee.RefKind != RefKind.None)
        {
            return callee.RefKind is RefKind.In or RefKind.RefReadOnlyParameter ? InferredRegion.Borrowed : InferredRegion.Escapes;
        }

        var (kind, target) = RegionOf(callee);
        switch (kind)
        {
            case InferredRegion.Borrowed:
                return InferredRegion.Borrowed;
            case InferredRegion.StoredIn:
                break;
            default:
                return InferredRegion.Escapes;
        }

        // Kept by the callee's receiver (a constructor: the new object), or by another of its arguments.
        IOperation? holder = null;
        switch (argument.Parent)
        {
            case IInvocationOperation invocation when target is null:
                holder = invocation.Instance;
                if (holder is null)
                {
                    return InferredRegion.Escapes;
                }

                break;
            case IObjectCreationOperation when target is null:
                // A new object that keeps it: fine if the object is kept where the parameter may be; not followed.
                return InferredRegion.Escapes;
            case IInvocationOperation invocation:
                foreach (var other in invocation.Arguments)
                {
                    if (other.Parameter?.Name == target)
                    {
                        holder = other.Value;
                    }
                }

                break;
            case IObjectCreationOperation creation:
                foreach (var other in creation.Arguments)
                {
                    if (other.Parameter?.Name == target)
                    {
                        holder = other.Value;
                    }
                }

                break;
        }

        switch (OperationHelpers.Unwrap(holder))
        {
            case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } when !method.IsStatic:
                return InferredRegion.StoredIn;
            case IParameterReferenceOperation { Parameter: var other } when IsOwnParameter(method, other) && CarriesRegion(other.Type):
                storedIn = other.Name;
                return InferredRegion.StoredIn;
            case ILocalReferenceOperation:
                return InferredRegion.Borrowed; // an arena (or object) of this method: an inner region
            default:
                return InferredRegion.Escapes;
        }
    }

    /// <summary>A callee parameter's region fact: declared, from the manifest, or inferred.</summary>
    private (InferredRegion Kind, string? Target) RegionOf(IParameterSymbol parameter)
    {
        var definition = parameter.OriginalDefinition;
        foreach (var attribute in definition.GetAttributes())
        {
            if (OwnershipModel.IsPatinaAttribute(attribute, PatinaNames.Borrowed))
            {
                return (InferredRegion.Borrowed, null);
            }

            if (OwnershipModel.IsPatinaAttribute(attribute, PatinaNames.StoredIn))
            {
                return (InferredRegion.StoredIn, attribute.ConstructorArguments.Length == 1 ? attribute.ConstructorArguments[0].Value as string : null);
            }
        }

        if (definition.ScopedKind != ScopedKind.None)
        {
            return (InferredRegion.Borrowed, null);
        }

        if (definition.ContainingSymbol is IMethodSymbol callee)
        {
            foreach (var entry in _model.GetManifestEntries(OwnershipModel.Definition(callee)))
            {
                if (entry.IsBorrowed(definition.Ordinal, definition.Name))
                {
                    return (InferredRegion.Borrowed, null);
                }
            }

            if (Get(callee) is { } inferred && definition.Ordinal < inferred.Parameters.Length)
            {
                var fact = inferred.Parameters[definition.Ordinal];
                return (fact.Region, fact.StoredInTarget);
            }
        }

        return (InferredRegion.Escapes, null);
    }

    /// <summary>Whether every lambda between the reference and the body goes straight to a parameter that borrows it.</summary>
    private bool InNonEscapingLambdas(IOperation reference, IOperation body)
    {
        for (var current = reference.Parent; current is not null && current != body; current = current.Parent)
        {
            if (current is ILocalFunctionOperation)
            {
                return false;
            }

            if (current is not IAnonymousFunctionOperation lambda)
            {
                continue;
            }

            var consumer = OperationHelpers.GetConsumer(lambda.Parent is IDelegateCreationOperation creation ? creation : lambda, out _);
            if (consumer is not IArgumentOperation { Parameter: { } parameter } || RegionOf(parameter).Kind != InferredRegion.Borrowed)
            {
                return false;
            }
        }

        return true;
    }

    // ---------------------------------------------------------------------------------------------
    // Results
    // ---------------------------------------------------------------------------------------------

    private ReturnOwnership? InferReturns(IMethodSymbol method, IOperation body)
    {
        var owned = 0;
        var borrowed = 0;
        foreach (var returned in ReturnedValues(body))
        {
            switch (ClassifyReturned(method, body, returned, 0))
            {
                case ReturnOwnership.Owned:
                    owned++;
                    break;
                case ReturnOwnership.Borrowed:
                    borrowed++;
                    break;
                case null:
                    if (!OperationHelpers.IsNullOrDefault(returned))
                    {
                        return null;
                    }

                    break;
            }
        }

        return owned > 0 && borrowed == 0 ? ReturnOwnership.Owned
            : borrowed > 0 && owned == 0 ? ReturnOwnership.Borrowed
            : null;
    }

    private ReturnOwnership? ClassifyReturned(IMethodSymbol method, IOperation body, IOperation returned, int depth)
    {
        if (depth > 4)
        {
            return null;
        }

        var value = OperationHelpers.Unwrap(returned);
        switch (value)
        {
            case null:
                return null;

            case ILiteralOperation or IDefaultValueOperation:
                return null; // null/default: neither

            case IConditionalOperation conditional:
                return Join(ClassifyReturned(method, body, conditional.WhenTrue, depth + 1), conditional.WhenFalse is null ? null : ClassifyReturned(method, body, conditional.WhenFalse, depth + 1));

            case IParameterReferenceOperation { Parameter: var parameter }:
                if (!IsOwnParameter(method, parameter))
                {
                    return null;
                }

                return _model.GetMethodOwnership(method, _tracking).GetParameter(parameter.Ordinal).Kind == ParameterOwnershipKind.Owns
                    ? ReturnOwnership.Owned
                    : ReturnOwnership.Borrowed;

            case ILocalReferenceOperation { Local: var local }:
                if (OwnershipSyntax.IsUsingLocal(local))
                {
                    return null;
                }

                // _cache[name] = typeface; return typeface;: the cache keeps it, so the caller only borrows it.
                if (IsStoredInMemberOrElement(body, local))
                {
                    return ReturnOwnership.Borrowed;
                }

                // var s = new X(); Own.Forget(s); return s;: a deliberate leak, so nobody owns it, the caller included.
                // Borrowed, not unknown: unknown would fall back to the naming conventions, which call a static
                // factory's result owned (issue #112).
                if (IsForgotten(body, local))
                {
                    return ReturnOwnership.Borrowed;
                }

                ReturnOwnership? result = null;
                var any = false;
                foreach (var assigned in Assignments(body, local))
                {
                    any = true;
                    var next = ClassifyReturned(method, body, assigned, depth + 1);
                    if (next is null)
                    {
                        if (!OperationHelpers.IsNullOrDefault(assigned))
                        {
                            return null;
                        }

                        continue;
                    }

                    result = result is null ? next : result == next ? result : null;
                    if (result is null)
                    {
                        return null;
                    }
                }

                return any ? result : null;

            case IFieldReferenceOperation or IPropertyReferenceOperation or IInstanceReferenceOperation or IArrayElementReferenceOperation:
                return ReturnOwnership.Borrowed;

            default:
                return Producers.Classify(_model, _tracking, value) != ReturnOwnership.Borrowed
                    ? ReturnOwnership.Owned
                    : value is IInvocationOperation ? ReturnOwnership.Borrowed : null;
        }
    }

    /// <summary>
    /// <c>[Owned] out</c>: every value the body writes to <paramref name="parameter"/> is owned (judged as a returned
    /// value is) or null, and at least one is owned. Passing it on as another method's out argument counts as owned
    /// only when that out parameter is itself owned. Anything else (a borrow, a deconstruction, an unknown value) infers
    /// nothing, so the value stays untracked as before.
    /// </summary>
    private bool IsOwnedOutByBody(IMethodSymbol method, IOperation body, IParameterSymbol parameter)
    {
        var owned = false;
        foreach (var operation in body.DescendantsAndSelf())
        {
            switch (operation)
            {
                case ISimpleAssignmentOperation assignment when IsParameter(assignment.Target, parameter):
                    switch (ClassifyReturned(method, body, assignment.Value, 0))
                    {
                        case ReturnOwnership.Owned:
                            owned = true;
                            break;
                        case null when OperationHelpers.IsNullOrDefault(assignment.Value):
                            break;
                        default:
                            return false;
                    }

                    break;

                case IArgumentOperation { Parameter.RefKind: RefKind.Out } argument when IsParameter(argument.Value, parameter):
                    if (!Storage.IsOwnedOut(argument, _model, _tracking))
                    {
                        return false;
                    }

                    owned = true;
                    break;

                case IDeconstructionAssignmentOperation deconstruction when deconstruction.Target.DescendantsAndSelf().Any(t => IsParameter(t, parameter)):
                    return false;
            }
        }

        return owned;

        static bool IsParameter(IOperation operation, IParameterSymbol parameter)
            => OperationHelpers.Unwrap(operation) is IParameterReferenceOperation reference
               && SymbolEqualityComparer.Default.Equals(reference.Parameter, parameter);
    }

    /// <summary>Whether the body assigns <paramref name="local"/> to a field, a property, an indexer or an array element.</summary>
    private static bool IsStoredInMemberOrElement(IOperation body, ILocalSymbol local)
    {
        foreach (var operation in body.DescendantsAndSelf())
        {
            if (operation is ISimpleAssignmentOperation
                {
                    Target: IFieldReferenceOperation or IPropertyReferenceOperation or IArrayElementReferenceOperation,
                } assignment
                && OperationHelpers.Unwrap(assignment.Value) is ILocalReferenceOperation stored
                && SymbolEqualityComparer.Default.Equals(stored.Local, local))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether every value of <paramref name="local"/> the body returns has been passed to <c>Own.Forget</c>: a forget
    /// that is a statement of the body's own block (so it runs on every path that reaches what follows it), with every
    /// return after it and no assignment to the local after it. A forget on some paths only proves nothing.
    /// </summary>
    private static bool IsForgotten(IOperation body, ILocalSymbol local)
    {
        foreach (var operation in body.DescendantsAndSelf())
        {
            if (operation is IInvocationOperation { Arguments.Length: 1, Parent: IExpressionStatementOperation { Parent: IBlockOperation block } } forget
                && (block == body || body is IMethodBodyOperation { BlockBody: var bodyBlock } && block == bodyBlock)
                && OwnershipModel.GetOwnHelper(forget.TargetMethod) == OwnHelper.Forget
                && OperationHelpers.Unwrap(forget.Arguments[0].Value) is ILocalReferenceOperation forgotten
                && SymbolEqualityComparer.Default.Equals(forgotten.Local, local))
            {
                var at = forget.Syntax.SpanStart;
                return ReturnedValues(body).All(returned => returned.Syntax.SpanStart > at)
                       && Assignments(body, local).All(assigned => assigned.Syntax.SpanStart < at);
            }
        }

        return false;
    }

    private static ReturnOwnership? Join(ReturnOwnership? a, ReturnOwnership? b)
        => a is null ? b : b is null ? a : a == b ? a : null;

    private static bool AllReturnsAreThis(IOperation body)
    {
        var any = false;
        foreach (var returned in ReturnedValues(body))
        {
            any = true;
            if (OperationHelpers.Unwrap(returned) is not IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
            {
                return false;
            }
        }

        return any;
    }

    /// <summary>
    /// <c>[return: RegionOf]</c>: every return is a value allocated in the region of the same parameter (or of the
    /// receiver): a call whose own result is <c>RegionOf</c> an argument that is that parameter, or the parameter itself.
    /// </summary>
    private bool TryInferRegionOf(IMethodSymbol method, IOperation body, out string? regionOf)
    {
        regionOf = null;
        var found = false;
        foreach (var returned in ReturnedValues(body))
        {
            foreach (var value in Branches(returned))
            {
                if (OperationHelpers.IsNullOrDefault(value))
                {
                    continue;
                }

                if (!TryRegionOfValue(method, value, out var root))
                {
                    return false;
                }

                if (found && root != regionOf)
                {
                    return false;
                }

                found = true;
                regionOf = root;
            }
        }

        return found;
    }

    private bool TryRegionOfValue(IMethodSymbol method, IOperation value, out string? root)
    {
        root = null;
        switch (OperationHelpers.Unwrap(value))
        {
            case IParameterReferenceOperation { Parameter: var parameter }
                when SymbolEqualityComparer.Default.Equals(parameter.ContainingSymbol.OriginalDefinition, method):
                root = parameter.Name; // 'in Arena arena' too: the region is the arena's, however it is passed
                return true;

            case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } when !method.IsStatic:
                return true;

            case IInvocationOperation invocation:
                var callee = OwnershipModel.Definition(invocation.TargetMethod);
                if (!TryCalleeRegionOf(callee, out var calleeRoot))
                {
                    return false;
                }

                IOperation? source;
                if (calleeRoot is null)
                {
                    source = invocation.Instance;
                }
                else
                {
                    source = null;
                    foreach (var argument in invocation.Arguments)
                    {
                        if (argument.Parameter?.Name == calleeRoot)
                        {
                            source = argument.Value;
                        }
                    }
                }

                return source is not null && TryRegionOfValue(method, source, out root);

            default:
                return false;
        }
    }

    private bool TryCalleeRegionOf(IMethodSymbol callee, out string? root)
    {
        root = null;
        foreach (var candidate in OwnershipModel.SelfAndOverridden(callee))
        {
            foreach (var attribute in candidate.GetReturnTypeAttributes())
            {
                if (OwnershipModel.IsPatinaAttribute(attribute, PatinaNames.RegionOf))
                {
                    root = attribute.ConstructorArguments.Length == 1 ? attribute.ConstructorArguments[0].Value as string : null;
                    return true;
                }
            }
        }

        if (Get(callee) is { HasRegionOf: true } inferred)
        {
            root = inferred.RegionOf;
            return true;
        }

        return false;
    }

    // ---------------------------------------------------------------------------------------------
    // Walking a body
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// A parameter type whose value has a region of its own, so <c>[StoredIn(nameof(p))]</c> can name it: an arena
    /// object, or an arena (an <c>IArena</c>, or a type with a <c>[return: RegionOf]</c> allocator). Keeping an arena
    /// object in anything else, an ordinary heap object, is an escape.
    /// </summary>
    private bool CarriesRegion(ITypeSymbol type)
    {
        if (_model.IsArenaObject(type))
        {
            return true;
        }

        if (type is ITypeParameterSymbol typeParameter)
        {
            foreach (var constraint in typeParameter.ConstraintTypes)
            {
                if (CarriesRegion(constraint))
                {
                    return true;
                }
            }

            return false;
        }

        foreach (var @interface in type.AllInterfaces)
        {
            if (@interface is { Name: "IArena", ContainingNamespace: { Name: "Runtime", ContainingNamespace.Name: "Patina" } })
            {
                return true;
            }
        }

        foreach (var member in type.GetMembers())
        {
            if (member is IMethodSymbol method && OwnershipModel.HasPatinaAttribute(method.GetReturnTypeAttributes(), PatinaNames.RegionOf))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsOwnParameter(IMethodSymbol method, IParameterSymbol parameter)
        => parameter.RefKind == RefKind.None && SymbolEqualityComparer.Default.Equals(parameter.ContainingSymbol.OriginalDefinition, method);

    /// <summary>The reads of <paramref name="parameter"/> in <paramref name="body"/>, and of the locals that alias it (<c>var a = p;</c>).</summary>
    private static List<IOperation> References(IOperation body, IParameterSymbol parameter)
    {
        var aliases = new HashSet<ISymbol>(SymbolEqualityComparer.Default) { parameter };
        var result = new List<IOperation>();
        for (var changed = true; changed;)
        {
            changed = false;
            result.Clear();
            foreach (var operation in body.DescendantsAndSelf())
            {
                ISymbol? referenced = operation switch
                {
                    IParameterReferenceOperation p => p.Parameter,
                    ILocalReferenceOperation l => l.Local,
                    _ => null,
                };
                if (referenced is null || !aliases.Contains(referenced))
                {
                    continue;
                }

                if (OperationHelpers.GetConsumer(operation, out var child) is ISimpleAssignmentOperation { Target: var written } && written == child)
                {
                    continue; // a write to the alias, not a use of the value
                }

                result.Add(operation);

                // var a = p; a = p; (also through Own.Give/Own.Take): 'a' is the same value.
                var aliasTarget = AliasOf(operation);
                if (aliasTarget is not null && aliases.Add(aliasTarget))
                {
                    changed = true;
                }
            }
        }

        return result;
    }

    private static ISymbol? AliasOf(IOperation reference)
    {
        IOperation value = reference;
        for (var depth = 0; depth < 4; depth++)
        {
            switch (OperationHelpers.GetConsumer(value, out var child))
            {
                case IArgumentOperation { Parent: IInvocationOperation helper } when OwnershipModel.GetOwnHelper(helper.TargetMethod) is OwnHelper.Give or OwnHelper.Take:
                    value = helper;
                    continue;
                case IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator }:
                    return declarator.Symbol;
                case ISimpleAssignmentOperation assignment when assignment.Value == child && OperationHelpers.Unwrap(assignment.Target) is ILocalReferenceOperation local:
                    return local.Local;
                default:
                    return null;
            }
        }

        return null;
    }

    /// <summary>The values a local is initialized or assigned with in <paramref name="body"/>.</summary>
    private static IEnumerable<IOperation> Assignments(IOperation body, ILocalSymbol local)
    {
        foreach (var operation in body.DescendantsAndSelf())
        {
            switch (operation)
            {
                case IVariableDeclaratorOperation declarator when SymbolEqualityComparer.Default.Equals(declarator.Symbol, local):
                    if (declarator.Initializer?.Value is { } initial)
                    {
                        yield return initial;
                    }
                    else if (declarator.Parent is IVariableDeclarationOperation { Initializer.Value: { } shared })
                    {
                        yield return shared;
                    }

                    break;
                case ISimpleAssignmentOperation assignment when OperationHelpers.Unwrap(assignment.Target) is ILocalReferenceOperation target
                                                                 && SymbolEqualityComparer.Default.Equals(target.Local, local):
                    yield return assignment.Value;
                    break;
            }
        }
    }

    /// <summary>The returned values of the body itself, not of lambdas or local functions inside it.</summary>
    private static IEnumerable<IOperation> ReturnedValues(IOperation body)
    {
        var stack = new Stack<IOperation>();
        stack.Push(body);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current != body && current is IAnonymousFunctionOperation or ILocalFunctionOperation)
            {
                continue;
            }

            if (current is IReturnOperation { Kind: OperationKind.Return, ReturnedValue: { } returned })
            {
                yield return returned;
            }

            foreach (var child in current.ChildOperations)
            {
                stack.Push(child);
            }
        }
    }

    private static IEnumerable<IOperation> Branches(IOperation value)
    {
        if (OperationHelpers.Unwrap(value) is IConditionalOperation { WhenFalse: { } whenFalse } conditional)
        {
            foreach (var branch in Branches(conditional.WhenTrue))
            {
                yield return branch;
            }

            foreach (var branch in Branches(whenFalse))
            {
                yield return branch;
            }
        }
        else
        {
            yield return value;
        }
    }
}
