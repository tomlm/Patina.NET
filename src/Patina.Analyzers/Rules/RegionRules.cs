using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Patina.Analyzers.Flow;
using Patina.Analyzers.Model;

namespace Patina.Analyzers.Rules;

/// <summary>
/// Arena regions (PAT032-PAT035). An <c>[ArenaObject]</c> value lives in the region of the arena it came from: the block
/// that owns the arena (or, when the arena is reset in a <c>finally</c>, the <c>try</c> block that resets it), the
/// lifetime of the instance that owns a class-scoped arena, or, for a parameter, the caller's region. Inside its region
/// it can be copied and shared freely; it must not get anywhere that may outlive the region.
/// </summary>
/// <remarks>
/// <para>
/// Lexical and flow-insensitive, with no lifetime annotations: a local holds every region assigned to it, regions nest
/// as their blocks do, and every region of the caller (a parameter's, <c>this</c>'s, an allocator parameter's) contains
/// every region the body creates. Between two caller regions, only <c>[StoredIn]</c> says which outlives which.
/// </para>
/// <para>
/// Sinks: a static (outlives everything), a field of an object (allowed when the object's region is inside the value's:
/// inner may point to outer), a return (allowed for a value of the caller's region that the call site ties to its
/// arguments, or the region <c>[return: RegionOf]</c> names), an argument (allowed for <c>[Borrowed]</c>, checked for
/// <c>[StoredIn]</c>, an error otherwise), an event, and, through the lambda that captured it, any of these. An
/// <c>async</c> method can't use a value of its caller's region after an <c>await</c> (PAT033).
/// </para>
/// <para>
/// A region also ends early where its arena is reset (an <c>[InvalidatesBorrows]</c> call such as <c>Reset()</c>) or
/// released: a value allocated from it before that call can't be used after it (PAT035). This part follows the code's
/// order within the method, and a loop's next iteration.
/// </para>
/// </remarks>
internal sealed class RegionRules
{
    private readonly RegionFacts _facts;
    private readonly OwnershipModel _model;
    private readonly IMethodSymbol _method;
    private readonly IOperation _root;
    private readonly Action<Diagnostic> _report;

    /// <summary>The regions of locals and parameters (including lambda parameters), flow-insensitively.</summary>
    private readonly Dictionary<ISymbol, ImmutableHashSet<Atom>> _variables = new(SymbolEqualityComparer.Default);

    /// <summary>Interned atoms, so they compare by reference.</summary>
    private readonly Dictionary<(object, object?), Atom> _atoms = new();

    /// <summary>Caller regions known to outlive others: [StoredIn] facts, as edges "key outlives each value".</summary>
    private readonly Dictionary<Atom, HashSet<Atom>> _outlives = new();

    /// <summary>The atoms a nested function's (lambda or local function's) captures belong to.</summary>
    private readonly Dictionary<IOperation, RegionValue?> _captureCache = new();

    private readonly HashSet<SyntaxNode> _reported = new();

    private RegionRules(RegionFacts facts, OwnershipModel model, IMethodSymbol method, IOperation root, Action<Diagnostic> report)
    {
        _facts = facts;
        _model = model;
        _method = method;
        _root = root;
        _report = report;
    }

    public static void Analyze(OperationBlockAnalysisContext context, RegionFacts facts, OwnershipModel model)
    {
        if (context.OwningSymbol is not IMethodSymbol method)
        {
            return;
        }

        // Every method that can carry the annotations: ordinary, explicit implementations, operators, accessors,
        // constructors. Local functions have no block of their own: AnalyzeLocalFunction checks them.
        if (method.MethodKind is not MethodKind.AnonymousFunction)
        {
            CheckDeclarations(method, facts, context.ReportDiagnostic);
        }

        IOperation? analyzed = null;
        foreach (var block in context.OperationBlocks)
        {
            var root = block;
            while (root.Parent is not null)
            {
                root = root.Parent;
            }

            if (root == analyzed || root is not (IMethodBodyOperation or IConstructorBodyOperation or IBlockOperation))
            {
                continue;
            }

            analyzed = root;
            if (!Involved(root, method, facts))
            {
                continue;
            }

            new RegionRules(facts, model, method, root, context.ReportDiagnostic).Run();
        }
    }

    /// <summary>PAT034 for a local function's region annotations.</summary>
    public static void AnalyzeLocalFunction(OperationAnalysisContext context, RegionFacts facts)
        => CheckDeclarations(((ILocalFunctionOperation)context.Operation).Symbol, facts, context.ReportDiagnostic);

    /// <summary>Cheap gate: does the body touch an arena object at all?</summary>
    private static bool Involved(IOperation root, IMethodSymbol method, RegionFacts facts)
    {
        if (!method.IsStatic && facts.IsArenaObject(method.ContainingType))
        {
            return true;
        }

        foreach (var parameter in method.Parameters)
        {
            if (facts.IsArenaObject(parameter.Type))
            {
                return true;
            }
        }

        foreach (var operation in OperationHelpers.DescendantsAndSelf(root))
        {
            if (operation.Type is { } type && facts.IsArenaObject(type))
            {
                return true;
            }
        }

        return false;
    }

    // -------------------------------------------------------------------------------------------------------------
    // Regions
    // -------------------------------------------------------------------------------------------------------------

    private enum AtomKind : byte
    {
        /// <summary>A block region: an arena this function owns, until its block ends or a <c>finally</c> resets it.</summary>
        Block,

        /// <summary>A region of the function's caller: a parameter's, an allocator parameter's, or <c>this</c>'s.</summary>
        Caller,
    }

    private sealed class Atom
    {
        public Atom(AtomKind kind, SyntaxNode scope, ISymbol symbol, string description)
        {
            Kind = kind;
            Scope = scope;
            Symbol = symbol;
            Description = description;
        }

        public AtomKind Kind { get; }

        /// <summary>For a block region, the block; for a caller region, the function whose caller it belongs to.</summary>
        public SyntaxNode Scope { get; }

        /// <summary>The arena local of a block region; the parameter (or the method, for <c>this</c>) of a caller region.</summary>
        public ISymbol Symbol { get; }

        /// <summary>A noun phrase for messages: "the arena declared on line 12".</summary>
        public string Description { get; }
    }

    /// <summary>A value's regions, and how to name it in a message.</summary>
    private sealed class RegionValue
    {
        public RegionValue(ImmutableHashSet<Atom> atoms, string subject, Location location, bool captured = false)
        {
            Atoms = atoms;
            Subject = subject;
            Location = location;
            Captured = captured;
        }

        public ImmutableHashSet<Atom> Atoms { get; }

        /// <summary>"'node'", or "This TreeNode" for an expression.</summary>
        public string Subject { get; }

        public Location Location { get; }

        /// <summary>The value is a delegate, and these are the regions of what its lambda captured.</summary>
        public bool Captured { get; }
    }

    /// <summary>Whether a value of region <paramref name="a"/> lives at least as long as one of region <paramref name="b"/>.</summary>
    private bool Outlives(Atom a, Atom b)
    {
        if (a == b)
        {
            return true;
        }

        switch (a.Kind, b.Kind)
        {
            case (AtomKind.Caller, AtomKind.Block):
                return a.Scope.SyntaxTree == b.Scope.SyntaxTree && a.Scope.Span.Contains(b.Scope.Span);

            case (AtomKind.Block, AtomKind.Block):
                return a.Scope.SyntaxTree == b.Scope.SyntaxTree && a.Scope.Span.Contains(b.Scope.Span);

            case (AtomKind.Caller, AtomKind.Caller):
                var seen = new HashSet<Atom>();
                var stack = new Stack<Atom>();
                stack.Push(a);
                while (stack.Count > 0)
                {
                    var current = stack.Pop();
                    if (!seen.Add(current) || !_outlives.TryGetValue(current, out var shorter))
                    {
                        continue;
                    }

                    foreach (var next in shorter)
                    {
                        if (next == b)
                        {
                            return true;
                        }

                        stack.Push(next);
                    }
                }

                return false;

            default:
                return false;
        }
    }

    private Atom BlockAtom(SyntaxNode scope, ILocalSymbol allocator)
    {
        if (!_atoms.TryGetValue((scope, allocator), out var atom))
        {
            var declaration = allocator.Locations.FirstOrDefault();
            var line = declaration is null ? 0 : declaration.GetMappedLineSpan().StartLinePosition.Line + 1;
            var name = allocator.Name.StartsWith("__", StringComparison.Ordinal) ? string.Empty : $" '{allocator.Name}'";
            atom = new Atom(AtomKind.Block, scope, allocator, $"the arena{name} declared on line {line}");
            _atoms.Add((scope, allocator), atom);
        }

        return atom;
    }

    private Atom CallerAtom(ISymbol symbol, SyntaxNode function, string description)
    {
        if (!_atoms.TryGetValue((symbol, null), out var atom))
        {
            atom = new Atom(AtomKind.Caller, function, symbol, description);
            _atoms.Add((symbol, null), atom);
        }

        return atom;
    }

    private SyntaxNode MethodSyntax => _root.Syntax;

    /// <summary>The region of <c>this</c>: its caller's for an arena object, the instance's lifetime for anything else.</summary>
    private Atom ThisAtom()
        => CallerAtom(_method, MethodSyntax, _facts.IsArenaObject(_method.ContainingType)
            ? "its caller's arena"
            : $"the arena of this {_method.ContainingType.Name}");

    // -------------------------------------------------------------------------------------------------------------
    // The analysis
    // -------------------------------------------------------------------------------------------------------------

    private void Run()
    {
        SeedParameters();
        SolveVariables();
        foreach (var operation in OperationHelpers.DescendantsAndSelf(_root))
        {
            CheckSink(operation);
        }

        CheckAwaits();
        CheckResets();
    }

    /// <summary>
    /// Parameters that carry a caller's region: arena-object parameters declared <c>[Borrowed]</c> or <c>[StoredIn]</c>
    /// (the method promises not to keep them anywhere else), and every arena-object parameter of a lambda or local
    /// function (a borrow of whatever its invoker passed). [StoredIn] facts become "outlives" edges.
    /// </summary>
    private void SeedParameters()
    {
        foreach (var parameter in _method.Parameters)
        {
            var stored = _facts.TryGetStoredIn(parameter, out var target);
            if (!_facts.IsArenaObject(parameter.Type) || (!stored && !_facts.IsBorrowed(parameter)))
            {
                continue;
            }

            var atom = CallerAtom(parameter, MethodSyntax, "the caller's arena");
            _variables[parameter] = ImmutableHashSet.Create(atom);
            if (!stored)
            {
                continue;
            }

            Atom? shorter = null;
            if (target is null)
            {
                shorter = _method.IsStatic ? null : ThisAtom();
            }
            else if (_method.Parameters.FirstOrDefault(p => p.Name == target) is { } other)
            {
                shorter = CallerAtom(other, MethodSyntax, "the caller's arena");
            }

            if (shorter is not null)
            {
                if (!_outlives.TryGetValue(atom, out var set))
                {
                    _outlives[atom] = set = new HashSet<Atom>();
                }

                set.Add(shorter);
            }
        }

        foreach (var operation in OperationHelpers.DescendantsAndSelf(_root))
        {
            var (function, symbol) = operation switch
            {
                IAnonymousFunctionOperation lambda => (lambda.Syntax, lambda.Symbol),
                ILocalFunctionOperation local => (local.Syntax, local.Symbol),
                _ => (null!, (IMethodSymbol?)null),
            };
            if (symbol is null)
            {
                continue;
            }

            foreach (var parameter in symbol.Parameters)
            {
                if (_facts.IsArenaObject(parameter.Type))
                {
                    _variables[parameter] = ImmutableHashSet.Create(CallerAtom(parameter, function, "its caller's arena"));
                }
            }
        }
    }

    /// <summary>
    /// Every assignment to a local (or parameter) adds the value's regions to the variable's, and so does storing into a
    /// local container (an element of a local array, a field of a local struct, a collection held in a local). Repeated
    /// until nothing changes.
    /// </summary>
    private void SolveVariables()
    {
        var flows = new List<(ISymbol Target, IOperation Value)>();
        foreach (var operation in OperationHelpers.DescendantsAndSelf(_root))
        {
            switch (operation)
            {
                case IVariableDeclaratorOperation { Initializer.Value: { } value } declarator:
                    flows.Add((declarator.Symbol, value));
                    break;

                case IAssignmentOperation assignment when LocalContainer(assignment.Target) is { } container:
                    flows.Add((container, assignment.Value));
                    break;

                case IForEachLoopOperation loop:
                    foreach (var local in loop.Locals)
                    {
                        flows.Add((local, loop.Collection));
                    }

                    break;

                // 'x is Node n', 'x is Node { } n', 'case Node n:', a switch expression arm: the variable holds the value tested.
                case IDeclarationPatternOperation { DeclaredSymbol: { } declared } pattern when PatternInput(pattern) is { } input:
                    flows.Add((declared, input));
                    break;

                case IRecursivePatternOperation { DeclaredSymbol: { } declared } pattern when PatternInput(pattern) is { } input:
                    flows.Add((declared, input));
                    break;

                // 'var (a, b) = (n, 1)': each target its own value.
                case IDeconstructionAssignmentOperation deconstruction:
                    foreach (var (target, value) in DeconstructionPairs(deconstruction.Target, deconstruction.Value))
                    {
                        if (LocalContainer(target) is { } container)
                        {
                            flows.Add((container, value));
                        }
                    }

                    break;

                case IArgumentOperation { Parameter: { } parameter, Parent: IInvocationOperation { Instance: { } instance } }
                    when _model.IsCollectionStore(parameter) && LocalContainer(instance) is { } collection:
                    flows.Add((collection, ((IArgumentOperation)operation).Value));
                    break;
            }
        }

        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var (target, value) in flows)
            {
                if (Evaluate(value) is not { } region)
                {
                    continue;
                }

                var before = _variables.TryGetValue(target, out var atoms) ? atoms : ImmutableHashSet<Atom>.Empty;
                var after = before.Union(region.Atoms);
                if (after.Count != before.Count)
                {
                    _variables[target] = after;
                    changed = true;
                }
            }

            _captureCache.Clear();
        }
    }

    /// <summary>The local (or parameter) a store into <paramref name="target"/> lands in, when it is the variable itself or a container it holds.</summary>
    /// <summary>
    /// The value a pattern tests: the operand of <c>is</c>, or the value a switch statement or expression switches on.
    /// A variable in a nested pattern holds part of it, which lives where it does.
    /// </summary>
    private static IOperation? PatternInput(IOperation pattern)
    {
        for (var current = pattern.Parent; current is not null; current = current.Parent)
        {
            switch (current)
            {
                case IIsPatternOperation isPattern:
                    return isPattern.Value;
                case ISwitchOperation switchStatement:
                    return switchStatement.Value;
                case ISwitchExpressionOperation switchExpression:
                    return switchExpression.Value;
                case IBlockOperation:
                    return null;
            }
        }

        return null;
    }

    /// <summary>
    /// Each target of a deconstruction with the value it receives, when the value is a tuple written out
    /// (<c>(a, b) = (n, 1)</c>, nested ones too). A <c>Deconstruct</c> call's outputs aren't known.
    /// </summary>
    private static IEnumerable<(IOperation Target, IOperation Value)> DeconstructionPairs(IOperation target, IOperation value)
    {
        if (target is IDeclarationExpressionOperation declaration)
        {
            target = declaration.Expression;
        }

        target = OperationHelpers.Unwrap(target)!;
        value = OperationHelpers.Unwrap(value)!;
        if (target is ITupleOperation targets)
        {
            if (value is ITupleOperation values && values.Elements.Length == targets.Elements.Length)
            {
                for (var i = 0; i < targets.Elements.Length; i++)
                {
                    foreach (var pair in DeconstructionPairs(targets.Elements[i], values.Elements[i]))
                    {
                        yield return pair;
                    }
                }
            }

            yield break;
        }

        yield return (target, value);
    }

    private static ISymbol? LocalContainer(IOperation target)
    {
        target = OperationHelpers.Unwrap(target)!;
        switch (target)
        {
            case ILocalReferenceOperation local:
                return local.Local;
            case IParameterReferenceOperation { Parameter.RefKind: RefKind.None } parameter:
                return parameter.Parameter;
            case IArrayElementReferenceOperation element:
                return LocalOf(element.ArrayReference);
            case IFieldReferenceOperation { Instance: { } instance } when instance.Type?.IsValueType == true:
                return LocalOf(instance);
            case IPropertyReferenceOperation { Property.IsIndexer: true } indexer when indexer.Instance is { } indexed:
                return LocalOf(indexed);
            case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ImplicitReceiver }:
                return InitializedLocal(target);
            default:
                return null;
        }

        static ISymbol? LocalOf(IOperation operation)
            => OperationHelpers.Unwrap(operation) switch
            {
                ILocalReferenceOperation local => local.Local,
                IParameterReferenceOperation { Parameter.RefKind: RefKind.None } parameter => parameter.Parameter,
                IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ImplicitReceiver } receiver => InitializedLocal(receiver),
                _ => null,
            };
    }

    /// <summary>
    /// The local an initializer fills, for its implicit receiver: <c>list</c> in <c>var list = new List&lt;Node&gt; { n }</c>,
    /// <c>p</c> in <c>p = new Pair { A = n }</c>. Storing there is storing into the local's object, as the statements
    /// <c>list.Add(n)</c> and <c>p.A = n</c> would. Null in a nested member initializer, or when the object goes elsewhere.
    /// </summary>
    private static ISymbol? InitializedLocal(IOperation receiver)
    {
        for (var current = receiver.Parent; current is not null; current = current.Parent)
        {
            if (current is not IObjectOrCollectionInitializerOperation initializer)
            {
                continue;
            }

            if (initializer.Parent is not IObjectCreationOperation creation)
            {
                return null;
            }

            return OperationHelpers.GetConsumer(creation, out var created) switch
            {
                IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator } => declarator.Symbol,
                ISimpleAssignmentOperation assignment when assignment.Value == created => OperationHelpers.Unwrap(assignment.Target) switch
                {
                    ILocalReferenceOperation local => local.Local,
                    IParameterReferenceOperation { Parameter.RefKind: RefKind.None } parameter => parameter.Parameter,
                    _ => null,
                },
                _ => null,
            };
        }

        return null;
    }

    /// <summary>The regions of the value <paramref name="operation"/> computes, or null when it is not in any.</summary>
    private RegionValue? Evaluate(IOperation? operation)
    {
        operation = OperationHelpers.ResolveConditionalInstance(operation);
        switch (operation)
        {
            case null:
                return null;

            case ILocalReferenceOperation local:
                return Variable(local.Local, operation);

            case IParameterReferenceOperation parameter:
                return Variable(parameter.Parameter, operation);

            case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }
                when !_method.IsStatic && _facts.IsArenaObject(_method.ContainingType):
                return new RegionValue(ImmutableHashSet.Create(ThisAtom()), "'this'", operation.Syntax.GetLocation());

            case IFieldReferenceOperation { Field.IsStatic: false, Instance: { } instance } field
                when CarriesRegion(field.Type):
                return Member(instance, field.Field.Name, operation);

            case IPropertyReferenceOperation { Property.IsIndexer: true, Instance: { } instance } indexer
                when CarriesRegion(indexer.Type):
                return Rename(Evaluate(instance), operation);

            case IPropertyReferenceOperation { Property.IsStatic: false } property
                when property.Instance is { } receiver && CarriesRegion(property.Type):
                return Member(receiver, property.Property.Name, operation);

            case IArrayElementReferenceOperation element:
                return Rename(Evaluate(element.ArrayReference), operation);

            case IInvocationOperation invocation:
                return Call(invocation);

            case IConditionalOperation conditional:
                return Union(Evaluate(conditional.WhenTrue), Evaluate(conditional.WhenFalse));

            case ICoalesceOperation coalesce:
                return Union(Evaluate(coalesce.Value), Evaluate(coalesce.WhenNull));

            case ISwitchExpressionOperation switchExpression:
                return switchExpression.Arms.Aggregate((RegionValue?)null, (acc, arm) => Union(acc, Evaluate(arm.Value)));

            case IAssignmentOperation assignment:
                return Evaluate(assignment.Value);

            case IConversionOperation conversion:
                return Evaluate(conversion.Operand);

            case IDelegateCreationOperation creation:
                return Evaluate(creation.Target);

            case IAnonymousFunctionOperation or ILocalFunctionOperation:
                return Captures(operation);

            case IMethodReferenceOperation { Method.MethodKind: MethodKind.LocalFunction } reference:
                return LocalFunctionCaptures(reference.Method);

            case IMethodReferenceOperation { Instance: { } instance }:
                return Evaluate(instance);

            case IArrayCreationOperation { Initializer: { } initializer }:
                return initializer.ElementValues.Aggregate((RegionValue?)null, (acc, element) => Union(acc, Evaluate(element)));

            case ITupleOperation tuple:
                return tuple.Elements.Aggregate((RegionValue?)null, (acc, element) => Union(acc, Evaluate(element)));

            case IAddressOfOperation addressOf:
                return Evaluate(addressOf.Reference);

            case { Kind: OperationKind.None }:
                // Pointer indirection (p->f, *p) and other forms without an IOperation shape: whatever they read from.
                return operation.ChildOperations.Aggregate((RegionValue?)null, (acc, child) => Union(acc, Evaluate(child)));

            default:
                return null;
        }
    }

    private RegionValue? Variable(ISymbol symbol, IOperation reference)
        => _variables.TryGetValue(symbol, out var atoms) && !atoms.IsEmpty
            ? new RegionValue(atoms, $"'{symbol.Name}'", reference.Syntax.GetLocation())
            : null;

    /// <summary>
    /// A field or property of an object lives as long as the object, no longer (inner may point to outer, so it may
    /// live longer, but nothing more is known). A field of <c>this</c> in a type that owns a class-scoped arena holds
    /// objects of that arena.
    /// </summary>
    private RegionValue? Member(IOperation instance, string name, IOperation reference)
    {
        if (Evaluate(instance) is { } region)
        {
            return new RegionValue(region.Atoms, $"'{name}'", reference.Syntax.GetLocation());
        }

        if (OperationHelpers.Unwrap(instance) is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } && !_method.IsStatic)
        {
            return new RegionValue(ImmutableHashSet.Create(ThisAtom()), $"'{name}'", reference.Syntax.GetLocation());
        }

        return null;
    }

    private static RegionValue? Rename(RegionValue? value, IOperation reference)
        => value is null ? null : new RegionValue(value.Atoms, value.Subject, reference.Syntax.GetLocation(), value.Captured);

    private static RegionValue? Union(RegionValue? a, RegionValue? b)
        => a is null ? b : b is null ? a : new RegionValue(a.Atoms.Union(b.Atoms), a.Subject, a.Location, a.Captured);

    /// <summary>Whether a value of <paramref name="type"/> can hold an arena object: the type itself, or anything it converts to.</summary>
    private bool CarriesRegion(ITypeSymbol? type)
        => type is not null
           && (_facts.IsArenaObject(type)
               || type.SpecialType == SpecialType.System_Object
               || type.TypeKind is TypeKind.TypeParameter or TypeKind.Interface or TypeKind.Delegate or TypeKind.Array);

    /// <summary>
    /// A call's result: the region <c>[return: RegionOf]</c> names, for a result that is an arena object; otherwise, for a
    /// result that can hold one, the regions of its arena-object arguments and receiver (the call site assumes it comes
    /// from them), plus what a local function or delegate it calls captured.
    /// </summary>
    private RegionValue? Call(IInvocationOperation invocation)
    {
        var target = invocation.TargetMethod;
        if (OwnershipModel.GetOwnHelper(target) != OwnHelper.None || IsUnsafeHelper(target))
        {
            return invocation.Arguments.Length == 0 ? null : Rename(Evaluate(invocation.Arguments[0].Value), invocation);
        }

        var regionOf = _facts.GetRegionOf(target);
        if (regionOf.Count > 0)
        {
            if (!_facts.IsArenaObject(invocation.Type))
            {
                return null;
            }

            RegionValue? result = null;
            foreach (var name in regionOf)
            {
                var source = name is null ? invocation.Instance : invocation.Arguments.FirstOrDefault(a => a.Parameter?.Name == name)?.Value;
                result = Union(result, source is null ? null : RegionOfSource(source, invocation));
            }

            return result is null ? null : new RegionValue(result.Atoms, $"This {invocation.Type!.Name}", invocation.Syntax.GetLocation());
        }

        if (!CarriesRegion(invocation.Type))
        {
            return null;
        }

        var inputs = Evaluate(invocation.Instance);
        foreach (var argument in invocation.Arguments)
        {
            if (argument.Parameter?.RefKind != RefKind.Out)
            {
                inputs = Union(inputs, Evaluate(argument.Value));
            }
        }

        if (target.MethodKind == MethodKind.LocalFunction)
        {
            inputs = Union(inputs, LocalFunctionCaptures(target));
        }

        return inputs is null ? null : new RegionValue(inputs.Atoms, invocation.Type is { } type && _facts.IsArenaObject(type) ? $"This {type.Name}" : inputs.Subject, invocation.Syntax.GetLocation());
    }

    private static bool IsUnsafeHelper(IMethodSymbol method)
        => method.ContainingType is { Name: "Unsafe", ContainingNamespace: { Name: "CompilerServices" } ns } && ns.ToDisplayString() == "System.Runtime.CompilerServices";

    /// <summary>
    /// The region a <c>[RegionOf]</c> source names: an arena object's own region, or the region of an allocator. An
    /// allocator local this function owns gives the innermost <c>try</c> block whose <c>finally</c> resets or releases it,
    /// or else its declaring block; an allocator parameter gives the caller's region; an allocator field of <c>this</c>
    /// gives the instance's. Anything else (a static allocator) lives as long as the program: no region.
    /// </summary>
    private RegionValue? RegionOfSource(IOperation source, IOperation site)
    {
        if (Evaluate(source) is { } value)
        {
            return value;
        }

        var location = site.Syntax.GetLocation();
        switch (OperationHelpers.Unwrap(source))
        {
            case ILocalReferenceOperation local:
                return new RegionValue(ImmutableHashSet.Create(BlockAtom(ArenaScope(local.Local, site), local.Local)), string.Empty, location);

            case IParameterReferenceOperation parameter:
                var function = parameter.Parameter.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction }
                    ? FunctionSyntax(site) ?? MethodSyntax
                    : MethodSyntax;
                return new RegionValue(ImmutableHashSet.Create(CallerAtom(parameter.Parameter, function, "the caller's arena")), string.Empty, location);

            case IFieldReferenceOperation { Field.IsStatic: false, Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } }:
                return new RegionValue(ImmutableHashSet.Create(ThisAtom()), string.Empty, location);

            default:
                return null;
        }
    }

    /// <summary>The innermost lambda or local function syntax around <paramref name="site"/>, or null in the method itself.</summary>
    private static SyntaxNode? FunctionSyntax(IOperation site)
    {
        for (var current = site.Parent; current is not null; current = current.Parent)
        {
            if (current is IAnonymousFunctionOperation or ILocalFunctionOperation)
            {
                return current.Syntax;
            }
        }

        return null;
    }

    /// <summary>Where an allocator local's allocations die: the innermost try block that resets or releases it in its finally, or its declaring block.</summary>
    private SyntaxNode ArenaScope(ILocalSymbol allocator, IOperation site)
    {
        IOperation child = site;
        for (var parent = site.Parent; parent is not null; child = parent, parent = parent.Parent)
        {
            if (parent is ITryOperation { Finally: { } @finally } tryOperation && tryOperation.Body == child && Resets(@finally, allocator))
            {
                return tryOperation.Body.Syntax;
            }
        }

        var declarator = allocator.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
        for (var node = declarator?.Parent; node is not null; node = node.Parent)
        {
            // Top-level statements share one scope, as a method's block does: each sits in a GlobalStatementSyntax of its own.
            if (node is GlobalStatementSyntax { Parent: { } unit })
            {
                return unit;
            }

            if (node is BlockSyntax or UsingStatementSyntax or SwitchSectionSyntax or ForStatementSyntax or CommonForEachStatementSyntax)
            {
                return node;
            }
        }

        return MethodSyntax;
    }

    private bool Resets(IOperation block, ILocalSymbol allocator)
    {
        foreach (var operation in OperationHelpers.DescendantsAndSelf(block))
        {
            if (operation is IInvocationOperation { Instance: { } instance } call
                && OperationHelpers.ResolveConditionalInstance(instance) is ILocalReferenceOperation local
                && SymbolEqualityComparer.Default.Equals(local.Local, allocator))
            {
                var ownership = _model.GetMethodOwnership(call.TargetMethod);
                if (ownership.InvalidatesBorrows || ownership.ReleasesReceiver)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>The regions a lambda's captures belong to (a delegate made from it carries them).</summary>
    private RegionValue? Captures(IOperation function)
    {
        if (_captureCache.TryGetValue(function, out var cached))
        {
            return cached;
        }

        _captureCache[function] = null; // recursion guard
        RegionValue? result = null;
        var symbol = function switch
        {
            IAnonymousFunctionOperation lambda => lambda.Symbol,
            ILocalFunctionOperation local => local.Symbol,
            _ => null,
        };
        foreach (var operation in OperationHelpers.DescendantsAndSelf(function))
        {
            RegionValue? captured = operation switch
            {
                ILocalReferenceOperation local when !IsDeclaredWithin(local.Local, function) => Variable(local.Local, operation),
                IParameterReferenceOperation parameter when !IsDeclaredWithin(parameter.Parameter, function) => Variable(parameter.Parameter, operation),
                IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } => Evaluate(operation),
                IFieldReferenceOperation { Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } } => Evaluate(operation),
                IInvocationOperation { TargetMethod.MethodKind: MethodKind.LocalFunction } call when !SymbolEqualityComparer.Default.Equals(call.TargetMethod, symbol) => LocalFunctionCaptures(call.TargetMethod),
                _ => null,
            };
            if (captured is not null && result is null)
            {
                result = new RegionValue(captured.Atoms, captured.Subject, captured.Location, captured: true);
            }
            else if (captured is not null)
            {
                result = new RegionValue(result!.Atoms.Union(captured.Atoms), result.Subject, result.Location, captured: true);
            }
        }

        _captureCache[function] = result;
        return result;
    }

    private RegionValue? LocalFunctionCaptures(IMethodSymbol localFunction)
    {
        foreach (var operation in OperationHelpers.DescendantsAndSelf(_root))
        {
            if (operation is ILocalFunctionOperation declaration && SymbolEqualityComparer.Default.Equals(declaration.Symbol, localFunction.OriginalDefinition))
            {
                return Captures(declaration);
            }
        }

        return null;
    }

    private static bool IsDeclaredWithin(ISymbol symbol, IOperation function)
    {
        foreach (var reference in symbol.DeclaringSyntaxReferences)
        {
            if (reference.SyntaxTree == function.Syntax.SyntaxTree && function.Syntax.Span.Contains(reference.Span))
            {
                return true;
            }
        }

        return false;
    }

    // -------------------------------------------------------------------------------------------------------------
    // Sinks (PAT032)
    // -------------------------------------------------------------------------------------------------------------

    private void CheckSink(IOperation operation)
    {
        switch (operation)
        {
            case ISimpleAssignmentOperation assignment:
                CheckStore(assignment.Target, assignment.Value);
                break;

            // 's_node ??= n', 's_action += () => Look(n)': stores as much as '=' is.
            case ICoalesceAssignmentOperation coalesce:
                CheckStore(coalesce.Target, coalesce.Value);
                break;

            case ICompoundAssignmentOperation compound:
                CheckStore(compound.Target, compound.Value);
                break;

            // '(s_node, i) = (n, 1)': each target its own value.
            case IDeconstructionAssignmentOperation deconstruction:
                foreach (var (target, value) in DeconstructionPairs(deconstruction.Target, deconstruction.Value))
                {
                    CheckStore(target, value);
                }

                break;

            case IEventAssignmentOperation { Adds: true } subscription when Evaluate(subscription.HandlerValue) is { } handler:
                Report(handler, "be captured by an event handler, which may outlive it");
                break;

            case IReturnOperation { ReturnedValue: { } returned } @return when FunctionSyntax(@return) is null:
                CheckReturn(returned);
                break;

            case IArgumentOperation argument:
                CheckArgument(argument);
                break;
        }
    }

    private void CheckStore(IOperation target, IOperation value)
    {
        if (LocalContainer(target) is not null || Evaluate(value) is not { } region)
        {
            return;
        }

        var unwrapped = OperationHelpers.Unwrap(target);
        var stored = region.Captured ? "be captured by a lambda stored in" : "be stored in";
        switch (unwrapped)
        {
            case IFieldReferenceOperation { Field.IsStatic: true } field:
                Report(region, $"{stored} static '{field.Field.Name}', which outlives it");
                return;

            case IPropertyReferenceOperation { Property.IsStatic: true } property:
                Report(region, $"{stored} static '{property.Property.Name}', which outlives it");
                return;

            case IFieldReferenceOperation { Instance: { } instance }:
                CheckHolder(region, instance, $"{stored} '{target.Syntax}'");
                return;

            case IPropertyReferenceOperation { Instance: { } instance }:
                CheckHolder(region, instance, $"{stored} '{target.Syntax}'");
                return;

            case IArrayElementReferenceOperation element:
                CheckHolder(region, element.ArrayReference, $"{stored} '{target.Syntax}'");
                return;

            case IParameterReferenceOperation { Parameter.RefKind: RefKind.Out or RefKind.Ref } parameter when FunctionSyntax(target) is null:
                CheckEscapeToCaller(region, $"be handed back through '{parameter.Parameter.Name}'");
                return;

            default:
                if (unwrapped is { Kind: OperationKind.None })
                {
                    // A field of a native struct through a pointer (p->f = value): the struct's region holds it.
                    var holder = unwrapped.ChildOperations.FirstOrDefault();
                    if (holder is not null)
                    {
                        CheckHolder(region, holder, $"{stored} '{target.Syntax}'");
                    }
                }

                return;
        }
    }

    /// <summary>A value stored into (or kept by) <paramref name="holder"/>: allowed when the holder's region lies inside the value's.</summary>
    private void CheckHolder(RegionValue value, IOperation holder, string action)
    {
        var holderRegion = HolderRegion(holder);
        if (holderRegion is null)
        {
            Report(value, $"{action}, which may outlive it");
            return;
        }

        foreach (var outer in holderRegion.Atoms)
        {
            if (value.Atoms.Any(atom => !Outlives(atom, outer)))
            {
                var inner = value.Atoms.First(atom => !Outlives(atom, outer));
                Report(value, inner, $"{action}, which belongs to {outer.Description} and may outlive it");
                return;
            }
        }
    }

    /// <summary>
    /// The region of an object that keeps a value: an arena object's own region, <c>this</c> (the instance's region,
    /// which a class-scoped arena's objects share), or null for a heap object, which may live forever.
    /// </summary>
    private RegionValue? HolderRegion(IOperation holder)
    {
        if (Evaluate(holder) is { } region)
        {
            return region;
        }

        return OperationHelpers.Unwrap(holder) is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } && !_method.IsStatic
            ? new RegionValue(ImmutableHashSet.Create(ThisAtom()), "'this'", holder.Syntax.GetLocation())
            : null;
    }

    private void CheckReturn(IOperation returned)
    {
        if (Evaluate(returned) is not { } region)
        {
            return;
        }

        var regionOf = _facts.GetRegionOf(_method);
        var allowed = new List<Atom>();
        if (regionOf.Count > 0)
        {
            foreach (var name in regionOf)
            {
                if (name is null)
                {
                    if (!_method.IsStatic)
                    {
                        allowed.Add(ThisAtom());
                    }
                }
                else if (_method.Parameters.FirstOrDefault(p => p.Name == name) is { } parameter)
                {
                    allowed.Add(_variables.TryGetValue(parameter, out var atoms) && atoms.Count == 1 ? atoms.First() : CallerAtom(parameter, MethodSyntax, "the caller's arena"));
                }
            }
        }
        else
        {
            // The call site ties the result to its arena-object arguments and receiver.
            if (!_method.IsStatic && _facts.IsArenaObject(_method.ContainingType))
            {
                allowed.Add(ThisAtom());
            }

            foreach (var parameter in _method.Parameters)
            {
                if (_variables.TryGetValue(parameter, out var atoms) && atoms.Count == 1 && atoms.First().Kind == AtomKind.Caller && atoms.First().Symbol.Equals(parameter, SymbolEqualityComparer.Default))
                {
                    allowed.Add(atoms.First());
                }
            }
        }

        foreach (var atom in region.Atoms)
        {
            if (!allowed.Any(a => Outlives(atom, a)))
            {
                var hint = atom.Kind == AtomKind.Caller && atom.Symbol is IParameterSymbol { } allocator && !_facts.IsArenaObject(allocator.Type)
                    ? $"; mark the result [return: RegionOf(nameof({allocator.Name}))] to tie it to the caller's arena"
                    : string.Empty;
                Report(region, atom, $"be returned from '{_method.Name}', which outlives it{hint}");
                return;
            }
        }
    }

    private void CheckEscapeToCaller(RegionValue region, string action)
    {
        foreach (var atom in region.Atoms)
        {
            if (atom.Kind == AtomKind.Block)
            {
                Report(region, atom, $"{action}, which outlives it");
                return;
            }
        }
    }

    private void CheckArgument(IArgumentOperation argument)
    {
        if (argument.Parameter is not { } parameter
            || parameter.RefKind == RefKind.Out
            || argument.Parent is not (IInvocationOperation or IObjectCreationOperation)
            || Evaluate(argument.Value) is not { } region)
        {
            return;
        }

        var target = argument.Parent switch
        {
            IInvocationOperation invocation => invocation.TargetMethod,
            IObjectCreationOperation creation => creation.Constructor,
            _ => null,
        };
        if (target is null
            || OwnershipModel.GetOwnHelper(target) != OwnHelper.None
            || IsUnsafeHelper(target)
            || target.MethodKind is MethodKind.LocalFunction or MethodKind.DelegateInvoke
            || _facts.IsBorrowed(parameter)
            || (argument.Parent is IInvocationOperation { Instance: { } collection } && _model.IsCollectionStore(parameter) && LocalContainer(collection) is not null))
        {
            return;
        }

        var methodName = target.MethodKind == MethodKind.Constructor ? $"new {target.ContainingType.Name}" : $"{target.ContainingType.Name}.{target.Name}";
        if (_facts.TryGetStoredIn(parameter, out var storedIn))
        {
            RegionValue? keptIn;
            if (storedIn is null)
            {
                // The receiver; for a constructor, the new object, which lives on the heap.
                keptIn = argument.Parent is IInvocationOperation { Instance: { } instance } ? HolderRegion(instance) : null;
            }
            else
            {
                var holder = (argument.Parent switch
                {
                    IInvocationOperation invocation => invocation.Arguments,
                    IObjectCreationOperation creation => creation.Arguments,
                    _ => ImmutableArray<IArgumentOperation>.Empty,
                }).FirstOrDefault(a => a.Parameter?.Name == storedIn)?.Value;
                keptIn = holder is null ? null : RegionOfSource(holder, argument);
            }

            var action = $"be passed to '{parameter.Name}' of '{methodName}', which keeps it";
            if (keptIn is null)
            {
                Report(region, $"{action} in a heap object, which may outlive it. Copy it to the heap");
                return;
            }

            foreach (var outer in keptIn.Atoms)
            {
                var inner = region.Atoms.FirstOrDefault(atom => !Outlives(atom, outer));
                if (inner is not null)
                {
                    Report(region, inner, $"{action} in an object from {outer.Description}, which may outlive it");
                    return;
                }
            }

            return;
        }

        // Where the message suggests [Borrowed], the diagnostic names the parameter for the fix.
        var declared = parameter.OriginalDefinition;
        var borrowable = declared.ContainingSymbol.OriginalDefinition.GetDocumentationCommentId() is { } methodId
            ? ImmutableDictionary<string, string?>.Empty.Add(Descriptors.BorrowableParameterProperty, methodId + "|" + declared.Ordinal)
            : null;
        if (region.Captured)
        {
            if (RunsLater(target))
            {
                Report(region, "be captured by a task that outlives it. Give the task its own arena, or copy what it needs to the heap");
            }
            else if (IsThread(target))
            {
                Report(region, "be captured by a thread that outlives it. Give the thread its own arena, or copy what it needs to the heap");
            }
            else
            {
                Report(region, region.Atoms.First(), $"be captured by a lambda passed to '{parameter.Name}' of '{methodName}', which may keep it. Mark '{parameter.Name}' [Borrowed] if '{methodName}' only calls it before returning", borrowable);
            }

            return;
        }

        Report(region, region.Atoms.First(), $"be passed to '{parameter.Name}' of '{methodName}', which may keep it. Copy it to the heap, or mark '{parameter.Name}' [Borrowed] if '{methodName}' doesn't keep it", borrowable);
    }

    private static bool RunsLater(IMethodSymbol method)
    {
        var type = method.ContainingType?.OriginalDefinition;
        if (type is null || type.ContainingNamespace?.ToDisplayString() is not ("System.Threading.Tasks" or "System.Threading"))
        {
            return false;
        }

        return (type.Name, method.Name) switch
        {
            ("Task", "Run" or "ContinueWith") => true,
            ("Task`1" or "Task", "ContinueWith") => true,
            ("TaskFactory", "StartNew") => true,
            ("ThreadPool", "QueueUserWorkItem" or "UnsafeQueueUserWorkItem") => true,
            _ => false,
        };
    }

    private static bool IsThread(IMethodSymbol method)
        => method.MethodKind == MethodKind.Constructor && method.ContainingType is { Name: "Thread" } type && type.ContainingNamespace?.ToDisplayString() == "System.Threading";

    private void Report(RegionValue value, string action)
        => Report(value, value.Atoms.First(), action);

    private void Report(RegionValue value, Atom atom, string action, ImmutableDictionary<string, string?>? properties = null)
    {
        var node = value.Location.SourceTree?.GetRoot().FindNode(value.Location.SourceSpan, getInnermostNodeForTie: true);
        if (node is not null && !_reported.Add(node))
        {
            return;
        }

        _report(Diagnostic.Create(Descriptors.PAT032_ArenaObjectEscapes, value.Location, properties, value.Subject, atom.Description, action));
    }

    // -------------------------------------------------------------------------------------------------------------
    // await (PAT033)
    // -------------------------------------------------------------------------------------------------------------

    /// <summary>In an async function, a value of a caller's region used after an <c>await</c>: the caller may have reset its arena meanwhile.</summary>
    private void CheckAwaits()
    {
        var functions = new List<(IOperation Body, bool IsAsync)> { (_root, _method.IsAsync) };
        foreach (var operation in OperationHelpers.DescendantsAndSelf(_root))
        {
            switch (operation)
            {
                case IAnonymousFunctionOperation lambda:
                    functions.Add((lambda, lambda.Symbol.IsAsync));
                    break;
                case ILocalFunctionOperation local:
                    functions.Add((local, local.Symbol.IsAsync));
                    break;
            }
        }

        foreach (var (body, isAsync) in functions)
        {
            if (!isAsync)
            {
                continue;
            }

            var awaits = AwaitPoints(body);
            if (awaits.Count == 0)
            {
                continue;
            }

            // In source order, so the first use after an await is the one reported.
            var reported = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            foreach (var operation in OwnOperations(body).OrderBy(o => o.Syntax.SpanStart))
            {
                ISymbol? symbol = operation switch
                {
                    ILocalReferenceOperation local => local.Local,
                    IParameterReferenceOperation parameter => parameter.Parameter,
                    IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } => _method,
                    _ => null,
                };
                if (symbol is null || reported.Contains(symbol) || Evaluate(operation) is not { } region)
                {
                    continue;
                }

                // Borrowed from the caller: a parameter's region, or 'this' of an arena object. (A class-scoped arena
                // lives as long as the instance, which the method's own 'this' keeps reachable.)
                var borrowed = region.Atoms.FirstOrDefault(a => a.Kind == AtomKind.Caller
                    && (a.Symbol is IParameterSymbol || _facts.IsArenaObject(_method.ContainingType)));
                if (borrowed is null)
                {
                    continue;
                }

                var after = awaits.FirstOrDefault(a => a.Span.End <= operation.Syntax.SpanStart || SharesLoop(a, operation.Syntax, body.Syntax))
                            ?? AwaitBeforeItsUse(operation);
                if (after is null)
                {
                    continue;
                }

                reported.Add(symbol);
                var line = after.GetLocation().GetMappedLineSpan().StartLinePosition.Line + 1;
                _report(Diagnostic.Create(Descriptors.PAT033_ArenaObjectUsedAfterAwait, operation.Syntax.GetLocation(), region.Subject, borrowed.Description, line));
            }
        }
    }

    /// <summary>
    /// Where a function suspends: each <c>await</c>; an <c>await foreach</c>, whose body and what follows run after its
    /// first <c>MoveNextAsync</c>; an <c>await using</c>, which awaits <c>DisposeAsync</c> where it ends (a statement's end,
    /// or a declaration's block's end). What follows the returned node in source order runs after the await.
    /// </summary>
    private static List<SyntaxNode> AwaitPoints(IOperation body)
    {
        var points = new List<SyntaxNode>();
        foreach (var operation in OwnOperations(body))
        {
            switch (operation)
            {
                case IAwaitOperation:
                    points.Add(operation.Syntax);
                    break;
                case IForEachLoopOperation { IsAsynchronous: true } loop:
                    points.Add(loop.Collection.Syntax);
                    break;
                case IUsingOperation { IsAsynchronous: true } statement:
                    points.Add(statement.Syntax);
                    break;
                case IUsingDeclarationOperation { IsAsynchronous: true } declaration when declaration.Syntax.Parent is { } scope:
                    points.Add(scope);
                    break;
            }
        }

        return points;
    }

    /// <summary>
    /// An await that the use of <paramref name="reference"/> waits for: the value is read first, but the store or call it
    /// is read for runs after a later operand's await (<c>node.Left = await F()</c>, <c>M(node, await G())</c>).
    /// </summary>
    private static SyntaxNode? AwaitBeforeItsUse(IOperation reference)
    {
        var current = reference;
        while (current.Parent is { } parent)
        {
            switch (parent)
            {
                case IConversionOperation or IParenthesizedOperation or IArgumentOperation:
                case IMemberReferenceOperation member when member.Instance == current:
                    current = parent;
                    continue;

                case IAssignmentOperation assignment when assignment.Target == current:
                    return FirstAwait(new[] { assignment.Value });

                case IInvocationOperation invocation:
                    return FirstAwait(invocation.Arguments.Where(a => a != current && a.Syntax.SpanStart > current.Syntax.Span.End));

                case IObjectCreationOperation creation:
                    return FirstAwait(creation.Arguments.Where(a => a != current && a.Syntax.SpanStart > current.Syntax.Span.End));

                default:
                    return null;
            }
        }

        return null;

        static SyntaxNode? FirstAwait(IEnumerable<IOperation> operands)
            => operands.SelectMany(o => OwnOperations(o).Prepend(o)).OfType<IAwaitOperation>().FirstOrDefault()?.Syntax;
    }

    /// <summary>The operations of a function body, not those of the lambdas and local functions inside it.</summary>
    private static IEnumerable<IOperation> OwnOperations(IOperation body)
    {
        var stack = new Stack<IOperation>();
        foreach (var child in body.ChildOperations)
        {
            stack.Push(child);
        }

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is IAnonymousFunctionOperation or ILocalFunctionOperation)
            {
                continue;
            }

            yield return current;
            foreach (var child in current.ChildOperations)
            {
                stack.Push(child);
            }
        }
    }

    /// <summary>Whether a loop inside <paramref name="function"/> contains both the await and the use (the use comes again after it).</summary>
    private static bool SharesLoop(SyntaxNode await, SyntaxNode use, SyntaxNode function)
    {
        for (var node = use.Parent; node is not null && node != function; node = node.Parent)
        {
            if (node is ForStatementSyntax or CommonForEachStatementSyntax or WhileStatementSyntax or DoStatementSyntax
                && node.Span.Contains(await.Span))
            {
                return true;
            }
        }

        return false;
    }

    // -------------------------------------------------------------------------------------------------------------
    // Reset (PAT035)
    // -------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// An arena object allocated from an arena (a local of its region, or of an arena parameter's) used after a call that resets
    /// or releases that arena: a read the reset can reach, on some path, while the variable still holds a value from before
    /// it. Followed on each function's control-flow graph, so a use in a sibling branch or another switch section is not
    /// after the reset, and any write in between (an assignment, <c>out</c>, a deconstruction, a pattern variable) gives the
    /// variable a value of its own again. A loop that runs the reset carries a value from before it into the next turn.
    /// </summary>
    private void CheckResets()
    {
        var arenas = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var operation in OperationHelpers.DescendantsAndSelf(_root))
        {
            if (operation is IInvocationOperation { Instance: { } instance } call && ArenaVariable(instance) is { } arena && IsReset(call))
            {
                arenas.Add(arena);
            }
        }

        if (arenas.Count == 0 || CreateGraph(_root) is not { } root)
        {
            return;
        }

        var graphs = new List<(ControlFlowGraph Graph, ISymbol Function)>();
        AddGraphs(root, _method, graphs);

        foreach (var pair in _variables)
        {
            var variable = pair.Key;
            var type = variable switch
            {
                ILocalSymbol local => local.Type,
                IParameterSymbol parameter => parameter.Type,
                _ => null,
            };

            // An arena object (or a native one's pointer) held in the variable itself. A collection that held one is a
            // store PAT032 judges; reading its count after a reset reads no arena memory.
            if (!_facts.IsArenaObject(type))
            {
                continue;
            }

            var reported = false;
            foreach (var atom in pair.Value)
            {
                if (reported || atom.Symbol is null || !arenas.Contains(atom.Symbol) || SymbolEqualityComparer.Default.Equals(variable, atom.Symbol))
                {
                    continue;
                }

                foreach (var (graph, function) in graphs)
                {
                    var (use, call) = new StaleUses(this, graph, function, variable, atom.Symbol).FirstStaleRead();
                    if (use is null || call is null)
                    {
                        continue;
                    }

                    var line = call.Syntax.GetLocation().GetMappedLineSpan().StartLinePosition.Line + 1;
                    _report(Diagnostic.Create(Descriptors.PAT035_ArenaObjectUsedAfterReset, use.Syntax.GetLocation(), $"'{variable.Name}'", atom.Description, call.Syntax.ToString(), line));
                    reported = true;
                    break;
                }
            }
        }
    }

    /// <summary>A written call that resets or releases its receiver: <c>arena.Reset()</c>, <c>arena.Dispose()</c>.</summary>
    private bool IsReset(IInvocationOperation call)
    {
        if (call.IsImplicit)
        {
            return false; // a 'using' disposing at the end of its scope, where nothing from the arena is left in it
        }

        var ownership = _model.GetMethodOwnership(call.TargetMethod);
        return ownership.InvalidatesBorrows || ownership.ReleasesReceiver;
    }

    private static ControlFlowGraph? CreateGraph(IOperation root)
        => root switch
        {
            IMethodBodyOperation body => ControlFlowGraph.Create(body),
            IConstructorBodyOperation body => ControlFlowGraph.Create(body),
            IBlockOperation { Parent: null } body => ControlFlowGraph.Create(body),
            _ => null,
        };

    /// <summary>The graph, and those of the lambdas and local functions in it, each with the function it is the body of.</summary>
    private static void AddGraphs(ControlFlowGraph graph, ISymbol function, List<(ControlFlowGraph Graph, ISymbol Function)> graphs)
    {
        graphs.Add((graph, function));
        foreach (var block in graph.Blocks)
        {
            foreach (var root in block.BranchValue is { } branch ? block.Operations.Add(branch) : block.Operations)
            {
                foreach (var operation in root.DescendantsAndSelf())
                {
                    if (operation is IFlowAnonymousFunctionOperation lambda)
                    {
                        AddGraphs(graph.GetAnonymousFunctionControlFlowGraph(lambda), lambda.Symbol, graphs);
                    }
                }
            }
        }

        foreach (var local in graph.LocalFunctions)
        {
            AddGraphs(graph.GetLocalFunctionControlFlowGraph(local), local, graphs);
        }
    }

    /// <summary>The arena local or parameter a call's receiver is: <c>arena.Reset()</c>, <c>arena?.Dispose()</c>.</summary>
    private static ISymbol? ArenaVariable(IOperation instance)
        => OperationHelpers.Unwrap(OperationHelpers.ResolveConditionalInstance(instance)) switch
        {
            ILocalReferenceOperation local => local.Local,
            IParameterReferenceOperation parameter => parameter.Parameter,
            _ => null,
        };

    /// <summary>
    /// One variable against one arena's resets, on one function's graph: a forward pass where a reset makes the value the
    /// variable holds stale and a write makes it its own again. Exceptions reach a catch with any state of its try; a
    /// branch through a finally runs it and then goes on to where the branch was going.
    /// </summary>
    private sealed class StaleUses
    {
        private const int Unassigned = 1;
        private const int Fresh = 2;
        private const int Stale = 4;

        private readonly RegionRules _rules;
        private readonly ControlFlowGraph _graph;
        private readonly ISymbol _function;
        private readonly ISymbol _variable;
        private readonly ISymbol _arena;
        private readonly State?[] _in;
        private readonly Dictionary<ControlFlowRegion, HashSet<int>> _afterFinally = new();
        private readonly Dictionary<int, List<int>> _handlers = new();

        private State _state;
        private (IOperation? Use, IInvocationOperation? Call) _found;
        private bool _reporting;

        public StaleUses(RegionRules rules, ControlFlowGraph graph, ISymbol function, ISymbol variable, ISymbol arena)
        {
            _rules = rules;
            _graph = graph;
            _function = function;
            _variable = variable;
            _arena = arena;
            _in = new State?[graph.Blocks.Length];
            IndexEdges();
        }

        /// <summary>The first read (in source order) that may see a value from before a reset, and that reset.</summary>
        public (IOperation? Use, IInvocationOperation? Call) FirstStaleRead()
        {
            // A parameter, or a variable of the function this one is inside, holds a value from before it starts.
            var declaredHere = _variable is ILocalSymbol && SymbolEqualityComparer.Default.Equals(_variable.ContainingSymbol, _function);
            var worklist = new Queue<int>();
            Join(0, new State(declaredHere ? Unassigned : Fresh, null), worklist);
            while (worklist.Count > 0)
            {
                var ordinal = worklist.Dequeue();
                var output = Run(ordinal, _in[ordinal]!.Value);
                foreach (var successor in Successors(ordinal))
                {
                    Join(successor, output, worklist);
                }

                if (_handlers.TryGetValue(ordinal, out var handlers))
                {
                    foreach (var handler in handlers)
                    {
                        Join(handler, _in[ordinal]!.Value, worklist);
                        Join(handler, output, worklist);
                    }
                }
            }

            _reporting = true;
            for (var ordinal = 0; ordinal < _in.Length; ordinal++)
            {
                if (_in[ordinal] is { } input)
                {
                    Run(ordinal, input);
                }
            }

            return _found;
        }

        private void Join(int ordinal, State state, Queue<int> worklist)
        {
            var joined = _in[ordinal] is { } existing ? existing.Join(state) : state;
            if (_in[ordinal] is { } before && before.Equals(joined))
            {
                return;
            }

            _in[ordinal] = joined;
            worklist.Enqueue(ordinal);
        }

        private State Run(int ordinal, State input)
        {
            _state = input;
            var block = _graph.Blocks[ordinal];
            foreach (var operation in block.Operations)
            {
                Walk(operation);
            }

            if (block.BranchValue is { } branch)
            {
                Walk(branch);
            }

            return _state;
        }

        /// <summary>The operation's reads and writes of the variable, and its resets of the arena, in evaluation order.</summary>
        private void Walk(IOperation operation)
        {
            switch (operation)
            {
                case IFlowAnonymousFunctionOperation:
                    return; // its own graph

                case ISimpleAssignmentOperation assignment:
                    Walk(assignment.Value);
                    if (IsVariable(assignment.Target))
                    {
                        Write();
                    }
                    else
                    {
                        Walk(assignment.Target);
                    }

                    return;

                case IDeconstructionAssignmentOperation deconstruction:
                    Walk(deconstruction.Value);
                    foreach (var target in deconstruction.Target.DescendantsAndSelf())
                    {
                        if (IsVariable(target))
                        {
                            Write();
                        }
                    }

                    return;

                case IArgumentOperation { Parameter.RefKind: RefKind.Out or RefKind.Ref } argument
                    when IsVariable(argument.Value is IDeclarationExpressionOperation declared ? declared.Expression : argument.Value):
                    Write();
                    return;

                case IDeclarationPatternOperation { DeclaredSymbol: { } declared } when SymbolEqualityComparer.Default.Equals(declared, _variable):
                case IRecursivePatternOperation { DeclaredSymbol: { } recursive } when SymbolEqualityComparer.Default.Equals(recursive, _variable):
                    WalkChildren(operation);
                    Write();
                    return;

                case IInvocationOperation { Instance: { } instance } call:
                    WalkChildren(call);
                    if (_rules.IsReset(call) && SymbolEqualityComparer.Default.Equals(ArenaVariable(instance), _arena)
                        && (_state.Flags & Fresh) != 0)
                    {
                        _state = new State((_state.Flags & ~Fresh) | Stale, State.Earlier(_state.Reset, call));
                    }

                    return;

                case ILocalReferenceOperation or IParameterReferenceOperation when IsVariable(operation):
                    if (_reporting && (_state.Flags & Stale) != 0
                        && (_found.Use is null || operation.Syntax.SpanStart < _found.Use.Syntax.SpanStart))
                    {
                        _found = (operation, _state.Reset);
                    }

                    return;
            }

            WalkChildren(operation);
        }

        private void WalkChildren(IOperation operation)
        {
            foreach (var child in operation.ChildOperations)
            {
                Walk(child);
            }
        }

        private void Write() => _state = new State(Fresh, null);

        private bool IsVariable(IOperation operation)
            => OperationHelpers.Unwrap(operation) switch
            {
                ILocalReferenceOperation local => SymbolEqualityComparer.Default.Equals(local.Local, _variable),
                IParameterReferenceOperation parameter => SymbolEqualityComparer.Default.Equals(parameter.Parameter, _variable),
                _ => false,
            };

        private IEnumerable<int> Successors(int ordinal)
        {
            var block = _graph.Blocks[ordinal];
            if (block.FallThroughSuccessor is { Semantics: ControlFlowBranchSemantics.StructuredExceptionHandling })
            {
                // The end of a finally: on to wherever the branches that ran it were going.
                if (Enclosing(block, ControlFlowRegionKind.Finally) is { } region && _afterFinally.TryGetValue(region, out var targets))
                {
                    foreach (var target in targets)
                    {
                        yield return target;
                    }
                }

                yield break;
            }

            foreach (var branch in new[] { block.ConditionalSuccessor, block.FallThroughSuccessor })
            {
                if (branch is null || branch.Semantics is ControlFlowBranchSemantics.Throw or ControlFlowBranchSemantics.Rethrow
                    or ControlFlowBranchSemantics.Error or ControlFlowBranchSemantics.ProgramTermination)
                {
                    continue;
                }

                if (!branch.FinallyRegions.IsEmpty)
                {
                    yield return branch.FinallyRegions[0].FirstBlockOrdinal;
                }
                else if (branch.Destination is { } destination)
                {
                    yield return destination.Ordinal;
                }
            }
        }

        /// <summary>Where each finally goes when it ends, and which catches a block's exceptions may reach.</summary>
        private void IndexEdges()
        {
            foreach (var block in _graph.Blocks)
            {
                foreach (var branch in new[] { block.ConditionalSuccessor, block.FallThroughSuccessor })
                {
                    if (branch is null || branch.FinallyRegions.IsEmpty)
                    {
                        continue;
                    }

                    for (var i = 0; i < branch.FinallyRegions.Length; i++)
                    {
                        var next = i + 1 < branch.FinallyRegions.Length ? branch.FinallyRegions[i + 1].FirstBlockOrdinal : branch.Destination?.Ordinal;
                        if (next is { } target)
                        {
                            if (!_afterFinally.TryGetValue(branch.FinallyRegions[i], out var targets))
                            {
                                _afterFinally[branch.FinallyRegions[i]] = targets = new HashSet<int>();
                            }

                            targets.Add(target);
                        }
                    }
                }
            }

            IndexHandlers(_graph.Root);
        }

        private void IndexHandlers(ControlFlowRegion region)
        {
            if (region.Kind == ControlFlowRegionKind.TryAndCatch && region.NestedRegions.Length > 1)
            {
                var guarded = region.NestedRegions[0];
                for (var ordinal = guarded.FirstBlockOrdinal; ordinal <= guarded.LastBlockOrdinal; ordinal++)
                {
                    if (!_handlers.TryGetValue(ordinal, out var handlers))
                    {
                        _handlers[ordinal] = handlers = new List<int>();
                    }

                    for (var i = 1; i < region.NestedRegions.Length; i++)
                    {
                        handlers.Add(region.NestedRegions[i].FirstBlockOrdinal);
                    }
                }
            }

            foreach (var nested in region.NestedRegions)
            {
                IndexHandlers(nested);
            }
        }

        private static ControlFlowRegion? Enclosing(BasicBlock block, ControlFlowRegionKind kind)
        {
            for (var region = block.EnclosingRegion; region is not null; region = region.EnclosingRegion)
            {
                if (region.Kind == kind)
                {
                    return region;
                }
            }

            return null;
        }

        /// <summary>
        /// What the variable may hold at a point (Unassigned, Fresh, Stale, as flags that join by OR), and the earliest
        /// reset that made it stale.
        /// </summary>
        private readonly struct State : IEquatable<State>
        {
            public State(int flags, IInvocationOperation? reset)
            {
                Flags = flags;
                Reset = reset;
            }

            public int Flags { get; }

            public IInvocationOperation? Reset { get; }

            public State Join(State other) => new(Flags | other.Flags, Earlier(Reset, other.Reset));

            public static IInvocationOperation? Earlier(IInvocationOperation? a, IInvocationOperation? b)
                => a is null ? b : b is null ? a : a.Syntax.SpanStart <= b.Syntax.SpanStart ? a : b;

            public bool Equals(State other) => Flags == other.Flags && ReferenceEquals(Reset, other.Reset);

            public override bool Equals(object? obj) => obj is State other && Equals(other);

            public override int GetHashCode() => Flags;
        }
    }

    // -------------------------------------------------------------------------------------------------------------
    // Declarations (PAT034)
    // -------------------------------------------------------------------------------------------------------------

    private static void CheckDeclarations(IMethodSymbol method, RegionFacts facts, Action<Diagnostic> report)
    {
        var location = method.Locations.FirstOrDefault();
        if (location is null || !location.IsInSource)
        {
            return;
        }

        foreach (var name in facts.GetRegionOf(method))
        {
            if (name is null && method.IsStatic)
            {
                report(Diagnostic.Create(Descriptors.PAT034_InvalidRegionAnnotation, location, $"[return: RegionOf] on static method '{method.Name}' names its receiver, and it has none; name a parameter: [return: RegionOf(nameof(arena))]"));
            }
            else if (name is not null && !method.Parameters.Any(p => p.Name == name))
            {
                report(Diagnostic.Create(Descriptors.PAT034_InvalidRegionAnnotation, location, $"[return: RegionOf(\"{name}\")] on '{method.Name}' names no parameter of it"));
            }
        }

        foreach (var parameter in method.Parameters)
        {
            if (!facts.TryGetStoredIn(parameter, out var target))
            {
                continue;
            }

            var parameterLocation = parameter.Locations.FirstOrDefault() ?? location;
            if (target is null && method.IsStatic)
            {
                report(Diagnostic.Create(Descriptors.PAT034_InvalidRegionAnnotation, parameterLocation, $"[StoredIn] on '{parameter.Name}' names the receiver, and static method '{method.Name}' has none; name a parameter: [StoredIn(nameof(arena))]"));
            }
            else if (target is not null && (target == parameter.Name || !method.Parameters.Any(p => p.Name == target)))
            {
                report(Diagnostic.Create(Descriptors.PAT034_InvalidRegionAnnotation, parameterLocation, $"[StoredIn(\"{target}\")] on '{parameter.Name}' names no other parameter of '{method.Name}'"));
            }
        }
    }
}
