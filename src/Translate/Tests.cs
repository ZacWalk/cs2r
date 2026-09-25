using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace cs2r.Pipeline;

internal sealed partial class Translate
{
    // Maps an NUnit (`Assert.That` / `Assert.AreEqual` / ...) or FluentAssertions
    // (`x.Should().Be(y)`) assertion to the matching Rust macro (`assert_eq!` / `assert!`),
    // represented as a receiver-less <see cref="CallExpr"/> whose callee is the macro name.
    private bool TryLowerAssert(InvocationExpressionSyntax inv, out IrExpr? result)
    {
        result = null;
        if (inv.Expression is not MemberAccessExpressionSyntax ma) return false;

        IrExpr Eq(IrExpr a, IrExpr b)
        {
            return new CallExpr("assert_eq!", new List<IrExpr> { a, b }) { Type = UnitType.Instance };
        }

        IrExpr Ne(IrExpr a, IrExpr b)
        {
            return new CallExpr("assert_ne!", new List<IrExpr> { a, b }) { Type = UnitType.Instance };
        }

        IrExpr True(IrExpr a)
        {
            return new CallExpr("assert!", new List<IrExpr> { a }) { Type = UnitType.Instance };
        }

        IrExpr False(IrExpr a)
        {
            return new CallExpr("assert!", new List<IrExpr> { new UnaryExpr("!", a) }) { Type = UnitType.Instance };
        }

        IrExpr Rel(IrExpr a, string op, IrExpr b)
        {
            return new CallExpr("assert!", new List<IrExpr> { new BinaryExpr(op, a, b) }) { Type = UnitType.Instance };
        }

        // NUnit classic / constraint model: `Assert.<Member>(...)`.
        if (ma.Expression is IdentifierNameSyntax { Identifier.Text: "Assert" })
        {
            var a = inv.ArgumentList.Arguments;
            switch (ma.Name.Identifier.Text)
            {
                case "That" when a.Count >= 2:
                    result = LowerThatConstraint(LowerExpr(a[0].Expression), a[1].Expression);
                    return result is not null;
                case "AreEqual" when a.Count == 2 || (a.Count == 3 && IsStringArg(a[2].Expression)):
                    result = Eq(LowerExpr(a[1].Expression), LowerExpr(a[0].Expression));
                    return true;
                case "AreEqual" when a.Count >= 3:
                    return false;
                case "AreNotEqual" when a.Count == 2 || (a.Count == 3 && IsStringArg(a[2].Expression)):
                    result = Ne(LowerExpr(a[1].Expression), LowerExpr(a[0].Expression));
                    return true;
                case "AreNotEqual" when a.Count >= 3:
                    return false;
                case "IsTrue" or "True" when a.Count >= 1:
                    result = True(LowerExpr(a[0].Expression));
                    return true;
                case "IsFalse" or "False" when a.Count >= 1:
                    result = False(LowerExpr(a[0].Expression));
                    return true;
                case "IsNull" or "Null" when a.Count >= 1:
                    result = True(new MethodCallExpr(LowerExpr(a[0].Expression), "is_none", Array.Empty<IrExpr>(), null)
                        { Type = PrimType.Bool });
                    return true;
                case "IsNotNull" or "NotNull" when a.Count >= 1:
                    result = True(new MethodCallExpr(LowerExpr(a[0].Expression), "is_some", Array.Empty<IrExpr>(), null)
                        { Type = PrimType.Bool });
                    return true;
                default:
                    return false;
            }
        }

        // FluentAssertions: `<subject>.Should().<Be|BeTrue|...>(<arg>)`.
        if (ma.Expression is InvocationExpressionSyntax shouldInv
            && shouldInv.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "Should" } shouldMa)
        {
            var subject = LowerExpr(shouldMa.Expression);
            var a = inv.ArgumentList.Arguments;

            IrExpr Arg()
            {
                return LowerExpr(a[0].Expression);
            }

            result = ma.Name.Identifier.Text switch
            {
                "Be" when a.Count >= 1 => Eq(subject, Arg()),
                "NotBe" when a.Count >= 1 => Ne(subject, Arg()),
                "BeTrue" => True(subject),
                "BeFalse" => False(subject),
                "BeGreaterThan" when a.Count >= 1 => Rel(subject, ">", Arg()),
                "BeLessThan" when a.Count >= 1 => Rel(subject, "<", Arg()),
                "BeGreaterThanOrEqualTo" when a.Count >= 1 => Rel(subject, ">=", Arg()),
                "BeLessThanOrEqualTo" when a.Count >= 1 => Rel(subject, "<=", Arg()),
                _ => null
            };
            return result is not null;
        }

        return false;
    }

    // An NUnit `Assert.That(actual, <constraint>)` constraint expression -> the matching macro.
    private IrExpr? LowerThatConstraint(IrExpr actual, ExpressionSyntax constraint)
    {
        IrExpr Macro(string name, IrExpr arg)
        {
            return new CallExpr(name, new List<IrExpr> { arg }) { Type = UnitType.Instance };
        }

        // `Is.EqualTo(x)` / `Is.GreaterThan(x)` / `Is.Not.EqualTo(x)` (single-arg constraint calls).
        if (constraint is InvocationExpressionSyntax ci
            && ci.Expression is MemberAccessExpressionSyntax cm
            && ci.ArgumentList.Arguments.Count == 1)
        {
            var val = LowerExpr(ci.ArgumentList.Arguments[0].Expression);
            var negated = cm.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "Not" };
            return cm.Name.Identifier.Text switch
            {
                "EqualTo" when negated => new CallExpr("assert_ne!", new List<IrExpr> { actual, val })
                    { Type = UnitType.Instance },
                "EqualTo" => new CallExpr("assert_eq!", new List<IrExpr> { actual, val }) { Type = UnitType.Instance },
                "GreaterThan" => Macro("assert!", new BinaryExpr(">", actual, val)),
                "LessThan" => Macro("assert!", new BinaryExpr("<", actual, val)),
                "GreaterThanOrEqualTo" => Macro("assert!", new BinaryExpr(">=", actual, val)),
                "LessThanOrEqualTo" => Macro("assert!", new BinaryExpr("<=", actual, val)),
                _ => null
            };
        }

        // `Is.True` / `Is.False` (member-access constraints).
        if (constraint is MemberAccessExpressionSyntax mm)
            return mm.Name.Identifier.Text switch
            {
                "True" => Macro("assert!", actual),
                "False" => Macro("assert!", new UnaryExpr("!", actual)),
                _ => null
            };

        return null;
    }

    // True if an invocation is an assertion call we recognize by SHAPE -- the NUnit `Assert.*`
    // family (incl. ClassicAssert/StringAssert/CollectionAssert/Assume/Warn) or a FluentAssertions
    // `<subject>.Should().<matcher>(...)` chain. Used to NOTE-and-skip assertion forms we can't map,
    // so an unmapped assert is attributed to its test method rather than corrupting the whole file.
    private static bool IsAssertionCall(InvocationExpressionSyntax inv)
    {
        if (inv.Expression is not MemberAccessExpressionSyntax ma) return false;

        if (ma.Expression is IdentifierNameSyntax id
            && id.Identifier.Text is "Assert" or "ClassicAssert" or "StringAssert" or "CollectionAssert" or "Assume"
                or "Warn")
            return true;

        // FluentAssertions: `<subject>.Should().<matcher>(...)`.
        return ma.Expression is InvocationExpressionSyntax shouldInv
               && shouldInv.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "Should" };
    }

    /// <summary>True if a method carries an NUnit/xUnit test attribute we port to a Rust `#[test]`.</summary>
    public static bool IsTestMethod(MethodDeclarationSyntax m)
    {
        return m.AttributeLists.SelectMany(al => al.Attributes).Any(at => TestAttrNames.Contains(AttrShortName(at)));
    }

    public static bool IsIgnoredTest(MethodDeclarationSyntax method) =>
        method.AttributeLists.SelectMany(list => list.Attributes)
            .Any(attribute => AttrShortName(attribute) is "Ignore" or "Ignored" or "Explicit")
        || method.Ancestors().OfType<TypeDeclarationSyntax>()
            .Any(type => type.AttributeLists.SelectMany(list => list.Attributes)
                .Any(attribute => AttrShortName(attribute) is "Ignore" or "Ignored" or "Explicit"));

    public static bool IsFixtureLifecycleMethod(MethodDeclarationSyntax method) =>
        method.AttributeLists.SelectMany(list => list.Attributes)
            .Any(attribute => AttrShortName(attribute)
                is "SetUp" or "OneTimeSetUp" or "TearDown" or "OneTimeTearDown");

    private bool IsStringArg(ExpressionSyntax expression) =>
        _model.GetTypeInfo(expression).Type?.SpecialType == SpecialType.System_String;

    private static string AttrShortName(AttributeSyntax at)
    {
        var n = at.Name is QualifiedNameSyntax q ? q.Right.Identifier.Text : at.Name.ToString();
        return n.EndsWith("Attribute", StringComparison.Ordinal) ? n[..^"Attribute".Length] : n;
    }

    /// <summary>
    ///     Lowers an NUnit test method to one Rust <c>#[test]</c> function — or, for a method
    ///     carrying several <c>[TestCase(...)]</c> attributes, one function per case (with the
    ///     case's positional arguments bound to the method's parameters as <c>let</c> locals).
    /// </summary>
    public IEnumerable<IrFunction> LowerTestMethods(MethodDeclarationSyntax m)
    {
        var baseName = Naming.ToSnake(m.Identifier.Text);
        var cases = m.AttributeLists.SelectMany(al => al.Attributes)
            .Where(at => AttrShortName(at) == "TestCase" && at.ArgumentList is not null)
            .ToList();

        if (cases.Count == 0)
        {
            // A parameterized [Test]/[Theory] whose arguments come from NUnit value providers
            // ([Values]/[Range]/[Random]/[TestCaseSource]) rather than [TestCase]. For the
            // `[Random(min,max,count)] int x` form we can bind each parameter to one faithful
            // sample (`let x = rng_range_i32(min, max);`): these are property tests whose assertion
            // holds for any input, so a single random sample is a correct (if narrower) port.
            // Anything we can't bind is NOTE-and-skipped so the porter drops just this method.
            if (m.ParameterList.Parameters.Count > 0)
            {
                if (TryBindValueProviders(m, out var binds))
                {
                    yield return LowerTestBody(m, baseName, null, binds);
                    yield break;
                }

                Notes.Add($"test: parameterized test without [TestCase] values `{Trunc(m.Identifier.Text)}`");
                yield break;
            }

            yield return LowerTestBody(m, baseName, null);
        }
        else
        {
            for (var i = 0; i < cases.Count; i++)
                yield return LowerTestBody(m, $"{baseName}_case{i + 1}", cases[i].ArgumentList);
        }
    }

    // Attempts to bind every parameter of a value-provider test to one representative sample,
    // returning the `let` bindings. Only the `[Random(min, max, count, ...)] int x` form is
    // supported (mapped to `let x = rng_range_i32(min, max);`); any other provider or a non-int
    // parameter makes the whole method un-bindable so it is NOTE-skipped by the caller.
    private bool TryBindValueProviders(MethodDeclarationSyntax m, out List<IrStmt> binds)
    {
        binds = new List<IrStmt>();
        foreach (var p in m.ParameterList.Parameters)
        {
            var random = p.AttributeLists.SelectMany(al => al.Attributes)
                .FirstOrDefault(at => AttrShortName(at) == "Random");
            if (random?.ArgumentList is null) return false;

            var positional = random.ArgumentList.Arguments.Where(a => a.NameEquals is null).ToList();
            if (positional.Count < 2) return false; // need at least (min, max)

            var pty = LowerType(_model.GetTypeInfo(p.Type!).Type);
            if (pty is not PrimType { Name: "i32" }) return false; // rng_range_i32 yields i32

            var min = LowerExpr(positional[0].Expression);
            var max = LowerExpr(positional[1].Expression);
            binds.Add(new LetStmt(Naming.ToSnake(p.Identifier.Text), pty,
                new CallExpr("rng_range_i32", new List<IrExpr> { min, max }) { Type = pty }, false));
        }

        return binds.Count > 0;
    }

    private IrFunction LowerTestBody(MethodDeclarationSyntax m, string fnName, AttributeArgumentListSyntax? caseArgs,
        List<IrStmt>? paramBinds = null)
    {
        var sym = _model.GetDeclaredSymbol(m);
        var isThrows = TryGetThrowsCall(m, out var throwExpr, out var throwVariant);
        var body = new List<IrStmt>();
        IrExpr? expected = null;

        // Value-provider parameters (`[Random(min,max,count)] int x`) bound to one sample each.
        if (paramBinds is not null) body.AddRange(paramBinds);

        // Bind a [TestCase]'s positional args to the method's parameters as `let` locals,
        // and capture any `ExpectedResult = x` as the value the method's return is asserted against.
        if (caseArgs is not null)
        {
            var pars = m.ParameterList.Parameters;
            var positional = caseArgs.Arguments.Where(a => a.NameEquals is null).ToList();
            for (var i = 0; i < pars.Count && i < positional.Count; i++)
            {
                var pty = LowerType(_model.GetTypeInfo(pars[i].Type!).Type);
                body.Add(new LetStmt(Naming.ToSnake(pars[i].Identifier.Text), pty, LowerExpr(positional[i].Expression),
                    false));
            }

            var exp = caseArgs.Arguments
                .FirstOrDefault(a => a.NameEquals?.Name.Identifier.Text == "ExpectedResult");
            if (exp is not null) expected = LowerExpr(exp.Expression);
        }

        // NUnit fixture: emit the class's field initializers + [SetUp] body as `let mut` locals so
        // the ported test (a free fn) has the instance state it references.
        if (_fixtureFields.Count != 0 || _fixtureSetup.Count != 0) EmitFixturePrelude(body);

        if (isThrows)
        {
            // `Assert.Throws<T>(() => Foo(x))` -> assert the (fallible) call returns `Err(Error::T(..))`.
            // C# exceptions lower to `Result`, so the call yields an `Err` rather than panicking.
            if (throwExpr is not null)
            {
                // Emit the test's setup statements (local decls etc.) so the throwing call's operands
                // are in scope, then the `matches!` assertion on the call. We DROP the assertion
                // statement and any `Action act = () => ...` lambda local (it becomes the throwing call).
                if (m.Body is not null)
                    foreach (var s in m.Body.Statements)
                    {
                        if (IsThrowAssertionStmt(s) || IsThrowLambdaLocalDecl(s)) continue;
                        body.Add(LowerStmt(s));
                    }

                var matches = new CallExpr("matches!", new List<IrExpr>
                {
                    LowerExpr(throwExpr),
                    new RawExpr($"Err(Error::{throwVariant}(_))")
                }) { Type = PrimType.Bool };
                body.Add(new ExprStmt(new CallExpr("assert!", new List<IrExpr> { matches })
                    { Type = UnitType.Instance }));
            }
            else
                // A block-bodied or otherwise unresolved `Assert.Throws<T>(() => { ... })` -- we can't
                // tell WHICH statement throws (often NUnit Assert.Pass/SuccessException via an event
                // handler, not a direct call). NOTE-and-skip so this becomes a skipped test rather than
                // an assertion that never sees the error.
            {
                Notes.Add($"test: unresolved Assert.Throws body `{Trunc(m.Identifier.Text)}`");
            }
        }
        else if (m.Body is not null)
        {
            foreach (var s in m.Body.Statements) body.Add(AssertReturn(LowerStmt(s), expected));
        }
        else if (m.ExpressionBody is not null)
        {
            var e = LowerExpr(m.ExpressionBody.Expression);
            body.Add(expected is not null ? AssertEq(e, expected) : new ExprStmt(e));
        }

        return new IrFunction(fnName, Array.Empty<IrParam>(), UnitType.Instance, body)
        {
            Self = SelfKind.None,
            IsPublic = false,
            // An `Assert.Throws` test inspects the returned `Err` itself, so it must NOT be flipped to a
            // fallible `Result` fn (which would `?`-propagate the error out); a null symbol keeps the
            // fallibility solver from marking it, so the `matches!(call, Err(..))` call stays unwrapped.
            Symbol = isThrows ? null : sym,
            Attributes = new[] { "#[test]" }
        };
    }

    // For an `[TestCase(..., ExpectedResult = e)]` method, a `return v;` asserts `v == e`.
    private IrStmt AssertReturn(IrStmt s, IrExpr? expected)
    {
        return expected is not null && s is ReturnStmt { Value: not null } r ? AssertEq(r.Value, expected) : s;
    }

    private static IrStmt AssertEq(IrExpr value, IrExpr expected)
    {
        return new ExprStmt(new CallExpr("assert_eq!", new List<IrExpr> { value, expected })
            { Type = UnitType.Instance });
    }

    // Records a test class's fixture so its [Test] methods (ported as free fns) can reproduce the
    // instance state they reference: instance-field initializers + the [SetUp] body become `let mut`
    // locals, and references to those fields resolve to those locals instead of `self.field`.
    public void SetTestFixture(TypeDeclarationSyntax cls)
    {
        _fixtureFields = new HashSet<string>(StringComparer.Ordinal);
        _fixtureInits = new List<(string, ExpressionSyntax)>();
        _fixtureSetup = new List<StatementSyntax>();

        foreach (var fd in cls.Members.OfType<FieldDeclarationSyntax>())
        {
            if (fd.Modifiers.Any(mm => mm.Text is "static" or "const")) continue;

            foreach (var v in fd.Declaration.Variables)
                if (v.Initializer is not null)
                {
                    var snake = Naming.ToSnake(v.Identifier.Text);
                    _fixtureInits.Add((snake, v.Initializer.Value));
                    _fixtureFields.Add(snake);
                }
        }

        var setups = cls.Members.OfType<MethodDeclarationSyntax>()
            .Where(method => method.AttributeLists.SelectMany(list => list.Attributes)
                .Any(attribute => AttrShortName(attribute) is "SetUp" or "OneTimeSetUp"))
            .ToList();
        foreach (var setup in setups.Where(method => method.Body is not null))
        {
            var statements = setup.Body!.Statements.ToList();
            _fixtureSetup.AddRange(statements);
            foreach (var st in statements)
                if (st is ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax asn }
                    && FixtureAssignTarget(asn.Left) is string fld)
                    _fixtureFields.Add(fld);
        }

        if (cls.Members.OfType<MethodDeclarationSyntax>().Any(method =>
                method.AttributeLists.SelectMany(list => list.Attributes)
                    .Any(attribute => AttrShortName(attribute) is "TearDown" or "OneTimeTearDown")))
            Notes.Add("test: fixture teardown is not ported");
    }

    // The snake field name an assignment targets, if its LHS is a non-static instance field.
    private string? FixtureAssignTarget(ExpressionSyntax left)
    {
        return _model.GetSymbolInfo(left).Symbol is IFieldSymbol { IsStatic: false, IsConst: false } f
            ? Naming.ToSnake(f.Name)
            : null;
    }

    // Emits the fixture prelude (field initializers, then the [SetUp] body) into a test body. A
    // field's FIRST assignment becomes its `let mut` declaration; later writes are plain assignments.
    private void EmitFixturePrelude(List<IrStmt> body)
    {
        var declared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (snake, init) in _fixtureInits)
            if (declared.Add(snake))
            {
                var v = LowerExpr(init);
                body.Add(new LetStmt(snake, v.Type, v, true));
            }

        foreach (var st in _fixtureSetup)
            if (st is ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax asn }
                && asn.OperatorToken.Text == "="
                && FixtureAssignTarget(asn.Left) is string fld && declared.Add(fld))
            {
                var v = LowerExpr(asn.Right);
                body.Add(new LetStmt(fld, v.Type, v, true));
            }
            else
            {
                body.Add(LowerStmt(st));
            }
    }

    // A statement that holds the `Assert.Throws<T>(...)` / `act.Should().Throw<T>()` assertion -- we
    // replace it with the bare throwing call (asserted by `#[should_panic]`), so it is not re-lowered.
    private static bool IsThrowAssertionStmt(StatementSyntax s)
    {
        return s.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
            .Any(i => IsAssertThrows(i) || IsFluentThrow(i, out _));
    }

    // An `Action act = () => ...` / `Func<...> f = () => ...` local whose lambda is the throwing call;
    // it becomes the bare call, so its declaration is dropped (avoids an unused/borrowing closure).
    private static bool IsThrowLambdaLocalDecl(StatementSyntax s)
    {
        return s is LocalDeclarationStatementSyntax l && l.Declaration.Variables.Any(v =>
            v.Initializer?.Value is ParenthesizedLambdaExpressionSyntax or SimpleLambdaExpressionSyntax);
    }

    // Detects an `Assert.Throws<T>(...)` (NUnit) or `act.Should().Throw<T>()` (FluentAssertions)
    // test and resolves the call expected to panic (inline lambda, local function, or `Action` local).
    private bool TryGetThrowsCall(MethodDeclarationSyntax m, out ExpressionSyntax? call, out string variant)
    {
        call = null;
        variant = "Other";
        foreach (var inv in m.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (IsAssertThrows(inv))
            {
                call = ResolveThrowingExpr(m, inv.ArgumentList.Arguments.FirstOrDefault()?.Expression);
                variant = ThrowsVariant(inv);
                return true;
            }

            if (IsFluentThrow(inv, out var subject))
            {
                call = ResolveThrowingExpr(m, subject);
                variant = ThrowsVariant(inv);
                return true;
            }
        }

        return false;
    }

    // The `Error` variant an `Assert.Throws<TException>` / `.Should().Throw<TException>()` expects,
    // matching the variant `ResultLowering` emits for `throw new TException(..)` (strip namespace +
    // the `Exception` suffix; `Exception`/none -> `Other`).
    private static string ThrowsVariant(InvocationExpressionSyntax inv)
    {
        foreach (var name in inv.DescendantNodes().OfType<GenericNameSyntax>())
            if (name.Identifier.Text is "Throws" or "Catch" or "Throw" or "ThrowExactly"
                && name.TypeArgumentList.Arguments.Count == 1)
                return ExceptionVariantName(name.TypeArgumentList.Arguments[0].ToString());

        return "Other";
    }

    private static string ExceptionVariantName(string typeName)
    {
        var name = typeName;
        var dot = name.LastIndexOf('.');
        if (dot >= 0) name = name[(dot + 1)..];
        const string suffix = "Exception";
        if (name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.Ordinal))
            name = name[..^suffix.Length];
        return name.Length == 0 || name == "Exception" ? "Other" : name;
    }

    private static ExpressionSyntax? ResolveThrowingExpr(MethodDeclarationSyntax m, ExpressionSyntax? arg)
    {
        return arg switch
        {
            ParenthesizedLambdaExpressionSyntax lam => lam.ExpressionBody,
            SimpleLambdaExpressionSyntax lam => lam.ExpressionBody,
            IdentifierNameSyntax id => FindLocalFunctionExpr(m, id.Identifier.Text) ??
                                       FindLocalLambdaExpr(m, id.Identifier.Text),
            _ => arg
        };
    }

    private static bool IsAssertThrows(InvocationExpressionSyntax inv)
    {
        return inv.Expression is MemberAccessExpressionSyntax ma
               && ma.Expression is IdentifierNameSyntax { Identifier.Text: "Assert" }
               && ma.Name.Identifier.Text is "Throws" or "Catch";
    }

    private static bool IsFluentThrow(InvocationExpressionSyntax inv, out ExpressionSyntax? subject)
    {
        subject = null;
        if (inv.Expression is MemberAccessExpressionSyntax ma
            && ma.Name.Identifier.Text is "Throw" or "ThrowExactly"
            && ma.Expression is InvocationExpressionSyntax shouldInv
            && shouldInv.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "Should" } shouldMa)
        {
            subject = shouldMa.Expression;
            return true;
        }

        return false;
    }

    private static ExpressionSyntax? FindLocalFunctionExpr(MethodDeclarationSyntax m, string name)
    {
        return m.DescendantNodes().OfType<LocalFunctionStatementSyntax>()
            .FirstOrDefault(f => f.Identifier.Text == name)?.ExpressionBody?.Expression;
    }

    private static ExpressionSyntax? FindLocalLambdaExpr(MethodDeclarationSyntax m, string name)
    {
        foreach (var local in m.DescendantNodes().OfType<LocalDeclarationStatementSyntax>())
        foreach (var v in local.Declaration.Variables)
            if (v.Identifier.Text == name && v.Initializer?.Value is LambdaExpressionSyntax lam)
                return lam.ExpressionBody;

        return null;
    }
}