using Microsoft.CodeAnalysis;

namespace cs2r.Pipeline;

/// <summary>
///     Phase 4c (analysis) — whole-program fallibility solver.
///     C# fallibility is implicit (any method may throw); Rust makes it explicit in the
///     return type. This pass computes, by fixpoint over the call graph, exactly which
///     methods can fail, so <see cref="ResultLowering" /> can flip their signatures to
///     <c>Result&lt;T&gt;</c> and thread <c>?</c> through the call sites.
///     Seed:  a method whose body contains an (uncaught) <c>throw</c> is fallible.
///     Step:  a method that calls a fallible method is fallible.
///     try/catch absorption is a later phase; here every throw/call is treated as uncaught.
/// </summary>
internal static class FallibilityAnalysis
{
    public static HashSet<ISymbol> Run(IReadOnlyList<IrModule> modules)
    {
        var allFns = new List<IrFunction>();
        foreach (var m in modules)
        {
            foreach (var st in m.Structs) allFns.AddRange(st.Methods);

            allFns.AddRange(m.Functions);
        }

        var fallible = new HashSet<ISymbol>(SymbolEqualityComparer.Default);

        // Seed: any method that directly throws.
        foreach (var fn in allFns)
            if (fn.Symbol is not null && AnyThrow(fn.Body))
                fallible.Add(fn.Symbol);

        // Propagate up the call graph until no new method becomes fallible.
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var fn in allFns)
            {
                if (fn.Symbol is null || fallible.Contains(fn.Symbol)) continue;

                if (CallsFallible(fn.Body, fallible))
                {
                    fallible.Add(fn.Symbol);
                    changed = true;
                }
            }

            // A fallible method that IMPLEMENTS an interface member makes that interface member fallible
            // too — so a caller invoking it THROUGH the interface (`box_dyn.method()`) is itself marked
            // fallible on the next sweep and threads `?`. Mirrors ResultLowering wrapping the trait sig.
            foreach (var fn in allFns)
            {
                if (fn.Symbol is not IMethodSymbol { ContainingType: { } owner } ms || !fallible.Contains(ms))
                    continue;
                foreach (var iface in owner.AllInterfaces)
                foreach (var member in iface.GetMembers().OfType<IMethodSymbol>())
                    if (SymbolEqualityComparer.Default.Equals(owner.FindImplementationForInterfaceMember(member), ms)
                        && fallible.Add(member))
                        changed = true;
            }

            foreach (var fn in allFns)
            {
                if (fn.Symbol is not IMethodSymbol { ContainingType: { } implementationOwner } implementation
                    || fallible.Contains(implementation))
                    continue;

                foreach (var iface in implementationOwner.AllInterfaces)
                foreach (var member in iface.GetMembers().OfType<IMethodSymbol>())
                    if (fallible.Contains(member)
                        && SymbolEqualityComparer.Default.Equals(
                            implementationOwner.FindImplementationForInterfaceMember(member),
                            implementation))
                    {
                        fallible.Add(implementation);
                        changed = true;
                    }
            }
        }

        foreach (var fn in allFns)
            if (fn.Symbol is not null && fallible.Contains(fn.Symbol))
                fn.IsFallible = true;

        return fallible;
    }

    // ---- throw detection --------------------------------------------------

    private static bool AnyThrow(IReadOnlyList<IrStmt> body)
    {
        return body.Any(StmtThrows);
    }

    private static bool StmtThrows(IrStmt s)
    {
        return s switch
        {
            ThrowStmt => true,
            IfStmt i => i.Then.Any(StmtThrows) || (i.Else?.Any(StmtThrows) ?? false),
            WhileStmt w => w.Body.Any(StmtThrows),
            ForRangeStmt f => f.Body.Any(StmtThrows),
            ForEachStmt fe => fe.Body.Any(StmtThrows),
            MatchStmt ms => ms.Arms.Any(arm => arm.Body.Any(StmtThrows)),
            BlockStmt b => b.Stmts.Any(StmtThrows),
            // A try body's throws are caught by a general `catch` (absorbed); with typed-only catches an
            // uncaught type may still propagate. Catch handlers and `finally` always contribute.
            TryCatchStmt tc => (!tc.Catches.Any(c => c.Variant is null) && tc.Try.Any(StmtThrows))
                               || tc.Catches.Any(c => c.Handler.Any(StmtThrows))
                               || tc.Finally.Any(StmtThrows),
            _ => false
        };
    }

    // ---- fallible-call detection ------------------------------------------

    private static bool CallsFallible(IReadOnlyList<IrStmt> body, HashSet<ISymbol> fallible)
    {
        return body.Any(s => StmtCalls(s, fallible));
    }

    private static bool StmtCalls(IrStmt s, HashSet<ISymbol> f)
    {
        return s switch
        {
            LetStmt l => l.Init is not null && ExprCalls(l.Init, f),
            AssignStmt a => ExprCalls(a.Target, f) || ExprCalls(a.Value, f),
            ExprStmt e => ExprCalls(e.Expr, f),
            ReturnStmt r => r.Value is not null && ExprCalls(r.Value, f),
            IfStmt i => ExprCalls(i.Cond, f) || i.Then.Any(x => StmtCalls(x, f)) ||
                        (i.Else?.Any(x => StmtCalls(x, f)) ?? false),
            WhileStmt w => ExprCalls(w.Cond, f) || w.Body.Any(x => StmtCalls(x, f)),
            ForRangeStmt fr => ExprCalls(fr.Start, f) || ExprCalls(fr.End, f) || fr.Body.Any(x => StmtCalls(x, f)),
            ForEachStmt fe => ExprCalls(fe.Iter, f) || fe.Body.Any(x => StmtCalls(x, f)),
            MatchStmt ms => ExprCalls(ms.Scrutinee, f) ||
                            ms.Arms.Any(arm => arm.Body.Any(x => StmtCalls(x, f))),
            BlockStmt b => b.Stmts.Any(x => StmtCalls(x, f)),
            // A try body's fallible calls are caught by a general `catch` (absorbed); typed-only catches
            // may let an uncaught error propagate. Catch handlers and `finally` always contribute.
            TryCatchStmt tc => (!tc.Catches.Any(c => c.Variant is null) && tc.Try.Any(x => StmtCalls(x, f)))
                               || tc.Catches.Any(c => c.Handler.Any(x => StmtCalls(x, f)))
                               || tc.Finally.Any(x => StmtCalls(x, f)),
            ThrowStmt th => th.DynMessage is not null && ExprCalls(th.DynMessage, f),
            _ => false
        };
    }

    internal static bool ExprCalls(IrExpr e, HashSet<ISymbol> f)
    {
        return e switch
        {
            MethodCallExpr m => IsFallible(m.Symbol, f) || ExprCalls(m.Receiver, f) ||
                                m.Args.Any(a => ExprCalls(a, f)),
            CallExpr c => IsFallible(c.Symbol, f) ||
                          (c.Receiver is not null && ExprCalls(c.Receiver, f)) || c.Args.Any(a => ExprCalls(a, f)),
            NewExpr n => IsFallible(n.Symbol, f) || n.Args.Any(a => ExprCalls(a, f)),
            StructInitExpr si => si.Inits.Any(i => ExprCalls(i.Value, f)),
            BinaryExpr b => ExprCalls(b.Left, f) || ExprCalls(b.Right, f),
            UnaryExpr u => ExprCalls(u.Operand, f),
            CastExpr c => ExprCalls(c.Operand, f),
            LetCondExpr lc => ExprCalls(lc.Source, f),
            FieldAccess fa => ExprCalls(fa.Receiver, f),
            IndexAccess ix => ExprCalls(ix.Receiver, f) || ExprCalls(ix.Index, f),
            CondExpr cnd => ExprCalls(cnd.Cond, f) || ExprCalls(cnd.Then, f) || ExprCalls(cnd.Else, f),
            TupleExpr tp => tp.Items.Any(i => ExprCalls(i, f)),
            ArrayInitExpr ai => ai.Elems.Any(x => ExprCalls(x, f)),
            ArrayRepeatExpr ar => ExprCalls(ar.Value, f) || ExprCalls(ar.Count, f),
            MatchExpr me => ExprCalls(me.Scrutinee, f) ||
                            me.Arms.Any(arm => (arm.Guard is not null && ExprCalls(arm.Guard, f)) || ExprCalls(arm.Body, f)),
            BlockExpr be => be.Stmts.Any(x => StmtCalls(x, f)) || ExprCalls(be.Result, f),
            LetExpr le => ExprCalls(le.Init, f) || ExprCalls(le.Body, f),
            RangeExpr re => ExprCalls(re.Start, f) || ExprCalls(re.End, f),
            SliceExpr se => ExprCalls(se.Recv, f) ||
                            (se.Start is not null && ExprCalls(se.Start, f)) ||
                            (se.End is not null && ExprCalls(se.End, f)),
            SliceFromToExpr sf => ExprCalls(sf.Recv, f) || ExprCalls(sf.Start, f) || ExprCalls(sf.End, f),
            SliceRangeExpr sr => ExprCalls(sr.Recv, f) || ExprCalls(sr.End, f),
            ClosureExpr closure => ExprCalls(closure.Body, f),
            IntrinsicExpr ic => ic.Args.Any(a => ExprCalls(a, f)),
            // A fallible call inside a closure propagates to the closure's own Result, not to
            // the enclosing method, so it does NOT make the enclosing method fallible.
            _ => false
        };
    }

    private static bool IsFallible(IMethodSymbol? symbol, HashSet<ISymbol> fallible) =>
        symbol is not null && (fallible.Contains(symbol) || fallible.Contains(symbol.OriginalDefinition));
}