using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Patina.Analyzers.Model;

namespace Patina.Analyzers.Flow;

/// <summary>What a body does that may allocate: an allocation of its own, or a call whose callee must be judged.</summary>
internal enum AllocationFindingKind : byte
{
    Allocation,
    Call,
}

/// <summary>
/// One thing a body does that may allocate. For <see cref="AllocationFindingKind.Allocation"/>, <see cref="Text"/> says
/// what allocates; for <see cref="AllocationFindingKind.Call"/>, <see cref="Callee"/> is the method called and
/// <see cref="Virtual"/> whether the call is dispatched at run time.
/// </summary>
internal readonly record struct AllocationFinding(AllocationFindingKind Kind, Location Location, string Text, IMethodSymbol? Callee, bool Virtual);

/// <summary>
/// Walks a body and lists what may allocate on the GC heap, for <c>[NoGC]</c>: <c>new</c> of a reference type, arrays,
/// collection expressions that build one, boxing, strings built at run time (concatenation, interpolation to
/// <c>string</c>, a non-formattable interpolation hole), capturing lambdas and instance method groups, <c>params</c>
/// arrays, <c>foreach</c> over a class or interface enumerator, event subscriptions, <c>dynamic</c>, and every call,
/// property access and user-defined operator. Anything inside a <c>throw</c> is skipped (the failure path may
/// allocate), as are calls to <c>[Conditional]</c> methods compiled out, and lambda bodies (they run when invoked).
/// </summary>
internal sealed class AllocationScanner
{
    private readonly AllocationModel _model;
    private readonly List<AllocationFinding> _findings = new();
    private readonly Func<IMethodSymbol, bool> _scanLocalFunction;
    private readonly HashSet<IMethodSymbol> _scannedLocalFunctions = new(SymbolEqualityComparer.Default);
    private readonly bool _scanLambdas;
    private INamedTypeSymbol? _spanFormattable;

    private AllocationScanner(AllocationModel model, Func<IMethodSymbol, bool> scanLocalFunction, bool scanLambdas)
    {
        _model = model;
        _scanLocalFunction = scanLocalFunction;
        _scanLambdas = scanLambdas;
    }

    /// <summary>
    /// Lists what <paramref name="body"/> may allocate. <paramref name="scanLocalFunction"/> says whether a local function
    /// declared in it is part of the same check (true: its body is scanned too; false: it is judged where it is called).
    /// With <paramref name="scanLambdas"/>, lambda and anonymous-method bodies written in it are scanned as part of it too,
    /// wherever the delegate goes: in <c>[NoGC]</c> code, they are <c>[NoGC]</c> code.
    /// </summary>
    public static List<AllocationFinding> Scan(IOperation body, AllocationModel model, Func<IMethodSymbol, bool> scanLocalFunction, bool scanLambdas)
    {
        var scanner = new AllocationScanner(model, scanLocalFunction, scanLambdas);
        scanner.Visit(body);
        return scanner._findings;
    }

    private void Allocation(IOperation operation, string text)
        => _findings.Add(new AllocationFinding(AllocationFindingKind.Allocation, operation.Syntax.GetLocation(), text, null, false));

    private void Call(IOperation operation, IMethodSymbol? callee, bool isVirtual)
    {
        if (callee is not null)
        {
            _findings.Add(new AllocationFinding(AllocationFindingKind.Call, operation.Syntax.GetLocation(), Abbreviate(operation.Syntax.ToString()), callee, isVirtual));
        }
    }

    private void VisitChildren(IOperation operation)
    {
        foreach (var child in operation.ChildOperations)
        {
            Visit(child);
        }
    }

    private void Visit(IOperation? operation)
    {
        Cancellation.ThrowIfRequested();
        switch (operation)
        {
            case null:
                return;

            // The failure path may allocate: the exception, its message, anything built for it.
            case IThrowOperation:
                return;

            // nameof(c.Name) is a constant: nothing in it runs.
            case INameOfOperation:
                return;

            case IUnaryOperation { OperatorMethod: { } unaryOperator } unary:
                Call(unary, unaryOperator, isVirtual: false);
                VisitChildren(unary);
                return;

            case IIncrementOrDecrementOperation { OperatorMethod: { } incrementOperator } increment:
                Call(increment, incrementOperator, isVirtual: false);
                VisitChildren(increment);
                return;

            case IDeconstructionAssignmentOperation deconstruction:
                if (deconstruction.Syntax is AssignmentExpressionSyntax assignmentSyntax && deconstruction.SemanticModel is { } deconstructionModel)
                {
                    CallDeconstruct(deconstruction, deconstructionModel.GetDeconstructionInfo(assignmentSyntax));
                }

                VisitChildren(deconstruction);
                return;

            case ILocalFunctionOperation local:
                if (_scannedLocalFunctions.Add(local.Symbol) && _scanLocalFunction(local.Symbol))
                {
                    Visit((IOperation?)local.Body ?? local.IgnoredBody);
                }

                return;

            case IDelegateCreationOperation creation:
                VisitDelegateCreation(creation);
                return;

            // A lambda that isn't converted to a delegate here (a lambda passed on): its body runs later, and is part of the
            // check when the code it is written in is [NoGC].
            case IAnonymousFunctionOperation lambda:
                if (_scanLambdas)
                {
                    Visit(lambda.Body);
                }

                return;

            case ILockOperation lockOperation:
                VisitLock(lockOperation);
                return;

            case IInvocationOperation invocation:
                VisitInvocation(invocation);
                return;

            case IObjectCreationOperation creation:
                if (creation.Type is { IsReferenceType: true } type)
                {
                    Allocation(creation, $"'{Abbreviate(creation.Syntax.ToString())}' allocates a {Display(type)}");
                }
                else
                {
                    Call(creation, creation.Constructor, isVirtual: false);
                }

                VisitChildren(creation);
                return;

            case IAnonymousObjectCreationOperation anonymous:
                Allocation(anonymous, $"'{Abbreviate(anonymous.Syntax.ToString())}' allocates an anonymous object");
                VisitChildren(anonymous);
                return;

            case ITypeParameterObjectCreationOperation typeParameter:
                if (typeParameter.Type is ITypeParameterSymbol { HasValueTypeConstraint: false, HasUnmanagedTypeConstraint: false } parameter)
                {
                    Allocation(typeParameter, $"'{Abbreviate(typeParameter.Syntax.ToString())}' allocates when '{parameter.Name}' is a class");
                }

                VisitChildren(typeParameter);
                return;

            case IArrayCreationOperation array:
                VisitArrayCreation(array);
                return;

            case IConversionOperation conversion:
                VisitConversion(conversion);
                return;

            case IBinaryOperation binary:
                VisitBinary(binary);
                return;

            case ICompoundAssignmentOperation compound:
                if (compound.OperatorMethod is { } compoundOperator)
                {
                    Call(compound, compoundOperator, isVirtual: false);
                }
                else if (compound.Type?.SpecialType == SpecialType.System_String)
                {
                    Allocation(compound, $"'{Abbreviate(compound.Syntax.ToString())}' builds a new string");
                }
                else if (compound.Type?.TypeKind == TypeKind.Delegate)
                {
                    Allocation(compound, $"'{Abbreviate(compound.Syntax.ToString())}' builds a new delegate");
                }

                VisitChildren(compound);
                return;

            case IEventAssignmentOperation eventAssignment:
                Allocation(eventAssignment, $"'{Abbreviate(eventAssignment.Syntax.ToString())}' builds a new delegate list");
                VisitChildren(eventAssignment);
                return;

            case IInterpolatedStringHandlerCreationOperation handler:
                VisitHandlerCreation(handler);
                return;

            case IInterpolatedStringOperation interpolated:
                if (!interpolated.ConstantValue.HasValue)
                {
                    Allocation(interpolated, $"the interpolated string '{Abbreviate(interpolated.Syntax.ToString())}' builds a string; pass it to a method that takes an interpolated string handler instead");
                }

                VisitChildren(interpolated);
                return;

            case IPropertyReferenceOperation property:
                VisitProperty(property);
                return;

            case IImplicitIndexerReferenceOperation indexer:
                switch (indexer.IndexerSymbol)
                {
                    case IMethodSymbol slice:
                        Call(indexer, slice, isVirtual: false);
                        break;
                    case IPropertySymbol { GetMethod: { } getter }:
                        Call(indexer, getter, isVirtual: false);
                        break;
                }

                VisitChildren(indexer);
                return;

            case IForEachLoopOperation forEach:
                VisitForEach(forEach);
                return;

            case IUsingOperation usingOperation:
                CallDispose(usingOperation, usingOperation.Resources);
                VisitChildren(usingOperation);
                return;

            case IUsingDeclarationOperation usingDeclaration:
                CallDispose(usingDeclaration, usingDeclaration.DeclarationGroup);
                VisitChildren(usingDeclaration);
                return;

            case IWithOperation with when with.Type is { IsReferenceType: true } recordType:
                Allocation(with, $"'{Abbreviate(with.Syntax.ToString())}' copies the {Display(recordType)} into a new object");
                VisitChildren(with);
                return;

            case IDynamicInvocationOperation or IDynamicMemberReferenceOperation or IDynamicObjectCreationOperation or IDynamicIndexerAccessOperation:
                Allocation(operation, $"'{Abbreviate(operation.Syntax.ToString())}' uses dynamic, which allocates");
                VisitChildren(operation);
                return;

            case IFunctionPointerInvocationOperation pointer:
                _findings.Add(new AllocationFinding(AllocationFindingKind.Call, pointer.Syntax.GetLocation(), Abbreviate(pointer.Syntax.ToString()), null, true));
                VisitChildren(pointer);
                return;
        }

        if (operation.Kind == OperationKind.None && operation.Syntax is CollectionExpressionSyntax collection)
        {
            VisitCollectionExpression(operation, collection);
        }

        VisitChildren(operation);
    }

    private void VisitInvocation(IInvocationOperation invocation)
    {
        if (IsCompiledOut(invocation))
        {
            return; // a [Conditional] call the compiler removes, arguments and all
        }

        var method = invocation.TargetMethod;

        // A struct calling Object's, ValueType's or Enum's own virtual method (not overridden) is boxed for the call.
        if (invocation.Instance is { Type: { IsValueType: true } receiverType }
            && method.ContainingType?.SpecialType is SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum
            && !method.IsStatic)
        {
            Allocation(invocation, $"'{Abbreviate(invocation.Syntax.ToString())}' boxes the {Display(receiverType)} to call '{method.Name}', which it doesn't override");
        }
        else
        {
            Call(invocation, method, invocation.IsVirtual && !IsExactReceiver(invocation.Instance));
        }

        VisitChildren(invocation);
    }

    private void VisitDelegateCreation(IDelegateCreationOperation creation)
    {
        switch (creation.Target)
        {
            // A lambda that captures nothing (static or not) is cached by the compiler after its first use; one that captures
            // allocates a closure and a new delegate each time it runs.
            case IAnonymousFunctionOperation lambda:
                var kind = lambda.Syntax is AnonymousMethodExpressionSyntax ? "anonymous method" : "lambda";
                var captured = lambda.Symbol.IsStatic ? new List<ISymbol?>() : Captures(lambda.Body, lambda.Symbol);
                if (captured.Count > 0)
                {
                    Allocation(creation, $"{kind} captures {Names(captured)}: allocates {Cost(captured)}{StateHint(lambda.Body, captured)}");
                }

                if (_scanLambdas)
                {
                    Visit(lambda.Body); // [NoGC] code: the lambda is too, wherever the delegate is passed
                }

                return;

            case IMethodReferenceOperation reference:
                VisitMethodGroup(creation, reference);
                Visit(reference.Instance);
                return;

            default:
                Allocation(creation, $"'{Abbreviate(creation.Syntax.ToString())}' allocates a delegate");
                VisitChildren(creation);
                return;
        }
    }

    /// <summary>
    /// A method converted to a delegate: an instance method (or an extension method on a value) allocates a delegate each
    /// time; a static method, or a local function that captures nothing, is cached from C# 11 on and allocates each
    /// time before it; a local function that captures allocates a closure (a class, since it is also a delegate) and a
    /// delegate.
    /// </summary>
    private void VisitMethodGroup(IDelegateCreationOperation creation, IMethodReferenceOperation reference)
    {
        var method = reference.Method;
        var name = Abbreviate(reference.Syntax.ToString());
        if (method.MethodKind == MethodKind.LocalFunction && !method.IsStatic
            && LocalFunctionBody(method, reference) is { } body && Captures(body, method) is { Count: > 0 } captured)
        {
            Allocation(creation, $"local function '{method.Name}' captures {Names(captured)}: as a delegate, it allocates {Cost(captured)}{StateHint(body, captured)}");
            return;
        }

        var isStatic = method.IsStatic || method.MethodKind == MethodKind.LocalFunction;
        if (!isStatic || method.IsExtensionMethod && reference.Instance is not null)
        {
            Allocation(creation, $"converting the instance method '{name}' to a delegate allocates a delegate each time; use a static method or a static lambda");
        }
        else if (creation.Syntax.SyntaxTree.Options is CSharpParseOptions { LanguageVersion: < LanguageVersion.CSharp11 })
        {
            Allocation(creation, $"converting the method '{name}' to a delegate allocates a delegate each time before C# 11, which caches it; use a static lambda, or C# 11 or later");
        }
    }

    /// <summary><c>lock</c>: <c>Monitor.Enter</c>/<c>Exit</c>, or <c>Lock.EnterScope</c> and its scope's <c>Dispose</c> for a <c>System.Threading.Lock</c>.</summary>
    private void VisitLock(ILockOperation lockOperation)
    {
        var compilation = _model.Compilation;
        var lockType = compilation.GetTypeByMetadataName("System.Threading.Lock");
        if (lockType is not null && SymbolEqualityComparer.Default.Equals(lockOperation.LockedValue.Type, lockType))
        {
            var enterScope = lockType.GetMembers("EnterScope").OfType<IMethodSymbol>().FirstOrDefault(m => m.Parameters.IsEmpty);
            Call(lockOperation.LockedValue, enterScope, isVirtual: false);
            if (enterScope?.ReturnType is { } scope)
            {
                Call(lockOperation.LockedValue, scope.GetMembers("Dispose").OfType<IMethodSymbol>().FirstOrDefault(m => m.Parameters.IsEmpty), isVirtual: false);
            }
        }
        else if (compilation.GetTypeByMetadataName("System.Threading.Monitor") is { } monitor)
        {
            Call(lockOperation.LockedValue, monitor.GetMembers("Enter").OfType<IMethodSymbol>().FirstOrDefault(m => m.Parameters.Length == 2), isVirtual: false);
            Call(lockOperation.LockedValue, monitor.GetMembers("Exit").OfType<IMethodSymbol>().FirstOrDefault(m => m.Parameters.Length == 1), isVirtual: false);
        }

        VisitChildren(lockOperation);
    }

    private void VisitArrayCreation(IArrayCreationOperation array)
    {
        if (array.IsImplicit && array.Parent is IArgumentOperation { ArgumentKind: ArgumentKind.ParamArray } argument)
        {
            var empty = array.DimensionSizes.Length == 1 && array.DimensionSizes[0].ConstantValue is { HasValue: true, Value: 0 };
            if (!empty)
            {
                var callee = argument.Parent switch
                {
                    IInvocationOperation call => call.TargetMethod.Name,
                    IObjectCreationOperation create => create.Constructor?.ContainingType.Name,
                    _ => null,
                };
                Allocation(argument, $"the params array for '{callee}' is allocated on every call");
            }
        }
        else
        {
            Allocation(array, $"'{Abbreviate(array.Syntax.ToString())}' allocates an array; use stackalloc, an [InlineArray] struct, or ArrayPool<T>.New");
        }

        VisitChildren(array);
    }

    /// <summary>The <c>Deconstruct</c> methods a deconstruction calls, nested ones too; a tuple calls none.</summary>
    private void CallDeconstruct(IOperation operation, DeconstructionInfo info)
    {
        if (info.Method is { } method)
        {
            Call(operation, method, isVirtual: false);
        }

        foreach (var nested in info.Nested)
        {
            CallDeconstruct(operation, nested);
        }
    }

    /// <summary>A lambda converted to <c>Expression&lt;T&gt;</c>: building the tree allocates its nodes.</summary>
    private static bool IsExpressionTree(ITypeSymbol? type)
    {
        for (var current = type as INamedTypeSymbol; current is not null; current = current.BaseType)
        {
            if (current is { Name: "Expression" or "LambdaExpression" } && current.ContainingNamespace?.ToDisplayString() == "System.Linq.Expressions")
            {
                return true;
            }
        }

        return false;
    }

    private void VisitConversion(IConversionOperation conversion)
    {
        if (IsExpressionTree(conversion.Type) && OperationHelpers.Unwrap(conversion.Operand) is IAnonymousFunctionOperation)
        {
            Allocation(conversion, $"'{Abbreviate(conversion.Operand.Syntax.ToString())}' builds an expression tree");
            return; // the lambda's body is data, not code that runs
        }

        if (conversion.Conversion.IsUserDefined)
        {
            Call(conversion, conversion.Conversion.MethodSymbol, isVirtual: false);
        }
        else if (IsBoxing(conversion) && !IsNullOrTypeTest(conversion))
        {
            Allocation(conversion, $"'{Abbreviate(conversion.Operand.Syntax.ToString())}' is boxed to '{conversion.Type!.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}'");
        }

        VisitChildren(conversion);
    }

    private static bool IsBoxing(IConversionOperation conversion)
    {
        if (conversion.Type is not { } target || conversion.Operand.Type is not { } source || conversion.Conversion.IsIdentity
            || target.TypeKind == TypeKind.Error || source.TypeKind == TypeKind.Error)
        {
            return false;
        }

        var sourceIsValue = source.IsValueType
                            || source is ITypeParameterSymbol { HasReferenceTypeConstraint: false } parameter && !parameter.ConstraintTypes.Any(t => t.IsReferenceType);
        if (!sourceIsValue || source.IsRefLikeType)
        {
            return false;
        }

        return target.IsReferenceType || target is ITypeParameterSymbol { HasReferenceTypeConstraint: true };
    }

    /// <summary>A boxing conversion straight into a null check or a type test: the JIT removes the box.</summary>
    private static bool IsNullOrTypeTest(IConversionOperation conversion)
    {
        switch (conversion.Parent)
        {
            case IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals } comparison:
                var other = comparison.LeftOperand == conversion ? comparison.RightOperand : comparison.LeftOperand;
                return other.ConstantValue is { HasValue: true, Value: null };
            case IIsTypeOperation or IIsPatternOperation:
                return true;
            default:
                return false;
        }
    }

    private void VisitBinary(IBinaryOperation binary)
    {
        if (binary.OperatorMethod is { } method)
        {
            Call(binary, method, isVirtual: false);
        }
        else if (binary.OperatorKind == BinaryOperatorKind.Add && !binary.ConstantValue.HasValue)
        {
            if (binary.Type?.SpecialType == SpecialType.System_String)
            {
                Allocation(binary, $"'{Abbreviate(binary.Syntax.ToString())}' builds a new string; format into a Span<char> instead");
            }
            else if (binary.Type?.TypeKind == TypeKind.Delegate)
            {
                Allocation(binary, $"'{Abbreviate(binary.Syntax.ToString())}' builds a new delegate");
            }
        }

        VisitChildren(binary);
    }

    /// <summary>
    /// An interpolated string converted to a handler builds no string itself: the handler's constructor and its
    /// <c>Append*</c> calls are judged as calls, and each hole must format without <c>ToString()</c>.
    /// </summary>
    private void VisitHandlerCreation(IInterpolatedStringHandlerCreationOperation handler)
    {
        if (handler.HandlerCreation is IObjectCreationOperation creation)
        {
            if (creation.Type is { IsReferenceType: true } handlerType)
            {
                Allocation(creation, $"the interpolated string handler '{Display(handlerType)}' is a class, allocated for every string");
            }
            else
            {
                Call(handler, creation.Constructor, isVirtual: false);
            }

            foreach (var argument in creation.Arguments)
            {
                Visit(argument.Value);
            }
        }

        if (handler.Content is not IInterpolatedStringOperation content)
        {
            return;
        }

        foreach (var part in content.Parts)
        {
            if (part is not IInterpolatedStringAppendOperation append)
            {
                Visit(part);
                continue;
            }

            if (append.AppendCall is IInvocationOperation call)
            {
                Call(call, call.TargetMethod, call.IsVirtual);
                if (append.Kind == OperationKind.InterpolatedStringAppendFormatted && call.Arguments.Length > 0)
                {
                    CheckHole(call.Arguments[0].Value);
                }

                foreach (var argument in call.Arguments)
                {
                    Visit(argument.Value);
                }
            }
            else
            {
                Visit(append.AppendCall);
            }
        }
    }

    /// <summary>A hole formats without a string only as <c>string</c>, <c>char</c>, <c>ReadOnlySpan&lt;char&gt;</c>, or an <c>ISpanFormattable</c>.</summary>
    private void CheckHole(IOperation value)
    {
        var hole = value;
        while (hole is IConversionOperation { IsImplicit: true } implicitConversion)
        {
            hole = implicitConversion.Operand;
        }

        var type = hole.Type;
        if (type is null || IsFormattableWithoutString(type))
        {
            return;
        }

        Allocation(hole, $"the interpolation hole '{Abbreviate(hole.Syntax.ToString())}' is a {Display(type)}, which isn't ISpanFormattable, so it is formatted with ToString()");
    }

    private bool IsFormattableWithoutString(ITypeSymbol type)
    {
        if (type.SpecialType is SpecialType.System_String or SpecialType.System_Char)
        {
            return true;
        }

        if (type is INamedTypeSymbol { Name: "ReadOnlySpan", Arity: 1 } span
            && span.ContainingNamespace?.ToDisplayString() == "System"
            && span.TypeArguments[0].SpecialType == SpecialType.System_Char)
        {
            return true;
        }

        _spanFormattable ??= _model.Compilation.GetTypeByMetadataName("System.ISpanFormattable");
        if (_spanFormattable is null)
        {
            return false;
        }

        if (type is ITypeParameterSymbol parameter)
        {
            return parameter.ConstraintTypes.Any(c => Implements(c, _spanFormattable));
        }

        return Implements(type, _spanFormattable);
    }

    private static bool Implements(ITypeSymbol type, INamedTypeSymbol @interface)
        => SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, @interface)
           || type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, @interface));

    private void VisitProperty(IPropertyReferenceOperation property)
    {
        var symbol = property.Property;
        var isVirtual = AllocationModel.IsDispatched(symbol.GetMethod ?? symbol.SetMethod!) && !IsExactReceiver(property.Instance);
        var parent = property.Parent;
        var isWrite = parent is ISimpleAssignmentOperation simple && simple.Target == property
                      || parent is IDeconstructionAssignmentOperation;
        var isReadWrite = parent is ICompoundAssignmentOperation compound && compound.Target == property
                          || parent is ICoalesceAssignmentOperation coalesce && coalesce.Target == property
                          || parent is IIncrementOrDecrementOperation;
        if (!isWrite || isReadWrite)
        {
            Call(property, symbol.GetMethod, isVirtual);
        }

        if (isWrite || isReadWrite)
        {
            Call(property, symbol.SetMethod, isVirtual);
        }

        VisitChildren(property);
    }

    private void VisitForEach(IForEachLoopOperation forEach)
    {
        // 'foreach (var x in ...)' and 'foreach (var (a, b) in ...)' alike.
        if (forEach.Syntax is CommonForEachStatementSyntax syntax && forEach.SemanticModel is { } semanticModel && !forEach.IsAsynchronous)
        {
            if (syntax is ForEachVariableStatementSyntax deconstructing)
            {
                CallDeconstruct(forEach, semanticModel.GetDeconstructionInfo(deconstructing));
            }

            var info = semanticModel.GetForEachStatementInfo(syntax);
            var collectionType = forEach.Collection is IConversionOperation { IsImplicit: true } converted ? converted.Operand.Type : forEach.Collection.Type;
            var lowered = collectionType is IArrayTypeSymbol
                          || collectionType?.SpecialType == SpecialType.System_String
                          || collectionType is INamedTypeSymbol { Name: "Span" or "ReadOnlySpan", Arity: 1 } span && span.ContainingNamespace?.ToDisplayString() == "System";
            if (!lowered && info.GetEnumeratorMethod?.ReturnType is { } enumerator
                && (enumerator.IsReferenceType || enumerator.TypeKind == TypeKind.Interface))
            {
                Allocation(forEach.Collection, $"foreach over '{Abbreviate(forEach.Collection.Syntax.ToString())}' allocates its enumerator ({Display(enumerator)}); use a type with a struct enumerator, a span, or a for loop");
            }

            else if (!lowered && info.GetEnumeratorMethod is { } getEnumerator)
            {
                // A struct enumerator: the loop calls GetEnumerator, MoveNext, Current and Dispose, which are judged like
                // any call (the built-in manifest vouches for the BCL's, a body in this compilation is read).
                Call(forEach.Collection, getEnumerator, isVirtual: false);
                Call(forEach.Collection, info.MoveNextMethod, isVirtual: false);
                Call(forEach.Collection, info.CurrentProperty?.GetMethod, isVirtual: false);
                // The loop disposes the enumerator through IDisposable: the call that runs is the struct's own Dispose.
                if (info.DisposeMethod is { } dispose)
                {
                    Call(forEach.Collection, getEnumerator.ReturnType.FindImplementationForInterfaceMember(dispose) as IMethodSymbol ?? dispose, isVirtual: false);
                }
            }

            if (info.ElementConversion.IsBoxing)
            {
                Allocation(forEach, $"each element is boxed to '{info.ElementType?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}'");
            }
        }

        Visit(forEach.Collection);
        Visit(forEach.Body);
    }

    private void CallDispose(IOperation usingOperation, IOperation? resources)
    {
        if (resources is null)
        {
            return;
        }

        var types = new List<ITypeSymbol>();
        switch (resources)
        {
            case IVariableDeclarationGroupOperation group:
                foreach (var declaration in group.Declarations)
                {
                    foreach (var declarator in declaration.Declarators)
                    {
                        types.Add(declarator.Symbol.Type);
                    }
                }

                break;
            default:
                if (resources.Type is { } type)
                {
                    types.Add(type);
                }

                break;
        }

        foreach (var type in types)
        {
            var dispose = FindDispose(type);
            if (dispose is not null)
            {
                Call(usingOperation, dispose, AllocationModel.IsDispatched(dispose) && !type.IsValueType && type is INamedTypeSymbol { IsSealed: false });
            }
        }
    }

    private IMethodSymbol? FindDispose(ITypeSymbol type)
    {
        foreach (var member in type.GetMembers("Dispose"))
        {
            if (member is IMethodSymbol { Parameters.IsEmpty: true, IsStatic: false } method)
            {
                return method;
            }
        }

        var disposable = _model.Compilation.GetSpecialType(SpecialType.System_IDisposable);
        var interfaceDispose = disposable.GetMembers("Dispose").OfType<IMethodSymbol>().FirstOrDefault();
        return interfaceDispose is null ? null : type.FindImplementationForInterfaceMember(interfaceDispose) as IMethodSymbol ?? interfaceDispose;
    }

    private void VisitCollectionExpression(IOperation operation, CollectionExpressionSyntax syntax)
    {
        var type = operation.SemanticModel?.GetTypeInfo(syntax).ConvertedType;
        if (type is null || type is INamedTypeSymbol { Name: "Span" or "ReadOnlySpan", Arity: 1 } span && span.ContainingNamespace?.ToDisplayString() == "System")
        {
            return; // on the stack, or the program's static data
        }

        Allocation(operation, $"the collection expression '{Abbreviate(syntax.ToString())}' allocates a {Display(type)}");
    }

    /// <summary>
    /// What a lambda or local function captures, in order of first use: locals and parameters of the code around it (as
    /// their symbols), and <c>this</c> (as null). Captures of local functions it calls count too.
    /// </summary>
    private static List<ISymbol?> Captures(IOperation body, IMethodSymbol function)
    {
        var captured = new List<ISymbol?>();
        Collect(body, function, captured, depth: 0);
        return captured;
    }

    private static void Collect(IOperation root, IMethodSymbol function, List<ISymbol?> captured, int depth)
    {
        foreach (var operation in root.DescendantsAndSelf())
        {
            ISymbol? symbol;
            switch (operation)
            {
                case ILocalReferenceOperation local when !IsWithin(local.Local.ContainingSymbol, function):
                    symbol = local.Local;
                    break;
                case IParameterReferenceOperation parameter when !IsWithin(parameter.Parameter.ContainingSymbol, function):
                    symbol = parameter.Parameter;
                    break;
                case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }:
                    symbol = null;
                    break;
                case IInvocationOperation { TargetMethod: { MethodKind: MethodKind.LocalFunction, IsStatic: false } local }
                    when depth < 4 && !IsWithin(local, function) && LocalFunctionBody(local, root) is { } body:
                    Collect(body, local, captured, depth + 1);
                    continue;
                default:
                    continue;
            }

            if (!captured.Any(c => SymbolEqualityComparer.Default.Equals(c, symbol)))
            {
                captured.Add(symbol);
            }
        }
    }

    /// <summary>Capturing only <c>this</c> binds the delegate to the instance: no closure object, but a delegate each time.</summary>
    private static string Cost(List<ISymbol?> captured)
        => captured.Count == 1 && captured[0] is null ? "a delegate bound to 'this' each time" : "a closure and a delegate";

    private static string Names(List<ISymbol?> captured)
    {
        var names = captured.Select(c => $"'{c?.Name ?? "this"}'").ToList();
        return names.Count == 1 ? names[0] : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[names.Count - 1];
    }

    /// <summary>
    /// When the function only reads what it captures, a hint to pass it as state through an overload that takes one;
    /// when it captures only <c>this</c>, to make it static and pass the instance.
    /// </summary>
    private static string StateHint(IOperation body, List<ISymbol?> captured)
    {
        if (captured.Count == 1 && captured[0] is null)
        {
            return "; pass the instance as state to an overload that takes one, and make it static";
        }

        foreach (var operation in body.DescendantsAndSelf())
        {
            var written = operation switch
            {
                ISimpleAssignmentOperation assignment => assignment.Target,
                ICompoundAssignmentOperation compound => compound.Target,
                ICoalesceAssignmentOperation coalesce => coalesce.Target,
                IIncrementOrDecrementOperation increment => increment.Target,
                IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } argument => argument.Value,
                _ => null,
            };

            var target = written switch
            {
                ILocalReferenceOperation local => (ISymbol)local.Local,
                IParameterReferenceOperation parameter => parameter.Parameter,
                _ => null,
            };

            if (target is not null && captured.Any(c => SymbolEqualityComparer.Default.Equals(c, target)))
            {
                return string.Empty; // it writes what it captures: state passed by value wouldn't do
            }
        }

        return "; it only reads what it captures, so pass that as state to an overload that takes one and make it static (string.Create(length, state, static (span, s) => ...))";
    }

    private static IOperation? LocalFunctionBody(IMethodSymbol local, IOperation anywhere)
    {
        if (local.DeclaringSyntaxReferences.Length != 1 || anywhere.SemanticModel is not { } semanticModel)
        {
            return null;
        }

        var syntax = local.DeclaringSyntaxReferences[0].GetSyntax();
        return syntax.SyntaxTree == semanticModel.SyntaxTree && semanticModel.GetOperation(syntax) is ILocalFunctionOperation declared
            ? (IOperation?)declared.Body ?? declared.IgnoredBody
            : null;
    }

    private static bool IsWithin(ISymbol? symbol, IMethodSymbol function)
    {
        for (var current = symbol; current is not null; current = current.ContainingSymbol)
        {
            if (SymbolEqualityComparer.Default.Equals(current, function))
            {
                return true;
            }

            if (current is INamedTypeSymbol)
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>A receiver whose exact type is known: a struct, a sealed class, <c>base</c>, or <c>new T()</c>.</summary>
    private static bool IsExactReceiver(IOperation? instance)
        => instance is null
           || instance.Type is { IsValueType: true }
           || instance.Type is INamedTypeSymbol { IsSealed: true }
           || instance is IInstanceReferenceOperation { Syntax: BaseExpressionSyntax };

    /// <summary>A call to a <c>[Conditional]</c> method none of whose symbols this file defines: the compiler removes it.</summary>
    private static bool IsCompiledOut(IInvocationOperation invocation)
    {
        string[]? symbols = null;
        var conditional = false;
        foreach (var attribute in invocation.TargetMethod.GetAttributes())
        {
            if (attribute.AttributeClass is not { Name: "ConditionalAttribute" } attributeClass
                || attributeClass.ContainingNamespace?.ToDisplayString() != "System.Diagnostics"
                || attribute.ConstructorArguments.Length != 1
                || attribute.ConstructorArguments[0].Value is not string name)
            {
                continue;
            }

            conditional = true;
            symbols ??= invocation.Syntax.SyntaxTree.Options is CSharpParseOptions options ? options.PreprocessorSymbolNames.ToArray() : Array.Empty<string>();
            if (Array.IndexOf(symbols, name) >= 0)
            {
                return false;
            }
        }

        return conditional;
    }

    private static string Display(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);

    private static string Abbreviate(string text) => OperationHelpers.Abbreviate(text, 60);
}
