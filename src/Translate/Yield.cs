using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace cs2r.Pipeline;

internal sealed partial class Translate
{
    // Matches the supported lazy-sequence getter shape: a `get` accessor whose leading statements are
    // each either a top-level `yield return P` (a `prefix` value) or a local declaration (`hoisted`
    // state), followed by a terminal `while(true)` whose body contains EXACTLY one top-level
    // `yield return E` (no `yield break`, no nested yields). Splits the loop body into `pre`/`post`
    // around the yield. Anything else returns false (left as a gap note, never mistranslated).
    private static bool TryMatchYieldSequenceProperty(PropertyDeclarationSyntax prop,
        out List<ExpressionSyntax> prefix, out List<StatementSyntax> hoisted, out List<StatementSyntax> pre,
        out ExpressionSyntax yieldExpr, out List<StatementSyntax> post,
        out ExpressionSyntax? cond, out List<StatementSyntax> innerPre, out List<StatementSyntax> innerPost,
        out string? foreachVar, out ExpressionSyntax? foreachSrc, out ForStatementSyntax? forNode,
        out List<StatementSyntax>? flatBody)
    {
        prefix = new List<ExpressionSyntax>();
        hoisted = new List<StatementSyntax>();
        pre = new List<StatementSyntax>();
        post = new List<StatementSyntax>();
        yieldExpr = null!;
        cond = null;
        innerPre = new List<StatementSyntax>();
        innerPost = new List<StatementSyntax>();
        foreachVar = null;
        foreachSrc = null;
        forNode = null;
        flatBody = null;

        var getter = prop.AccessorList?.Accessors
            .FirstOrDefault(a => a.Kind() == SyntaxKind.GetAccessorDeclaration);
        if (getter?.Body is not { } body) return false;

        // A self-referential sequence (`new Self().Sequence...` inside its own getter) would lower to a
        // recursively-defined `impl Iterator` return type, which Rust cannot resolve (E0720). Bail, so it
        // stays a gap rather than emitting an opaque-type cycle.
        var selfType = prop.FirstAncestorOrSelf<TypeDeclarationSyntax>()?.Identifier.Text;
        if (selfType is not null && body.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
                .Any(oc => (oc.Type as IdentifierNameSyntax)?.Identifier.Text == selfType))
            return false;

        // No `yield break` anywhere (it would need a terminating branch we don't model).
        if (body.DescendantNodes().OfType<YieldStatementSyntax>()
            .Any(y => y.Kind() == SyntaxKind.YieldBreakStatement))
            return false;

        var stmts = body.Statements;
        if (stmts.Count == 0) return false;

        // The terminal statement is an infinite `while(true)` or `for(init; ; incr)` (both lower to a
        // `from_fn`), or a `foreach` over a source sequence (lazy `.map`). Anything else is a gap.
        var terminal = stmts.Last();
        var isForeach = terminal is ForEachStatementSyntax;
        var isInfiniteFor = terminal is ForStatementSyntax { Condition: null };
        if (!isForeach && !isInfiniteFor
                       && (terminal is not WhileStatementSyntax wlChk
                           || wlChk.Condition is not LiteralExpressionSyntax lit
                           || lit.Kind() != SyntaxKind.TrueLiteralExpression))
            return false;

        // Leading statements: each is a prefix `yield return E` or a hoisted local declaration; nothing
        // else (a leading `if`/loop with a yield needs resume-in-the-middle we don't model).
        for (var i = 0; i < stmts.Count - 1; i++)
            switch (stmts[i])
            {
                case YieldStatementSyntax { Expression: { } pe } ys when ys.Kind() == SyntaxKind.YieldReturnStatement:
                    prefix.Add(pe);
                    break;
                // A local declaration (`var queue = new Queue<..>()`) or a setup expression statement
                // (`queue.Enqueue(2)`) becomes once-run captured state, emitted above the `from_fn`. Both
                // run before the prefix yields are pulled, which is unobservable for pure setup (the
                // existing corpus only ever does state init here).
                case LocalDeclarationStatementSyntax:
                case ExpressionStatementSyntax:
                    hoisted.Add(stmts[i]);
                    break;
                default:
                    return false;
            }

        // Terminal `foreach(var x in SRC){ [pre]; yield return E; [post] }` -> lazy `SRC.map(..)`. The
        // yield must be a DIRECT statement of the foreach body (no nesting). A SINGLE conditional yield
        // (`if(cond){ ..yield.. }` with no `else`, plus statements that run every element) instead lowers
        // to `SRC.filter_map(..)`. Anything else (multiple yields / yields nested in loops) lowers to
        // `SRC.flat_map(..)` over the whole body (each `yield return E` -> `out.push(E)`).
        if (terminal is ForEachStatementSyntax fe)
        {
            var feYields = fe.DescendantNodes().OfType<YieldStatementSyntax>().ToList();
            if (feYields.Count == 0 || feYields.Any(y => y.Kind() != SyntaxKind.YieldReturnStatement
                                                         || y.Expression is null))
                return false;
            var feStmts = fe.Statement is BlockSyntax fb
                ? fb.Statements.ToList()
                : new List<StatementSyntax> { fe.Statement };
            foreachVar = fe.Identifier.Text;
            foreachSrc = fe.Expression;
            yieldExpr = feYields[0].Expression!;

            if (feYields.Count == 1)
            {
                var fyi = feStmts.FindIndex(s => s is YieldStatementSyntax);
                if (fyi >= 0)
                {
                    pre = feStmts.Take(fyi).ToList();
                    post = feStmts.Skip(fyi + 1).ToList();
                    return true;
                }

                // Conditional: the single yield sits inside one `if (cond) { ..; yield return E; .. }` (no
                // `else`) that is a direct statement of the foreach body. Statements before/after that `if`
                // run for every element; the if-body runs only when `cond` holds -> `.filter_map(..)`.
                var feIfi = feStmts.FindIndex(s => s is IfStatementSyntax { Else: null } ifs
                                                   && (ifs.Statement is BlockSyntax ib2
                                                       ? ib2.Statements.Any(x => x is YieldStatementSyntax)
                                                       : ifs.Statement is YieldStatementSyntax));
                if (feIfi >= 0)
                {
                    var feIf = (IfStatementSyntax)feStmts[feIfi];
                    var feIfBody = feIf.Statement is BlockSyntax ibody2
                        ? ibody2.Statements.ToList()
                        : new List<StatementSyntax> { feIf.Statement };
                    var feIyi = feIfBody.FindIndex(s => s is YieldStatementSyntax);
                    if (feIyi >= 0)
                    {
                        cond = feIf.Condition;
                        pre = feStmts.Take(feIfi).ToList();
                        post = feStmts.Skip(feIfi + 1).ToList();
                        innerPre = feIfBody.Take(feIyi).ToList();
                        innerPost = feIfBody.Skip(feIyi + 1).ToList();
                        return true;
                    }
                }
            }

            // Catch-all: multiple yields and/or yields nested inside loops -> `.flat_map`, materializing
            // each element's emissions into a `Vec` (`yield return E` -> `out.push(E)`).
            flatBody = feStmts;
            return true;
        }

        var wl = terminal as WhileStatementSyntax;
        if (terminal is ForStatementSyntax fs) forNode = fs;
        var loopBody = forNode is { } f ? f.Statement : wl!.Statement;

        // All yields in the loop must be `yield return E` (already no `yield break`).
        var loopYields = terminal.DescendantNodes().OfType<YieldStatementSyntax>().ToList();
        if (loopYields.Count == 0 || loopYields.Any(y => y.Kind() != SyntaxKind.YieldReturnStatement
                                                         || y.Expression is null))
            return false;
        yieldExpr = loopYields[0].Expression!;

        var loopStmts = loopBody is BlockSyntax blk
            ? blk.Statements.ToList()
            : new List<StatementSyntax> { loopBody };

        if (loopYields.Count == 1)
        {
            var yi = loopStmts.FindIndex(s => s is YieldStatementSyntax);
            if (yi >= 0)
            {
                // The yield is a DIRECT statement of the loop body (unconditional).
                pre = loopStmts.Take(yi).ToList();
                post = loopStmts.Skip(yi + 1).ToList();
                return true;
            }

            // Otherwise the single yield must sit inside one `if (cond) { ..; yield return E; .. }` (no
            // `else`) that is a direct statement of the loop body. Lowers to a `from_fn` whose internal
            // `loop` advances state every iteration and returns `Some(E)` only when `cond` holds.
            var ifi = loopStmts.FindIndex(s => s is IfStatementSyntax { Else: null } ifs
                                               && (ifs.Statement is BlockSyntax ib
                                                   ? ib.Statements.Any(x => x is YieldStatementSyntax)
                                                   : ifs.Statement is YieldStatementSyntax));
            if (ifi >= 0)
            {
                var ifStmt = (IfStatementSyntax)loopStmts[ifi];
                var ifBody = ifStmt.Statement is BlockSyntax ibody
                    ? ibody.Statements.ToList()
                    : new List<StatementSyntax> { ifStmt.Statement };
                var iyi = ifBody.FindIndex(s => s is YieldStatementSyntax);
                if (iyi >= 0)
                {
                    cond = ifStmt.Condition;
                    pre = loopStmts.Take(ifi).ToList();
                    post = loopStmts.Skip(ifi + 1).ToList();
                    innerPre = ifBody.Take(iyi).ToList();
                    innerPost = ifBody.Skip(iyi + 1).ToList();
                    return true;
                }
            }
        }

        // Catch-all for an infinite `while(true)`/`for(;;)` with MULTIPLE or nested yields: a buffered
        // generator. `flatBody` is the loop body (each `yield return E` -> `__pending.push_back(E)`); the
        // builder drains a `VecDeque` one outer-iteration at a time. `forNode` (if any) still supplies the
        // for-init state and incrementors.
        flatBody = loopStmts;
        return true;
    }

    // Emits the `from_fn` lazy-iterator getter for a matched sequence property. The hoisted declarations
    // become `let mut` state captured by the `move` closure; each call runs the loop body once, returning
    // `Some(E)` (post-yield statements advance the state). Any `prefix` yields become a leading `vec![..]`
    // chained ahead of the `from_fn` so they are produced first.
    private IrFunction BuildYieldSequenceGetter(string snake, IPropertySymbol? psym, RustType item,
        List<ExpressionSyntax> prefix, List<StatementSyntax> hoisted, List<StatementSyntax> pre,
        ExpressionSyntax yieldExpr, List<StatementSyntax> post,
        ExpressionSyntax? cond, List<StatementSyntax> innerPre, List<StatementSyntax> innerPost,
        string? foreachVar, ExpressionSyntax? foreachSrc, ForStatementSyntax? forNode,
        List<StatementSyntax>? flatBody)
    {
        var body = new List<IrStmt>();
        foreach (var h in hoisted)
        {
            var lowered = LowerStmt(h);
            body.Add(lowered is LetStmt ls ? ls with { Mutable = true } : lowered);
        }

        // A terminal `for(init; ; incr)` loop: its `init` declarations become `let mut` state persisting
        // across calls (hoisted above the `from_fn`), and its incrementors advance that state after each
        // yield. Both are lowered from in-tree nodes (the for-init declaration / incrementor expressions).
        if (forNode is { Declaration: { } fd })
        {
            var declTy = LowerType(_model.GetTypeInfo(fd.Type).Type);
            foreach (var v in fd.Variables)
                if (v.Initializer is { } init)
                    body.Add(new LetStmt(Naming.ToSnake(v.Identifier.Text), declTy, LowerExpr(init.Value), true));
        }

        var incStmts = forNode is null
            ? new List<IrStmt>()
            : forNode.Incrementors.Select(LowerExprStatement).ToList();

        // Terminal `foreach(var x in SRC){ pre; yield E; post }` -> `SRC.into_iter().map(move |x| {..})`.
        // `.into_iter()` is valid on both a `Vec` and an `impl Iterator` (identity for the latter), so a
        // source local typed as either works without tracking. Any `prefix` yields chain ahead.
        if (foreachSrc is not null)
        {
            var srcRust = RustCodeGen.RenderExpr(LowerExpr(foreachSrc));
            var fv = Naming.ToSnake(foreachVar!);
            if (flatBody is not null)
            {
                // Multiple / nested yields per element -> `SRC.into_iter().flat_map(move |x| { let mut
                // __out = Vec::new(); <body, each `yield return E` -> __out.push(E)>; __out })`.
                if (prefix.Count > 0)
                {
                    var parts = string.Join(", ", prefix.Select(p => RustCodeGen.RenderExpr(LowerExpr(p))));
                    body.Add(new RawStmt(
                        $"return vec![{parts}].into_iter().chain({srcRust}.into_iter().flat_map(move |{fv}| {{"));
                }
                else
                {
                    body.Add(new RawStmt($"return {srcRust}.into_iter().flat_map(move |{fv}| {{"));
                }

                body.Add(new RawStmt("let mut __out = Vec::new();"));
                EmitYieldBody(flatBody, body, item, "__out", "push");
                body.Add(new RawStmt("__out"));
                body.Add(new RawStmt(prefix.Count > 0 ? "}));" : "});"));

                return new IrFunction(snake, new List<IrParam>(), new ImplIteratorType(item), body)
                    { Self = SelfKind.Ref, IsPublic = true, Symbol = psym?.GetMethod };
            }

            if (cond is not null)
            {
                // `foreach(x in SRC){ [pre]; if(cond){ [innerPre]; yield E; [innerPost] } [post] }`
                // -> `SRC.into_iter().filter_map(move |x| { pre; let r = if cond { ..; Some(E) } else
                // { None }; post; r })`. `pre`/`post` advance per-element state every iteration; the
                // yielded value is `.clone()`d so post-yield mutation of the same state can't move it.
                if (prefix.Count > 0)
                {
                    var parts = string.Join(", ", prefix.Select(p => RustCodeGen.RenderExpr(LowerExpr(p))));
                    body.Add(new RawStmt(
                        $"return vec![{parts}].into_iter().chain({srcRust}.into_iter().filter_map(move |{fv}| {{"));
                }
                else
                {
                    body.Add(new RawStmt($"return {srcRust}.into_iter().filter_map(move |{fv}| {{"));
                }

                foreach (var p in pre) body.Add(LowerStmt(p));
                body.Add(new RawStmt($"let __ret = if {RustCodeGen.RenderExpr(LowerExpr(cond))} {{"));
                foreach (var p in innerPre) body.Add(LowerStmt(p));
                body.Add(new LetStmt("__r", item,
                    new MethodCallExpr(LowerExpr(yieldExpr), "clone", Array.Empty<IrExpr>(), null) { Type = item },
                    false));
                foreach (var p in innerPost) body.Add(LowerStmt(p));
                body.Add(new RawStmt("Some(__r)"));
                body.Add(new RawStmt("} else { None };"));
                foreach (var p in post) body.Add(LowerStmt(p));
                body.Add(new RawStmt("__ret"));
                body.Add(new RawStmt(prefix.Count > 0 ? "}));" : "});"));

                return new IrFunction(snake, new List<IrParam>(), new ImplIteratorType(item), body)
                    { Self = SelfKind.Ref, IsPublic = true, Symbol = psym?.GetMethod };
            }

            if (prefix.Count > 0)
            {
                var parts = string.Join(", ", prefix.Select(p => RustCodeGen.RenderExpr(LowerExpr(p))));
                body.Add(
                    new RawStmt($"return vec![{parts}].into_iter().chain({srcRust}.into_iter().map(move |{fv}| {{"));
            }
            else
            {
                body.Add(new RawStmt($"return {srcRust}.into_iter().map(move |{fv}| {{"));
            }

            foreach (var p in pre) body.Add(LowerStmt(p));
            body.Add(new LetStmt("__ret", item, LowerExpr(yieldExpr), false));
            foreach (var p in post) body.Add(LowerStmt(p));
            body.Add(new RawStmt("__ret"));
            body.Add(new RawStmt(prefix.Count > 0 ? "}));" : "});"));

            return new IrFunction(snake, new List<IrParam>(), new ImplIteratorType(item), body)
                { Self = SelfKind.Ref, IsPublic = true, Symbol = psym?.GetMethod };
        }

        // Buffered generator for an infinite `while(true)`/`for(;;)` with MULTIPLE or nested yields: drain
        // a `VecDeque` that is refilled by running ONE outer-iteration (pushing each `yield return E` via
        // `push_back`) whenever it runs dry. `forNode` state (`let mut` above) + incrementors advance it.
        if (flatBody is not null)
        {
            body.Add(new RawStmt(
                "let mut __pending: std::collections::VecDeque<_> = std::collections::VecDeque::new();"));
            if (prefix.Count > 0)
            {
                var parts = string.Join(", ", prefix.Select(p => RustCodeGen.RenderExpr(LowerExpr(p))));
                body.Add(new RawStmt($"return vec![{parts}].into_iter().chain(::std::iter::from_fn(move || {{"));
            }
            else
            {
                body.Add(new RawStmt("return ::std::iter::from_fn(move || {"));
            }

            body.Add(new RawStmt("while __pending.is_empty() {"));
            EmitYieldBody(flatBody, body, item, "__pending", "push_back");
            body.AddRange(incStmts);
            body.Add(new RawStmt("}"));
            body.Add(new RawStmt("__pending.pop_front()"));
            body.Add(new RawStmt(prefix.Count > 0 ? "}));" : "});"));

            return new IrFunction(snake, new List<IrParam>(), new ImplIteratorType(item), body)
                { Self = SelfKind.Ref, IsPublic = true, Symbol = psym?.GetMethod };
        }

        if (prefix.Count > 0)
        {
            var parts = string.Join(", ", prefix.Select(p => RustCodeGen.RenderExpr(LowerExpr(p))));
            body.Add(new RawStmt($"return vec![{parts}].into_iter().chain(::std::iter::from_fn(move || {{"));
        }
        else
        {
            body.Add(new RawStmt("return ::std::iter::from_fn(move || {"));
        }

        if (cond is null)
        {
            // Unconditional yield: one loop body per call.
            foreach (var p in pre) body.Add(LowerStmt(p));
            body.Add(new LetStmt("__ret", item, LowerExpr(yieldExpr), false));
            foreach (var p in post) body.Add(LowerStmt(p));
            body.AddRange(incStmts);
            body.Add(new RawStmt("Some(__ret)"));
        }
        else
        {
            // Conditional yield: spin an internal `loop`, advancing state each iteration, and
            // return `Some(E)` only on the iteration where `cond` holds. Post-`if` statements run
            // in BOTH the yielding branch (before returning) and the non-yielding branch.
            body.Add(new RawStmt("loop {"));
            foreach (var p in pre) body.Add(LowerStmt(p));
            body.Add(new RawStmt($"if {RustCodeGen.RenderExpr(LowerExpr(cond))} {{"));
            foreach (var p in innerPre) body.Add(LowerStmt(p));
            body.Add(new LetStmt("__ret", item, LowerExpr(yieldExpr), false));
            foreach (var p in innerPost) body.Add(LowerStmt(p));
            foreach (var p in post) body.Add(LowerStmt(p));
            body.AddRange(incStmts);
            body.Add(new RawStmt("return Some(__ret);"));
            body.Add(new RawStmt("}"));
            foreach (var p in post) body.Add(LowerStmt(p));
            body.AddRange(incStmts);
            body.Add(new RawStmt("}"));
        }

        body.Add(new RawStmt(prefix.Count > 0 ? "}));" : "});"));

        return new IrFunction(snake, new List<IrParam>(), new ImplIteratorType(item), body)
            { Self = SelfKind.Ref, IsPublic = true, Symbol = psym?.GetMethod };
    }

    // Lowers a generator body for the `flat_map` path: each `yield return E` becomes `__out.push(E)`,
    // and `for`/`while`/`if`/blocks are re-emitted as Rust control flow with their inner yields rewritten
    // the same way. All nodes are in-tree (no SyntaxFactory). Any other statement lowers normally; an
    // unsupported construct gap-notes through `LowerStmt`/`LowerExpr`, triggering the caller's rollback.
    private void EmitYieldBody(IEnumerable<StatementSyntax> stmts, List<IrStmt> body, RustType item,
        string sink, string pushMethod)
    {
        foreach (var s in stmts)
            switch (s)
            {
                case YieldStatementSyntax { Expression: { } ye }:
                    body.Add(new ExprStmt(new MethodCallExpr(new LocalRef(sink), pushMethod,
                        new List<IrExpr> { LowerExpr(ye) }, null)));
                    break;
                case BlockSyntax blk:
                    EmitYieldBody(blk.Statements, body, item, sink, pushMethod);
                    break;
                case ForStatementSyntax fs:
                {
                    // `for(init; cond; incr) body` -> `init; while cond { body; incr; }`.
                    if (fs.Declaration is { } fd)
                    {
                        var declTy = LowerType(_model.GetTypeInfo(fd.Type).Type);
                        foreach (var v in fd.Variables)
                            if (v.Initializer is { } init)
                                body.Add(new LetStmt(Naming.ToSnake(v.Identifier.Text), declTy,
                                    LowerExpr(init.Value), true));
                    }

                    foreach (var ie in fs.Initializers) body.Add(LowerExprStatement(ie));
                    var condR = fs.Condition is { } c ? RustCodeGen.RenderExpr(LowerExpr(c)) : "true";
                    body.Add(new RawStmt($"while {condR} {{"));
                    EmitYieldBody(
                        fs.Statement is BlockSyntax fbk ? fbk.Statements : new[] { fs.Statement }, body, item, sink,
                        pushMethod);
                    foreach (var inc in fs.Incrementors) body.Add(LowerExprStatement(inc));
                    body.Add(new RawStmt("}"));
                    break;
                }
                case ForEachStatementSyntax fes:
                    // `foreach(x in SRC) body` -> `for x in SRC.into_iter() { body }`.
                    body.Add(new RawStmt(
                        $"for {Naming.ToSnake(fes.Identifier.Text)} in {RustCodeGen.RenderExpr(LowerExpr(fes.Expression))}.into_iter() {{"));
                    EmitYieldBody(
                        fes.Statement is BlockSyntax febk ? febk.Statements : new[] { fes.Statement }, body, item, sink,
                        pushMethod);
                    body.Add(new RawStmt("}"));
                    break;
                case WhileStatementSyntax ws:
                    body.Add(new RawStmt($"while {RustCodeGen.RenderExpr(LowerExpr(ws.Condition))} {{"));
                    EmitYieldBody(
                        ws.Statement is BlockSyntax wbk ? wbk.Statements : new[] { ws.Statement }, body, item, sink,
                        pushMethod);
                    body.Add(new RawStmt("}"));
                    break;
                case IfStatementSyntax ifs:
                    body.Add(new RawStmt($"if {RustCodeGen.RenderExpr(LowerExpr(ifs.Condition))} {{"));
                    EmitYieldBody(
                        ifs.Statement is BlockSyntax ibk ? ibk.Statements : new[] { ifs.Statement }, body, item, sink,
                        pushMethod);
                    if (ifs.Else is { } els)
                    {
                        body.Add(new RawStmt("} else {"));
                        EmitYieldBody(
                            els.Statement is BlockSyntax ebk ? ebk.Statements : new[] { els.Statement }, body, item,
                            sink, pushMethod);
                    }

                    body.Add(new RawStmt("}"));
                    break;
                default:
                    body.Add(LowerStmt(s));
                    break;
            }
    }
}