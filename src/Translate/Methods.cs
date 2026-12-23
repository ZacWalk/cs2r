using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace cs2r.Pipeline;

internal sealed partial class Translate
{
    public IrFunction LowerMethod(MethodDeclarationSyntax m)
    {
        return LowerMethod(m, Array.Empty<string>(), EmptyConstraints);
    }

    public IrFunction LowerMethod(MethodDeclarationSyntax m, IReadOnlyList<string> movableClassParams,
        IReadOnlyDictionary<string, string> classConstraints)
    {
        var sym = _model.GetDeclaredSymbol(m);
        var ps = new List<IrParam>();
        _iterLocals.Clear();
        _optionLocals.Clear();
        _nonNullableParams.Clear();
        var preludeComparer = ImplementsPreludeComparer(sym);
        foreach (var p in m.ParameterList.Parameters)
        {
            var pSym = _model.GetDeclaredSymbol(p);
            var pType = DeclaredParameterType(pSym,
                LowerType(pSym?.Type ?? _model.GetTypeInfo(p.Type!).Type));

            // The `object?` param of an `Equals(object?)` override has no Rust `object` counterpart;
            // in our object-free model the only value that can reach it is the concrete enclosing
            // type, so type it as that type (`&Self` after borrow analysis). The body's
            // `obj is T other` self-downcast is then vacuously true (see LowerBinary).
            if (sym is { IsOverride: true, Name: "Equals" }
                && pSym is { Type.SpecialType: SpecialType.System_Object })
                pType = LowerType(sym.ContainingType);

            // A prelude comparer impl (`IComparer<T>.Compare`, `IEqualityComparer<T>.Equals/...`) must
            // match the trait's non-null element params, so drop the BCL's nullable `T?` wrapper. The
            // body's `param is null` guard is then dead code (the ref always exists) — tracked here so
            // the is-pattern lowering folds it to `false` instead of `is_none()` on a non-Option value.
            if (preludeComparer && pType is OptionType stripped)
            {
                pType = stripped.Inner;
                _nonNullableParams.Add(Naming.ToSnake(p.Identifier.Text));
            }

            ps.Add(new IrParam(Naming.ToSnake(p.Identifier.Text), pType)
            {
                ByRef = pSym?.RefKind is RefKind.Ref or RefKind.Out
            });
        }

        // Register + hoist any local functions BEFORE lowering the body, so their call sites (and the
        // hoisted bodies' recursive self-calls) resolve to the lifted associated fn.
        RegisterLocalFunctions(m);

        var ret = sym is null || sym.ReturnsVoid
            ? UnitType.Instance
            : DeclaredReturnType(sym, LowerType(sym.ReturnType));

        // A `yield`-based iterator is lowered EAGERLY: the body builds a Vec (`__yield`) and returns it.
        // Identical results for finite, side-effect-order-independent sequences (the algorithm corpus).
        var isYield = m.Body is not null && m.Body.DescendantNodes().OfType<YieldStatementSyntax>().Any();
        var savedYieldVar = _yieldVar;
        if (isYield)
        {
            var elem = sym?.ReturnType is INamedTypeSymbol { TypeArguments.Length: > 0 } en
                ? LowerType(en.TypeArguments[0])
                : UnitType.Instance;
            ret = new VecType(elem);
            _yieldVar = "__yield";
        }

        var body = new List<IrStmt>();
        if (m.Body is not null)
            foreach (var s in m.Body.Statements)
                body.Add(LowerStmt(s));
        else if (m.ExpressionBody is not null)
            // A void expression-bodied method (`void Foo() => list.Add(x);` / `=> field = null;`) is a
            // STATEMENT, not a returned value — lowering it as `return <expr>` would gap on assignments
            // and mis-type void invocations. Non-void bodies still `return` their value.
            body.Add(sym is not null && sym.ReturnsVoid
                ? LowerExprStatement(m.ExpressionBody.Expression)
                : new ReturnStmt(LowerExpr(m.ExpressionBody.Expression)));
        else
        {
            // A bodyless method — a P/Invoke `extern` (DllImport) or other native binding with no C#
            // body. There is no portable Rust equivalent, so emit a diverging `todo!()` stub: the
            // signature still type-checks (a bare `{}` would be `()` vs the declared return type), and the
            // gap note records that the native call was dropped.
            Notes.Add($"decl: extern/native method `{m.Identifier.Text}`");
            body.Add(new RawStmt("todo!(/* UNMAPPED: extern/native method body */);"));
        }

        if (isYield)
        {
            // `let mut __yield = Vec::new(); <body>; return __yield;` (element type inferred from pushes
            // and the `Vec<T>` return type).
            body.Insert(0,
                new LetStmt("__yield", ret, new CallExpr("Vec::new", new List<IrExpr>()) { Type = ret }, true));
            body.Add(new ReturnStmt(new LocalRef("__yield") { Type = ret }));
            _yieldVar = savedYieldVar;
        }

        // Collapse the temp-variable swap idiom (`t = a[i]; a[i] = a[j]; a[j] = t;`) into `a.swap(i, j)`
        // everywhere in the body — the element-by-element form moves non-Copy `T` out of the Vec (E0507).
        body = RewriteTempSwaps(body);

        // Type params on this method = its own generics, plus any field-unused CLASS param it
        // references in its signature (moved off the struct). Bounds come from both `where` clauses.
        var allConstraints = MergeConstraints(classConstraints, ExtractConstraints(m.ConstraintClauses));
        var typeParams = TypeParamNames(m.TypeParameterList).Select(p => WithBound(p, allConstraints)).ToList();
        foreach (var p in movableClassParams)
            if (ps.Any(par => RustTypeUsesParam(par.Type, p)) || RustTypeUsesParam(ret, p))
                typeParams.Add(WithBound(p, allConstraints));

        _localFns.Clear();
        _inlineLocalFns.Clear();

        if (ret is OptionType) body = CoerceReturns(body, ret);

        var isStatic = sym?.IsStatic ?? m.Modifiers.Any(SyntaxKind.StaticKeyword);
        return new IrFunction(MethodName(sym, Naming.ToSnake(m.Identifier.Text)), ps, ret, body)
        {
            Self = isStatic ? SelfKind.None : SelfKind.Ref, // refined by MutabilityAnalysis
            IsPublic = sym?.DeclaredAccessibility != Accessibility.Private,
            Symbol = sym,
            TypeParams = typeParams
        };
    }

    // Pre-pass: lift every TOP-LEVEL, instance-state-free local function in `m` to a static associated
    // fn (added to `_pendingHoisted`) and record it in `_localFns` so call sites can be rewritten. Bails
    // (leaving the existing gap note) for any local fn that is nested in another local fn or that touches
    // `this`/an instance member — keeping v1 correct rather than risking a mistranslation.
    private void RegisterLocalFunctions(MethodDeclarationSyntax m)
    {
        if (m.Body is null) return;
        var lfs = m.Body.DescendantNodes().OfType<LocalFunctionStatementSyntax>().ToList();
        if (lfs.Count == 0) return;

        foreach (var lf in lfs)
        {
            if (lf.Ancestors().OfType<LocalFunctionStatementSyntax>().Any()) return; // nested-in-lf
            if (_model.GetDeclaredSymbol(lf) is not IMethodSymbol) return;
            // A lf that touches instance state can't be STATIC-hoisted; it is only handled if it is
            // inlinable (expression-bodied, no params) -> otherwise keep the v1 gap for the whole method.
            if (AccessesInstanceState(lf) && !IsInlinableLocalFn(lf)) return;
        }

        foreach (var lf in lfs)
        {
            var lfSym = _model.GetDeclaredSymbol(lf)!;
            if (AccessesInstanceState(lf))
            {
                _inlineLocalFns[lfSym] = lf.ExpressionBody!.Expression;
                continue;
            }

            _localFns[lfSym] = new LocalFnInfo(Naming.ToSnake(lf.Identifier.Text), ComputeCaptures(lf, lfSym));
        }

        foreach (var lf in lfs)
        {
            var lfSym = _model.GetDeclaredSymbol(lf)!;
            if (_localFns.TryGetValue(lfSym, out var info))
                _pendingHoisted.Add(LowerLocalFunction(lf, lfSym, info));
        }
    }

    // An expression-bodied local fn with NO parameters can be inlined verbatim at each call site (its
    // captured enclosing locals/params and `self` are all still in scope there), so an instance-state
    // access is fine. Params would require arg substitution, so those still bail.
    private static bool IsInlinableLocalFn(LocalFunctionStatementSyntax lf)
    {
        return lf is { ExpressionBody: not null, Body: null } && lf.ParameterList.Parameters.Count == 0;
    }

    // True if the local function reads/writes `this`, `base`, or any instance field/property/method of
    // the enclosing type (which a STATIC hoist could not reach without an explicit `self` thread).
    private bool AccessesInstanceState(LocalFunctionStatementSyntax lf)
    {
        foreach (var node in lf.DescendantNodes())
        {
            if (node is ThisExpressionSyntax or BaseExpressionSyntax) return true;
            if (node is IdentifierNameSyntax idn)
            {
                // Only an UNQUALIFIED reference is implicit-`this`; the `.Name` of a member access
                // (`node.Left`) is a member of that receiver, not of the enclosing instance.
                if (idn.Parent is MemberAccessExpressionSyntax ma && ma.Name == idn) continue;
                var s = _model.GetSymbolInfo(idn).Symbol;
                if (s is IFieldSymbol { IsStatic: false } or IPropertySymbol { IsStatic: false }) return true;
                if (s is IMethodSymbol { IsStatic: false, MethodKind: MethodKind.Ordinary }) return true;
            }
        }

        return false;
    }

    // Enclosing locals/params referenced inside the local fn, in first-use order. A `Copy` value read
    // (never mutated) is threaded by value; everything else by reference (`&mut` if mutated).
    private IReadOnlyList<LfCapture> ComputeCaptures(LocalFunctionStatementSyntax lf, IMethodSymbol lfSym)
    {
        var body = (SyntaxNode?)lf.Body ?? lf.ExpressionBody;
        var order = new List<LfCapture>();
        if (body is null) return order;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var idn in body.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            var s = _model.GetSymbolInfo(idn).Symbol;
            if (s is not (ILocalSymbol or IParameterSymbol)) continue;
            if (SymbolEqualityComparer.Default.Equals(s.ContainingSymbol, lfSym)) continue; // lf's own

            var snake = Naming.ToSnake(idn.Identifier.Text);
            if (!seen.Add(snake)) continue;

            var declType = s switch
            {
                ILocalSymbol ls => ls.Type,
                IParameterSymbol ps => ps.Type,
                _ => null
            };
            var rust = LowerType(declType);
            var mut = IsCapturedMutated(body, s);
            var byRef = rust is not PrimType || mut;
            order.Add(new LfCapture(snake, s, rust, byRef, mut));
        }

        return order;
    }

    private bool IsCapturedMutated(SyntaxNode body, ISymbol sym)
    {
        bool Refers(ExpressionSyntax e)
        {
            return SymbolEqualityComparer.Default.Equals(_model.GetSymbolInfo(e).Symbol, sym);
        }

        foreach (var node in body.DescendantNodes())
            switch (node)
            {
                case AssignmentExpressionSyntax asg when Refers(asg.Left):
                    return true;
                case PrefixUnaryExpressionSyntax pre
                    when pre.IsKind(SyntaxKind.PreIncrementExpression)
                         || pre.IsKind(SyntaxKind.PreDecrementExpression):
                    if (Refers(pre.Operand)) return true;
                    break;
                case PostfixUnaryExpressionSyntax post
                    when post.IsKind(SyntaxKind.PostIncrementExpression)
                         || post.IsKind(SyntaxKind.PostDecrementExpression):
                    if (Refers(post.Operand)) return true;
                    break;
                case InvocationExpressionSyntax inv
                    when inv.Expression is MemberAccessExpressionSyntax ma
                         && Refers(ma.Expression) && IsMutatingMethodName(ma.Name.Identifier.Text):
                    return true;
            }

        return false;
    }

    private static bool IsMutatingMethodName(string n)
    {
        return n is "Add" or "AddRange" or "Insert" or "Remove" or "RemoveAt" or "Clear" or "Push" or "Pop"
            or "Enqueue" or "Dequeue" or "Sort" or "Reverse" or "AddFirst" or "AddLast" or "Append";
    }

    // Lower a local function to a static associated fn: its own params, then the captured params.
    private IrFunction LowerLocalFunction(LocalFunctionStatementSyntax lf, IMethodSymbol lfSym, LocalFnInfo info)
    {
        var ps = new List<IrParam>();
        foreach (var p in lf.ParameterList.Parameters)
            ps.Add(new IrParam(Naming.ToSnake(p.Identifier.Text), LowerType(_model.GetTypeInfo(p.Type!).Type)));
        foreach (var c in info.Captures)
            ps.Add(new IrParam(c.Name, c.Type));

        var ret = lfSym.ReturnsVoid ? UnitType.Instance : LowerType(lfSym.ReturnType);

        var saved = new HashSet<string>(_activeCaptureRefs, StringComparer.Ordinal);
        _activeCaptureRefs.Clear();
        foreach (var c in info.Captures)
            if (c.ByRef)
                _activeCaptureRefs.Add(c.Name);

        var body = new List<IrStmt>();
        if (lf.Body is not null)
            foreach (var s in lf.Body.Statements)
                body.Add(LowerStmt(s));
        else if (lf.ExpressionBody is not null)
            body.Add(lfSym.ReturnsVoid
                ? LowerExprStatement(lf.ExpressionBody.Expression)
                : new ReturnStmt(LowerExpr(lf.ExpressionBody.Expression)));

        _activeCaptureRefs.Clear();
        foreach (var n in saved) _activeCaptureRefs.Add(n);

        return new IrFunction(info.Name, ps, ret, body)
        {
            Self = SelfKind.None,
            IsPublic = false,
            Symbol = lfSym,
            TypeParams = TypeParamNames(lf.TypeParameterList).Select(p => WithBound(p, EmptyConstraints)).ToList()
        };
    }

    // A call to a hoisted local fn -> `Self::name(<args>, <capture args>)`. Capture args carry their own
    // explicit borrow (so the generic arg-borrow pass leaves them alone): an owned local is `&mut x`/`&x`,
    // while a capture already in scope as a reference (a recursive call) reborrows as `&mut *x`/`&*x`.
    private IrExpr LowerLocalFnCall(InvocationExpressionSyntax inv, LocalFnInfo info, RustType t)
    {
        var args = inv.ArgumentList.Arguments.Select(a => LowerExpr(a.Expression)).ToList();
        foreach (var c in info.Captures) args.Add(BuildCaptureArg(c));
        var sym = _model.GetSymbolInfo(inv).Symbol as IMethodSymbol;
        return new CallExpr($"Self::{info.Name}", args) { Type = t, Symbol = sym };
    }

    private IrExpr BuildCaptureArg(LfCapture c)
    {
        IrExpr baseRef = c.Symbol is IParameterSymbol
            ? new ParamRef(c.Name) { Type = c.Type }
            : new LocalRef(c.Name) { Type = c.Type };

        if (!c.ByRef) return baseRef; // Copy, by value

        var op = c.Mut ? "&mut " : "&";
        return _activeCaptureRefs.Contains(c.Name)
            ? new UnaryExpr(op, new UnaryExpr("*", baseRef)) // reborrow `&mut *x`
            : new UnaryExpr(op, baseRef); // borrow owned `&mut x`
    }

    // ---- Statements -------------------------------------------------------
}