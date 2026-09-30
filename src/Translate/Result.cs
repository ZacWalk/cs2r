using Microsoft.CodeAnalysis;

namespace cs2r.Pipeline;

/// <summary>
///     Phase 4c (rewrite) — lowers C# exceptions to idiomatic Rust <c>Result</c>:
///     <list type="bullet">
///         <item>a fallible method's return type <c>R</c> becomes <c>Result&lt;R&gt;</c>,</item>
///         <item><c>throw new XException(msg)</c> becomes <c>return Err(Error::X(msg))</c>,</item>
///         <item><c>return x;</c> becomes <c>return Ok(x);</c> (a void tail becomes <c>return Ok(());</c>),</item>
///         <item>a call to a fallible method is propagated with <c>?</c> (<see cref="TryExpr" />).</item>
///     </list>
///     Runs AFTER the ownership / smart-pointer passes, so the <c>Ok</c>/<c>Err</c>/<c>?</c>
///     wrappers it introduces are seen only by the code generator. Returns the set of
///     <c>Error</c> variants emitted, so the driver can declare the crate-wide <c>enum Error</c>.
/// </summary>
internal static class ResultLowering
{
    private static List<string>? _activeGaps;

    public static IReadOnlyCollection<string> Run(IReadOnlyList<IrModule> modules,
        HashSet<ISymbol>? fallibleSymbols = null)
    {
        // Set of methods proven fallible (keyed by symbol) — drives `?` insertion. Seeded with the
        // whole-program fallibility set (which also includes interface members whose implementation is
        // fallible, so a call THROUGH the interface is threaded), then unioned with any Ir-level flags.
        var fallible = fallibleSymbols is null
            ? new HashSet<ISymbol>(SymbolEqualityComparer.Default)
            : new HashSet<ISymbol>(fallibleSymbols, SymbolEqualityComparer.Default);
        foreach (var m in modules)
        {
            foreach (var st in m.Structs)
            foreach (var fn in st.Methods)
                if (fn.IsFallible && fn.Symbol is not null)
                    fallible.Add(fn.Symbol);

            foreach (var fn in m.Functions)
                if (fn.IsFallible && fn.Symbol is not null)
                    fallible.Add(fn.Symbol);
        }

        var variants = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var m in modules)
        {
            foreach (var st in m.Structs)
                for (var i = 0; i < st.Methods.Count; i++)
                    if (st.Methods[i].IsFallible || ContainsTryCatch(st.Methods[i].Body))
                        st.Methods[i] = LowerFn(st.Methods[i], fallible, variants);

            for (var i = 0; i < m.Functions.Count; i++)
                if (m.Functions[i].IsFallible || ContainsTryCatch(m.Functions[i].Body))
                    m.Functions[i] = LowerFn(m.Functions[i], fallible, variants);
        }

        // Fallback variant for rethrow / non-typed throws. A `try` with only a `finally` creates no variant
        // but still renders a `Result`-returning closure, so it needs the error type too.
        if (variants.Count > 0
            || modules.SelectMany(m => m.Structs.SelectMany(st => st.Methods).Concat(m.Functions))
                .Any(fn => ContainsTryCatch(fn.Body)))
            variants.Add("Other");

        return variants;
    }

    // A method must be Result-processed if it can fail OR merely contains a try/catch (whose try body is
    // rewritten into a `Result`-returning closure even when the method itself never fails).
    private static bool ContainsTryCatch(IReadOnlyList<IrStmt> body) => body.Any(StmtHasTryCatch);

    private static bool StmtHasTryCatch(IrStmt s) => s switch
    {
        TryCatchStmt => true,
        IfStmt i => i.Then.Any(StmtHasTryCatch) || (i.Else?.Any(StmtHasTryCatch) ?? false),
        WhileStmt w => w.Body.Any(StmtHasTryCatch),
        ForRangeStmt fr => fr.Body.Any(StmtHasTryCatch),
        ForEachStmt fe => fe.Body.Any(StmtHasTryCatch),
        BlockStmt b => b.Stmts.Any(StmtHasTryCatch),
        MatchStmt m => m.Arms.Any(arm => arm.Body.Any(StmtHasTryCatch)),
        _ => false
    };

    private static IrFunction LowerFn(IrFunction fn, HashSet<ISymbol> fallible, SortedSet<string> variants)
    {
        _activeGaps = fn.Gaps;
        // A fallible fn runs its whole body in a `Result` context (returns -> Ok, throws -> Err, fallible
        // calls -> `?`); a non-fallible fn that only holds a try/catch keeps its signature — but its
        // try body still becomes a `Result`-returning closure, so the try body is rewritten in-context.
        var resultCtx = fn.IsFallible;
        var body = fn.Body.Select(s => RewriteStmt(s, fallible, variants, resultCtx)).ToList();
        if (!fn.IsFallible) return fn with { Body = body };

        if (fn.ReturnType is UnitType && body.LastOrDefault() is not ReturnStmt)
            body.Add(new ReturnStmt(OkValue(null))); // `return Ok(());`

        return fn with { Body = body, ReturnType = new ResultType(fn.ReturnType) };
    }

    // ---- statement rewriting ----------------------------------------------

    private static IrStmt RewriteStmt(IrStmt s, HashSet<ISymbol> f, SortedSet<string> variants, bool resultCtx)
    {
        switch (s)
        {
            case ThrowStmt th:
                // In a Result context a throw returns an Err; outside one (a non-fallible fn's top level,
                // which the analysis proved has no escaping throw) it is left untouched.
                return resultCtx
                    ? new ReturnStmt(new CallExpr("Err", new[] { BuildError(th, variants) }))
                    : th;

            case ReturnStmt r:
                return resultCtx
                    ? new ReturnStmt(OkValue(r.Value is null ? null : Wrap(r.Value, f)))
                    : r with { Value = r.Value is null ? null : Wrap(r.Value, f) };

            case LetStmt let:
                return let with { Init = let.Init is null ? null : Wrap(let.Init, f) };

            case AssignStmt a:
                return a with { Value = Wrap(a.Value, f) };

            case ExprStmt e:
                return e with { Expr = Wrap(e.Expr, f) };

            case IfStmt i:
                return i with
                {
                    Cond = Wrap(i.Cond, f),
                    Then = i.Then.Select(x => RewriteStmt(x, f, variants, resultCtx)).ToList(),
                    Else = i.Else?.Select(x => RewriteStmt(x, f, variants, resultCtx)).ToList()
                };

            case WhileStmt w:
                return w with
                {
                    Cond = Wrap(w.Cond, f), Body = w.Body.Select(x => RewriteStmt(x, f, variants, resultCtx)).ToList()
                };

            case ForRangeStmt fr:
                return fr with
                {
                    Start = Wrap(fr.Start, f),
                    End = Wrap(fr.End, f),
                    Body = fr.Body.Select(x => RewriteStmt(x, f, variants, resultCtx)).ToList()
                };

            case ForEachStmt fe:
                return fe with
                {
                    Iter = Wrap(fe.Iter, f), Body = fe.Body.Select(x => RewriteStmt(x, f, variants, resultCtx)).ToList()
                };

            case BlockStmt blk:
                return blk with { Stmts = blk.Stmts.Select(x => RewriteStmt(x, f, variants, resultCtx)).ToList() };
            case MatchStmt ms:
                return ms with
                {
                    Scrutinee = Wrap(ms.Scrutinee, f),
                    Arms = ms.Arms
                        .Select(arm => arm with
                        {
                            Body = arm.Body.Select(x => RewriteStmt(x, f, variants, resultCtx)).ToList()
                        })
                        .ToList()
                };

            // A try body runs inside a `Result`-returning closure -> always a Result context. The catch
            // handlers and `finally` run in the enclosing method's context. `MethodFallible` records
            // whether the method returns `Result` (so codegen knows whether the `Ok` arm returns a bare
            // value or `Ok(value)`, and whether to emit an uncaught-error rethrow arm).
            case TryCatchStmt tc:
                // A typed `catch (E)` references `Error::E` even if no local `throw` creates it, so
                // register those variants too (else the match arm names a nonexistent variant).
                foreach (var c in tc.Catches)
                    if (c.Variant is not null)
                        variants.Add(c.Variant);

                return tc with
                {
                    Try = tc.Try.Select(x => RewriteStmt(x, f, variants, true)).ToList(),
                    Catches = tc.Catches
                        .Select(c => c with
                        {
                            Handler = c.Handler.Select(x => RewriteStmt(x, f, variants, resultCtx)).ToList()
                        })
                        .ToList(),
                    Finally = tc.Finally.Select(x => RewriteStmt(x, f, variants, resultCtx)).ToList(),
                    MethodFallible = resultCtx
                };

            default:
                return s;
        }
    }

    // ---- expression rewriting (wrap fallible calls with `?`) --------------

    private static IrExpr Wrap(IrExpr e, HashSet<ISymbol> f)
    {
        switch (e)
        {
            case MethodCallExpr m:
            {
                var rewritten = m with
                {
                    Receiver = Wrap(m.Receiver, f), Args = m.Args.Select(a => Wrap(a, f)).ToList()
                };
                return IsFallible(m.Symbol, f)
                    ? new TryExpr(rewritten) { Type = m.Type }
                    : rewritten;
            }

            case CallExpr c:
            {
                var rewritten = c with
                {
                    Receiver = c.Receiver is null ? null : Wrap(c.Receiver, f),
                    Args = c.Args.Select(a => Wrap(a, f)).ToList()
                };
                return IsFallible(c.Symbol, f)
                    ? new TryExpr(rewritten) { Type = c.Type }
                    : rewritten;
            }

            case NewExpr n:
            {
                var rewritten = n with { Args = n.Args.Select(a => Wrap(a, f)).ToList() };
                return IsFallible(n.Symbol, f)
                    ? new TryExpr(rewritten) { Type = n.Type }
                    : rewritten;
            }

            case StructInitExpr si:
                return si with { Inits = si.Inits.Select(p => (p.Field, Wrap(p.Value, f))).ToList() };

            case BinaryExpr b:
                return b with { Left = Wrap(b.Left, f), Right = Wrap(b.Right, f) };

            case UnaryExpr u:
                return u with { Operand = Wrap(u.Operand, f) };

            case CastExpr cast:
                return cast with { Operand = Wrap(cast.Operand, f) };

            case LetCondExpr lc:
                return lc with { Source = Wrap(lc.Source, f) };

            case FieldAccess fa:
                return fa with { Receiver = Wrap(fa.Receiver, f) };

            case IndexAccess ix:
                return ix with { Receiver = Wrap(ix.Receiver, f), Index = Wrap(ix.Index, f) };

            case CondExpr cnd:
                return cnd with { Cond = Wrap(cnd.Cond, f), Then = Wrap(cnd.Then, f), Else = Wrap(cnd.Else, f) };

            case TupleExpr tp:
                return tp with { Items = tp.Items.Select(x => Wrap(x, f)).ToList() };

            case ArrayInitExpr ai:
                return ai with { Elems = ai.Elems.Select(x => Wrap(x, f)).ToList() };

            case ArrayRepeatExpr ar:
                return ar with { Value = Wrap(ar.Value, f), Count = Wrap(ar.Count, f) };

            case SliceExpr s:
                return s with
                {
                    Recv = Wrap(s.Recv, f),
                    Start = s.Start is null ? null : Wrap(s.Start, f),
                    End = s.End is null ? null : Wrap(s.End, f)
                };

            case SliceFromToExpr sf:
                return sf with { Recv = Wrap(sf.Recv, f), Start = Wrap(sf.Start, f), End = Wrap(sf.End, f) };

            case LetExpr le:
                return le with { Init = Wrap(le.Init, f), Body = Wrap(le.Body, f) };
            case RangeExpr re:
                return re with { Start = Wrap(re.Start, f), End = Wrap(re.End, f) };
            case SliceRangeExpr sr:
                return sr with { Recv = Wrap(sr.Recv, f), End = Wrap(sr.End, f) };
            case MatchExpr me:
                return me with
                {
                    Scrutinee = Wrap(me.Scrutinee, f),
                    Arms = me.Arms
                        .Select(arm => arm with
                        {
                            Guard = arm.Guard is null ? null : Wrap(arm.Guard, f),
                            Body = Wrap(arm.Body, f)
                        })
                        .ToList()
                };
            case BlockExpr be:
                return be with
                {
                    Stmts = be.Stmts.Select(statement => WrapStmt(statement, f)).ToList(),
                    Result = Wrap(be.Result, f)
                };
            case IntrinsicExpr ic:
                return ic with { Args = ic.Args.Select(a => Wrap(a, f)).ToList() };
            case ClosureExpr closure:
                if (FallibilityAnalysis.ExprCalls(closure.Body, f))
                {
                    _activeGaps?.Add(
                        "result: fallible call inside lambda cannot propagate through the closure boundary");
                    return new RawExpr("todo!(\"fallible call inside lambda\")") { Type = closure.Type };
                }
                return closure;

            default:
                return e; // literals and references
        }
    }

    private static IrStmt WrapStmt(IrStmt statement, HashSet<ISymbol> fallible) => statement switch
    {
        LetStmt letStmt when letStmt.Init is not null => letStmt with { Init = Wrap(letStmt.Init, fallible) },
        AssignStmt assign => assign with
        {
            Target = Wrap(assign.Target, fallible),
            Value = Wrap(assign.Value, fallible)
        },
        ExprStmt expression => expression with { Expr = Wrap(expression.Expr, fallible) },
        _ => statement
    };

    private static bool IsFallible(IMethodSymbol? symbol, HashSet<ISymbol> fallible) =>
        symbol is not null && (fallible.Contains(symbol) || fallible.Contains(symbol.OriginalDefinition));

    // ---- builders ---------------------------------------------------------

    // `Ok(value)` (or `Ok(())` when value is null), reusing CallExpr so codegen is unchanged.
    private static IrExpr OkValue(IrExpr? value)
    {
        return new CallExpr("Ok", new[] { value ?? new RawExpr("()") });
    }

    // `Error::Variant(message_string)` for a throw.
    private static IrExpr BuildError(ThrowStmt th, SortedSet<string> variants)
    {
        var variant = VariantName(th.ExceptionType);
        variants.Add(variant);

        IrExpr message = th.LiteralMessage is not null
            ? new RawExpr($"{th.LiteralMessage}.to_string()")
            : th.DynMessage is not null
                ? new MethodCallExpr(th.DynMessage, "to_string", Array.Empty<IrExpr>(), null)
                : new RawExpr("String::new()");

        return new CallExpr($"Error::{variant}", new[] { message });
    }

    // "ArgumentOutOfRangeException" -> "ArgumentOutOfRange"; "" / "Exception" -> "Other".
    private static string VariantName(string exceptionType)
    {
        if (string.IsNullOrEmpty(exceptionType)) return "Other";

        const string suffix = "Exception";
        var name = exceptionType.Length > suffix.Length && exceptionType.EndsWith(suffix, StringComparison.Ordinal)
            ? exceptionType[..^suffix.Length]
            : exceptionType;

        return name.Length == 0 || name == "Exception" ? "Other" : name;
    }
}