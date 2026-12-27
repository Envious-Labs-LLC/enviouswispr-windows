using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;
using EnviousWispr.Pipeline;
using EnviousWispr.Services.Input;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A fact that needs the desk's clipboard; skipped where no clipboard can be reached.</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class ClipboardFactAttribute : FactAttribute
{
    public ClipboardFactAttribute()
    {
        if (!WindowsTextDeliverySafetyTests.ClipboardAvailable())
        {
            Skip = "No clipboard can be reached from this session; the production-paste half did not run.";
        }
    }
}

/// <summary>The theory form of <see cref="ClipboardFactAttribute"/>.</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class ClipboardTheoryAttribute : TheoryAttribute
{
    public ClipboardTheoryAttribute()
    {
        if (!WindowsTextDeliverySafetyTests.ClipboardAvailable())
        {
            Skip = "No clipboard can be reached from this session; the production-paste half did not run.";
        }
    }
}

[Collection("SystemClipboard")]
public sealed class WindowsTextDeliverySafetyTests
{
    private static readonly Lazy<bool> CachedClipboardAvailable = new(
        ClipboardGuard.Available,
        LazyThreadSafetyMode.ExecutionAndPublication);

    internal static bool ClipboardAvailable() => CachedClipboardAvailable.Value;

    [Fact]
    public void TheProductionAdapterNamesOnlyWhatAUiAutomationCallRefusedAsAccessibilityUnavailable()
    {
        // THE BOUNDARY IS THE CALL, NOT THE TYPE (plan-2 step 13). UI Automation hands most of its
        // failures to Marshal.ThrowExceptionForHR, so a refused operation arrives as an
        // InvalidOperationException raised by the runtime itself - the same type, from the same
        // place, as a defect of ours. Inside Automation(...) it is the control refusing and is
        // carried out as AutomationRefusalException; a disposal is never a refusal and comes out
        // unchanged; a cast failure inside is a defect and comes out unchanged; an
        // InvalidOperationException outside any call is ours.
        const int InvalidOperationHResult = unchecked((int)0x80131509);
        const int ElementNotAvailableHResult = unchecked((int)0x80040201);

        var fromHResult = Assert.Throws<AutomationRefusalException>(() =>
            WindowsTextTargetAdapter.Automation(() =>
            {
                Marshal.ThrowExceptionForHR(InvalidOperationHResult);
                return 0;
            }));
        Assert.IsType<InvalidOperationException>(fromHResult.InnerException);
        // RAISED BY THE RUNTIME, NOT BY UI AUTOMATION: the throwing assembly cannot be the test.
        Assert.NotEqual("UIAutomationClient", fromHResult.InnerException.Source);

        var fromComHResult = Assert.Throws<AutomationRefusalException>(() =>
            WindowsTextTargetAdapter.Automation(() =>
            {
                Marshal.ThrowExceptionForHR(ElementNotAvailableHResult);
                return 0;
            }));
        Assert.IsAssignableFrom<COMException>(fromComHResult.InnerException);

        var notEnabled = Assert.Throws<AutomationRefusalException>(() =>
            WindowsTextTargetAdapter.Automation<int>(() => throw new ElementNotEnabledException()));
        Assert.IsType<ElementNotEnabledException>(notEnabled.InnerException);
        Assert.IsType<ElementNotAvailableException>(Assert.Throws<AutomationRefusalException>(() =>
            WindowsTextTargetAdapter.Automation<int>(() => throw new ElementNotAvailableException())).InnerException);
        Assert.IsType<UnauthorizedAccessException>(Assert.Throws<AutomationRefusalException>(() =>
            WindowsTextTargetAdapter.Automation<int>(() => throw new UnauthorizedAccessException())).InnerException);
        Assert.IsType<Win32Exception>(Assert.Throws<AutomationRefusalException>(() =>
            WindowsTextTargetAdapter.Automation<int>(() => throw new Win32Exception(5))).InnerException);

        Assert.Throws<ObjectDisposedException>(() =>
            WindowsTextTargetAdapter.Automation<int>(() => throw new ObjectDisposedException("gate")));
        Assert.Throws<InvalidCastException>(() =>
            WindowsTextTargetAdapter.Automation<int>(() => throw new InvalidCastException()));
        Assert.Throws<OperationCanceledException>(() =>
            WindowsTextTargetAdapter.Automation<int>(() => throw new OperationCanceledException()));

        Assert.True(WindowsTextTargetAdapter.IsExpectedAutomationFailure(fromHResult));
        Assert.False(WindowsTextTargetAdapter.IsExpectedAutomationFailure(new InvalidOperationException("a defect of ours")));
        Assert.False(WindowsTextTargetAdapter.IsExpectedAutomationFailure(new ObjectDisposedException("gate")));
        Assert.False(WindowsTextTargetAdapter.IsExpectedAutomationFailure(fromHResult.InnerException));
        Assert.Equal(1, WindowsTextTargetAdapter.Automation(() => 1));
    }

    [Fact]
    public void EveryUiAutomationCallInTheAdapterIsMadeThroughTheBoundary()
    {
        // NOTHING ELSE TOUCHES UI AUTOMATION: a call made outside Automation(...) would answer a
        // refusal as a fault. Judged by what the compiler resolves, not by what the text looks like:
        // every member access or invocation in the adapter whose member belongs to a UI Automation
        // type - a property read, a pattern lookup, a write, a range operation, however it is split
        // across locals - must sit inside an Automation(...) call, or inside one of the two helpers
        // (ReadCaret, RuntimeId) whose only callers sit inside one. A UI Automation constant (a
        // pattern id, a control type, an enum member) is data, not a call, and is not counted.
        var input = Path.Combine(RepositoryRoot(), "src", "Production", "EnviousWispr.Services", "Input");
        // THE PROJECT'S IMPLICIT USINGS, SUPPLIED, so every local's type resolves and every access
        // has a symbol: a scan that could not type `valuePattern` would skip its calls and pass.
        var implicitUsings = CSharpSyntaxTree.ParseText(
            "global using System; global using System.Collections.Generic; global using System.IO; global using System.Linq; " +
            "global using System.Net.Http; global using System.Threading; global using System.Threading.Tasks;",
            path: "implicit-usings.cs");
        var trees = Directory
            .EnumerateFiles(input, "*.cs", SearchOption.TopDirectoryOnly)
            .Select(file => CSharpSyntaxTree.ParseText(File.ReadAllText(file), path: file))
            .Append(implicitUsings)
            .ToArray();
        var references = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty)
            .Split(Path.PathSeparator)
            .Where(path => path.Length > 0 && File.Exists(path))
            .Append(typeof(AutomationElement).Assembly.Location)
            .Append(typeof(ElementNotAvailableException).Assembly.Location)
            .Append(typeof(System.Windows.Forms.Clipboard).Assembly.Location)
            .Append(typeof(System.Drawing.Bitmap).Assembly.Location)
            .Append(typeof(TextDeliveryRefusalReason).Assembly.Location)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToArray();
        var compilation = CSharpCompilation.Create(
            "adapter-scan",
            trees,
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
        var automationElement = compilation.GetTypeByMetadataName(typeof(AutomationElement).FullName!);
        Assert.True(automationElement is { TypeKind: not TypeKind.Error }, "UI Automation did not resolve, so this gate would have scanned for nothing.");
        var adapterErrors = compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error && diagnostic.Location.SourceTree?.FilePath.EndsWith("WindowsTextTargetAdapter.cs", StringComparison.Ordinal) == true)
            .Select(diagnostic => diagnostic.ToString())
            .ToArray();
        Assert.True(adapterErrors.Length == 0, "the adapter did not compile in the scan, so its calls would not resolve: " + string.Join("; ", adapterErrors.Take(5)));

        var adapterTree = Assert.Single(trees, tree => tree.FilePath.EndsWith("WindowsTextTargetAdapter.cs", StringComparison.Ordinal));
        var model = compilation.GetSemanticModel(adapterTree);
        var root = adapterTree.GetRoot();
        var adapter = Assert.Single(root.DescendantNodes().OfType<ClassDeclarationSyntax>(), type => type.Identifier.Text == "WindowsTextTargetAdapter");
        var helpers = new[] { "ReadCaret", "RuntimeId" };
        Assert.Single(adapter.Members.OfType<MethodDeclarationSyntax>(), method => method.Identifier.Text == "Automation");
        var dynamicToken = adapter.DescendantTokens().FirstOrDefault(token => token.IsKind(SyntaxKind.IdentifierToken) && token.Text == "dynamic");
        Assert.True(dynamicToken == default, $"A dynamically dispatched call in the adapter at line {dynamicToken.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {dynamicToken.Parent?.Parent}");
        // EVERY EXPRESSION THE COMPILER RESOLVES TO A MEMBER, WHATEVER ITS SPELLING: `x.Member`,
        // the conditional `x?.Member`, a bare identifier under a `using static`, a qualified or
        // unqualified helper call, a helper taken as a delegate. The outermost expression for each
        // reference is judged (an invocation, not also the name inside it).
        var accesses = 0;
        var helperReferences = helpers.ToDictionary(helper => helper, _ => new List<ExpressionSyntax>(), StringComparer.Ordinal);
        foreach (var expression in adapter.DescendantNodes().OfType<ExpressionSyntax>())
        {
            // NOTHING IN THE ADAPTER IS RESOLVED AT RUNTIME. A `dynamic` receiver defers the member
            // lookup to the runtime binder and a reflection call names the member as a string; the
            // compiler resolves neither, so the scan would have no symbol to judge and would skip
            // the call. Both are refused outright, before the null-symbol skip.
            var typeInfo = model.GetTypeInfo(expression);
            Assert.True(
                typeInfo.Type is not IDynamicTypeSymbol && typeInfo.ConvertedType is not IDynamicTypeSymbol,
                $"A dynamically dispatched call in the adapter at line {Line(expression)}: {expression.Parent}");
            var symbol = Resolve(model, expression);
            Assert.True(
                symbol is null || !(symbol.ContainingNamespace?.ToDisplayString() ?? string.Empty).StartsWith("System.Reflection", StringComparison.Ordinal),
                $"A reflective call in the adapter at line {Line(expression)}: {expression.Parent}");

            // A HANDLE DOES NOT LEAVE THE BOUNDARY. What a member's namespace says is not what a call
            // does: `((object)element).GetHashCode()` resolves to Object.GetHashCode and dispatches to
            // UI Automation; `Expression.Constant(element)` hands the element to code that will call
            // it by name. So outside the boundary a live UI Automation object may only be the result
            // of an Automation call, tested against null, or passed to one of the adapter's own
            // methods - whose bodies this same scan reads. A cast, an alias, a member access, an
            // argument to anything else: refused.
            // NO HANDLE RIDES IN A TUPLE: a tuple converts component by component, so one element
            // can be erased while the tuple as a whole still carries a handle and passes every
            // aggregate check. A tuple type that carries a handle, as a value's type or as what it
            // converts to, is refused; the adapter's own records carry what needs carrying.
            Assert.True(
                !CarriesHandleInTuple(typeInfo.Type) && !CarriesHandleInTuple(typeInfo.ConvertedType),
                $"A UI Automation handle in a tuple at line {Line(expression)} ({expression.Kind()} {expression}): {expression.Parent}");

            // A HANDLE IS NEVER ERASED, INSIDE THE BOUNDARY OR OUT: a handle converted to object, to
            // an interface or to a type parameter - by a cast, an `as`, or the context it stands in -
            // leaves as something the scan cannot see and reaches UI Automation through virtual
            // dispatch later. A type name is not a value: `var`, a parameter's type and a cast's
            // target only name one.
            if (symbol is not ITypeSymbol)
            {
                Assert.True(
                    !IsHandleType(typeInfo.Type) || IsHandleType(typeInfo.ConvertedType),
                    $"A UI Automation handle erased at line {Line(expression)} ({expression.Kind()} {expression}): {expression.Parent}");
                var erasedByCast = expression switch
                {
                    CastExpressionSyntax cast => IsHandleType(model.GetTypeInfo(cast.Expression).Type) && !IsHandleType(model.GetTypeInfo(cast).Type),
                    BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AsExpression } conversion => IsHandleType(model.GetTypeInfo(conversion.Left).Type) && !IsHandleType(model.GetTypeInfo(conversion).Type),
                    _ => false,
                };
                Assert.False(erasedByCast, $"A UI Automation handle erased at line {Line(expression)} ({expression.Kind()} {expression}): {expression.Parent}");
            }

            if (IsHandleType(typeInfo.Type) && symbol is not ITypeSymbol && !ExecutesInsideTheBoundary(expression, model, helpers))
            {
                Assert.True(
                    HandleUseIsAllowedOutside(expression, model),
                    $"A UI Automation handle used outside the boundary at line {Line(expression)} ({expression.Kind()} {expression}): {expression.Parent}");
            }

            if (symbol is null || (expression.Parent is ExpressionSyntax parent && SymbolEqualityComparer.Default.Equals(Resolve(model, parent), symbol)))
            {
                continue;
            }

            // A CALL ON A HANDLE IS A UI AUTOMATION CALL WHATEVER DECLARED THE MEMBER: Array.CopyTo on
            // an AutomationElement[], Object.GetHashCode on an element, Array.Clone, GetEnumerator -
            // the receiver is the handle, and the member reaches it. Held to every rule below.
            if (IsUiAutomationCall(symbol) || IsCallOnHandle(expression, model))
            {
                accesses++;
                // A METHOD IS CALLED, NEVER CAPTURED: a method group taken inside the boundary is
                // invoked later, outside it, where a refusal would be a fault.
                Assert.True(symbol is not IMethodSymbol || IsInvoked(expression), $"A UI Automation method captured instead of called at line {Line(expression)}: {expression.Parent}");
                Assert.True(ExecutesInsideTheBoundary(expression, model, helpers), $"A UI Automation call outside the boundary at line {Line(expression)}: {expression.Parent}");

                // AN UNTYPED RESULT IS NOT TAKEN: a UI Automation member that answers `object`
                // (a generic property read) hands back what may be an element under a type the
                // scan cannot see; the adapter reads typed members only. An `out object` - the
                // pattern lookup - is admitted only as `out var x` narrowed at once by `is T t`,
                // and never used otherwise.
                var answers = symbol switch
                {
                    IPropertySymbol property => property.Type,
                    IMethodSymbol called => called.ReturnType,
                    _ => null,
                };
                Assert.True(
                    answers is null || !IsUntyped(answers),
                    $"An untyped UI Automation result at line {Line(expression)}: {expression.Parent}");

                // NO UNTYPED BUFFER IS HANDED IN EITHER: a call that fills an Array, an object or a
                // non-generic collection the caller allocated (CopyTo) moves handles into it inside
                // the library, with no conversion for the erasure check to see.
                if (symbol is IMethodSymbol filling && expression is InvocationExpressionSyntax fillingCall)
                {
                    // An `out` argument is the answer, not a buffer: it is held to the narrowing rule below.
                    foreach (var argument in fillingCall.ArgumentList.Arguments.Where(argument => !argument.RefKindKeyword.IsKind(SyntaxKind.OutKeyword)))
                    {
                        var handed = model.GetTypeInfo(argument.Expression).ConvertedType;
                        Assert.True(
                            !IsUntyped(handed) && handed?.SpecialType != SpecialType.System_Array && handed is not IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Object },
                            $"An untyped buffer handed to UI Automation at line {Line(expression)} ({filling.Name}): {expression.Parent}");
                    }
                }

                // THE ADAPTER DOES NOT ENUMERATE UI AUTOMATION: it works on the focused element and
                // its patterns. A collection of elements is refused outright, wherever it appears -
                // every way of emptying one (a loop, a spread, a copy, an enumerator) is a call the
                // boundary cannot follow.
                Assert.True(
                    !IsHandleCollection(answers),
                    $"A UI Automation collection taken at line {Line(expression)}: {expression.Parent}");
                if (symbol is IMethodSymbol withOut && expression is InvocationExpressionSyntax outCall)
                {
                    foreach (var parameter in withOut.Parameters.Where(parameter => parameter.RefKind == RefKind.Out && parameter.Type.SpecialType == SpecialType.System_Object))
                    {
                        var argument = outCall.ArgumentList.Arguments.ElementAtOrDefault(parameter.Ordinal);
                        var designation = (argument?.Expression as DeclarationExpressionSyntax)?.Designation as SingleVariableDesignationSyntax;
                        Assert.True(designation is not null, $"An untyped UI Automation result taken other than as `out var` at line {Line(expression)}: {expression.Parent}");
                        var local = model.GetDeclaredSymbol(designation!);
                        var narrowings = adapter.DescendantNodes().OfType<IdentifierNameSyntax>()
                            .Where(name => name.Identifier.Text == designation!.Identifier.Text && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(name).Symbol, local))
                            .ToArray();
                        Assert.True(narrowings.Length > 0, $"An untyped UI Automation result never narrowed at line {Line(expression)}: {expression.Parent}");
                        foreach (var reference in narrowings)
                        {
                            Assert.True(
                                reference.Parent is IsPatternExpressionSyntax { Pattern: DeclarationPatternSyntax } && ExecutesInsideTheBoundary(reference, model, helpers),
                                $"An untyped UI Automation result used before it is narrowed at line {Line(reference)}: {reference.Parent}");
                        }
                    }
                }
            }
            else if (symbol is IMethodSymbol { ContainingType.Name: "WindowsTextTargetAdapter" } method && helperReferences.TryGetValue(method.Name, out var uses))
            {
                Assert.True(IsInvoked(expression), $"{method.Name} captured instead of called at line {Line(expression)}: {expression.Parent}");
                uses.Add(expression);
            }
        }

        Assert.True(accesses >= 20, $"the scan resolved only {accesses} UI Automation calls; the adapter makes more than that, so the resolution is broken");

        // A PATTERN IS A CONVERSION WITHOUT A CAST: `element is object snapshot` binds the handle to
        // an object-typed local with no expression for the erasure check to see. A pattern whose
        // input carries a handle may narrow it only to a type that still carries one; a null test
        // narrows to nothing and is fine.
        foreach (var pattern in adapter.DescendantNodes().OfType<PatternSyntax>())
        {
            var info = model.GetTypeInfo(pattern);
            if (!IsHandleType(info.Type) || pattern is ConstantPatternSyntax or UnaryPatternSyntax or DiscardPatternSyntax)
            {
                continue;
            }

            var narrowed = pattern switch
            {
                DeclarationPatternSyntax declared => model.GetTypeInfo(declared.Type).Type,
                RecursivePatternSyntax { Type: { } named } => model.GetTypeInfo(named).Type,
                _ => info.ConvertedType ?? info.Type,
            };
            Assert.True(IsHandleType(narrowed), $"A UI Automation handle erased at line {Line(pattern)} (pattern {pattern}): {pattern.Parent}");
        }

        // A DECONSTRUCTION IS A CONVERSION PER COMPONENT: `(object key, var facts) = captured` erases
        // one element of a handle-bearing tuple while the destination as a whole still carries one.
        // A handle-bearing value is not deconstructed at all; the string-only tuple the adapter
        // takes apart carries none.
        foreach (var assignment in adapter.DescendantNodes().OfType<AssignmentExpressionSyntax>())
        {
            var deconstructs = assignment.Left is TupleExpressionSyntax || assignment.Left is DeclarationExpressionSyntax { Designation: ParenthesizedVariableDesignationSyntax };
            Assert.True(
                !deconstructs || !IsHandleType(model.GetTypeInfo(assignment.Right).Type),
                $"A UI Automation handle deconstructed at line {Line(assignment)}: {assignment}");
        }

        foreach (var loop in adapter.DescendantNodes().OfType<ForEachVariableStatementSyntax>())
        {
            Assert.True(
                !IsHandleType(model.GetForEachStatementInfo(loop).ElementType),
                $"A UI Automation handle deconstructed at line {Line(loop)}: foreach ({loop.Variable} in {loop.Expression})");
        }

        // A SPREAD IS A LOOP WITHOUT A KEYWORD: `[.. collection]` enumerates a handle-bearing
        // collection into whatever element type the target names, `object[]` included. It is refused
        // wherever it stands; the adapter materialises nothing from UI Automation.
        foreach (var spread in adapter.DescendantNodes().OfType<SpreadElementSyntax>())
        {
            Assert.True(!IsHandleType(model.GetTypeInfo(spread.Expression).Type), $"A UI Automation collection spread at line {Line(spread)}: {spread}");
        }

        // A LOOP IS A CALL TOO: `foreach` over a handle-bearing collection asks it for an enumerator
        // and each element - calls the expression scan does not see - so it happens inside the
        // boundary or not at all, and an element it yields as `object` is an untyped result.
        foreach (var loop in adapter.DescendantNodes().OfType<ForEachStatementSyntax>())
        {
            if (!IsHandleType(model.GetTypeInfo(loop.Expression).Type))
            {
                continue;
            }

            Assert.True(ExecutesInsideTheBoundary(loop.Expression, model, helpers), $"A UI Automation collection enumerated outside the boundary at line {Line(loop)}: {loop.Expression}");
            Assert.True(!IsUntyped(model.GetForEachStatementInfo(loop).ElementType), $"An untyped UI Automation result at line {Line(loop)}: foreach over {loop.Expression}");
            // THE LOOP VARIABLE KEEPS THE ELEMENT'S TYPE: `foreach (object child in handles)` erases
            // each element as it is bound, with no expression for the erasure check to see.
            var variable = model.GetDeclaredSymbol(loop) as ILocalSymbol;
            Assert.True(
                variable is not null && IsHandleType(variable.Type),
                $"A UI Automation handle erased at line {Line(loop)}: foreach ({loop.Type} {loop.Identifier.Text} in {loop.Expression})");
        }

        // THE HELPERS ARE REFERRED TO FROM INSIDE THE BOUNDARY, ONCE EACH, AND FROM NOWHERE ELSE -
        // by symbol, so a qualified call or a delegate reference counts the same as the plain call.
        foreach (var (helper, helperUses) in helperReferences)
        {
            var reference = Assert.Single(helperUses);
            Assert.True(ExecutesInsideTheBoundary(reference, model, []), $"{helper} is called outside the boundary at line {Line(reference)}");
        }
    }

    private static ISymbol? Resolve(SemanticModel model, ExpressionSyntax expression)
    {
        var info = model.GetSymbolInfo(expression);
        return info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
    }

    private static int Line(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

    /// <summary>
    /// Whether a type is, or carries, a live UI Automation object: an element, a pattern, a text range
    /// - or a tuple, an array, a generic instantiation or one of the adapter's own records with one
    /// inside. A compound value carries the handle out as surely as the handle itself: a tuple's
    /// GetHashCode hashes its element through AutomationElement.GetHashCode. Identifiers, constants
    /// and exceptions of the same namespaces are not handles.
    /// </summary>
    private static bool IsHandleType(ITypeSymbol? type) => CarriesHandle(type, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default));

    private static bool CarriesHandle(ITypeSymbol? type, HashSet<ITypeSymbol> visited)
    {
        if (type is null || !visited.Add(type))
        {
            return false;
        }

        switch (type)
        {
            case IArrayTypeSymbol array:
                return CarriesHandle(array.ElementType, visited);
            case INamedTypeSymbol { IsTupleType: true } tuple:
                return tuple.TupleElements.Any(element => CarriesHandle(element.Type, visited));
            case INamedTypeSymbol named:
                if (IsBareHandleType(named))
                {
                    return true;
                }

                if (named.TypeArguments.Any(argument => CarriesHandle(argument, visited)))
                {
                    return true;
                }

                // THE ADAPTER'S OWN RECORDS AND CLASSES ARE OPENED, BASES INCLUDED: a source-declared
                // type with a handle-typed field or property carries it, and so does one that
                // inherits such a member - a record's generated hash takes in its base's state. A
                // library type's fields are its own.
                if (named.Locations.Any(location => location.IsInSource) &&
                    named.GetMembers().Any(member => member switch
                    {
                        IFieldSymbol { IsStatic: false } field => CarriesHandle(field.Type, visited),
                        IPropertySymbol { IsStatic: false } property => CarriesHandle(property.Type, visited),
                        _ => false,
                    }))
                {
                    return true;
                }

                return CarriesHandle(named.BaseType, visited);
            default:
                return false;
        }
    }

    private static bool IsBareHandleType(INamedTypeSymbol named)
    {
        if (named is not { TypeKind: TypeKind.Class or TypeKind.Struct } ||
            !(named.ContainingNamespace?.ToDisplayString() ?? string.Empty).StartsWith("System.Windows.Automation", StringComparison.Ordinal))
        {
            return false;
        }

        for (var ancestor = named; ancestor is not null; ancestor = ancestor.BaseType)
        {
            if (ancestor.Name is "Exception" or "AutomationIdentifier")
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The only shapes a live UI Automation object may take outside the boundary: the boundary's own
    /// result, a null test, an argument to the adapter's own method - and in every one of them the
    /// object keeps its own type. A conversion to object or to a type parameter erases what the scan
    /// needs to see: `object cached = Automation(() => element)` and `ElementHash(element)` over an
    /// `object` parameter both reach AutomationElement.GetHashCode, which reads the runtime id.
    /// </summary>
    private static bool HandleUseIsAllowedOutside(ExpressionSyntax expression, SemanticModel model)
    {
        if (!IsHandleType(model.GetTypeInfo(expression).ConvertedType))
        {
            return false;
        }

        switch (expression)
        {
            case InvocationExpressionSyntax invocation:
                return invocation.Expression is IdentifierNameSyntax { Identifier.Text: "Automation" } && ResolvesToTheAdapter(model.GetSymbolInfo(invocation));
            case IdentifierNameSyntax identifier:
                return identifier.Parent switch
                {
                    IsPatternExpressionSyntax { Pattern: ConstantPatternSyntax { Expression: LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression } } } => true,
                    IsPatternExpressionSyntax { Pattern: UnaryPatternSyntax { Pattern: ConstantPatternSyntax { Expression: LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression } } } } => true,
                    BinaryExpressionSyntax { RawKind: (int)SyntaxKind.EqualsExpression or (int)SyntaxKind.NotEqualsExpression } comparison
                        when comparison.Left is LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression } || comparison.Right is LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression } => true,
                    ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax call } argument =>
                        model.GetSymbolInfo(call).Symbol is IMethodSymbol { ContainingType.Name: "WindowsTextTargetAdapter", IsGenericMethod: false } method &&
                        IsHandleType(ParameterFor(method, argument)?.Type),
                    _ => false,
                };
            default:
                return false;
        }
    }

    /// <summary>Whether a type is a tuple that carries a handle, directly or in a nested tuple, array or type argument.</summary>
    private static bool CarriesHandleInTuple(ITypeSymbol? type) => type switch
    {
        INamedTypeSymbol { IsTupleType: true } tuple => IsHandleType(tuple),
        INamedTypeSymbol named => named.TypeArguments.Any(CarriesHandleInTuple),
        IArrayTypeSymbol array => CarriesHandleInTuple(array.ElementType),
        _ => false,
    };

    /// <summary>Whether a member access or binding is made on a receiver that is, or carries, a handle.</summary>
    private static bool IsCallOnHandle(ExpressionSyntax expression, SemanticModel model)
    {
        var receiver = expression switch
        {
            InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } => access.Expression,
            MemberAccessExpressionSyntax access => access.Expression,
            InvocationExpressionSyntax { Expression: MemberBindingExpressionSyntax binding } => binding.Ancestors().OfType<ConditionalAccessExpressionSyntax>().FirstOrDefault()?.Expression,
            MemberBindingExpressionSyntax binding => binding.Ancestors().OfType<ConditionalAccessExpressionSyntax>().FirstOrDefault()?.Expression,
            _ => null,
        };
        return receiver is not null && model.GetSymbolInfo(receiver).Symbol is not ITypeSymbol && IsHandleType(model.GetTypeInfo(receiver).Type);
    }

    /// <summary>A UI Automation type that is itself a collection of handles - AutomationElementCollection and its kind.</summary>
    private static bool IsHandleCollection(ITypeSymbol? type) =>
        type is INamedTypeSymbol named && IsBareHandleType(named) &&
        named.AllInterfaces.Any(contract => contract.ToDisplayString() is "System.Collections.IEnumerable" or "System.Collections.ICollection");

    /// <summary>A type that says nothing about what it holds: object, or a non-generic collection interface whose elements come out as object.</summary>
    private static bool IsUntyped(ITypeSymbol? type) =>
        type is not null &&
        (type.SpecialType == SpecialType.System_Object ||
         (type is INamedTypeSymbol { TypeKind: TypeKind.Interface, IsGenericType: false } && type.ContainingNamespace?.ToDisplayString() == "System.Collections"));

    /// <summary>The parameter an argument binds to, by name or by position.</summary>
    private static IParameterSymbol? ParameterFor(IMethodSymbol method, ArgumentSyntax argument)
    {
        if (argument.NameColon is { } name)
        {
            return method.Parameters.FirstOrDefault(parameter => parameter.Name == name.Name.Identifier.Text);
        }

        var index = ((ArgumentListSyntax)argument.Parent!).Arguments.IndexOf(argument);
        return index >= 0 && index < method.Parameters.Length ? method.Parameters[index] : null;
    }

    /// <summary>Whether a resolved member is a live UI Automation call: a property or method of a type in the UI Automation namespaces, not a constant.</summary>
    private static bool IsUiAutomationCall(ISymbol symbol)
    {
        var space = symbol.ContainingType?.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        if (!space.StartsWith("System.Windows.Automation", StringComparison.Ordinal))
        {
            return false;
        }

        return symbol switch
        {
            IPropertySymbol => true,
            IMethodSymbol => true,
            _ => false,
        };
    }

    /// <summary>Whether a member expression is the target of an invocation - called, not merely named.</summary>
    private static bool IsInvoked(ExpressionSyntax expression) =>
        expression is InvocationExpressionSyntax ||
        (expression.Parent is InvocationExpressionSyntax invocation && invocation.Expression == expression);

    /// <summary>
    /// Whether the node executes inside the boundary: its nearest enclosing function is either a
    /// synchronous lambda that is the argument of an invocation of the adapter's own Automation
    /// method, or the body of an exempt helper itself. Nothing is inherited across a nested lambda
    /// or a local function - they may run later, outside the boundary's handler - nor across a query
    /// expression, whose clauses run when it is enumerated, and an async lambda resumes outside it. An access in the argument expression itself -
    /// `Automation(valuePattern.Current.Value.ToString)` - runs before the call and is outside.
    /// </summary>
    private static bool ExecutesInsideTheBoundary(SyntaxNode node, SemanticModel model, string[] exemptHelpers)
    {
        // A QUERY EXPRESSION IS A DEFERRED CALLBACK WITHOUT A LAMBDA TO SEE: its clauses run when
        // the query is enumerated, after the boundary has returned, so it stops the search like a
        // nested lambda does.
        var enclosing = node.Ancestors().FirstOrDefault(ancestor =>
            ancestor is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or MethodDeclarationSyntax or QueryExpressionSyntax);
        return enclosing switch
        {
            MethodDeclarationSyntax method => exemptHelpers.Contains(method.Identifier.Text, StringComparer.Ordinal),
            AnonymousFunctionExpressionSyntax lambda => lambda.AsyncKeyword.IsKind(SyntaxKind.None) && IsTheBoundaryLambda(lambda, model),
            _ => false,
        };
    }

    private static bool IsTheBoundaryLambda(AnonymousFunctionExpressionSyntax lambda, SemanticModel model) =>
        lambda.Parent is ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax invocation } } &&
        invocation.Expression is IdentifierNameSyntax { Identifier.Text: "Automation" } &&
        ResolvesToTheAdapter(model.GetSymbolInfo(invocation));

    private static bool ResolvesToTheAdapter(SymbolInfo info)
    {
        // A lambda argument the scan cannot fully type leaves the call unresolved with candidates;
        // the candidates are still the adapter's Automation<T>, and nothing else is named that.
        var candidates = info.Symbol is { } symbol ? [symbol] : info.CandidateSymbols;
        return candidates.Length == 0 || candidates.All(candidate => candidate is IMethodSymbol { Name: "Automation", ContainingType.Name: "WindowsTextTargetAdapter" });
    }

    [Theory]
    [InlineData(TargetContextStatus.AccessibilityUnavailable, TextDeliveryRefusalReason.AccessibilityUnavailable, TextDeliveryRefusalReason.AccessibilityUnavailable)]
    [InlineData(TargetContextStatus.AccessibilityUnavailable, TextDeliveryRefusalReason.UnsupportedTarget, TextDeliveryRefusalReason.UnsupportedTarget)]
    [InlineData(TargetContextStatus.AccessibilityUnavailable, TextDeliveryRefusalReason.None, TextDeliveryRefusalReason.AccessibilityUnavailable)]
    [InlineData(TargetContextStatus.Elevated, TextDeliveryRefusalReason.ElevatedTarget, TextDeliveryRefusalReason.ElevatedTarget)]
    [InlineData(TargetContextStatus.Protected, TextDeliveryRefusalReason.ProtectedField, TextDeliveryRefusalReason.ProtectedField)]
    [InlineData(TargetContextStatus.TargetUnavailable, TextDeliveryRefusalReason.TargetUnavailable, TextDeliveryRefusalReason.TargetChanged)]
    [InlineData(TargetContextStatus.TargetChanged, TextDeliveryRefusalReason.TargetChanged, TextDeliveryRefusalReason.TargetChanged)]
    [InlineData(TargetContextStatus.Available, TextDeliveryRefusalReason.None, TextDeliveryRefusalReason.TargetChanged)]
    public void TheCommitsSecondReadKeepsItsOwnName(TargetContextStatus status, TextDeliveryRefusalReason carried, TextDeliveryRefusalReason expected)
    {
        // THE COMMIT READS THE TARGET AGAIN JUST BEFORE THE WRITE. Accessibility that did not answer
        // the second time used to be filed as "target changed"; it says what it is now, with the
        // reason the capture gave. An available target whose caret moved is a changed target.
        var current = new TargetContextResult(status, RefusalReason: carried);

        Assert.Equal(expected, WindowsTextTargetAdapter.RevalidationRefusal(current));
    }

    [Theory]
    [InlineData(TargetContextStatus.AccessibilityUnavailable, TextDeliveryRefusalReason.UnsupportedTarget, TextDeliveryRefusalReason.UnsupportedTarget)]
    [InlineData(TargetContextStatus.AccessibilityUnavailable, TextDeliveryRefusalReason.AccessibilityUnavailable, TextDeliveryRefusalReason.AccessibilityUnavailable)]
    [InlineData(TargetContextStatus.AccessibilityUnavailable, TextDeliveryRefusalReason.None, TextDeliveryRefusalReason.AccessibilityUnavailable)]
    [InlineData(TargetContextStatus.Protected, TextDeliveryRefusalReason.ProtectedField, TextDeliveryRefusalReason.ProtectedField)]
    [InlineData(TargetContextStatus.Elevated, TextDeliveryRefusalReason.None, TextDeliveryRefusalReason.ElevatedTarget)]
    [InlineData(TargetContextStatus.TargetChanged, TextDeliveryRefusalReason.TargetChanged, TextDeliveryRefusalReason.TargetChanged)]
    public void ThePastesLastLookKeepsTheCapturesOwnRefusal(TargetContextStatus status, TextDeliveryRefusalReason carried, TextDeliveryRefusalReason expected)
    {
        // THE PREFLIGHT'S CAPTURE NAMES ITS OWN REFUSAL: a selection that became unsupported
        // between the commit's read and the keystroke is UnsupportedTarget, not "accessibility
        // unavailable"; the status is the answer only when the capture gave no reason.
        var expectedContext = Context(new TargetWindowId(42, 7, "1.2.3"), "before", string.Empty, "after");

        Assert.Equal(expected, WindowsTextTargetAdapter.PreflightRefusal(new TargetContextResult(status, RefusalReason: carried), expectedContext));
        Assert.Equal(
            TextDeliveryRefusalReason.None,
            WindowsTextTargetAdapter.PreflightRefusal(new TargetContextResult(TargetContextStatus.Available, expectedContext), expectedContext));
        Assert.Equal(
            TextDeliveryRefusalReason.TargetChanged,
            WindowsTextTargetAdapter.PreflightRefusal(new TargetContextResult(TargetContextStatus.Available, expectedContext with { Left = "moved" }), expectedContext));
    }

    [ClipboardFact]
    public async Task ASelectionThatBecameUnsupportedAtTheLastLookReachesTheDeliveryUnderItsOwnName()
    {
        // THROUGH THE PRODUCTION PASTE AND THE DELIVERY: the preflight's capture answers
        // AccessibilityUnavailable / UnsupportedTarget, and what comes back is UnsupportedTarget with
        // the fallback words on the clipboard - the code, the sentence and the words agree.
        using var guard = ClipboardGuard.Capture();
        var expectedContext = Context(new TargetWindowId(42, 7, "1.2.3"), "before", string.Empty, "after");
        var delivery = new ContextAwareTextDelivery(new ProductionPastingAdapter(() => WindowsTextTargetAdapter.PreflightRefusal(
            new TargetContextResult(TargetContextStatus.AccessibilityUnavailable, RefusalReason: TextDeliveryRefusalReason.UnsupportedTarget),
            expectedContext)));

        var result = await delivery.DeliverAsync(new TextDeliveryRequest(
            new ProcessedText(new DictationSessionId(Guid.NewGuid()), "kept"),
            new TargetWindowId(42, 7, "1.2.3"),
            "en",
            TextDeliveryOptions.Default,
            SnippetExpanded: false));

        Assert.Equal(TextDeliveryRefusalReason.UnsupportedTarget, result.RefusalReason);
        Assert.True(result.ClipboardFallback);
        Assert.Equal(TextDeliveryRoute.ClipboardOnly, result.Route);
        Assert.Null(result.Fault);
        Assert.Equal("Automatic paste is unsafe here, so the text was copied only. Press Ctrl+V", EnviousWispr.Core.Presentation.DeliveryStatusReport.For(result).Text);
        Assert.Equal("kept ", ClipboardGuard.GetText());
    }

    [Fact]
    public void ThePastesPreflightTranslatesOnlyWhatAccessibilityRefused()
    {
        // THE PREFLIGHT RUNS ON THE CLIPBOARD THREAD, inside the paste, where nothing knows UI
        // Automation. What accessibility refused is translated here, in the adapter; a defect in the
        // preflight comes out to be named - not answered "clipboard unavailable".
        Assert.Equal(TextDeliveryRefusalReason.None, WindowsTextTargetAdapter.GuardedPreflight(() => TextDeliveryRefusalReason.None));
        Assert.Equal(TextDeliveryRefusalReason.TargetChanged, WindowsTextTargetAdapter.GuardedPreflight(() => TextDeliveryRefusalReason.TargetChanged));
        Assert.Equal(
            TextDeliveryRefusalReason.AccessibilityUnavailable,
            WindowsTextTargetAdapter.GuardedPreflight(() => throw new AutomationRefusalException("refused", new InvalidOperationException())));
        Assert.Throws<InvalidCastException>(() => WindowsTextTargetAdapter.GuardedPreflight(() => throw new InvalidCastException()));
        Assert.Throws<ObjectDisposedException>(() => WindowsTextTargetAdapter.GuardedPreflight(() => throw new ObjectDisposedException("gate")));
    }

    [ClipboardFact]
    public async Task APreflightDefectDuringTheProductionPasteComesOutNamedWithTheClipboardRestoredAndNothingPasted()
    {
        // THE PRODUCTION PASTE, ON THE REAL CLIPBOARD, WITH A PREFLIGHT THAT THROWS. The words are on
        // the clipboard by then and nothing has been pasted; the paste puts the clipboard back
        // (the sentinel placed before it is there after it), the defect comes out of the paste as
        // itself - not as "clipboard unavailable" - and the delivery over an adapter that pastes
        // through the production paste names it DeliveryFaulted at the commit, with the words kept.
        var sentinel = $"EnviousWispr clipboard sentinel {Guid.NewGuid():N}";
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText(sentinel);

        await Assert.ThrowsAsync<InvalidCastException>(() => WindowsClipboardPaste.PasteAsync(
            "words that must not be pasted",
            "words that must not be pasted ",
            restoreClipboard: true,
            static () => throw new InvalidCastException("a defect in the preflight"),
            CancellationToken.None));
        Assert.Equal(sentinel, ClipboardGuard.GetText());

        var delivery = new ContextAwareTextDelivery(new ProductionPastingAdapter(static () => throw new InvalidCastException("a defect in the preflight")));
        var result = await delivery.DeliverAsync(new TextDeliveryRequest(
            new ProcessedText(new DictationSessionId(Guid.NewGuid()), "kept"),
            new TargetWindowId(42, 7, "1.2.3"),
            "en",
            TextDeliveryOptions.Default,
            SnippetExpanded: false));

        Assert.Equal(TextDeliveryRefusalReason.DeliveryFaulted, result.RefusalReason);
        Assert.Equal(new DeliveryFault(DeliveryStage.Commit, DeliveryFaultKind.InvalidCast, nameof(InvalidCastException)), result.Fault);
        Assert.False(result.ClipboardFallback);
        Assert.Equal("kept", delivery.RecoveryText?.Text);
        Assert.Equal(sentinel, ClipboardGuard.GetText());
    }

    [ClipboardFact]
    public async Task AccessibilityRefusedInTheProductionPastesPreflightLeavesTheFallbackOnTheClipboardWithItsName()
    {
        // THE SAME PASTE, WITH ACCESSIBILITY REFUSING IN THE PREFLIGHT (through the adapter's guard):
        // nothing is pasted, the fallback words are left on the clipboard for the person to paste, and
        // the refusal keeps its name through the delivery.
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText("before");

        var pasted = await WindowsClipboardPaste.PasteAsync(
            "words",
            "words ",
            restoreClipboard: true,
            () => WindowsTextTargetAdapter.GuardedPreflight(static () => throw new AutomationRefusalException("refused", new InvalidOperationException())),
            CancellationToken.None);

        Assert.Equal(TextDeliveryRoute.ClipboardOnly, pasted.Route);
        Assert.True(pasted.ClipboardFallback);
        Assert.False(pasted.Delivered);
        Assert.Equal(TextDeliveryRefusalReason.AccessibilityUnavailable, pasted.RefusalReason);
        Assert.Equal("words ", ClipboardGuard.GetText());

        var delivery = new ContextAwareTextDelivery(new ProductionPastingAdapter(static () => throw new AutomationRefusalException("refused", new InvalidOperationException())));
        var result = await delivery.DeliverAsync(new TextDeliveryRequest(
            new ProcessedText(new DictationSessionId(Guid.NewGuid()), "kept"),
            new TargetWindowId(42, 7, "1.2.3"),
            "en",
            TextDeliveryOptions.Default,
            SnippetExpanded: false));

        Assert.Equal(TextDeliveryRefusalReason.AccessibilityUnavailable, result.RefusalReason);
        Assert.True(result.ClipboardFallback);
        Assert.Null(result.Fault);
        Assert.Null(delivery.RecoveryText);
    }

    [ClipboardFact]
    public async Task ARefusedPasteWhoseFallbackCannotBeWrittenGivesTheClipboardBack()
    {
        // #242, THE PRODUCTION PASTE ON THE REAL CLIPBOARD. The insertion goes on the clipboard, the
        // preflight refuses, and the fallback write fails (a null payload is refused by the clipboard
        // itself, before it is touched). Nothing was pasted and no fallback landed, so the person's
        // clipboard is put back: the sentinel placed before the paste is there after it.
        const string sentinel = "EnviousWispr sentinel copied before the paste";
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText(sentinel);
        string? duringPreflight = null;

        var pasted = await WindowsClipboardPaste.PasteAsync(
            "dictated words",
            null!,
            restoreClipboard: true,
            () =>
            {
                duringPreflight = ClipboardGuard.GetText();
                return TextDeliveryRefusalReason.TargetChanged;
            },
            CancellationToken.None);

        Assert.Equal("dictated words", duringPreflight);
        Assert.Equal(sentinel, ClipboardGuard.GetText());
        Assert.Equal(TextDeliveryRoute.None, pasted.Route);
        Assert.Equal(TextDeliveryRefusalReason.ClipboardUnavailable, pasted.RefusalReason);
        Assert.False(pasted.Delivered);
        Assert.False(pasted.ClipboardFallback);
        Assert.True(pasted.ClipboardRestored);
        Assert.False(pasted.ClipboardUncertain);
    }

    [ClipboardFact]
    public async Task ARefusedPasteWhoseClipboardCannotBeRestoredSaysTheClipboardIsUncertain()
    {
        // #242: ANOTHER HOLDER HAS THE CLIPBOARD OPEN from the moment the preflight refuses until the paste
        // has answered - the real way a fallback write fails. The restore fails the same way, and the
        // result says the clipboard is uncertain rather than a plain failure: once the holder lets go it
        // still holds the dictated words, not the sentinel the person had.
        const string sentinel = "EnviousWispr sentinel copied before the paste";
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText(sentinel);
        using var holder = new ClipboardHolder();

        var pasted = await WindowsClipboardPaste.PasteAsync(
            "dictated words",
            "dictated words ",
            restoreClipboard: true,
            () =>
            {
                holder.Open();
                return TextDeliveryRefusalReason.TargetChanged;
            },
            CancellationToken.None);
        holder.Dispose();

        Assert.True(holder.Opened, "the clipboard was held open, so both writes met a held clipboard");
        Assert.Equal(TextDeliveryRoute.None, pasted.Route);
        Assert.Equal(TextDeliveryRefusalReason.ClipboardUnavailable, pasted.RefusalReason);
        Assert.False(pasted.ClipboardFallback);
        Assert.False(pasted.ClipboardRestored);
        Assert.True(pasted.ClipboardUncertain);
        Assert.Equal("dictated words", ClipboardGuard.GetText());
    }

    [ClipboardFact]
    public async Task ARefusedPasteNeverOverwritesAClipboardThePersonChangedMeanwhile()
    {
        // #242, THE SEQUENCE-NUMBER GUARD: the person copies something while the paste is deciding. The
        // fallback write then fails, and the give-back must not undo the person's copy to undo ours - the
        // clipboard keeps what they copied, and that is neither a restore nor an uncertain clipboard.
        const string sentinel = "EnviousWispr sentinel copied before the paste";
        const string meanwhile = "EnviousWispr text the person copied meanwhile";
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText(sentinel);

        var pasted = await WindowsClipboardPaste.PasteAsync(
            "dictated words",
            null!,
            restoreClipboard: true,
            () =>
            {
                ClipboardGuard.SetText(meanwhile);
                return TextDeliveryRefusalReason.TargetChanged;
            },
            CancellationToken.None);

        Assert.Equal(meanwhile, ClipboardGuard.GetText());
        Assert.Equal(TextDeliveryRefusalReason.ClipboardUnavailable, pasted.RefusalReason);
        Assert.False(pasted.ClipboardRestored);
        Assert.False(pasted.ClipboardUncertain);
    }

    [ClipboardFact]
    public async Task AnInsertionWriteThatEmptiedTheClipboardAndThenFailedGivesTheClipboardBack()
    {
        // #242: THE FIRST WRITE FAILS AFTER EMPTYING THE CLIPBOARD, as a clipboard write can (it empties before
        // it sets a format) - here the real clipboard is really emptied on the paste's own thread, then the
        // write throws. The empty is our own change, so the person's clipboard is put back.
        const string sentinel = "EnviousWispr sentinel copied before the paste";
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText(sentinel);

        var pasted = await WindowsClipboardPaste.PasteAsync(
            "dictated words",
            "dictated words ",
            restoreClipboard: true,
            static () => TextDeliveryRefusalReason.None,
            EmptyThenFailFor("dictated words"),
            CancellationToken.None);

        Assert.Equal(sentinel, ClipboardGuard.GetText());
        Assert.Equal(TextDeliveryRoute.None, pasted.Route);
        Assert.Equal(TextDeliveryRefusalReason.ClipboardUnavailable, pasted.RefusalReason);
        Assert.False(pasted.Delivered);
        Assert.True(pasted.ClipboardRestored);
        Assert.False(pasted.ClipboardUncertain);
    }

    [ClipboardFact]
    public async Task ARefusedPasteWhoseFallbackWriteEmptiedTheClipboardAndThenFailedGivesTheClipboardBack()
    {
        // #242: THE INSERTION LANDS, THE PREFLIGHT REFUSES, AND THE FALLBACK WRITE EMPTIES THE CLIPBOARD AND THEN
        // FAILS. The sequence number moved past the insertion's by our own hand; that is still ours, so the
        // person's clipboard is put back rather than left empty.
        const string sentinel = "EnviousWispr sentinel copied before the paste";
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText(sentinel);

        var pasted = await WindowsClipboardPaste.PasteAsync(
            "dictated words",
            "dictated words ",
            restoreClipboard: true,
            static () => TextDeliveryRefusalReason.TargetChanged,
            EmptyThenFailFor("dictated words "),
            CancellationToken.None);

        Assert.Equal(sentinel, ClipboardGuard.GetText());
        Assert.Equal(TextDeliveryRefusalReason.ClipboardUnavailable, pasted.RefusalReason);
        Assert.False(pasted.ClipboardFallback);
        Assert.True(pasted.ClipboardRestored);
        Assert.False(pasted.ClipboardUncertain);
    }

    [ClipboardFact]
    public async Task AnInsertionWriteThatEmptiedTheClipboardAndCannotBeRestoredSaysTheClipboardIsUncertain()
    {
        // #242: THE SAME EMPTY-THEN-FAIL, with another holder taking the clipboard before the paste can put it
        // back. The restore fails, and the result says the clipboard is uncertain - not a plain failure.
        const string sentinel = "EnviousWispr sentinel copied before the paste";
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText(sentinel);
        using var holder = new ClipboardHolder();

        var pasted = await WindowsClipboardPaste.PasteAsync(
            "dictated words",
            "dictated words ",
            restoreClipboard: true,
            static () => TextDeliveryRefusalReason.None,
            (_, _, _) =>
            {
                System.Windows.Forms.Clipboard.Clear();
                holder.Open();
                Marshal.ThrowExceptionForHR(ClipboardCantClose); // a write that fails after emptying
                return default;
            },
            CancellationToken.None);
        holder.Dispose();

        Assert.True(holder.Opened, "the clipboard was held open, so the restore met a held clipboard");
        Assert.Equal(TextDeliveryRefusalReason.ClipboardUnavailable, pasted.RefusalReason);
        Assert.False(pasted.ClipboardRestored);
        Assert.True(pasted.ClipboardUncertain);
        Assert.Null(ClipboardGuard.GetText());
    }

    [ClipboardFact]
    public async Task AFailedWriteDuringWhichSomebodyElseCopiedLeavesTheirCopyAlone()
    {
        // #242, THE OWNER HALF OF THE GUARD: the insertion write fails having changed nothing itself, while
        // somebody else (another thread, standing in for another app) copies. The sequence number moved, but
        // not by our hand, so nothing is restored over their copy and nothing is uncertain.
        const string sentinel = "EnviousWispr sentinel copied before the paste";
        const string meanwhile = "EnviousWispr text the person copied meanwhile";
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText(sentinel);

        var pasted = await WindowsClipboardPaste.PasteAsync(
            "dictated words",
            "dictated words ",
            restoreClipboard: true,
            static () => TextDeliveryRefusalReason.None,
            (_, _, _) =>
            {
                ClipboardGuard.SetText(meanwhile);
                Marshal.ThrowExceptionForHR(ClipboardCantOpen);
                return default;
            },
            CancellationToken.None);

        Assert.Equal(meanwhile, ClipboardGuard.GetText());
        Assert.Equal(TextDeliveryRefusalReason.ClipboardUnavailable, pasted.RefusalReason);
        Assert.False(pasted.ClipboardRestored);
        Assert.False(pasted.ClipboardUncertain);
    }

    /// <summary>CLIPBRD_E_CANT_OPEN: a write that could not open the clipboard, before changing anything.</summary>
    private const int ClipboardCantOpen = unchecked((int)0x800401D0);

    /// <summary>CLIPBRD_E_CANT_CLOSE: a write that failed after it had opened and emptied the clipboard.</summary>
    private const int ClipboardCantClose = unchecked((int)0x800401D4);

    /// <summary>A clipboard writer that, for the named payload only, really empties the clipboard on the calling thread and then fails; every other payload is written for real.</summary>
    private static WindowsClipboardPaste.ClipboardTextWriter EmptyThenFailFor(string failingPayload) => (window, text, expected) =>
    {
        if (text == failingPayload)
        {
            System.Windows.Forms.Clipboard.Clear();
            Marshal.ThrowExceptionForHR(ClipboardCantClose); // a write that fails after emptying
        }

        return WindowsClipboardPaste.UnmarkedClipboardWriter(window, text, expected);
    };

    /// <summary>Holds the clipboard open from a thread of its own, as another app would, until disposed.</summary>
    [ClipboardFact]
    public async Task QuickAddsClearingWriteThatEmptiedTheClipboardAndThenFailedGivesTheClipboardBack()
    {
        // #247: THE CLEARING WRITE BEFORE THE COPY EMPTIES THE CLIPBOARD AND THEN FAILS, as a clipboard write can.
        // The empty is our own change, so the person's clipboard is put back, and no Copy is sent.
        const string sentinel = "EnviousWispr sentinel copied before Quick Add";
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText(sentinel);
        var copySent = false;

        var selection = await WindowsClipboardPaste.TryReadSelectionAsync(
            EmptyThenFailFor(string.Empty),
            () => copySent = true,
            CancellationToken.None);

        Assert.Equal(sentinel, ClipboardGuard.GetText());
        Assert.Null(selection);
        Assert.False(copySent);
    }

    [ClipboardFact]
    public async Task QuickAddReadsTheAppsAnswerToItsCopyAndGivesTheClipboardBack()
    {
        // #247: A STAND-IN APP ANSWERS THE COPY, on a thread of its own and AFTER THE COPY RETURNS, as another app does:
        // its write sends WM_DESTROYCLIPBOARD to our thread, which owns the clipboard after its clearing write, so it
        // lands only if our wait answers messages. Its answer is the selection, and the person's clipboard comes back.
        //
        // ORDERED BY AN EVENT, NOT BY A CLOCK (#701): the answer is written during our first wait, so it cannot miss
        // the time the app has to answer, however slow the machine.
        const string sentinel = "EnviousWispr sentinel copied before Quick Add";
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText(sentinel);
        using var app = new CopyDuringTheNextWait("selected word");

        var selection = await WindowsClipboardPaste.TryReadSelectionAsync(
            RealWrite,
            () =>
            {
                app.Ask();
                return true;
            },
            CancellationToken.None);

        Assert.Equal("selected word", selection);
        Assert.Equal(sentinel, ClipboardGuard.GetText());
        Assert.True(app.Copied(), "the stand-in's answer landed");
    }

    [ClipboardFact]
    public async Task QuickAddGivesBackAnEmptyClipboardEmpty()
    {
        // #247: THE EMPTY ORIGINAL. A clipboard that held nothing holds nothing after Quick Add read the answer.
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.Clear();
        Assert.Null(ClipboardGuard.GetText());
        using var app = new CopyDuringTheNextWait("selected word");

        var selection = await WindowsClipboardPaste.TryReadSelectionAsync(
            RealWrite,
            () =>
            {
                app.Ask();
                return true;
            },
            CancellationToken.None);

        Assert.Equal("selected word", selection);
        Assert.Null(ClipboardGuard.GetText());
        Assert.True(app.Copied(), "the stand-in's answer landed");
    }

    [ClipboardFact]
    public async Task QuickAddWithNoAnswerToItsCopyGivesTheClipboardBack()
    {
        // #247: THE APP IGNORES THE COPY. After the wait, our clearing write is still what is on the clipboard,
        // which is ours to replace, so the person's clipboard comes back and nothing is read.
        const string sentinel = "EnviousWispr sentinel copied before Quick Add";
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText(sentinel);

        var selection = await WindowsClipboardPaste.TryReadSelectionAsync(
            RealWrite,
            static () => true,
            CancellationToken.None);

        Assert.Equal(sentinel, ClipboardGuard.GetText());
        Assert.Null(selection);
    }

    [ClipboardFact]
    public async Task APersonsCopyWhileQuickAddWaitsForTheAnswerToSettleSurvives()
    {
        // #247: THE APP ANSWERS, AND THE PERSON COPIES IN ANOTHER APP A MOMENT LATER, before Quick Add has read
        // the answer. The person's copy has a different owner, so it is left alone: not read as the selection,
        // and not restored over.
        //
        // ORDERED BY AN EVENT, NOT BY A CLOCK (#555). The person's thread sends a message to a window of the
        // clipboard thread that it can only answer once it waits, and the first wait after the Copy returns is the
        // settle. Their copy is made while that message is being answered, so it cannot land before the settle.
        const string sentinel = "EnviousWispr sentinel copied before Quick Add";
        const string meanwhile = "EnviousWispr text the person copied meanwhile";
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText(sentinel);
        using var app = new ClipboardWriters();
        using var person = new CopyDuringTheNextWait(meanwhile);

        var selection = await WindowsClipboardPaste.TryReadSelectionAsync(
            RealWrite,
            () =>
            {
                // THE ANSWER IS ON THE CLIPBOARD BEFORE THE COPY RETURNS, deliberately, unlike the asynchronous answers above:
                // this test is about the owner check in the settle.
                var answered = app.StartWrite("selected word") && app.AllLanded();
                person.Ask();
                return answered;
            },
            CancellationToken.None);

        Assert.True(person.Copied(), "the person's copy landed during the wait");
        Assert.Equal(meanwhile, ClipboardGuard.GetText());
        Assert.Null(selection);
    }

    [ClipboardTheory]
    [InlineData(true, SelectionReadOutcome.KeysHeld)]
    [InlineData(false, SelectionReadOutcome.WindowChanged)]
    public async Task QuickAddSendsNoCopyWhenTheKeystrokeWouldGoWrong(bool keysDownAgain, SelectionReadOutcome expected)
    {
        // #714: the keys were up when the read began; at the keystroke one is down, or another window is in front.
        const string sentinel = "EnviousWispr sentinel copied before Quick Add";
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText(sentinel);
        var asked = 0;
        var looked = 0;
        var copySent = false;

        var read = await WindowsClipboardPaste.ReadSelectionWhenSafeAsync(
            RealWrite,
            () => copySent = true,
            () => keysDownAgain && ++asked > 1,
            () => keysDownAgain || ++looked == 1,
            static _ => false,
            static () => false,
            TimeSpan.FromSeconds(10),
            CancellationToken.None);

        Assert.Equal(expected, read.Outcome);
        Assert.False(copySent);
        Assert.Equal(sentinel, ClipboardGuard.GetText());
    }

    [ClipboardFact]
    public async Task QuickAddLeavesTheClipboardUntouchedWhileAKeyStaysDown()
    {
        var wrote = false;

        var read = await WindowsClipboardPaste.ReadSelectionWhenSafeAsync(
            (window, text, expected) =>
            {
                wrote = true;
                return RealWrite(window, text, expected);
            },
            static () => throw new InvalidOperationException("no Copy under a held key"),
            static () => true,
            static () => true,
            static _ => false,
            static () => false,
            TimeSpan.Zero,
            CancellationToken.None);

        Assert.Equal(SelectionReadOutcome.KeysHeld, read.Outcome);
        Assert.False(wrote);
    }

    [ClipboardTheory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ALateAnswerIsTakenBackAndThePersonsOwnCopyStays(bool fromTheProgramAsked, bool personCopying)
    {
        // #714: the Copy is answered after the read gave up. The asked program's answer is replaced by what the
        // person had; a copy from anywhere else, or one made after a key or mouse press in that program, is theirs.
        const string sentinel = "EnviousWispr sentinel copied before Quick Add";
        const string late = "EnviousWispr text written after Quick Add gave up";
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText(sentinel);
        using var writer = new ClipboardWriters();
        Task? watch = null;

        var read = await WindowsClipboardPaste.ReadSelectionWhenSafeAsync(
            RealWrite,
            static () => true,
            static () => false,
            static () => true,
            _ => fromTheProgramAsked,
            () => personCopying,
            TimeSpan.Zero,
            CancellationToken.None,
            watching: task => watch = task);
        Assert.Equal(SelectionReadOutcome.NothingCopied, read.Outcome);
        Assert.Equal(sentinel, ClipboardGuard.GetText());

        Assert.True(writer.StartWrite(late) && writer.AllLanded());
        await watch!;

        Assert.Equal(fromTheProgramAsked && !personCopying ? sentinel : late, ClipboardGuard.GetText());
    }

    [ClipboardFact]
    public async Task ACopyMadeBetweenTheReadingAndTheWriteIsKeptAndPutBack()
    {
        // #555: their copy lands after the clipboard was read and before the words are written over it. It is read
        // again, the words are pasted, and it is THEIR copy that comes back.
        const string sentinel = "EnviousWispr sentinel copied before the paste";
        const string meanwhile = "EnviousWispr text the person copied while the clipboard was read";
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText(sentinel);
        var writes = 0;
        string? atTheKeystroke = null;

        var pasted = await WindowsClipboardPaste.PasteAsync(
            "dictated words",
            "dictated words ",
            restoreClipboard: true,
            static () => TextDeliveryRefusalReason.None,
            (window, text, expected) =>
            {
                if (++writes == 1)
                {
                    ClipboardGuard.SetText(meanwhile);
                }

                return RealWrite(window, text, expected);
            },
            () =>
            {
                atTheKeystroke = ClipboardGuard.GetText();
                return true;
            },
            CancellationToken.None,
            settleDelay: TimeSpan.Zero);

        Assert.Equal(2, writes);
        Assert.Equal("dictated words", atTheKeystroke);
        Assert.True(pasted.Delivered);
        Assert.True(pasted.ClipboardRestored);
        Assert.Equal(meanwhile, ClipboardGuard.GetText());
    }

    [ClipboardFact]
    public async Task APasteNobodyRacesWritesOnce()
    {
        // #555: reading the clipboard must not count as a change, a picture and the formats Windows makes from it
        // included, or every paste would be made to read again.
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetPicture();
        var writes = 0;

        var pasted = await WindowsClipboardPaste.PasteAsync(
            "dictated words",
            "dictated words ",
            restoreClipboard: true,
            static () => TextDeliveryRefusalReason.None,
            (window, text, expected) =>
            {
                writes++;
                return RealWrite(window, text, expected);
            },
            static () => true,
            CancellationToken.None,
            settleDelay: TimeSpan.Zero);

        Assert.Equal(1, writes);
        Assert.True(pasted.Delivered);
        Assert.True(pasted.ClipboardRestored);
    }

    [ClipboardFact]
    public async Task AProgramThatKeepsWritingNeverCostsThePaste()
    {
        // #555: something writes before every write of ours. Two tries give way to it; the third writes as before,
        // and what comes back is the newest thing read.
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText("EnviousWispr sentinel copied before the paste");
        var writes = 0;
        string? atTheKeystroke = null;

        var pasted = await WindowsClipboardPaste.PasteAsync(
            "dictated words",
            "dictated words ",
            restoreClipboard: true,
            static () => TextDeliveryRefusalReason.None,
            (window, text, expected) =>
            {
                ClipboardGuard.SetText($"EnviousWispr rewrite {++writes}");
                return RealWrite(window, text, expected);
            },
            () =>
            {
                atTheKeystroke = ClipboardGuard.GetText();
                return true;
            },
            CancellationToken.None,
            settleDelay: TimeSpan.Zero);

        Assert.Equal(3, writes);
        Assert.True(pasted.Delivered);
        Assert.Equal("dictated words", atTheKeystroke);
        Assert.Equal("EnviousWispr rewrite 2", ClipboardGuard.GetText());
    }

    [ClipboardFact]
    public async Task ACopyOfSpreadsheetCellsStillPastesAndComesBack()
    {
        // #646: cells carry a display-only format (CF_DSPTEXT) beside their text.
        using var guard = ClipboardGuard.Capture();
        Assert.True(RawClipboard.WriteTextBeside(0x0081, "EnviousWispr sentinel cells"));

        var pasted = await WindowsClipboardPaste.PasteAsync(
            "dictated words", "dictated words ", restoreClipboard: true, static () => TextDeliveryRefusalReason.None,
            RealWrite, static () => true, CancellationToken.None, settleDelay: TimeSpan.Zero);

        Assert.True(pasted.Delivered, pasted.RefusalReason.ToString());
        Assert.Equal("EnviousWispr sentinel cells", ClipboardGuard.GetText());
    }

    [ClipboardFact]
    public async Task ACopyThatCannotBeKeptDoesNotStopThePaste()
    {
        // #646: an application-private object (CF_GDIOBJFIRST) cannot be copied out. The words go in anyway,
        // stay on the clipboard, and the result says the old clipboard did not come back.
        using var guard = ClipboardGuard.Capture();
        Assert.True(RawClipboard.WriteTextBeside(0x0300, "EnviousWispr sentinel copied before the paste"));

        var pasted = await WindowsClipboardPaste.PasteAsync(
            "dictated words", "dictated words ", restoreClipboard: true, static () => TextDeliveryRefusalReason.None,
            RealWrite, static () => true, CancellationToken.None, settleDelay: TimeSpan.Zero);

        Assert.True(pasted.Delivered, pasted.RefusalReason.ToString());
        Assert.True(pasted.ClipboardUncertain);
        Assert.Equal("dictated words", ClipboardGuard.GetText());
    }

    [ClipboardFact]
    public async Task ACopyThatIsOnlyADrawingHintIsNotReadAsAnEmptyClipboard()
    {
        // #646: read as empty, a restore would clear it and report it as given back.
        using var guard = ClipboardGuard.Capture();
        Assert.True(RawClipboard.WriteTextBeside(0x0081, text: null));
        Assert.Null(await WindowsClipboardPaste.RunOnStaForTestingAsync(() => WindowsClipboardPaste.TrySnapshotClipboard()));
    }

    [ClipboardFact]
    public async Task AFailedWriteOverACopyThatCannotBeKeptSaysItWasNotRestored()
    {
        using var guard = ClipboardGuard.Capture();
        Assert.True(RawClipboard.WriteUnreadable());

        var pasted = await WindowsClipboardPaste.PasteAsync(
            "dictated words", "dictated words ", restoreClipboard: true, static () => TextDeliveryRefusalReason.None,
            static (_, _, _) =>
            {
                System.Windows.Forms.Clipboard.Clear();
                Marshal.ThrowExceptionForHR(ClipboardCantClose); // a write that fails after emptying
                return default;
            },
            CancellationToken.None);

        Assert.Equal(TextDeliveryRefusalReason.ClipboardUnavailable, pasted.RefusalReason);
        Assert.True(pasted.ClipboardUncertain);
    }

    [ClipboardFact]
    public async Task ASecondReadingThatCannotBeCopiedIsPastedOverAsAFirstOneIs()
    {
        // #555 and #646: their newer copy cannot be copied either, so the words go in and stay.
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText("EnviousWispr sentinel copied before the paste");
        var writes = 0;

        var pasted = await WindowsClipboardPaste.PasteAsync(
            "dictated words", "dictated words ", restoreClipboard: true, static () => TextDeliveryRefusalReason.None,
            (window, text, expected) =>
            {
                if (++writes == 1)
                {
                    Assert.True(RawClipboard.WriteUnreadable());
                }

                return RealWrite(window, text, expected);
            },
            static () => true, CancellationToken.None, settleDelay: TimeSpan.Zero);

        Assert.Equal(2, writes);
        Assert.True(pasted.Delivered, pasted.RefusalReason.ToString());
        Assert.True(pasted.ClipboardUncertain);
        Assert.Equal("dictated words", ClipboardGuard.GetText());
    }

    [ClipboardFact]
    public async Task ABusyClipboardIsNeverPastedOver()
    {
        // #646: only a copy that cannot be made is written over, never a clipboard that cannot be opened.
        using var guard = ClipboardGuard.Capture();
        using var holder = new ClipboardHolder();
        holder.Open();
        var wrote = false;

        var pasted = await WindowsClipboardPaste.PasteAsync(
            "dictated words", "dictated words ", restoreClipboard: true, static () => TextDeliveryRefusalReason.None,
            (_, _, _) =>
            {
                wrote = true;
                return default;
            },
            static () => true, CancellationToken.None);

        Assert.True(holder.Opened);
        Assert.False(wrote);
        Assert.Equal(TextDeliveryRefusalReason.ClipboardUnavailable, pasted.RefusalReason);
    }

    [ClipboardFact]
    public async Task AWriteIsRefusedPastTheNumberItWasGivenAndMadeWhenWindowsGivesNone()
    {
        // #555, THE CONDITION ITSELF, on the production writer: a number the clipboard has moved past writes
        // nothing; no number (0, which is what Windows answers when it will not say) writes as before.
        const string sentinel = "EnviousWispr sentinel copied before the paste";
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText(sentinel);
        WindowsClipboardPaste.ClipboardWrite stale = default;
        string? afterStale = null;

        var pasted = await WindowsClipboardPaste.PasteAsync(
            "dictated words",
            "dictated words ",
            restoreClipboard: true,
            static () => TextDeliveryRefusalReason.None,
            (window, text, expected) =>
            {
                stale = RealWrite(window, text, expected - 1);
                afterStale = ClipboardGuard.GetText();
                return RealWrite(window, text, 0);
            },
            static () => true,
            CancellationToken.None,
            settleDelay: TimeSpan.Zero);

        Assert.True(stale.Superseded);
        Assert.False(stale.Written);
        Assert.Equal(sentinel, afterStale);
        Assert.True(pasted.Delivered);
    }

    [ClipboardFact]
    public async Task ACopyMadeWhileARefusedPasteWasDecidingIsKeptAndThePasteSaysItStopped()
    {
        // #555: nothing is pasted and their copy came after the words, so the words are not put over it.
        const string meanwhile = "EnviousWispr text the person copied during the refusal";
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText("EnviousWispr sentinel copied before the paste");

        var pasted = await WindowsClipboardPaste.PasteAsync(
            "dictated words",
            "dictated words ",
            restoreClipboard: true,
            () =>
            {
                ClipboardGuard.SetText(meanwhile);
                return TextDeliveryRefusalReason.TargetChanged;
            },
            CancellationToken.None);

        Assert.Equal(meanwhile, ClipboardGuard.GetText());
        Assert.True(pasted.PasteStopped);
        Assert.False(pasted.ClipboardFallback);
        Assert.Equal(TextDeliveryRefusalReason.TargetChanged, pasted.RefusalReason);
        Assert.False(pasted.ClipboardRestored);
        Assert.False(pasted.ClipboardUncertain);
    }

    [ClipboardFact]
    public async Task ARefusedPastesWordsReplacedAsSoonAsTheyWereWrittenAreNeverReportedAsCopied()
    {
        // #555: the write succeeded and somebody replaced it before it could be claimed. The clipboard holds theirs,
        // so "copied, press Ctrl+V" would paste their copy and drop the words: they are held instead.
        const string meanwhile = "EnviousWispr text the person copied over the fallback";
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText("EnviousWispr sentinel copied before the paste");

        var pasted = await WindowsClipboardPaste.PasteAsync(
            "dictated words",
            "dictated words ",
            restoreClipboard: true,
            static () => TextDeliveryRefusalReason.TargetChanged,
            RealWrite,
            static () => throw new InvalidOperationException("a refused paste must not send the paste keystroke"),
            CancellationToken.None,
            writeFallbackText: (window, text, expected) =>
            {
                var written = RealWrite(window, text, expected);
                ClipboardGuard.SetText(meanwhile);
                return written with { OwnedSequence = null };
            });

        Assert.False(pasted.ClipboardFallback);
        Assert.True(pasted.PasteStopped);
        Assert.Equal(meanwhile, ClipboardGuard.GetText());
    }

    [ClipboardTheory]
    [InlineData("formats")]
    [InlineData("empty")]
    [InlineData("object")]
    public void ARestoreNeverWritesPastTheLastWriteItKnows(string kind)
    {
        // #555: the restore is asked with a number somebody has written past since. It declines inside the write,
        // for each way a clipboard is put back; with the current number it restores.
        const string sentinel = "EnviousWispr sentinel copied before the paste";
        const string meanwhile = "EnviousWispr text the person copied after our last look";
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText(sentinel);
        var snapshot = kind switch
        {
            "empty" => new WindowsClipboardPaste.ClipboardSnapshot(IsEmpty: true, Data: null),
            "object" => new WindowsClipboardPaste.ClipboardSnapshot(IsEmpty: false, Data: new System.Windows.Forms.DataObject(
                System.Windows.Forms.DataFormats.UnicodeText, sentinel)),
            _ => ClipboardGuard.Snapshot(),
        };
        ClipboardGuard.SetText("dictated words");
        var ours = GetClipboardSequenceNumber();
        ClipboardGuard.SetText(meanwhile);

        var declined = ClipboardGuard.OnSta(() => WindowsClipboardPaste.RestoreWhileOurs(snapshot, ours));

        Assert.Equal((false, false), declined);
        Assert.Equal(meanwhile, ClipboardGuard.GetText());

        var restored = ClipboardGuard.OnSta(() => WindowsClipboardPaste.RestoreWhileOurs(snapshot, GetClipboardSequenceNumber()));

        Assert.Equal((true, false), restored);
        Assert.Equal(kind == "empty" ? null : sentinel, ClipboardGuard.GetText());
    }

    [ClipboardTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARestoreThatFailsAfterEmptyingIsTriedAgainAndNeverOverACopyMadeMeanwhile(bool theyCopy)
    {
        // #555 over #247: Windows refuses the second format, so every try fails after the empty. The tries go on
        // against what our own half write left, and end uncertain. A copy made between two tries ends them instead.
        const string meanwhile = "EnviousWispr text the person copied between two tries";
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText("dictated words");
        var snapshot = new WindowsClipboardPaste.ClipboardSnapshot(IsEmpty: false, Data: null, NativeEntries:
        [
            new(13, null, WindowsClipboardPaste.NativeClipboardEntryKind.HGlobal, System.Text.Encoding.Unicode.GetBytes("half\0")),
            new(0, null, WindowsClipboardPaste.NativeClipboardEntryKind.HGlobal, [1, 2]), // no such format
        ]);
        var ours = GetClipboardSequenceNumber();
        var personWrote = false;
        var person = new Thread(() =>
        {
            // The event is our first half write; the deadline only bounds a restore that never writes.
            var deadline = System.Diagnostics.Stopwatch.StartNew();
            while (GetClipboardSequenceNumber() == ours && deadline.Elapsed < TimeSpan.FromSeconds(10))
            {
                Thread.SpinWait(100);
            }

            personWrote = RawClipboard.WriteText(meanwhile);
        })
        {
            IsBackground = true,
        };
        if (theyCopy)
        {
            person.Start();
        }

        var answer = ClipboardGuard.OnSta(() => WindowsClipboardPaste.RestoreWhileOurs(snapshot, ours));

        if (theyCopy)
        {
            Assert.True(person.Join(TimeSpan.FromSeconds(10)));
            Assert.True(personWrote, "the person's copy landed");
            Assert.Equal((false, false), answer);
            Assert.Equal(meanwhile, ClipboardGuard.GetText());
        }
        else
        {
            Assert.Equal((false, true), answer);
            Assert.Equal("half", ClipboardGuard.GetText());
        }
    }

    [ClipboardFact]
    public async Task TheKeepTheWordsRewriteNeverWritesOverANewerCopy()
    {
        // #555 over #520.
        const string meanwhile = "EnviousWispr text the person copied after the paste";
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText("dictated words");
        var ours = GetClipboardSequenceNumber();
        ClipboardGuard.SetText(meanwhile);

        Assert.Equal((false, false), await WindowsClipboardPaste.RewriteUnmarkedWhileOursOnStaAsync("kept words", ours));
        Assert.Equal(meanwhile, ClipboardGuard.GetText());
        Assert.Equal((true, true), await WindowsClipboardPaste.RewriteUnmarkedWhileOursOnStaAsync("kept words", GetClipboardSequenceNumber()));
        Assert.Equal("kept words", ClipboardGuard.GetText());
    }

    [ClipboardFact]
    public async Task QuickAddKeepsACopyMadeBeforeItsClearingWrite()
    {
        // #555: their copy lands after Quick Add read the clipboard and before it empties it. It is read again, and
        // it is what comes back once the selection has been read.
        const string meanwhile = "EnviousWispr text the person copied as Quick Add started";
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText("EnviousWispr sentinel copied before Quick Add");
        using var app = new ClipboardWriters();
        var writes = 0;

        var selection = await WindowsClipboardPaste.TryReadSelectionAsync(
            (window, text, expected) =>
            {
                if (++writes == 1)
                {
                    ClipboardGuard.SetText(meanwhile);
                }

                return RealWrite(window, text, expected);
            },
            () => app.StartWrite("selected word"),
            CancellationToken.None);

        Assert.Equal(2, writes);
        Assert.Equal("selected word", selection);
        Assert.Equal(meanwhile, ClipboardGuard.GetText());
        Assert.True(app.AllLanded(), "the stand-in's answer landed");
    }

    [ClipboardFact]
    public async Task QuickAddSendsNoCopyWhenTheirCopyAlreadyReplacedItsClearingWrite()
    {
        // #555: the answer the writer gives when somebody wrote before it could claim its own write.
        const string meanwhile = "EnviousWispr text the person copied right after the clearing write";
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText("EnviousWispr sentinel copied before Quick Add");
        var copySent = false;

        var selection = await WindowsClipboardPaste.TryReadSelectionAsync(
            (window, text, expected) =>
            {
                var written = RealWrite(window, text, expected);
                ClipboardGuard.SetText(meanwhile);
                return written with { OwnedSequence = null };
            },
            () => copySent = true,
            CancellationToken.None);

        Assert.Null(selection);
        Assert.False(copySent);
        Assert.Equal(meanwhile, ClipboardGuard.GetText());
    }

    [ClipboardFact]
    public async Task APersonsCopyJustAfterAPasteIsNotHeldUpOrRestoredOver()
    {
        // #247, THE PASTE PATH'S TWIN: the words are pasted (a stand-in answers the keystroke) and the person copies
        // something at once, from a thread of their own. Their write sends WM_DESTROYCLIPBOARD to our thread, which
        // owns the clipboard for the whole 200 ms settle. A settle that answers messages lets their copy land inside
        // it, so the give-back sees a newer write and leaves it alone; a settle that does not holds their copy until
        // the give-back has already decided the clipboard is still ours, and then restores over it.
        const string sentinel = "EnviousWispr sentinel copied before the paste";
        const string meanwhile = "EnviousWispr text the person copied just after the paste";
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText(sentinel);
        using var person = new ClipboardWriters();

        var pasted = await WindowsClipboardPaste.PasteAsync(
            "dictated words",
            "dictated words ",
            restoreClipboard: true,
            static () => TextDeliveryRefusalReason.None,
            WindowsClipboardPaste.UnmarkedClipboardWriter,
            () => person.StartWrite(meanwhile),
            CancellationToken.None);

        Assert.True(person.AllLanded(), "the person's copy landed");
        Assert.Equal(meanwhile, ClipboardGuard.GetText());
        // NOT HELD UP: a settle that answers messages lets the copy through in milliseconds; one that does not holds it
        // for the whole 200 ms. The bound sits between the two.
        Assert.True(person.WriteMilliseconds.Single() < 120, $"the person's copy took {person.WriteMilliseconds.Single()} ms");
        Assert.True(pasted.Delivered);
        Assert.Equal(TextDeliveryRoute.ClipboardPaste, pasted.Route);
        Assert.False(pasted.ClipboardRestored);
        Assert.False(pasted.ClipboardUncertain);
    }

    [ClipboardFact]
    public async Task AGiveBackThatFindsTheClipboardHeldNeverRestoresOverTheWriteThatWasHoldingIt()
    {
        // #247, THE RESTORE'S RETRY: right after the paste, somebody opens the clipboard and holds it past the 200 ms
        // settle before emptying it. The give-back finds the clipboard still ours, cannot open it, and retries. Each
        // retry must answer their WM_DESTROYCLIPBOARD (or their copy waits on us until we give up, and we report the
        // clipboard uncertain) and must look again before trying: their copy has landed by then, it is theirs, and
        // putting the snapshot back over it would destroy it.
        const string sentinel = "EnviousWispr sentinel copied before the paste";
        const string meanwhile = "EnviousWispr text the person copied while the paste settled";
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText(sentinel);
        using var opened = new ManualResetEventSlim();
        var personWrote = false;
        var person = new Thread(() => personWrote = RawClipboard.WriteText(meanwhile, opened, holdBeforeEmpty: TimeSpan.FromMilliseconds(250)))
        {
            IsBackground = true,
        };

        var pasted = await WindowsClipboardPaste.PasteAsync(
            "dictated words",
            "dictated words ",
            restoreClipboard: true,
            static () => TextDeliveryRefusalReason.None,
            WindowsClipboardPaste.UnmarkedClipboardWriter,
            () =>
            {
                person.Start();
                return opened.Wait(TimeSpan.FromSeconds(10));
            },
            CancellationToken.None);
        Assert.True(person.Join(TimeSpan.FromSeconds(10)));

        Assert.True(personWrote, "the person's copy landed");
        Assert.Equal(meanwhile, ClipboardGuard.GetText());
        Assert.True(pasted.Delivered);
        Assert.False(pasted.ClipboardRestored);
        Assert.False(pasted.ClipboardUncertain);
    }

    [ClipboardFact]
    public async Task ARefusedPastesFallbackNeverWritesOverAWriterItWasWaitingOn()
    {
        // #247, THE RETRY: the paste is refused while somebody has the clipboard open and is emptying it - which
        // sends WM_DESTROYCLIPBOARD to our thread, the owner after the insertion write, and waits for the answer. Our
        // fallback write cannot open the clipboard until they finish. The retry's wait answers them, so their copy
        // lands at once (a sleeping retry holds it for its whole run); and the retry then finds a newer write by
        // somebody else and stops rather than put the fallback over it. Their copy stays, and nothing is restored
        // over it: the words are held, not on the clipboard.
        const string sentinel = "EnviousWispr sentinel copied before the paste";
        const string meanwhile = "EnviousWispr text the person copied during the refusal";
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText(sentinel);
        using var opened = new ManualResetEventSlim();
        var personWrote = false;
        long personMilliseconds = -1;
        var person = new Thread(() =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            personWrote = RawClipboard.WriteText(meanwhile, opened, holdBeforeEmpty: TimeSpan.FromMilliseconds(5));
            personMilliseconds = clock.ElapsedMilliseconds;
        })
        {
            IsBackground = true,
        };

        var pasted = await WindowsClipboardPaste.PasteAsync(
            "dictated words",
            "dictated words ",
            restoreClipboard: true,
            () =>
            {
                person.Start();
                return opened.Wait(TimeSpan.FromSeconds(10))
                    ? TextDeliveryRefusalReason.TargetChanged
                    : throw new TimeoutException("the person's writer never opened the clipboard");
            },
            WindowsClipboardPaste.UnmarkedClipboardWriter,
            static () => throw new InvalidOperationException("a refused paste must not send the paste keystroke"),
            CancellationToken.None);
        Assert.True(person.Join(TimeSpan.FromSeconds(10)));

        Assert.True(personWrote, "the person's copy landed");
        Assert.Equal(meanwhile, ClipboardGuard.GetText());
        Assert.True(personMilliseconds < 200, $"the person's copy took {personMilliseconds} ms: held behind our retries");
        Assert.Equal(TextDeliveryRoute.None, pasted.Route);
        Assert.False(pasted.ClipboardFallback);
        Assert.Equal(TextDeliveryRefusalReason.TargetChanged, pasted.RefusalReason);
        Assert.True(pasted.PasteStopped);
        Assert.False(pasted.ClipboardRestored);
        Assert.False(pasted.ClipboardUncertain);
    }

    [ClipboardFact]
    public void AWriteRetryStopsAtAWriteThatLandedBetweenItsTries()
    {
        // #247, THE WRITER ITSELF: somebody holds the clipboard open, so our first try fails; while we wait between
        // tries they write. The next try would put our text over theirs, so the writer stops and says it failed.
        const string sentinel = "EnviousWispr sentinel copied before the write";
        const string meanwhile = "EnviousWispr text another app wrote between our tries";
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText(sentinel);
        var opened = new ManualResetEventSlim();
        var firstFailure = new ManualResetEventSlim();
        var personWrote = false;
        var person = new Thread(() => personWrote = RawClipboard.WriteText(
            meanwhile, opened, TimeSpan.Zero, beforeEmpty: firstFailure))
        {
            IsBackground = true,
        };

        Exception? failure = null;
        var unrelatedReleased = false;
        var ours = new Thread(() =>
        {
            // The observer must ignore an unrelated failure on this same thread.
            try { Marshal.ThrowExceptionForHR(unchecked((int)0x80004005)); }
            catch (ExternalException) { }
            unrelatedReleased = firstFailure.IsSet;
            try
            {
                WindowsClipboardPaste.SetClipboardTextOrThrow("EnviousWispr words that must not replace theirs");
            }
            catch (ExternalException exception)
            {
                failure = exception;
            }
        });
        ours.SetApartmentState(ApartmentState.STA);
        void ObserveFailure(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs args)
        {
            if (Environment.CurrentManagedThreadId == ours.ManagedThreadId &&
                args.Exception is ExternalException &&
                new System.Diagnostics.StackTrace().GetFrames().Any(frame =>
                    frame.GetMethod() is { Name: "WithPumpingRetry" } method &&
                    method.DeclaringType == typeof(WindowsClipboardPaste)))
            {
                firstFailure.Set();
            }
        }

        var personStarted = false;
        var oursStarted = false;
        var oursJoined = false;
        var personJoined = false;
        Exception? primaryFailure = null;
        AppDomain.CurrentDomain.FirstChanceException += ObserveFailure;
        try
        {
            person.Start();
            personStarted = true;
            Assert.True(opened.Wait(TimeSpan.FromSeconds(10)), "the other writer opened the clipboard");
            ours.Start();
            oursStarted = true;
            Assert.True(ours.Join(TimeSpan.FromSeconds(10)));
            Assert.True(person.Join(TimeSpan.FromSeconds(10)));
            Assert.False(unrelatedReleased);
            Assert.True(firstFailure.IsSet, "the production clipboard write actually failed before the competing write");
        }
        catch (Exception exception)
        {
            primaryFailure = exception;
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= ObserveFailure;
            firstFailure.Set();
            oursJoined = !oursStarted || ours.Join(TimeSpan.FromSeconds(10));
            personJoined = !personStarted || person.Join(TimeSpan.FromSeconds(10));
        }
        if (oursJoined && personJoined)
        {
            opened.Dispose();
            firstFailure.Dispose();
        }
        Assert.True(oursJoined && personJoined, "Clipboard test threads finished before gate disposal.");
        if (primaryFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primaryFailure).Throw();

        Assert.True(personWrote, "the other writer's copy landed");
        Assert.Equal(meanwhile, ClipboardGuard.GetText());
        Assert.NotNull(failure);
    }

    [ClipboardFact]
    public void ACompetingWriterWithoutTheFailureSignalTimesOutWithoutWriting()
    {
        const string sentinel = "EnviousWispr clipboard handshake control";
        using var guard = ClipboardGuard.Capture();
        ClipboardGuard.SetText(sentinel);
        using var opened = new ManualResetEventSlim();
        using var absentFailure = new ManualResetEventSlim();

        Assert.False(RawClipboard.WriteText("must not be written", opened, TimeSpan.Zero,
            absentFailure, TimeSpan.FromMilliseconds(20)));
        Assert.True(opened.IsSet);
        Assert.False(absentFailure.IsSet);
        Assert.Equal(sentinel, ClipboardGuard.GetText());
    }

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    /// <summary>A copy made while the clipboard thread waits, by the person or by the app answering our Copy: asked from that thread with <see cref="Ask"/>, made only while it answers, which it can only do once it waits.</summary>
    private sealed class CopyDuringTheNextWait(string text) : IDisposable
    {
        private const int Message = 0x0401; // WM_USER + 1
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
        private readonly ManualResetEventSlim _answering = new();
        private readonly ManualResetEventSlim _done = new();
        private Waiter? _window;
        private Thread? _thread;
        private bool _copied;

        /// <summary>Called on the clipboard thread. Returns once the message is pending for it, without letting it answer.</summary>
        public void Ask()
        {
            _window = new Waiter(() =>
            {
                _answering.Set();

                // deadline-fallback: released by the copy; their write may need this thread to answer it.
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (!_done.IsSet && clock.Elapsed < Deadline)
                {
                    Thread.CurrentThread.Join(1);
                }
            });
            var handle = _window.Handle;
            var sent = false;
            _thread = new Thread(() =>
            {
                Volatile.Write(ref sent, SendNotifyMessage(handle, Message, IntPtr.Zero, IntPtr.Zero));
                if (_answering.Wait(Deadline))
                {
                    _copied = RawClipboard.WriteText(text);
                }

                _done.Set();
            })
            {
                IsBackground = true,
            };
            _thread.Start();

            // SPUN, NOT WAITED: a managed wait on this thread would answer the message here.
            var until = System.Diagnostics.Stopwatch.StartNew();
            while (!Volatile.Read(ref sent) && until.Elapsed < Deadline)
            {
                Thread.SpinWait(100);
            }
        }

        public bool Copied() => _thread is not null && _thread.Join(Deadline) && _answering.IsSet && _copied;

        public void Dispose()
        {
            _ = _thread?.Join(Deadline);

            // Destroyed on the thread that made it.
            WindowsClipboardPaste.RunOnStaForTestingAsync(() =>
            {
                _window?.DestroyHandle();
                return true;
            }).GetAwaiter().GetResult();
        }

        [DllImport("user32.dll")]
        private static extern bool SendNotifyMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

        private sealed class Waiter : System.Windows.Forms.NativeWindow
        {
            private readonly Action _onMessage;

            public Waiter(Action onMessage)
            {
                _onMessage = onMessage;
                CreateHandle(new System.Windows.Forms.CreateParams { Parent = new IntPtr(-3) });
            }

            protected override void WndProc(ref System.Windows.Forms.Message m)
            {
                if (m.Msg == Message)
                {
                    _onMessage();
                    return;
                }

                base.WndProc(ref m);
            }
        }
    }

    /// <summary>A plain Win32 clipboard write, as a native app makes one: opened with no window, so it owns the clipboard through none.</summary>
    private static class RawClipboard
    {
        private const uint UnicodeText = 13;
        private const uint MoveableMemory = 0x0002;

        public static bool WriteText(string text) => WriteText(text, opened: null, holdBeforeEmpty: TimeSpan.Zero);

        /// <summary>Text with one more format beside it, as a program that offers both copies them.</summary>
        public static bool WriteTextBeside(uint format, string? text)
        {
            var words = System.Text.Encoding.Unicode.GetBytes(text + '\0');
            var textMemory = GlobalAlloc(MoveableMemory, (UIntPtr)words.Length);
            var otherMemory = GlobalAlloc(MoveableMemory, (UIntPtr)4);
            Marshal.Copy(words, 0, GlobalLock(textMemory), words.Length);
            GlobalUnlock(textMemory);
            if (!TryOpenClipboard())
            {
                return false;
            }

            try
            {
                return EmptyClipboard() &&
                    (text is null || SetClipboardData(UnicodeText, textMemory) != IntPtr.Zero) &&
                    SetClipboardData(format, otherMemory) != IntPtr.Zero;
            }
            finally
            {
                CloseClipboard();
            }
        }

        /// <summary>CF_GDIOBJFIRST: an application-private object the snapshot cannot copy.</summary>
        private const uint Unreadable = 0x0300;

        public static bool WriteUnreadable()
        {
            var memory = GlobalAlloc(MoveableMemory, (UIntPtr)4);
            var taken = false;
            try
            {
                if (memory == IntPtr.Zero || !TryOpenClipboard())
                {
                    return false;
                }

                try
                {
                    taken = EmptyClipboard() && SetClipboardData(Unreadable, memory) != IntPtr.Zero;
                    return taken;
                }
                finally
                {
                    CloseClipboard();
                }
            }
            finally
            {
                if (!taken && memory != IntPtr.Zero)
                {
                    _ = GlobalFree(memory);
                }
            }
        }

        /// <param name="opened">Set once the clipboard is open and held, before it is emptied.</param>
        /// <param name="holdBeforeEmpty">How long the clipboard is held open before it is emptied.</param>
        public static bool WriteText(string text, ManualResetEventSlim? opened, TimeSpan holdBeforeEmpty,
            ManualResetEventSlim? beforeEmpty = null, TimeSpan? beforeEmptyTimeout = null)
        {
            var bytes = (text.Length + 1) * 2;
            var memory = GlobalAlloc(MoveableMemory, (UIntPtr)bytes);
            if (memory == IntPtr.Zero)
            {
                return false;
            }

            var target = GlobalLock(memory);
            Marshal.Copy(text.ToCharArray(), 0, target, text.Length);
            Marshal.WriteInt16(target, text.Length * 2, 0);
            GlobalUnlock(memory);
            if (!TryOpenClipboard())
            {
                return false;
            }

            try
            {
                opened?.Set();
                // deadline-fallback: the subject's actual first write failure releases this gate.
                if (beforeEmpty is not null && !beforeEmpty.Wait(beforeEmptyTimeout ?? TimeSpan.FromSeconds(10)))
                {
                    GlobalFree(memory);
                    return false;
                }
                // test-fixture-timer: the clipboard is held open this long before it is emptied, so the other
                // side is already trying to write when the empty asks it to answer.
                var held = System.Diagnostics.Stopwatch.StartNew();
                while (held.Elapsed < holdBeforeEmpty)
                {
                    Thread.SpinWait(100);
                }

                return EmptyClipboard() && SetClipboardData(UnicodeText, memory) != IntPtr.Zero;
            }
            finally
            {
                CloseClipboard();
            }
        }

        /// <summary>Another program holds the clipboard for a moment after a change, and one try loses to it.</summary>
        private static bool TryOpenClipboard()
        {
            for (var attempt = 0; attempt < 50; attempt++)
            {
                if (OpenClipboard(IntPtr.Zero))
                {
                    return true;
                }

                Thread.SpinWait(1000);
            }

            return false;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool OpenClipboard(IntPtr newOwner);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool EmptyClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetClipboardData(uint format, IntPtr memory);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalFree(IntPtr memory);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalLock(IntPtr memory);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalUnlock(IntPtr memory);
    }

    /// <summary>The production clipboard writer, so a test that writes through it exercises its condition and retries too.</summary>
    private static WindowsClipboardPaste.ClipboardWrite RealWrite(IntPtr window, string text, uint expected) =>
        WindowsClipboardPaste.UnmarkedClipboardWriter(window, text, expected);

    /// <summary>A stand-in for another app: each write runs on a thread of its own that stays alive until disposed, so the clipboard's owner stays that thread's window as it would for a running app.</summary>
    private sealed class ClipboardWriters : IDisposable
    {
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
        private readonly ManualResetEventSlim _release = new();
        private readonly List<Thread> _threads = [];

        private readonly List<ManualResetEventSlim> _done = [];
        private int _landed;
        private readonly System.Collections.Concurrent.ConcurrentQueue<long> _writeMilliseconds = new();

        /// <summary>How long each landed write took, start to finish; a write held up by a clipboard owner that is not answering takes as long as the owner is deaf.</summary>
        public long[] WriteMilliseconds => [.. _writeMilliseconds];

        /// <summary>Starts the write on a new thread and returns AT ONCE, as an app answering a keystroke does; true means it was started.</summary>
        /// <param name="afterWritten">Called on the writer's thread once the text is on the clipboard.</param>
        public bool StartWrite(string text, Action? afterWritten = null)
        {
            var done = new ManualResetEventSlim();
            var thread = new Thread(() =>
            {
                try
                {
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    System.Windows.Forms.Clipboard.SetDataObject(text, copy: true, retryTimes: 10, retryDelay: 50);
                    Interlocked.Increment(ref _landed);
                    _writeMilliseconds.Enqueue(clock.ElapsedMilliseconds);
                    afterWritten?.Invoke();
                }
                catch (ExternalException)
                {
                }

                done.Set();
                // deadline-fallback: released by Dispose; the deadline only bounds a test that never disposes.
                _release.Wait(Deadline);
            })
            {
                IsBackground = true,
            };
            thread.SetApartmentState(ApartmentState.STA);
            lock (_threads)
            {
                _threads.Add(thread);
                _done.Add(done);
            }

            thread.Start();
            return true;
        }

        /// <summary>Waits for every started write to finish, and says whether each one landed.</summary>
        public bool AllLanded()
        {
            ManualResetEventSlim[] pending;
            lock (_threads)
            {
                pending = [.. _done];
            }

            return pending.All(done => done.Wait(Deadline)) && Volatile.Read(ref _landed) == pending.Length;
        }

        public void Dispose()
        {
            _release.Set();
            lock (_threads)
            {
                foreach (var thread in _threads)
                {
                    thread.Join(Deadline);
                }
            }
        }
    }

    private sealed class ClipboardHolder : IDisposable
    {
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
        private readonly ManualResetEventSlim _opened = new();
        private readonly ManualResetEventSlim _release = new();
        private Thread? _thread;

        public bool Opened { get; private set; }

        /// <summary>Opens the clipboard on the holder's thread and returns once it is open (or could not be).</summary>
        public void Open()
        {
            _thread = new Thread(() =>
            {
                // With a window, as programs hold it: held with none, a reader that names none still gets in (#646).
                var window = new System.Windows.Forms.NativeWindow();
                window.CreateHandle(new System.Windows.Forms.CreateParams());
                Opened = OpenClipboard(window.Handle);
                _opened.Set();
                if (Opened)
                {
                    // deadline-fallback: released by Dispose; the deadline only bounds a test that never disposes.
                    _release.Wait(Deadline);
                    CloseClipboard();
                }

                window.DestroyHandle();
            })
            {
                IsBackground = true,
            };
            _thread.Start();
            if (!_opened.Wait(Deadline))
            {
                throw new TimeoutException("The clipboard holder did not report within its deadline.");
            }
        }

        public void Dispose()
        {
            _release.Set();
            _thread?.Join(Deadline);
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool OpenClipboard(IntPtr newOwner);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseClipboard();
    }

    /// <summary>An adapter whose context is a standard field that cannot be written directly and whose commit is the production paste with the given preflight.</summary>
    private sealed class ProductionPastingAdapter(
        Func<TextDeliveryRefusalReason> preflight,
        WindowsClipboardPaste.ClipboardTextWriter? writeText = null) : ITextTargetAdapter
    {
        public Task<TextCommitResult> CopyOnlyAsync(ProcessedText text, bool keepOutOfHistory, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<TargetContextResult> CaptureContextAsync(TargetWindowId target, TextDeliveryOptions options, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TargetContextResult(TargetContextStatus.Available, Context(target, "before", string.Empty, "after")));

        public Task<TextCommitResult> CommitAsync(TextCommitRequest request, CancellationToken cancellationToken = default) =>
            writeText is null
                ? WindowsClipboardPaste.PasteAsync(
                    request.Text.Text,
                    request.FallbackText.Text,
                    request.Options.RestoreClipboardAfterPaste,
                    () => WindowsTextTargetAdapter.GuardedPreflight(preflight),
                    cancellationToken)
                : WindowsClipboardPaste.PasteAsync(
                    request.Text.Text,
                    request.FallbackText.Text,
                    request.Options.RestoreClipboardAfterPaste,
                    () => WindowsTextTargetAdapter.GuardedPreflight(preflight),
                    writeText,
                    static () => throw new InvalidOperationException("this delivery must not paste"),
                    cancellationToken);
    }

    /// <summary>
    /// The desk's clipboard, every format copied through the production snapshot before a test
    /// touches it, and put back whole when the test ends - by the using, so on a failed assertion
    /// too. A capture that cannot copy every format refuses, and the test does not run against a
    /// clipboard it could not restore.
    /// </summary>
    internal sealed class ClipboardGuard : IDisposable
    {
        private readonly WindowsClipboardPaste.ClipboardSnapshot _snapshot;

        private ClipboardGuard(WindowsClipboardPaste.ClipboardSnapshot snapshot)
        {
            _snapshot = snapshot;
        }

        public static ClipboardGuard Capture()
        {
            var snapshot = OnSta(WindowsClipboardPaste.TrySnapshotClipboard);
            Assert.True(snapshot is not null, "the desk's clipboard could not be copied whole, so it was not touched");
            return new ClipboardGuard(snapshot!);
        }

        public static WindowsClipboardPaste.ClipboardSnapshot Snapshot() => OnSta(WindowsClipboardPaste.TrySnapshotClipboard)!;

        public static void SetPicture() => OnSta(static () =>
        {
            using var picture = new System.Drawing.Bitmap(8, 8);
            System.Windows.Forms.Clipboard.SetImage(picture);
            return true;
        });

        public static string? GetText() => OnSta(static () => System.Windows.Forms.Clipboard.ContainsText() ? System.Windows.Forms.Clipboard.GetText() : null);

        public static void SetText(string text) => OnSta(() =>
        {
            System.Windows.Forms.Clipboard.SetText(text);
            return true;
        });

        public static void Clear() => OnSta(static () =>
        {
            System.Windows.Forms.Clipboard.Clear();
            return true;
        });

        /// <summary>Whether the clipboard can be reached and copied whole from this session; a test that needs it is skipped otherwise.</summary>
        public static bool Available()
        {
            try
            {
                return OnSta(WindowsClipboardPaste.TrySnapshotClipboard) is not null;
            }
            catch (Exception exception) when (exception is ExternalException or InvalidOperationException or ThreadStateException)
            {
                return false;
            }
        }

        public void Dispose()
        {
            if (!OnSta(() => WindowsClipboardPaste.TryRestoreClipboard(_snapshot)))
            {
                throw new InvalidOperationException("The desk's clipboard could not be put back after the test.");
            }
        }

        public static T OnSta<T>(Func<T> operation)
        {
            T? result = default;
            Exception? failure = null;
            var thread = new Thread(() =>
            {
                try
                {
                    result = operation();
                }
                catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
                {
                    failure = exception;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (failure is not null)
            {
                throw failure;
            }

            return result!;
        }
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory.FullName;
    }

    [Fact]
    public async Task ADisposedProductionAdapterSurfacesItsDisposalNotAnAccessibilityFailure()
    {
        // THE PRODUCTION ADAPTER, DISPOSED, THEN ASKED. Its automation gate throws
        // ObjectDisposedException before any window is touched; the adapter used to swallow that as
        // "accessibility unavailable" through its InvalidOperationException arm. It escapes now, and
        // the delivery over it answers DeliveryDisposed with the words kept.
        var adapter = new WindowsTextTargetAdapter();
        adapter.Dispose();
        var target = new TargetWindowId(42, 7, "1.2.3");

        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            adapter.CaptureContextAsync(target, TextDeliveryOptions.Default));

        var delivery = new ContextAwareTextDelivery(adapter);
        var result = await delivery.DeliverAsync(new TextDeliveryRequest(
            new ProcessedText(new DictationSessionId(Guid.NewGuid()), "kept"),
            target,
            "en",
            TextDeliveryOptions.Default,
            SnippetExpanded: false));

        Assert.Equal(TextDeliveryRefusalReason.DeliveryDisposed, result.RefusalReason);
        Assert.Equal(new DeliveryFault(DeliveryStage.ContextCapture, DeliveryFaultKind.ObjectDisposed, nameof(ObjectDisposedException)), result.Fault);
        Assert.Equal("kept", delivery.RecoveryText?.Text);
    }

    [Fact]
    public void ClipboardSnapshotClonesKnownValuesAndRefusesUnknownReferences()
    {
        var bytes = new byte[] { 1, 2, 3 };

        var clonedBytes = Assert.IsType<byte[]>(
            WindowsClipboardPaste.CloneClipboardValue(bytes));

        Assert.Equal(bytes, clonedBytes);
        Assert.NotSame(bytes, clonedBytes);
        Assert.Equal("immutable", WindowsClipboardPaste.CloneClipboardValue("immutable"));
        Assert.Null(WindowsClipboardPaste.CloneClipboardValue(new object()));
    }

    [Fact]
    public void AClipboardStreamIsCopiedWholeOrTheSnapshotIsRefused()
    {
        // THE WHOLE VALUE OR NOTHING (plan-2 step 13, round five). A seekable stream standing past
        // its start is copied from the start and left where it stood; a stream that cannot seek
        // would be consumed by the copy, so it is refused; a stream that fails to read is refused
        // with its position put back. A refused value refuses the whole snapshot.
        using var seekable = new SeekableOnly([1, 2, 3, 4, 5]) { Position = 3 };
        var copy = Assert.IsType<MemoryStream>(WindowsClipboardPaste.CloneClipboardValue(seekable));
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, copy.ToArray());
        Assert.Equal(0, copy.Position);
        Assert.Equal(3, seekable.Position);

        using var forwardOnly = new ForwardOnly([1, 2, 3]);
        Assert.Null(WindowsClipboardPaste.CloneClipboardValue(forwardOnly));
        Assert.Equal(0, forwardOnly.Reads);

        using var failing = new SeekableOnly([1, 2, 3]) { Position = 2, FailReads = true };
        Assert.Null(WindowsClipboardPaste.CloneClipboardValue(failing));
        Assert.Equal(2, failing.Position);

        // A COPY THAT READ EVERYTHING AND THEN COULD NOT PUT THE STREAM BACK IS REFUSED TOO: the
        // clipboard's value has changed, and a snapshot taken then would not be the clipboard.
        using var stuck = new SeekableOnly([1, 2, 3]) { Position = 1, FailPositionRestoreAfterRead = true };
        Assert.Null(WindowsClipboardPaste.CloneClipboardValue(stuck));
        Assert.True(stuck.ReadToTheEnd, "the copy should have read the stream before the position failed to go back");
    }

    /// <summary>A stream that is not a MemoryStream: seekable, readable, and able to fail its reads on request.</summary>
    private sealed class SeekableOnly(byte[] bytes) : Stream
    {
        private readonly MemoryStream _inner = new(bytes);

        public bool FailReads { get; init; }

        /// <summary>When set, the position can be set to the start for the copy but refuses to go back afterwards.</summary>
        public bool FailPositionRestoreAfterRead { get; init; }

        public bool ReadToTheEnd { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set
            {
                if (FailPositionRestoreAfterRead && ReadToTheEnd)
                {
                    throw new IOException("the stream would not go back");
                }

                _inner.Position = value;
            }
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (FailReads)
            {
                throw new IOException("the stream would not read");
            }

            var read = _inner.Read(buffer, offset, count);
            ReadToTheEnd |= _inner.Position == _inner.Length;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>A stream that cannot seek: reading it consumes it, and the snapshot must not.</summary>
    private sealed class ForwardOnly(byte[] bytes) : Stream
    {
        private readonly MemoryStream _inner = new(bytes);

        public int Reads { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Reads++;
            return _inner.Read(buffer, offset, count);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    [Theory]
    [InlineData(0, 16_384)]
    [InlineData(4_097, 16_384)]
    [InlineData(256, 0)]
    [InlineData(256, 1_048_577)]
    public async Task DeliveryOptionsRejectUnboundedNativeReadsAndWrites(
        int contextWindowCharacters,
        int maximumDirectValueCharacters)
    {
        using var adapter = new WindowsTextTargetAdapter();
        var options = new TextDeliveryOptions(
            RestoreClipboardAfterPaste: true,
            contextWindowCharacters,
            maximumDirectValueCharacters);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            adapter.CaptureContextAsync(new TargetWindowId(1), options));
    }

    [Fact]
    public void SendInputLayoutMatchesTheWin64Abi()
    {
        Assert.Equal(8, IntPtr.Size);
        Assert.Equal(40, WindowsClipboardPaste.NativeInputSize);
        Assert.Equal(24, WindowsClipboardPaste.NativeKeyboardInputSize);
        Assert.Equal(4, WindowsClipboardPaste.NativeKeyboardFlagsOffset);
    }

    [Theory]
    [InlineData(TextTargetKind.Terminal, "safe command", TextDeliveryRefusalReason.None)]
    [InlineData(
        TextTargetKind.Terminal,
        "unsafe command\r\n",
        TextDeliveryRefusalReason.UnsafeMultilineTarget)]
    [InlineData(
        TextTargetKind.Game,
        "hello",
        TextDeliveryRefusalReason.UnsupportedTarget)]
    [InlineData(TextTargetKind.Browser, "hello", TextDeliveryRefusalReason.None)]
    public void CompatibilityPolicyRefusesOnlyPinnedUnsafeShapes(
        TextTargetKind kind,
        string text,
        TextDeliveryRefusalReason expected)
    {
        Assert.Equal(expected, WindowsTextTargetAdapter.CompatibilityRefusal(kind, text));
    }

    [Fact]
    public void CaretIdentityIncludesElementAndBoundedSeam()
    {
        var target = new TargetWindowId(42, 7, "1.2.3");
        var expected = Context(target, "left", "", "right");

        Assert.True(WindowsTextTargetAdapter.CaretUnchanged(
            expected,
            Context(target, "left", "", "right")));
        Assert.False(WindowsTextTargetAdapter.CaretUnchanged(
            expected,
            Context(target with { FocusedElementId = "9.9.9" }, "left", "", "right")));
        Assert.False(WindowsTextTargetAdapter.CaretUnchanged(
            expected,
            Context(target, "changed", "", "right")));
    }

    private static CaretContext Context(
        TargetWindowId target,
        string left,
        string selection,
        string right) => new(
        target,
        target.FocusedElementId!,
        TextTargetKind.StandardEdit,
        left,
        selection,
        right,
        LeftReachedDocumentStart: true,
        RightReachedDocumentEnd: true,
        HasTextContext: true,
        SupportsDirectValueWrite: true,
        DirectValueWriteAtEnd: true);

    [Fact]
    public void PreflightRefusalHonorsCheckCaretTextUnchangedFlag()
    {
        var target = new TargetWindowId(0x555, 77, "WindowsTerminal", "term-focus");
        var expected = Context(target, "hello ", string.Empty, string.Empty);
        var leftDrifted = new TargetContextResult(TargetContextStatus.Available, expected with { Left = "hello world " });
        var selectionDrifted = new TargetContextResult(TargetContextStatus.Available, expected with { Selection = "hello" });
        var rightRedrew = new TargetContextResult(TargetContextStatus.Available, expected with { Right = "status redraw " });

        Assert.Equal(
            TextDeliveryRefusalReason.TargetChanged,
            WindowsTextTargetAdapter.PreflightRefusal(leftDrifted, expected, checkCaretTextUnchanged: false));
        Assert.Equal(
            TextDeliveryRefusalReason.TargetChanged,
            WindowsTextTargetAdapter.PreflightRefusal(selectionDrifted, expected, checkCaretTextUnchanged: false));
        Assert.Equal(
            TextDeliveryRefusalReason.TargetChanged,
            WindowsTextTargetAdapter.PreflightRefusal(rightRedrew, expected, checkCaretTextUnchanged: true));
        Assert.Equal(
            TextDeliveryRefusalReason.None,
            WindowsTextTargetAdapter.PreflightRefusal(rightRedrew, expected, checkCaretTextUnchanged: false));
    }

    [Fact]
    public void EmptyOrMissingSelectionProducesAvailableEmptyContextWithoutUnsupportedTargetRefusal()
    {
        var target = new TargetWindowId(0x777, 88, "EXCEL", "excel-cell");
        var empty = WindowsTextDeliveryPolicy.EmptyContext(target, "excel-cell", TextTargetKind.Office);
        Assert.False(empty.HasTextContext);
        Assert.Equal(string.Empty, empty.Left);
        Assert.Equal(string.Empty, empty.Right);
        Assert.False(empty.SupportsDirectValueWrite);

        var adapterPath = Path.Combine(
            RepositoryRoot(),
            "src",
            "Production",
            "EnviousWispr.Services",
            "Input",
            "WindowsTextTargetAdapter.cs");
        var adapterSource = File.ReadAllText(adapterPath);
        Assert.Contains("if (caret is null || caret.NoSelection)", adapterSource, StringComparison.Ordinal);
        Assert.DoesNotContain("caret.NoSelection && targetKind != TextTargetKind.Terminal", adapterSource, StringComparison.Ordinal);
    }
}
