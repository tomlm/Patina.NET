using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;

namespace Patina;

/// <summary>One inferred manifest fact, with the evidence a reviewer needs to check it.</summary>
internal sealed record Fact(string Key, string Value, string Evidence);

/// <summary>
/// Drafts ownership manifest facts for a compiled assembly from its IL:
/// <list type="bullet">
/// <item>Types: <c>tracked=true</c> when Dispose releases fields or the type holds native handles or has a finalizer;
/// <c>tracked=false</c> for a sealed type whose Dispose releases nothing; <c>wrapper=true</c> when all it releases
/// is what its constructors take ownership of.</item>
/// <item>Parameters: <c>owns</c> when stored in a field Dispose releases (<c>owns-unless:leaveOpen</c> when a flag set
/// from a parameter guards the release), following constructor chaining; <c>releases</c> when the method releases it.</item>
/// <item>Returns: <c>owned</c> for a new value or another owned-returning call, <c>borrowed</c> for a field or argument.</item>
/// <item>Release methods: <c>this=releases</c> for a method that disposes its own instance (<c>Close()</c>).</item>
/// </list>
/// Async methods and iterators are skipped: their bodies live in compiler-generated state machines.
/// </summary>
internal sealed class ManifestGenerator
{
    private static readonly string[] OwnedNamePrefixes = { "Create", "Open", "Rent", "Build", "Clone" };

    private readonly ManifestFacts _bcl;
    private readonly Dictionary<MethodDefinition, MethodFlow?> _flows = new();
    private readonly Dictionary<string, bool> _releasable = new(StringComparer.Ordinal);
    private readonly Dictionary<TypeDefinition, TypeInfo> _types = new();
    private readonly Dictionary<(MethodDefinition, int), ParamFact?> _parameters = new();
    private readonly Dictionary<MethodDefinition, (string? Value, string Evidence)> _returns = new();
    private ModuleDefinition _module = null!;

    public ManifestGenerator(ManifestFacts bcl)
    {
        _bcl = bcl;
    }

    public List<(string Id, List<Fact> Facts)> Generate(AssemblyDefinition assembly)
    {
        _module = assembly.MainModule;
        var results = new List<(string Id, List<Fact> Facts)>();
        foreach (var type in _module.GetTypes().OrderBy(t => DocIds.Type(t), StringComparer.Ordinal))
        {
            if (!IsVisible(type) || type.IsInterface)
            {
                continue;
            }

            var typeFacts = TypeFacts(type);
            if (typeFacts.Count > 0)
            {
                results.Add((DocIds.Type(type), typeFacts));
            }

            foreach (var method in type.Methods)
            {
                if (!IsVisible(method) || !DocIds.IsExpressible(method))
                {
                    continue;
                }

                var facts = MethodFacts(method);
                if (facts.Count > 0)
                {
                    results.Add((DocIds.Method(method), facts));
                }
            }
        }

        return results;
    }

    // ---------------------------------------------------------------------------------------------
    // Types
    // ---------------------------------------------------------------------------------------------

    private List<Fact> TypeFacts(TypeDefinition type)
    {
        var facts = new List<Fact>();
        if (!IsReleasable(type) || type.FullName is "System.Threading.Tasks.Task" or "System.Threading.Tasks.Task`1")
        {
            return facts;
        }

        var info = Info(type);
        var reasons = new List<string>();
        if (info.Released.Count > 0)
        {
            reasons.Add("Dispose releases " + string.Join(", ", info.Released.Keys.Select(f => f.Name)));
        }

        if (info.NativeField is { } native)
        {
            reasons.Add($"holds a native handle in {native.Name}");
        }

        if (info.HasFinalizer)
        {
            reasons.Add("has a finalizer");
        }

        if (reasons.Count > 0)
        {
            facts.Add(new Fact("tracked", "true", string.Join("; ", reasons)));
            if (IsWrapper(type, info))
            {
                facts.Add(new Fact("wrapper", "true", "releases only what its constructors take ownership of, and does nothing else on Dispose"));
            }
        }
        else if (type.IsAbstract && info.OtherWork is null)
        {
            // TextReader, HashAlgorithm: the base releases nothing, its subclasses hold the resources.
            facts.Add(new Fact("tracked", "true", "an abstract disposable base: its subclasses hold the resources"));
        }
        else if (info.DisposeMethods.Count > 0 && info.OtherWork is null && !info.CallsBaseDispose)
        {
            facts.Add(new Fact("tracked", "false", "Dispose releases nothing"));
        }
        else if (info.OtherWork is { } work)
        {
            facts.Add(new Fact("tracked", "true", $"Dispose does work Patina cannot classify (calls {work})"));
        }

        return facts;
    }

    private bool IsWrapper(TypeDefinition type, TypeInfo info)
    {
        if (info.Released.Count == 0 || info.NativeField is not null || info.HasFinalizer || info.OtherWork is not null)
        {
            return false;
        }

        // Every released field must be one a visible constructor takes ownership of.
        var ownedByConstructors = new HashSet<FieldDefinition>();
        foreach (var constructor in type.Methods.Where(m => m.IsConstructor && !m.IsStatic && IsVisible(m)))
        {
            for (var p = 0; p < constructor.Parameters.Count; p++)
            {
                if (Parameter(constructor, p) is { Field: { } field })
                {
                    ownedByConstructors.Add(field);
                }
            }
        }

        return info.Released.Keys.All(ownedByConstructors.Contains);
    }

    private TypeInfo Info(TypeDefinition type)
    {
        if (_types.TryGetValue(type, out var known))
        {
            return known;
        }

        var info = new TypeInfo();
        _types[type] = info;

        info.NativeField = type.Fields.FirstOrDefault(f => !f.IsStatic && IsNativeHandle(f.FieldType));
        info.HasFinalizer = type.Methods.Any(m => m.Name == "Finalize" && m.IsVirtual && !m.HasParameters && m.HasBody);

        // Dispose, DisposeAsync, Close, and what they call on this object, transitively. A helper runs under the guards of the
        // call that reaches it: 'if (!_leaveOpen) DisposeInner();' makes DisposeInner's releases conditional too.
        var pending = new Queue<(MethodDefinition Method, List<Guard> Guards)>(
            type.Methods.Where(m => m.HasBody && IsDisposeName(m.Name)).Select(m => (m, new List<Guard>())));
        var seen = new HashSet<MethodDefinition>();
        while (pending.Count > 0)
        {
            var (method, inherited) = pending.Dequeue();
            if (!seen.Add(method) || Flow(method) is not { } flow)
            {
                continue;
            }

            info.DisposeMethods.Add(method);
            foreach (var call in flow.Calls)
            {
                if (call.Receiver is { Kind: OriginKind.This } && Resolve(call.Method) is { } callee && callee.DeclaringType == type && callee.HasBody)
                {
                    pending.Enqueue((callee, Combine(inherited, Guards(flow, call.Index, type))));
                    continue;
                }

                if (ReleasedField(call, type) is { } released)
                {
                    if (!info.Released.ContainsKey(released.Field))
                    {
                        info.Released[released.Field] = new Release(Combine(inherited, Guards(flow, call.Index, type)), released.Via);
                    }

                    continue;
                }

                if (call.Receiver is { Kind: OriginKind.This } && IsDisposeName(call.Method.Name))
                {
                    // base.Dispose(disposing): work only if the base type's Dispose does any.
                    if (Resolve(call.Method) is { DeclaringType: { } baseType } && baseType.Module == _module)
                    {
                        var baseInfo = Info(baseType);
                        if (baseInfo.Released.Count > 0 || baseInfo.OtherWork is not null || baseInfo.CallsBaseDispose || baseInfo.NativeField is not null)
                        {
                            info.CallsBaseDispose = true;
                        }
                    }
                    else
                    {
                        info.CallsBaseDispose = true;
                    }

                    continue;
                }

                if (!IsBookkeeping(call.Method))
                {
                    info.OtherWork ??= call.Method.DeclaringType.Name + "." + call.Method.Name;
                }
            }
        }

        return info;
    }

    /// <summary>A call that releases a field of this type: <c>_f.Dispose()</c>, <c>_f?.Close()</c>, <c>ArrayPool.Return(_f)</c>.</summary>
    private (FieldDefinition Field, string Via)? ReleasedField(CallEvent call, TypeDefinition type)
    {
        if (IsReleaseCall(call.Method) && call.Receiver is { Kind: OriginKind.Field, Field: { } receiver }
            && receiver.Resolve() is { } field && field.DeclaringType == type)
        {
            return (field, call.Method.Name + "()");
        }

        for (var k = 0; k < call.Arguments.Length; k++)
        {
            if (call.Arguments[k] is { Kind: OriginKind.Field, Field: { } argument } && argument.Resolve() is { } passed && passed.DeclaringType == type
                && _bcl.Method(DocIds.Method(call.Method), "arg" + k) is "releases" or "releases-rental")
            {
                return (passed, call.Method.DeclaringType.Name + "." + call.Method.Name);
            }
        }

        return null;
    }

    /// <summary>
    /// A release that every path reaches only through one side of a branch on a boolean field (<c>if (!_leaveOpen)</c>,
    /// <c>if (_leaveOpen) ... else ...</c>, <c>if (!LeaveOpen)</c> through a property) depends on that flag.
    /// </summary>
    /// <summary>The guards of a call site and those it runs under, the outer ones first; one guard per flag.</summary>
    private static List<Guard> Combine(List<Guard> outer, List<Guard> inner)
    {
        var combined = new List<Guard>(outer);
        combined.AddRange(inner.Where(g => combined.All(o => o.Flag != g.Flag)));
        return combined;
    }

    private List<Guard> Guards(MethodFlow flow, int index, TypeDefinition type)
    {
        var guards = new List<Guard>();
        foreach (var branch in flow.Branches)
        {
            if (Flag(branch.Condition, type) is not { } condition || branch.Target < 0 || branch.Target == branch.Index + 1)
            {
                continue;
            }

            // The branch jumps when the flag's value is 'jumpsWhen'.
            var jumpsWhen = branch.OnTrue != condition.Negated;
            bool? requires = !flow.Reaches(index, branch.Index, branch.Target) ? jumpsWhen
                : !flow.Reaches(index, branch.Index, branch.Index + 1) ? !jumpsWhen
                : null;
            if (requires is { } value && guards.All(g => g.Flag != condition.Field))
            {
                guards.Add(new Guard(condition.Field, value));
            }
        }

        return guards;
    }

    /// <summary>A boolean field of this type behind a condition, directly or through a property getter (<c>LeaveOpen =&gt; !_closable</c>).</summary>
    private (FieldDefinition Field, bool Negated)? Flag(Origin condition, TypeDefinition type)
    {
        switch (condition)
        {
            case { Kind: OriginKind.Field, Field: { } field } when field.FieldType.MetadataType == MetadataType.Boolean && field.Resolve() is { } definition && definition.DeclaringType == type:
                return (definition, condition.Negated);

            case { Kind: OriginKind.Call, Index: 1, Method: { } getter } when Resolve(getter) is { IsGetter: true } definition && definition.DeclaringType == type
                                                                        && Flow(definition) is { Returns.Count: 1 } getterFlow:
                return Flag(getterFlow.Returns[0], type) is { } inner ? (inner.Field, inner.Negated != condition.Negated) : null;

            default:
                return null;
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Methods
    // ---------------------------------------------------------------------------------------------

    private List<Fact> MethodFacts(MethodDefinition method)
    {
        var facts = new List<Fact>();
        if (IsStateMachine(method))
        {
            return facts;
        }

        for (var p = 0; p < method.Parameters.Count; p++)
        {
            if (!IsReleasable(method.Parameters[p].ParameterType))
            {
                continue;
            }

            if (Parameter(method, p) is { } owned)
            {
                facts.Add(new Fact("arg" + p, owned.Value, owned.Evidence));
            }
            else if (!method.IsConstructor && ReleasesParameter(method, p) is { } released)
            {
                facts.Add(new Fact("arg" + p, "releases", released));
            }
        }

        if (!method.IsConstructor && method.ReturnType.MetadataType != MetadataType.Void && IsReleasable(method.ReturnType))
        {
            var (value, evidence) = Returns(method);
            var isGetter = method.IsGetter;
            if (value == "owned" || (value == "borrowed" && !isGetter))
            {
                facts.Add(new Fact("returns", value, evidence));
            }
        }

        if (!method.IsConstructor && !method.IsStatic && IsReleasable(method.DeclaringType)
            && method.Name is not ("Dispose" or "DisposeAsync" or "DisposeAsyncCore" or "Finalize") && !method.Name.Contains(".Dispose")
            && Flow(method) is { } flow && ReleasesSelf(method, flow) is { } why)
        {
            facts.Add(new Fact("this", "releases", why));
        }

        return facts;
    }

    /// <summary>
    /// A method that releases its own instance: it disposes itself (<c>Close() =&gt; Dispose(true)</c>), or, when its name
    /// says so (Close, Shutdown, Release, ...), releases what Dispose releases. <c>Open()</c> calling <c>Close()</c> to
    /// reset does not count.
    /// </summary>
    private string? ReleasesSelf(MethodDefinition method, MethodFlow flow)
    {
        if (flow.Calls.FirstOrDefault(c => c.Receiver is { Kind: OriginKind.This } && c.Method.Name is "Dispose" or "DisposeAsync" && !flow.OnException(c.Index)) is { } dispose)
        {
            return $"calls {dispose.Method.Name} on itself";
        }

        if (method.Name is not ("Close" or "Shutdown" or "Release" or "Free" or "Destroy" or "Terminate"))
        {
            return null;
        }

        if (flow.Calls.FirstOrDefault(c => c.Receiver is { Kind: OriginKind.This } && c.Method.Name == "Close" && !flow.OnException(c.Index)) is { } close)
        {
            return $"calls {close.Method.Name} on itself";
        }

        var info = Info(method.DeclaringType);
        return flow.Calls.Select(c => ReleasedField(c, method.DeclaringType)).FirstOrDefault(r => r is { } released && info.Released.ContainsKey(released.Field)) is { } field
            ? $"releases {field.Field.Name}, as Dispose does"
            : null;
    }

    /// <summary>
    /// Whether the method takes ownership of parameter <paramref name="p"/>: stores it in a field Dispose releases,
    /// or (constructors) passes it to a chained constructor that does.
    /// </summary>
    private ParamFact? Parameter(MethodDefinition method, int p)
    {
        var key = (method, p);
        if (_parameters.TryGetValue(key, out var known))
        {
            return known;
        }

        _parameters[key] = null; // cycle guard
        var result = ComputeParameter(method, p);
        _parameters[key] = result;
        return result;
    }

    private ParamFact? ComputeParameter(MethodDefinition method, int p)
    {
        if (Flow(method) is not { } flow)
        {
            return null;
        }

        var type = method.DeclaringType;
        var info = Info(type);
        foreach (var store in flow.Stores)
        {
            if (store.Instance.Kind == OriginKind.This && store.Value is { Kind: OriginKind.Argument } value && value.Index == p
                && store.Field.Resolve() is { } field && info.Released.TryGetValue(field, out var release))
            {
                var stored = $"stores '{method.Parameters[p].Name}' in {field.Name}, which Dispose releases ({release.Via})";
                return Condition(release, flow, method, field, stored);
            }
        }

        // _inner = new DeflateStream(stream, mode, leaveOpen: false): handed to a new object this type keeps and releases.
        foreach (var call in flow.Calls)
        {
            if (call.Receiver is not null || call.Method.Name != ".ctor")
            {
                continue;
            }

            for (var k = 0; k < call.Arguments.Length; k++)
            {
                if (call.Arguments[k] is not { Kind: OriginKind.Argument } passed || passed.Index != p)
                {
                    continue;
                }

                var kept = flow.Stores.FirstOrDefault(s => s.Instance.Kind == OriginKind.This && s.Value.Kind == OriginKind.New && s.Value.Method == call.Method
                                                           && s.Field.Resolve() is { } f && info.Released.ContainsKey(f));
                if (kept?.Field.Resolve() is not { } keptField)
                {
                    continue;
                }

                var target = Resolve(call.Method);
                var inner = target is not null && target.Module == _module ? Parameter(target, k) : null;
                var calleeFact = inner?.Value ?? _bcl.Method(DocIds.Method(call.Method), "arg" + k);
                if (calleeFact is null || calleeFact == "borrows")
                {
                    continue;
                }

                var release = info.Released[keptField];
                var wrapped = $"wraps '{method.Parameters[p].Name}' in a new {call.Method.DeclaringType.Name} kept in {keptField.Name}, which Dispose releases";
                var mapped = MapCondition(calleeFact, call, target, method, wrapped, keptField);
                return mapped is null || release.Guards.Count == 0 ? mapped : Condition(release, flow, method, keptField, wrapped);
            }
        }

        // : this(stream, false) / : base(stream) / Init(stream, ...)
        foreach (var call in flow.Calls)
        {
            var chained = call.Method.Name == ".ctor" && method.IsConstructor;
            var helper = !chained && call.Method.HasThis && Resolve(call.Method) is { HasBody: true } helperTarget && helperTarget.DeclaringType == method.DeclaringType;
            if ((!chained && !helper) || call.Receiver is not { Kind: OriginKind.This })
            {
                continue;
            }

            for (var k = 0; k < call.Arguments.Length; k++)
            {
                if (call.Arguments[k] is not { Kind: OriginKind.Argument } argument || argument.Index != p)
                {
                    continue;
                }

                var target = Resolve(call.Method);
                string? calleeFact;
                ParamFact? inner = null;
                if (helper && target is not null && Flow(target) is { } helperFlow
                    && helperFlow.Stores.FirstOrDefault(s => s.Instance.Kind == OriginKind.This && s.Value is { Kind: OriginKind.Argument } v && v.Index == k
                                                             && s.Field.Resolve() is { } f && info.Released.ContainsKey(f)) is { } helperStore)
                {
                    // Init(socket): the helper stores it; this method sets the flags that guard its release.
                    var helperField = helperStore.Field.Resolve()!;
                    return Condition(info.Released[helperField], flow, method, helperField,
                        $"passes '{method.Parameters[p].Name}' to {call.Method.Name}(...), which stores it in {helperField.Name}, which Dispose releases ({info.Released[helperField].Via})");
                }

                if (target is not null && target.Module == _module)
                {
                    inner = Parameter(target, k);
                    calleeFact = inner?.Value;
                }
                else
                {
                    calleeFact = _bcl.Method(DocIds.Method(call.Method), "arg" + k);
                }

                if (calleeFact is null || calleeFact == "borrows")
                {
                    continue;
                }

                var callee = helper ? call.Method.Name : target?.DeclaringType == method.DeclaringType ? "this" : "base";
                var via = $"passes '{method.Parameters[p].Name}' to {callee}(...), which {(inner?.Evidence ?? "takes ownership of it (built-in manifest)")}";
                return MapCondition(calleeFact, call, target, method, via, inner?.Field);
            }
        }

        return null;
    }

    /// <summary>
    /// Turns a guarded release into <c>owns</c>, <c>owns-unless:q</c>, <c>owns-if:q</c>, or nothing. A guard on a flag
    /// this constructor sets from a parameter decides it; a flag it never sets keeps its default (false), like the
    /// <c>if (_disposed) return;</c> at the top of Dispose.
    /// </summary>
    private ParamFact? Condition(Release release, MethodFlow flow, MethodDefinition method, FieldDefinition field, string evidence)
    {
        foreach (var guard in release.Guards)
        {
            switch (FlagSource(guard.Flag, flow, method, depth: 0))
            {
                case { Kind: OriginKind.Argument } source:
                    // Released only if the flag is guard.Requires; _closable = !leaveOpen flips the parameter's sense.
                    var name = method.Parameters[source.Index].Name;
                    var ownsWhenTrue = guard.Requires != source.Negated;
                    return new ParamFact((ownsWhenTrue ? "owns-if:" : "owns-unless:") + name,
                        $"{evidence} only if {guard.Flag.Name} is {(guard.Requires ? "true" : "false")}, set from {(source.Negated ? "!" : "")}'{name}'", field);
                case { Kind: OriginKind.Constant } constant:
                    if ((constant.Index != 0) != guard.Requires)
                    {
                        return null; // set so the release never happens
                    }

                    break;
                case null:
                    if (guard.Requires)
                    {
                        return null; // stays false: never released
                    }

                    break;
                default:
                    return null; // set from something Patina cannot follow
            }
        }

        return new ParamFact("owns", evidence, field);
    }

    /// <summary>
    /// What a method (or a helper it calls on this object, like <c>InitializeDeflater(stream, leaveOpen)</c>) sets a
    /// flag from, in terms of the method's own parameters. Null when nothing there sets it.
    /// </summary>
    private Origin? FlagSource(FieldDefinition flag, MethodFlow flow, MethodDefinition method, int depth)
    {
        if (flow.Stores.LastOrDefault(s => s.Instance.Kind == OriginKind.This && s.Field.Resolve() == flag) is { } store)
        {
            return store.Value.Kind is OriginKind.Argument or OriginKind.Constant ? store.Value : Origin.Unknown;
        }

        if (depth > 3)
        {
            return null;
        }

        foreach (var call in flow.Calls)
        {
            if (call.Receiver is not { Kind: OriginKind.This } || Resolve(call.Method) is not { HasBody: true } helper
                || helper.DeclaringType != method.DeclaringType || Flow(helper) is not { } helperFlow)
            {
                continue;
            }

            if (FlagSource(flag, helperFlow, helper, depth + 1) is not { } inner)
            {
                continue;
            }

            if (inner.Kind != OriginKind.Argument)
            {
                return inner;
            }

            // The helper sets it from its own parameter: what did this method pass there?
            var passed = inner.Index < call.Arguments.Length ? call.Arguments[inner.Index] : Origin.Unknown;
            return passed.Kind is OriginKind.Argument or OriginKind.Constant
                ? passed with { Negated = passed.Negated != inner.Negated }
                : Origin.Unknown;
        }

        return null;
    }

    /// <summary>A chained constructor's conditional ownership, in terms of this constructor's parameters.</summary>
    private static ParamFact? MapCondition(string calleeFact, CallEvent call, MethodDefinition? target, MethodDefinition method, string evidence, FieldDefinition? field)
    {
        if (calleeFact == "owns")
        {
            return new ParamFact("owns", evidence, field);
        }

        var colon = calleeFact.IndexOf(':');
        if (colon < 0 || target is null)
        {
            return null;
        }

        var kind = calleeFact.Substring(0, colon);
        var conditionName = calleeFact.Substring(colon + 1);
        var position = target.Parameters.FirstOrDefault(x => x.Name == conditionName)?.Index ?? -1;
        if (position < 0 || position >= call.Arguments.Length)
        {
            return null;
        }

        var unless = kind == "owns-unless";
        var passed = call.Arguments[position];
        switch (passed.Kind)
        {
            case OriginKind.Argument:
                return new ParamFact(kind + ":" + method.Parameters[passed.Index].Name, evidence, field);
            case OriginKind.Constant:
                var set = passed.Index != 0;
                return set == unless ? null : new ParamFact("owns", $"{evidence}, with {conditionName}: {(set ? "true" : "false")}", field);
            default:
                return null;
        }
    }

    private string? ReleasesParameter(MethodDefinition method, int p)
    {
        if (Flow(method) is not { } flow || method.Name is "Dispose" or "DisposeAsync")
        {
            return null;
        }

        foreach (var call in flow.Calls)
        {
            // Cleanup after a failure (a catch that disposes and rethrows) isn't what the method does with the argument.
            if (flow.OnException(call.Index))
            {
                continue;
            }

            if (IsReleaseCall(call.Method) && call.Receiver is { Kind: OriginKind.Argument } receiver && receiver.Index == p)
            {
                return $"calls {call.Method.Name}() on '{method.Parameters[p].Name}'";
            }

            for (var k = 0; k < call.Arguments.Length; k++)
            {
                if (call.Arguments[k] is { Kind: OriginKind.Argument } argument && argument.Index == p
                    && _bcl.Method(DocIds.Method(call.Method), "arg" + k) is "releases" or "releases-rental")
                {
                    return $"passes '{method.Parameters[p].Name}' to {call.Method.DeclaringType.Name}.{call.Method.Name}, which releases it";
                }
            }
        }

        return null;
    }

    private (string? Value, string Evidence) Returns(MethodDefinition method)
    {
        if (_returns.TryGetValue(method, out var known))
        {
            return known;
        }

        _returns[method] = (null, string.Empty); // cycle guard
        var result = ComputeReturns(method);
        _returns[method] = result;
        return result;
    }

    private (string? Value, string Evidence) ComputeReturns(MethodDefinition method)
    {
        if (IsStateMachine(method) || Flow(method) is not { } flow || flow.Returns.Count == 0)
        {
            return (null, string.Empty);
        }

        var owned = new List<string>();
        var borrowed = new List<string>();
        foreach (var origin in flow.Returns)
        {
            switch (origin.Kind)
            {
                case OriginKind.New or OriginKind.Call when Cached(flow, origin) is { } cache:
                    borrowed.Add($"a value it caches in {cache.Name}");
                    break;
                case OriginKind.New when origin.Method is { } constructor && IsReleasable(constructor.DeclaringType):
                    owned.Add("new " + constructor.DeclaringType.Name);
                    break;
                case OriginKind.Call when origin.Method is { } callee && PassedThrough(flow, origin) is { } passed:
                    // UpdateAcceptSocket(socket, ...) returns its argument: judge what was passed.
                    switch (passed.Kind)
                    {
                        case OriginKind.New when passed.Method is { } made && IsReleasable(made.DeclaringType):
                            owned.Add($"new {made.DeclaringType.Name}, through {callee.Name}(...)");
                            break;
                        case OriginKind.Field or OriginKind.This or OriginKind.Argument:
                            borrowed.Add($"what it passes to {callee.Name}(...)");
                            break;
                        default:
                            return (null, string.Empty);
                    }

                    break;
                case OriginKind.Call when origin.Method is { } callee:
                    switch (CallReturns(callee))
                    {
                        case ("owned", var why):
                            owned.Add(why);
                            break;
                        case ("borrowed", var why):
                            borrowed.Add(why);
                            break;
                        default:
                            return (null, string.Empty);
                    }

                    break;
                case OriginKind.Field when origin.Field is { } field:
                    borrowed.Add("field " + field.Name);
                    break;
                case OriginKind.This:
                    borrowed.Add("itself");
                    break;
                case OriginKind.Argument:
                    borrowed.Add($"its argument '{method.Parameters[origin.Index].Name}'");
                    break;
                case OriginKind.Constant:
                    break; // return null
                default:
                    return (null, string.Empty);
            }
        }

        if (owned.Count > 0 && borrowed.Count == 0)
        {
            return ("owned", "returns " + string.Join(" or ", owned.Distinct()));
        }

        if (borrowed.Count > 0 && owned.Count == 0)
        {
            return ("borrowed", "returns " + string.Join(" or ", borrowed.Distinct()));
        }

        return (null, string.Empty);
    }

    /// <summary>For a call to a method of this assembly that returns one of its own arguments: what was passed there.</summary>
    private Origin? PassedThrough(MethodFlow flow, Origin call)
    {
        if (call.Method is null || Resolve(call.Method) is not { } target || target.Module != _module || Flow(target) is not { Returns.Count: > 0 } targetFlow)
        {
            return null;
        }

        var returned = targetFlow.Returns.Where(r => r.Kind != OriginKind.Constant).Distinct().ToList();
        if (returned.Count != 1 || returned[0].Kind != OriginKind.Argument
            || flow.Calls.FirstOrDefault(c => c.Index == call.Site) is not { } site || returned[0].Index >= site.Arguments.Length)
        {
            return null;
        }

        return site.Arguments[returned[0].Index];
    }

    /// <summary><c>return _stream ??= new NetworkStream(...)</c>: the new value is also kept in a field, so the caller borrows it.</summary>
    private static FieldReference? Cached(MethodFlow flow, Origin origin)
        => flow.Stores.FirstOrDefault(s => s.Instance.Kind == OriginKind.This && s.Value.Kind == origin.Kind && s.Value.Method == origin.Method)?.Field;

    private (string? Value, string Evidence) CallReturns(MethodReference callee)
    {
        var target = Resolve(callee);
        if (target is not null && target.Module == _module)
        {
            var (value, _) = Returns(target);
            return (value, $"{callee.Name}(...), which {(value == "owned" ? "returns an owned value" : "returns a borrow")}");
        }

        var manifest = _bcl.Method(DocIds.Method(callee), "returns");
        if (manifest is "owned" or "rental")
        {
            return ("owned", $"{callee.DeclaringType.Name}.{callee.Name}(...) (owned in the built-in manifest)");
        }

        if (manifest == "borrowed")
        {
            return ("borrowed", $"{callee.DeclaringType.Name}.{callee.Name}(...) (borrowed in the built-in manifest)");
        }

        // Patina's own convention for unannotated factories.
        if (IsReleasable(callee.ReturnType) && (!callee.HasThis || OwnedNamePrefixes.Any(prefix => callee.Name.StartsWith(prefix, StringComparison.Ordinal))))
        {
            return ("owned", $"{callee.DeclaringType.Name}.{callee.Name}(...) (a factory, by Patina's naming convention)");
        }

        return (null, string.Empty);
    }

    // ---------------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------------

    private MethodFlow? Flow(MethodDefinition method)
    {
        if (!_flows.TryGetValue(method, out var flow))
        {
            try
            {
                flow = MethodFlow.Analyze(method);
            }
            catch (Exception)
            {
                flow = null; // unusual IL: no facts rather than wrong ones
            }

            _flows[method] = flow;
        }

        return flow;
    }

    private static MethodDefinition? Resolve(MethodReference method)
    {
        try
        {
            return method.Resolve();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>IDisposable or IAsyncDisposable, through base types, interfaces, and type-parameter constraints.</summary>
    private bool IsReleasable(TypeReference type)
    {
        if (type is GenericParameter parameter)
        {
            return parameter.Constraints.Any(c => IsReleasable(c.ConstraintType));
        }

        if (type.IsArray || type.IsPointer || type.IsByReference)
        {
            return false;
        }

        var key = type.GetElementType().FullName;
        if (key is "System.Threading.Tasks.Task" or "System.Threading.Tasks.Task`1" or "System.Threading.Tasks.ValueTask" or "System.Threading.Tasks.ValueTask`1"
            || IsEnumerator(type))
        {
            return false; // disposable, but nobody owns them: tasks, and enumerators that foreach disposes
        }

        if (_releasable.TryGetValue(key, out var known))
        {
            return known;
        }

        _releasable[key] = false; // cycle guard
        var result = false;
        try
        {
            if (key is "System.IDisposable" or "System.IAsyncDisposable")
            {
                result = true;
            }
            else if (type.Resolve() is { } definition)
            {
                result = definition.Interfaces.Any(i => IsReleasable(i.InterfaceType))
                         || (definition.BaseType is { } baseType && IsReleasable(baseType));
            }
        }
        catch (Exception)
        {
            result = false;
        }

        _releasable[key] = result;
        return result;
    }

    private static bool IsEnumerator(TypeReference type)
    {
        try
        {
            for (var current = type.Resolve(); current is not null; current = current.BaseType?.Resolve())
            {
                if (current.Interfaces.Any(i => i.InterfaceType.Namespace == "System.Collections" && i.InterfaceType.Name == "IEnumerator"
                                                || i.InterfaceType.Namespace == "System.Collections.Generic" && i.InterfaceType.Name == "IEnumerator`1"))
                {
                    return true;
                }
            }
        }
        catch (Exception)
        {
            return false;
        }

        return false;
    }

    private static bool IsNativeHandle(TypeReference type)
    {
        if (type.IsPointer || type.MetadataType is MetadataType.IntPtr or MetadataType.UIntPtr)
        {
            return true;
        }

        try
        {
            for (var current = type.Resolve(); current is not null; current = current.BaseType?.Resolve())
            {
                if (current.FullName == "System.Runtime.InteropServices.SafeHandle")
                {
                    return true;
                }
            }
        }
        catch (Exception)
        {
            return false;
        }

        return false;
    }

    private static bool IsDisposeName(string name)
        => name is "Dispose" or "DisposeAsync" or "DisposeAsyncCore" or "Close"
           || name.EndsWith(".Dispose", StringComparison.Ordinal) || name.EndsWith(".DisposeAsync", StringComparison.Ordinal);

    private static bool IsReleaseCall(MethodReference method)
        => method.HasThis && method.Parameters.Count == 0 && method.Name is "Dispose" or "Close" or "DisposeAsync";

    /// <summary>Calls Dispose may make without doing real work: GC bookkeeping, flags, and exceptions.</summary>
    private static bool IsBookkeeping(MethodReference method)
    {
        var type = method.DeclaringType.FullName;
        return type is "System.GC" or "System.Threading.Interlocked" or "System.Threading.Volatile" or "System.Object"
               || method.Name.StartsWith("ThrowIf", StringComparison.Ordinal)
               || (method.Name == ".ctor" && method.DeclaringType.Name.EndsWith("Exception", StringComparison.Ordinal));
    }

    private static bool IsStateMachine(MethodDefinition method)
        => method.CustomAttributes.Any(a => a.AttributeType.Name is "AsyncStateMachineAttribute" or "IteratorStateMachineAttribute" or "AsyncIteratorStateMachineAttribute");

    private static bool IsVisible(TypeDefinition type)
    {
        for (var current = type; current is not null; current = current.DeclaringType)
        {
            var visible = current.IsNested
                ? current.IsNestedPublic || current.IsNestedFamily || current.IsNestedFamilyOrAssembly
                : current.IsPublic;
            if (!visible)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>A method code outside the assembly can call: public or protected (a derived type's), static or not, but not a static constructor.</summary>
    private static bool IsVisible(MethodDefinition method)
        => (method.IsPublic || method.IsFamily || method.IsFamilyOrAssembly) && !(method.IsStatic && method.IsConstructor);

    private sealed class TypeInfo
    {
        public Dictionary<FieldDefinition, Release> Released { get; } = new();

        public List<MethodDefinition> DisposeMethods { get; } = new();

        public FieldDefinition? NativeField { get; set; }

        public bool HasFinalizer { get; set; }

        public bool CallsBaseDispose { get; set; }

        public string? OtherWork { get; set; }
    }

    /// <summary>A release reached only when <see cref="Flag"/> has the value <see cref="Requires"/>.</summary>
    private sealed record Guard(FieldDefinition Flag, bool Requires);

    private sealed record Release(List<Guard> Guards, string Via);

    private sealed record ParamFact(string Value, string Evidence, FieldDefinition? Field);
}
