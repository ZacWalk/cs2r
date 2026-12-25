using System.Text;
using Microsoft.CodeAnalysis;

namespace cs2r.Pipeline;

/// <summary>
///     Renders a typed <see cref="IrModule" /> to Rust. Type rendering is driven by each
///     value's computed <see cref="OwnershipStrategy" />, so the same struct can appear as
///     `T`, `&mut T`, `Rc&lt;RefCell&lt;T&gt;&gt;`, or `Arc&lt;Mutex&lt;T&gt;&gt;` depending on how it is used.
/// </summary>
internal sealed class RustCodeGen
{
    private readonly StringBuilder _sb = new();
    private int _indent;
    private bool _threadSafeDelegateContext;
    private static IReadOnlyDictionary<string, IrParam> _currentParams = new Dictionary<string, IrParam>();

    // Locals bound to a reference by an enclosing `for x in &items`.
    private static readonly HashSet<string> _refBindings = new(StringComparer.Ordinal);

    // True while rendering a `&self`/`&mut self` method, where reading a field yields a reference.
    private static bool _selfBorrowed;

    // True while deciding an argument for a slot that OWNS its value.
    private static bool _wantOwned;

    // `Option`/`Result` methods that take `self` by value.
    private static readonly HashSet<string> ConsumesReceiver = new(StringComparer.Ordinal)
        { "unwrap", "unwrap_or", "unwrap_or_else", "unwrap_or_default", "expect" };

    // `IsBorrowedExpr` asked in an owning context (some of its cases only hold when the value is
    // about to be moved, not when a reference to the place is all that is wanted).
    private static bool IsBorrowedByOwningUse(IrExpr e)
    {
        var previous = _wantOwned;
        _wantOwned = true;
        var result = IsBorrowedExpr(e);
        _wantOwned = previous;
        return result;
    }

    /// <summary>
    ///     Whole-program map of callee symbol -> its parameter ownership strategies, used to
    ///     insert call-site borrows (`&`/`&mut`) when an owned arg is passed to a by-reference param.
    /// </summary>
    public static IReadOnlyDictionary<ISymbol, IReadOnlyList<OwnershipStrategy>> CalleeParamStrategies { get; set; }
        = new Dictionary<ISymbol, IReadOnlyList<OwnershipStrategy>>(SymbolEqualityComparer.Default);

    /// <summary>
    ///     Whole-program map of callee symbol -> its parameter TYPES. Paired with
    ///     <see cref="CalleeParamStrategies" /> this gives a call site both halves of the question
    ///     "what do I have, what does this slot want", which is what an adaptation is computed from.
    /// </summary>
    public static IReadOnlyDictionary<ISymbol, IReadOnlyList<RustType>> CalleeParamTypes { get; set; }
        = new Dictionary<ISymbol, IReadOnlyList<RustType>>(SymbolEqualityComparer.Default);

    public static IReadOnlySet<string> ThreadSafeTraitNames { get; set; } = new HashSet<string>();
    public static IReadOnlySet<string> ThreadSafeStructNames { get; set; } = new HashSet<string>();
    public static IReadOnlySet<string> CloneTypeNames { get; set; } = new HashSet<string>();

    public static string Render(IrModule module)
    {
        var g = new RustCodeGen();
        g.RenderModule(module);
        return g._sb.ToString();
    }

    // Builds the callee symbol -> param-strategies map across all modules (set on
    // <see cref="CalleeParamStrategies"/> before rendering to drive call-site borrows).
    public static IReadOnlyDictionary<ISymbol, IReadOnlyList<OwnershipStrategy>> BuildParamStrategies(
        IEnumerable<IrModule> modules)
    {
        var map = new Dictionary<ISymbol, IReadOnlyList<OwnershipStrategy>>(SymbolEqualityComparer.Default);
        var types = new Dictionary<ISymbol, IReadOnlyList<RustType>>(SymbolEqualityComparer.Default);

        void Add(IrFunction fn)
        {
            if (fn.Symbol is null) return;
            map[fn.Symbol] = fn.Params.Select(p => p.Strategy).ToList();
            types[fn.Symbol] = fn.Params.Select(p => p.Type).ToList();
        }

        foreach (var m in modules)
        {
            foreach (var st in m.Structs)
            foreach (var fn in st.Methods)
                Add(fn);

            foreach (var fn in m.Functions) Add(fn);

            // Trait methods too: a call through `Box<dyn Trait>` resolves to the INTERFACE method, so
            // without these every such call site skipped argument adaptation entirely.
            foreach (var tr in m.Traits)
            foreach (var tm in tr.Methods)
            {
                if (tm.Symbol is null) continue;
                map[tm.Symbol] = tm.Params.Select(p => p.Strategy).ToList();
                types[tm.Symbol] = tm.Params.Select(p => p.Type).ToList();
            }
        }

        CalleeParamTypes = types;
        return map;
    }

    public static IReadOnlySet<string> BuildThreadSafeTraitNames(IEnumerable<IrModule> modules)
    {
        var moduleList = modules.ToList();
        var structs = moduleList.SelectMany(m => m.Structs)
            .GroupBy(s => s.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var traits = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);

        void Visit(RustType type)
        {
            switch (type)
            {
                case DynTraitType trait:
                    traits.Add(trait.Name);
                    foreach (var argument in trait.TypeArgs) Visit(argument);
                    break;
                case NamedType named when visited.Add(named.Name) && structs.TryGetValue(named.Name, out var st):
                    foreach (var field in st.Fields) Visit(field.Type);
                    break;
                case NamedType named:
                    foreach (var argument in named.TypeArgs) Visit(argument);
                    break;
                case OptionType option: Visit(option.Inner); break;
                case VecType vector: Visit(vector.Elem); break;
                case ArrayType array: Visit(array.Elem); break;
                case SliceType slice: Visit(slice.Elem); break;
                case RefType reference: Visit(reference.Inner); break;
            }
        }

        foreach (var staticField in moduleList.SelectMany(m => m.Statics)) Visit(staticField.Type);
        return traits;
    }

    // Whole-program pass (run after <see cref="CalleeParamStrategies"/> is populated): a local that is
    // passed by `&mut` to a callee renders as `&mut x` at the call site, which requires `let mut x`.
    // Intra-procedural mutability can't see the callee's signature, so mark those `let`s mutable here.
    public static void PropagateCallSiteMutability(IEnumerable<IrModule> modules)
    {
        foreach (var m in modules)
        {
            foreach (var st in m.Structs)
            foreach (var fn in st.Methods)
                MarkMutByCall(fn);

            foreach (var fn in m.Functions) MarkMutByCall(fn);
        }
    }

    private static void MarkMutByCall(IrFunction fn)
    {
        var names = new HashSet<string>();
        foreach (var s in fn.Body) ScanStmtForMutArgs(s, names);
        if (names.Count == 0) return;
        foreach (var s in fn.Body) MarkLetsMutable(s, names);
    }

    private static bool TryCalleeStrategies(IMethodSymbol? sym, out IReadOnlyList<OwnershipStrategy> strategies)
    {
        strategies = Array.Empty<OwnershipStrategy>();
        if (sym is null) return false;
        if (CalleeParamStrategies.TryGetValue(sym, out var s))
        {
            strategies = s;
            return true;
        }

        if (!SymbolEqualityComparer.Default.Equals(sym, sym.OriginalDefinition)
            && CalleeParamStrategies.TryGetValue(sym.OriginalDefinition, out s))
        {
            strategies = s;
            return true;
        }

        return false;
    }

    private static void RegisterByMutRefArgs(IReadOnlyList<IrExpr> args, IMethodSymbol? sym, HashSet<string> names)
    {
        if (!TryCalleeStrategies(sym, out var strat)) return;
        for (var i = 0; i < args.Count && i < strat.Count; i++)
            if (strat[i] == OwnershipStrategy.RefMut)
                RegisterMutableRoot(args[i], names);
    }

    private static void RegisterMutableRoot(IrExpr expression, HashSet<string> names)
    {
        switch (expression)
        {
            case LocalRef local: names.Add(local.Name); break;
            case ParamRef parameter: names.Add(parameter.Name); break;
            case FieldAccess field: RegisterMutableRoot(field.Receiver, names); break;
            case IndexAccess index: RegisterMutableRoot(index.Receiver, names); break;
            case UnaryExpr { Op: "&mut " } unary: RegisterMutableRoot(unary.Operand, names); break;
        }
    }

    // Interprocedural `&mut` propagation: a param passed as a by-`&mut` argument to another function must
    // itself be a `&mut` reference in the caller (else `&mut p` on a shared `&` reference is E0596). Runs
    // to a fixpoint — upgrading one param's strategy changes the callee-strategy table for ITS callers —
    // rebuilding `CalleeParamStrategies` each round. Only reference params (`Ref`) are upgraded; owned
    // (`Move`) params can already be borrowed mutably (they just need a `mut` binding, handled elsewhere).
    public static void PropagateParamMutability(IEnumerable<IrModule> modules)
    {
        var mods = modules.ToList();
        var changed = true;
        var guard = 0;
        while (changed && guard++ < 32)
        {
            changed = false;
            CalleeParamStrategies = BuildParamStrategies(mods);
            foreach (var m in mods)
            {
                foreach (var st in m.Structs)
                foreach (var fn in st.Methods)
                    changed |= UpgradeRefParamsPassedByMut(fn);
                foreach (var fn in m.Functions)
                    changed |= UpgradeRefParamsPassedByMut(fn);
            }
        }
    }

    private static bool UpgradeRefParamsPassedByMut(IrFunction fn)
    {
        var names = new HashSet<string>();
        foreach (var s in fn.Body) ScanStmtForMutArgs(s, names);
        if (names.Count == 0) return false;
        var changed = false;
        foreach (var p in fn.Params)
            if (p.Strategy == OwnershipStrategy.Ref && names.Contains(p.Name))
            {
                p.Strategy = OwnershipStrategy.RefMut;
                p.Mutated = true;
                changed = true;
            }

        return changed;
    }

    private static void ScanStmtForMutArgs(IrStmt s, HashSet<string> names)
    {
        switch (s)
        {
            case LetStmt { Init: { } init }: ScanExprForMutArgs(init, names); break;
            case AssignStmt a:
                ScanExprForMutArgs(a.Target, names);
                ScanExprForMutArgs(a.Value, names);
                break;
            case ExprStmt e: ScanExprForMutArgs(e.Expr, names); break;
            case ReturnStmt { Value: { } v }: ScanExprForMutArgs(v, names); break;
            case IfStmt i:
                ScanExprForMutArgs(i.Cond, names);
                foreach (var t in i.Then) ScanStmtForMutArgs(t, names);
                if (i.Else is not null)
                    foreach (var el in i.Else)
                        ScanStmtForMutArgs(el, names);
                break;
            case WhileStmt w:
                ScanExprForMutArgs(w.Cond, names);
                foreach (var b in w.Body) ScanStmtForMutArgs(b, names);
                break;
            case ForRangeStmt f:
                ScanExprForMutArgs(f.Start, names);
                ScanExprForMutArgs(f.End, names);
                foreach (var b in f.Body) ScanStmtForMutArgs(b, names);
                break;
            case ForEachStmt fe:
                ScanExprForMutArgs(fe.Iter, names);
                foreach (var b in fe.Body) ScanStmtForMutArgs(b, names);
                break;
            case TryCatchStmt tc:
                foreach (var b in tc.Try) ScanStmtForMutArgs(b, names);
                foreach (var c in tc.Catches)
                foreach (var b in c.Handler)
                    ScanStmtForMutArgs(b, names);
                foreach (var b in tc.Finally) ScanStmtForMutArgs(b, names);
                break;
            case MatchStmt ms:
                ScanExprForMutArgs(ms.Scrutinee, names);
                foreach (var arm in ms.Arms)
                    foreach (var statement in arm.Body)
                        ScanStmtForMutArgs(statement, names);
                break;
            case BlockStmt blk:
                foreach (var b in blk.Stmts) ScanStmtForMutArgs(b, names);
                break;
            case PanicStmt { DynMessage: { } dm }: ScanExprForMutArgs(dm, names); break;
            case ThrowStmt { DynMessage: { } tdm }: ScanExprForMutArgs(tdm, names); break;
        }
    }

    private static void ScanExprForMutArgs(IrExpr e, HashSet<string> names)
    {
        switch (e)
        {
            case MethodCallExpr m: RegisterByMutRefArgs(m.Args, m.Symbol, names); break;
            case CallExpr c: RegisterByMutRefArgs(c.Args, c.Symbol, names); break;
        }

        foreach (var child in SubExprs(e)) ScanExprForMutArgs(child, names);
    }

    private static IEnumerable<IrExpr> SubExprs(IrExpr e)
    {
        return e switch
        {
            FieldAccess f => new[] { f.Receiver },
            IndexAccess ix => new[] { ix.Receiver, ix.Index },
            BinaryExpr b => new[] { b.Left, b.Right },
            UnaryExpr u => new[] { u.Operand },
            CastExpr c => new[] { c.Operand },
            LetCondExpr lc => new[] { lc.Source },
            CondExpr c => new[] { c.Cond, c.Then, c.Else },
            TupleExpr t => t.Items,
            RangeExpr r => new[] { r.Start, r.End },
            ArrayInitExpr a => a.Elems,
            ArrayRepeatExpr a => new[] { a.Value, a.Count },
            IntrinsicExpr ic => ic.Args,
            NewExpr n => n.Args,
            StructInitExpr si => si.Inits.Select(x => x.Value),
            MethodCallExpr m => new[] { m.Receiver }.Concat(m.Args),
            CallExpr c => (c.Receiver is null ? Enumerable.Empty<IrExpr>() : new[] { c.Receiver }).Concat(c.Args),
            MatchExpr me => new[] { me.Scrutinee }.Concat(me.Arms.SelectMany(arm =>
                arm.Guard is null ? new[] { arm.Body } : new[] { arm.Guard, arm.Body })),
            LetExpr le => new[] { le.Init, le.Body },
            SliceRangeExpr sr => new[] { sr.Recv, sr.End },
            SliceFromToExpr sf => new[] { sf.Recv, sf.Start, sf.End },
            ClosureExpr cl => new[] { cl.Body },
            BlockExpr be => be.Stmts.SelectMany(SubStmtExprs).Append(be.Result),
            _ => Enumerable.Empty<IrExpr>()
        };
    }

    private static IEnumerable<IrExpr> SubStmtExprs(IrStmt s)
    {
        return s switch
        {
            LetStmt { Init: { } init } => new[] { init },
            AssignStmt a => new[] { a.Target, a.Value },
            ExprStmt e => new[] { e.Expr },
            ReturnStmt { Value: { } v } => new[] { v },
            _ => Enumerable.Empty<IrExpr>()
        };
    }

    private static void MarkLetsMutable(IrStmt s, HashSet<string> names)
    {
        switch (s)
        {
            case LetStmt l when names.Contains(l.Name): l.Mutable = true; break;
            case IfStmt i:
                foreach (var t in i.Then) MarkLetsMutable(t, names);
                if (i.Else is not null)
                    foreach (var el in i.Else)
                        MarkLetsMutable(el, names);
                break;
            case WhileStmt w:
                foreach (var b in w.Body) MarkLetsMutable(b, names);
                break;
            case ForRangeStmt f:
                foreach (var b in f.Body) MarkLetsMutable(b, names);
                break;
            case ForEachStmt fe:
                foreach (var b in fe.Body) MarkLetsMutable(b, names);
                break;
            case MatchStmt ms:
                foreach (var arm in ms.Arms)
                    foreach (var statement in arm.Body)
                        MarkLetsMutable(statement, names);
                break;
            case TryCatchStmt tc:
                foreach (var b in tc.Try) MarkLetsMutable(b, names);
                foreach (var c in tc.Catches)
                foreach (var b in c.Handler)
                    MarkLetsMutable(b, names);
                foreach (var b in tc.Finally) MarkLetsMutable(b, names);
                break;
            case BlockStmt blk:
                foreach (var b in blk.Stmts) MarkLetsMutable(b, names);
                break;
        }
    }

    // Whole-program pass (run last, just before rendering): a non-`Copy` local (`String`/`Vec`) that
    // is moved more than once within the same statement block triggers rustc E0382 ("use of moved
    // value"). Clone every move-use except the last per local. This is restricted to positions that
    // are unambiguous moves (assignment RHS, `return`, `let` init) and to `String`/`Vec` (both always
    // `Clone` in std), so it can only add an allocation -- never change behaviour or fail to compile.
    public static void InsertClones(IEnumerable<IrModule> modules)
    {
        foreach (var m in modules)
        {
            foreach (var st in m.Structs)
                for (var k = 0; k < st.Methods.Count; k++)
                    st.Methods[k] = CloneRewriteFn(st.Methods[k]);
            for (var k = 0; k < m.Functions.Count; k++)
                m.Functions[k] = CloneRewriteFn(m.Functions[k]);
        }
    }

    private static IrFunction CloneRewriteFn(IrFunction fn)
    {
        var localTypes = new Dictionary<string, RustType>(StringComparer.Ordinal);
        foreach (var s in fn.Body) CollectLocalTypes(s, localTypes);
        return fn with { Body = CloneRewriteBlock(fn.Body, localTypes) };
    }

    private static void CollectLocalTypes(IrStmt s, Dictionary<string, RustType> types)
    {
        switch (s)
        {
            case LetStmt l: types[l.Name] = l.DeclaredType; break;
            case IfStmt i:
                foreach (var t in i.Then) CollectLocalTypes(t, types);
                if (i.Else is not null)
                    foreach (var el in i.Else)
                        CollectLocalTypes(el, types);
                break;
            case WhileStmt w:
                foreach (var b in w.Body) CollectLocalTypes(b, types);
                break;
            case ForRangeStmt f:
                foreach (var b in f.Body) CollectLocalTypes(b, types);
                break;
            case ForEachStmt fe:
                foreach (var b in fe.Body) CollectLocalTypes(b, types);
                break;
            case TryCatchStmt tc:
                foreach (var b in tc.Try) CollectLocalTypes(b, types);
                foreach (var c in tc.Catches)
                foreach (var b in c.Handler)
                    CollectLocalTypes(b, types);
                foreach (var b in tc.Finally) CollectLocalTypes(b, types);
                break;
            case BlockStmt blk:
                foreach (var b in blk.Stmts) CollectLocalTypes(b, types);
                break;
        }
    }

    private static bool IsCloneNeeded(RustType t)
    {
        return t is StringType or VecType
               or NamedType { Name: "Guid" or "Exception" or "Random" };
    }

    // An Rc-backed prelude shim whose `.clone()` is a cheap reference-count bump (shared handle), so a
    // by-value argument that is still needed afterwards should be cloned rather than moved.
    private static bool IsCheapShareClone(RustType t) => t is NamedType { Name: "MemoryStream" or "Stream" };

    // Clone a bare-local `MemoryStream` argument (of a call) when that local is used later (`usedLater`),
    // so the value is SHARED instead of moved. Rewrites the statement's relevant expressions.
    private static IrStmt RewriteReusedShimArgs(IrStmt s, Func<string, bool> usedLater) => s switch
    {
        LetStmt { Init: { } init } l => l with { Init = RewriteShimArgsInExpr(init, usedLater) },
        AssignStmt a => a with { Value = RewriteShimArgsInExpr(a.Value, usedLater) },
        ExprStmt e => e with { Expr = RewriteShimArgsInExpr(e.Expr, usedLater) },
        ReturnStmt { Value: { } v } r => r with { Value = RewriteShimArgsInExpr(v, usedLater) },
        _ => s
    };

    private static IrExpr RewriteShimArgsInExpr(IrExpr e, Func<string, bool> usedLater)
    {
        static IrExpr CloneArg(IrExpr a, Func<string, bool> later)
        {
            // An Rc-backed shim local still needed afterwards is shared (cloned); a `LazyLock` static read
            // passed by value always needs a deref+clone to yield the owned `T` the parameter expects.
            var needsClone = (a is LocalRef { Name: var n } && IsCheapShareClone(a.Type) && later(n))
                             || (a is StaticReadExpr && IsCloneNeeded(a.Type));
            return needsClone
                ? new MethodCallExpr(a, "clone", Array.Empty<IrExpr>(), null) { Type = a.Type }
                : a;
        }

        return e switch
        {
            MethodCallExpr m => m with { Args = m.Args.Select(a => CloneArg(a, usedLater)).ToList() },
            CallExpr c => c with { Args = c.Args.Select(a => CloneArg(a, usedLater)).ToList() },
            NewExpr n => n with { Args = n.Args.Select(a => CloneArg(a, usedLater)).ToList() },
            _ => e
        };
    }

    private static RustType LocalType(LocalRef l, Dictionary<string, RustType> types)
    {
        return types.TryGetValue(l.Name, out var t) ? t : l.Type;
    }

    // Clone bare-local arguments that a callee takes BY VALUE when the local is read again later.
    private static IrStmt RewriteReusedMoveArgs(IrStmt s, Func<string, bool> usedLater,
        Dictionary<string, RustType> types) => s switch
    {
        LetStmt { Init: { } init } l => l with { Init = RewriteMoveArgsInExpr(init, usedLater, types) },
        AssignStmt a => a with { Value = RewriteMoveArgsInExpr(a.Value, usedLater, types) },
        ExprStmt e => e with { Expr = RewriteMoveArgsInExpr(e.Expr, usedLater, types) },
        ReturnStmt { Value: { } v } r => r with { Value = RewriteMoveArgsInExpr(v, usedLater, types) },
        _ => s
    };

    private static IrExpr RewriteMoveArgsInExpr(IrExpr e, Func<string, bool> usedLater,
        Dictionary<string, RustType> types)
    {
        IReadOnlyList<IrExpr> Rewrite(IReadOnlyList<IrExpr> args, IMethodSymbol? sym)
        {
            if (!TryCalleeStrategies(sym, out var strategies)) return args;
            IReadOnlyList<RustType>? wants = null;
            if (sym is not null) CalleeParamTypes.TryGetValue(sym, out wants);
            var outp = new List<IrExpr>(args.Count);
            for (var i = 0; i < args.Count; i++)
            {
                var strat = i < strategies.Count ? strategies[i] : OwnershipStrategy.Move;
                // A slice slot (`&[T]`) is a reference even at `Move`, so the argument is borrowed.
                var wantsSlice = wants is not null && i < wants.Count && wants[i] is SliceType;
                outp.Add(strat == OwnershipStrategy.Move && !wantsSlice
                         && args[i] is LocalRef lr
                         && IsCloneNeeded(LocalType(lr, types))
                         && usedLater(lr.Name)
                    ? new MethodCallExpr(args[i], "clone", Array.Empty<IrExpr>(), null) { Type = args[i].Type }
                    : args[i]);
            }

            return outp;
        }

        return e switch
        {
            MethodCallExpr m => m with { Args = Rewrite(m.Args, m.Symbol) },
            CallExpr c => c with { Args = Rewrite(c.Args, c.Symbol) },
            NewExpr n => n with { Args = Rewrite(n.Args, n.Symbol) },
            _ => e
        };
    }

    // True if a statement (recursively, including nested blocks and sub-expressions) references the
    // named local/param — used to decide whether a `let alias = src` must clone `src` (it's read later).
    private static bool StmtMentions(IrStmt s, string name) => s switch
    {
        LetStmt l => l.Init is not null && ExprMentions(l.Init, name),
        AssignStmt a => ExprMentions(a.Target, name) || ExprMentions(a.Value, name),
        ExprStmt e => ExprMentions(e.Expr, name),
        ReturnStmt r => r.Value is not null && ExprMentions(r.Value, name),
        IfStmt i => ExprMentions(i.Cond, name) || i.Then.Any(t => StmtMentions(t, name))
                    || (i.Else?.Any(el => StmtMentions(el, name)) ?? false),
        WhileStmt w => ExprMentions(w.Cond, name) || w.Body.Any(b => StmtMentions(b, name)),
        ForRangeStmt f => ExprMentions(f.Start, name) || ExprMentions(f.End, name)
                          || f.Body.Any(b => StmtMentions(b, name)),
        ForEachStmt fe => ExprMentions(fe.Iter, name) || fe.Body.Any(b => StmtMentions(b, name)),
        BlockStmt b => b.Stmts.Any(x => StmtMentions(x, name)),
        TryCatchStmt tc => tc.Try.Any(x => StmtMentions(x, name))
                           || tc.Catches.Any(c => c.Handler.Any(x => StmtMentions(x, name)))
                           || tc.Finally.Any(x => StmtMentions(x, name)),
        _ => false
    };

    private static bool ExprMentions(IrExpr e, string name) => e switch
    {
        LocalRef l => l.Name == name,
        ParamRef p => p.Name == name,
        FieldAccess fa => ExprMentions(fa.Receiver, name),
        IndexAccess ix => ExprMentions(ix.Receiver, name) || ExprMentions(ix.Index, name),
        BinaryExpr b => ExprMentions(b.Left, name) || ExprMentions(b.Right, name),
        UnaryExpr u => ExprMentions(u.Operand, name),
        CastExpr c => ExprMentions(c.Operand, name),
        MethodCallExpr m => (m.Receiver is not null && ExprMentions(m.Receiver, name))
                            || m.Args.Any(a => ExprMentions(a, name)),
        CallExpr c => (c.Receiver is not null && ExprMentions(c.Receiver, name))
                      || c.Args.Any(a => ExprMentions(a, name)),
        _ => false
    };

    // The move-position expression of a statement, if any (assignment RHS / return / let init).
    private static IrExpr? MoveUseExpr(IrStmt s)
    {
        return s switch
        {
            AssignStmt { Op: "=" } a => a.Value,
            ReturnStmt { Value: { } v } => v,
            LetStmt { Init: { } init } => init,
            _ => null
        };
    }

    private static IrStmt RewriteNested(IrStmt s, Dictionary<string, RustType> types)
    {
        return s switch
        {
            IfStmt i => i with
            {
                Then = CloneRewriteBlock(i.Then, types),
                Else = i.Else is null ? null : CloneRewriteBlock(i.Else, types)
            },
            WhileStmt w => w with { Body = CloneRewriteBlock(w.Body, types) },
            ForRangeStmt f => f with { Body = CloneRewriteBlock(f.Body, types) },
            ForEachStmt fe => fe with { Body = CloneRewriteBlock(fe.Body, types) },
            TryCatchStmt tc => tc with
            {
                Try = CloneRewriteBlock(tc.Try, types),
                Catches = tc.Catches
                    .Select(c => c with { Handler = CloneRewriteBlock(c.Handler, types) }).ToList(),
                Finally = CloneRewriteBlock(tc.Finally, types)
            },
            BlockStmt blk => blk with { Stmts = CloneRewriteBlock(blk.Stmts, types) },
            _ => s
        };
    }

    private static IReadOnlyList<IrStmt> CloneRewriteBlock(IReadOnlyList<IrStmt> block,
        Dictionary<string, RustType> types)
    {
        // 1. Recurse into nested blocks (each is its own scope, handled independently).
        var stmts = block.Select(s => RewriteNested(s, types)).ToList();

        // 1b. A `static NAME: LazyLock<T>` read in a MOVE position yields a `LazyLock<T>`, not the
        // owned `T` the position demands, so deref+clone it. Unconditional (every such move-use never
        // compiled bare), so this only fixes, never regresses. Method receivers keep the bare form
        // (they're nested in a MethodCallExpr, not a top-level move-use).
        for (var idx = 0; idx < stmts.Count; idx++)
        {
            if (MoveUseExpr(stmts[idx]) is not StaticReadExpr sr || !IsCloneNeeded(sr.Type)) continue;
            var cloned = new MethodCallExpr(sr, "clone", Array.Empty<IrExpr>(), null) { Type = sr.Type };
            stmts[idx] = stmts[idx] switch
            {
                AssignStmt a => a with { Value = cloned },
                ReturnStmt r => r with { Value = cloned },
                LetStmt let => let with { Init = cloned },
                _ => stmts[idx]
            };
        }

        // 1c. A non-Copy field (`self.field`) or Vec/slice element (`vec[i]`) in a MOVE position moves
        // out of a `&self`/borrowed place — E0507. Clone it (String/Vec are always `Clone`). Safe: such
        // a move never compiled, so this only fixes. Construction (StructInitExpr) doesn't reach here.
        for (var idx = 0; idx < stmts.Count; idx++)
        {
            var mv = MoveUseExpr(stmts[idx]);
            if (mv is not (FieldAccess or IndexAccess) || !IsCloneNeeded(mv.Type)) continue;
            var cloned = new MethodCallExpr(mv, "clone", Array.Empty<IrExpr>(), null) { Type = mv.Type };
            stmts[idx] = stmts[idx] switch
            {
                AssignStmt a => a with { Value = cloned },
                ReturnStmt r => r with { Value = cloned },
                LetStmt let => let with { Init = cloned },
                _ => stmts[idx]
            };
        }

        // 1d. `let alias = src` where `src` is a bare local/param of clone-needed type AND `src` is used
        // again later in this block (incl. nested) — the plain move would leave those later uses dangling
        // (C# reference aliasing; Rust needs an independent owned copy). Clone the initializer.
        for (var idx = 0; idx < stmts.Count; idx++)
        {
            if (stmts[idx] is not LetStmt { Init: LocalRef or ParamRef } let2 || !IsCloneNeeded(let2.Init!.Type))
                continue;
            var srcName = let2.Init switch { LocalRef lr => lr.Name, ParamRef pr => pr.Name, _ => null };
            if (srcName is null || !stmts.Skip(idx + 1).Any(s => StmtMentions(s, srcName))) continue;
            stmts[idx] = let2 with
            {
                Init = new MethodCallExpr(let2.Init, "clone", Array.Empty<IrExpr>(), null) { Type = let2.Init.Type }
            };
        }

        // 1e. An Rc-backed shim value (`MemoryStream`) passed BY VALUE to a callee, then used again later,
        // must be SHARED via a cheap `.clone()` (an Rc bump), not moved (which leaves the later use
        // dangling — a `BinaryReader`/`BinaryWriter` over a stream shares the buffer + cursor in C#).
        for (var idx = 0; idx < stmts.Count; idx++)
        {
            var rest = stmts.Skip(idx + 1).ToList();
            stmts[idx] = RewriteReusedShimArgs(stmts[idx], n => rest.Any(s => StmtMentions(s, n)));
        }

        // 1f. A cloneable local passed BY VALUE to a callee and still used later in this block leaves
        // those later uses dangling (E0382). Only by-value (`Move`) parameters are rewritten, so this
        // can add an allocation but never change a type.
        for (var idx = 0; idx < stmts.Count; idx++)
        {
            var rest = stmts.Skip(idx + 1).ToList();
            stmts[idx] = RewriteReusedMoveArgs(stmts[idx], n => rest.Any(s => StmtMentions(s, n)), types);
        }

        // 2. Clone any move-use of a cloneable local that is read AGAIN later in this block. Counting
        // moves alone missed `data.pieces = pieces;` followed by `pieces.len()` -- the later use is a
        // borrow, not a move, but the value is gone all the same (E0382). The final use keeps the move.
        for (var idx = 0; idx < stmts.Count; idx++)
        {
            var s = stmts[idx];
            if (MoveUseExpr(s) is not LocalRef l || !IsCloneNeeded(LocalType(l, types))) continue;
            if (!stmts.Skip(idx + 1).Any(later => StmtMentions(later, l.Name))) continue;

            var cloned = new MethodCallExpr(l, "clone", Array.Empty<IrExpr>(), null)
                { Type = LocalType(l, types) };
            stmts[idx] = s switch
            {
                AssignStmt a => a with { Value = cloned },
                ReturnStmt r => r with { Value = cloned },
                LetStmt let => let with { Init = cloned },
                _ => s
            };
        }

        return stmts;
    }

    private void RenderModule(IrModule module)
    {
        foreach (var en in module.Enums)
        {
            RenderEnum(en);
            Line(string.Empty);
        }

        foreach (var tr in module.Traits)
        {
            RenderTrait(tr);
            Line(string.Empty);
        }

        foreach (var st in module.Structs)
        {
            RenderStruct(st);
            Line(string.Empty);
        }

        // Module-level statics for classes' `static` fields, rendered at top level so a class's
        // (free or inherent) methods reference them by bare path, no `self`.
        foreach (var sf in module.Statics)
        {
            var visibility = sf.IsPublic ? "pub " : string.Empty;
            if (sf.Type is DynFnType f)
            {
                // A `static` delegate field (e.g. OData's `static readonly Func<C,V> ComputeXFunc =
                // me => me.ComputeX()`). `impl Fn` is illegal in a static type, so store it as an owned
                // `Box<dyn Fn(..)>` (+ Send + Sync so the `LazyLock` static is `Sync`), boxing the init.
                var args = string.Join(", ", f.Params.Select(RenderTypeBare));
                var fnTy = f.Ret is UnitType
                    ? $"Box<dyn Fn({args}) + Send + Sync>"
                    : $"Box<dyn Fn({args}) -> {RenderTypeBare(f.Ret)} + Send + Sync>";
                Line(
                    $"{visibility}static {sf.Name}: LazyLock<{fnTy}> = LazyLock::new(|| Box::new({RenderExpr(sf.Init)}));");
            }
            else if (sf.Type is PrimType)
            {
                Line($"{visibility}static {sf.Name}: {RenderTypeBare(sf.Type)} = {RenderExpr(sf.Init)};");
            }
            else
            {
                Line(
                    $"{visibility}static {sf.Name}: LazyLock<{RenderTypeBare(sf.Type)}> = LazyLock::new(|| {RenderExpr(sf.Init)});");
            }

            Line(string.Empty);
        }

        foreach (var fn in module.Functions)
        {
            RenderFreeFunction(fn);
            Line(string.Empty);
        }
    }

    private void RenderEnum(IrEnum en)
    {
        // A closed-hierarchy ADT enum carries (boxed) struct payloads: it can't be `Copy` and its
        // `Eq`/`Default` depend on the payloads, and the payload structs are not required to implement
        // `Debug`, so only `Clone` is always safe.
        if (en.IsAdt)
        {
            Line("#[derive(Clone)]");
            Line($"pub enum {en.Name} {{");
            _indent++;
            for (var i = 0; i < en.Variants.Count; i++)
            {
                // A variant with no recorded payload is a plain unit variant; the payload list can be
                // shorter than the variant list, and indexing past it used to abort the whole FILE.
                var payload = en.Payloads is { } payloads && i < payloads.Count ? payloads[i] : null;
                Line(payload is null
                    ? $"{en.Variants[i].Name},"
                    : $"{en.Variants[i].Name}({RenderType(payload, OwnershipStrategy.Move)}),");
            }

            _indent--;
            Line("}");
            return;
        }

        // `Default` is additive: a C-like enum is always defaultable by nominating its first variant
        // (`#[default]`). Generated code defaults enum-typed fields (`Default::default()` in `new`,
        // struct-update), so deriving it turns those E0277s into a compiling no-op without changing
        // any value that is explicitly initialized.
        Line("#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]");
        Line($"pub enum {en.Name} {{");
        _indent++;
        for (var i = 0; i < en.Variants.Count; i++)
        {
            var (name, disc) = en.Variants[i];
            if (i == 0) Line("#[default]");
            Line(disc is null ? $"{name}," : $"{name} = {disc},");
        }

        _indent--;
        Line("}");

        // `(EnumType)intValue` in C# has no direct Rust equivalent (int -> enum is not a `as` cast), so
        // emit a `from_i32` that maps each discriminant back to its variant (falling back to the default
        // variant for an out-of-range value, mirroring C#'s permissive numeric-to-enum conversion).
        Line($"impl {en.Name} {{");
        _indent++;
        Line("pub fn from_i32(__v: i32) -> Self {");
        _indent++;
        Line("match __v {");
        _indent++;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < en.Variants.Count; i++)
        {
            var (name, disc) = en.Variants[i];
            var key = disc ?? i.ToString();
            if (!seen.Add(key)) continue; // skip duplicate discriminants (enum aliases) — first wins
            Line($"{key} => Self::{name},");
        }

        Line("_ => Self::default(),");
        _indent--;
        Line("}");
        _indent--;
        Line("}");
        // `Enum.IsDefined(typeof(E), v)` -> `E::is_defined(v as i32)`: true iff v is a known discriminant.
        var discs = new List<string>();
        var seenD = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < en.Variants.Count; i++)
        {
            var key = en.Variants[i].Discriminant ?? i.ToString();
            if (seenD.Add(key)) discs.Add(key);
        }

        Line($"pub fn is_defined(__v: i32) -> bool {{ matches!(__v, {string.Join(" | ", discs)}) }}");
        _indent--;
        Line("}");
        // `$"..{enumValue}"` interpolates the variant name; Rust needs `Display` (Debug prints the same
        // variant identifier for a C-like enum, matching C#'s `Enum.ToString`).
        Line($"impl std::fmt::Display for {en.Name} {{");
        _indent++;
        Line("fn fmt(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result { write!(f, \"{:?}\", self) }");
        _indent--;
        Line("}");
    }

    private void RenderTrait(IrTrait tr)
    {
        var previousContext = _threadSafeDelegateContext;
        _threadSafeDelegateContext = ThreadSafeTraitNames.Contains(tr.Name);
        Line($"pub trait {tr.Name}{Generics(tr.TypeParams)} {{");
        _indent++;
        // `as_any` lets a `Box<dyn Trait>` be downcast to a concrete type (`x is T` / `x as T`).
        if (tr.ProvidesAsAny) Line("fn as_any(&self) -> &dyn std::any::Any;");
        // Cross-cast to another interface (`x is IOther`): default None, overridden by implementers.
        foreach (var tgt in tr.CrossCastTargets)
            Line($"fn {Naming.WithPrefix("as_", Naming.ToSnake(tgt))}(&self) -> Option<&dyn {tgt}> {{ None }}");
        foreach (var m in tr.Methods)
            if (m.Body is null)
            {
                Line(RenderSignature(m) + ";");
            }
            else
            {
                Line(RenderSignature(m) + " {");
                _indent++;
                RenderBlock(m.Body, tail: true);
                _indent--;
                Line("}");
            }

        _indent--;
        Line("}");
        _threadSafeDelegateContext = previousContext;
    }

    private string RenderSignature(IrTraitMethod m)
    {
        var ps = new List<string>();
        switch (m.Self)
        {
            case SelfKind.Value: ps.Add("self"); break;
            case SelfKind.Ref: ps.Add("&self"); break;
            case SelfKind.RefMut: ps.Add("&mut self"); break;
        }

        foreach (var p in m.Params) ps.Add($"{p.Name}: {RenderTraitParamType(p.Type, p.Strategy)}");

        var ret = m.ReturnType is UnitType ? string.Empty : $" -> {RenderType(m.ReturnType, OwnershipStrategy.Move)}";
        return $"fn {m.Name}({string.Join(", ", ps)}){ret}";
    }

    // A trait method param type. `impl Trait` in argument position makes the method generic, which makes
    // the whole trait object-unsafe (no `Box<dyn Trait>` — the E0038 that blocks any interface with a
    // delegate param, e.g. DiffPlex's `IDiffer.CreateCustomDiffs(.., Func<string,string[]>)`). Render a
    // closure/`Func` param as `&dyn Fn(..)` instead: it is object-safe, and `&dyn Fn` still satisfies the
    // inherent method's `impl Fn`/`F: Fn` bound at the forwarding call site.
    private string RenderTraitParamType(RustType t, OwnershipStrategy strategy)
    {
        if (t is DynFnType f)
        {
            var args = string.Join(", ", f.Params.Select(RenderTypeBare));
            var bounds = _threadSafeDelegateContext ? " + Send + Sync" : string.Empty;
            return f.Ret is UnitType
                ? $"&(dyn Fn({args}){bounds})"
                : $"&(dyn Fn({args}) -> {RenderTypeBare(f.Ret)}{bounds})";
        }

        if (t is StringType && strategy == OwnershipStrategy.Ref) return "&str";

        return RenderType(t, strategy);
    }

    // A struct field type. A delegate field can't be `impl Fn` (only allowed in arg/return position);
    // store it as an owned trait object `Box<dyn Fn(..)>` so the struct has a concrete sized field.
    private string RenderFieldType(RustType t, OwnershipStrategy strategy)
    {
        if (t is DynFnType f)
        {
            var args = string.Join(", ", f.Params.Select(RenderTypeBare));
            var bounds = _threadSafeDelegateContext ? " + Send + Sync" : string.Empty;
            return f.Ret is UnitType
                ? $"Box<dyn Fn({args}){bounds}>"
                : $"Box<dyn Fn({args}) -> {RenderTypeBare(f.Ret)}{bounds}>";
        }

        return RenderType(t, strategy);
    }

    private void RenderStruct(IrStruct st)
    {
        var previousContext = _threadSafeDelegateContext;
        _threadSafeDelegateContext = ThreadSafeStructNames.Contains(st.Name);
        var generics = Generics(st.TypeParams);
        var typeArgs = GenericArgs(st.TypeParams);
        // A fieldless, non-generic struct (e.g. a stateless `IComparer`/strategy object) is trivially
        // `Copy`: deriving it lets such a value be passed/used multiple times (e.g. moved into a sorter
        // AND captured by a `sort_by` closure) without a double-move (E0382/E0507). Observationally
        // identical to move for a zero-field struct, so this can only ADD capability, never change behavior.
        // The same holds for a plain-data struct whose fields are ALL Copy primitives (e.g. a `record
        // Job(int Start, int End)`): every field is `Copy`+`Clone`, so the derive always compiles and is
        // strictly additive (it can fix a downstream `.iter().cloned()` or double-move, never regress).
        if (st.TypeParams.Count == 0
            && (st.Fields.Count == 0
                || st.Fields.All(f => f.Type is PrimType
                                      && f.Strategy is OwnershipStrategy.Copy or OwnershipStrategy.Move)))
            // All-Copy-primitive (or fieldless) structs are also `PartialEq` (every primitive is), so a
            // `record`/value-type used with `==` (e.g. `new Point(1,2) == new Point(1,2)`) compiles.
            // Additive: never breaks a struct that compiled before. (`Eq` is omitted because `f64` is a
            // valid Copy-prim field but is not `Eq`.)
            Line("#[derive(Clone, Copy, Default, PartialEq)]");
        else if (st.TypeParams.Count == 0 && st.Fields.All(f => IsLeafDefaultable(f.Type)))
            // Default is additive and bound-free for these field shapes: `Vec`/`Option`/`HashMap` default
            // to empty/None with NO element-`Default` requirement, primitives/`String` are `Default`. So
            // deriving it satisfies the `T: Default` uses (defaulted fields in `new`, struct-update) that
            // rustc otherwise rejects (E0277), and can never break a struct that compiled before.
            Line(st.Fields.All(f => IsLeafCloneable(f.Type))
                ? "#[derive(Clone, Default)]"
                : "#[derive(Default)]");
        else if (st.TypeParams.Count == 0 && st.Fields.All(f => IsCloneable(f.Type, st.Name)))
            Line("#[derive(Clone)]");
        Line($"pub struct {st.Name}{generics} {{");
        _indent++;
        foreach (var f in st.Fields) Line($"pub {f.Name}: {RenderFieldType(f.Type, f.Strategy)},");

        _indent--;
        Line("}");
        Line(string.Empty);

        if (st.Methods.Count > 0 || st.Consts.Count > 0)
        {
            Line($"impl{generics} {st.Name}{typeArgs} {{");
            _indent++;
            foreach (var c in st.Consts) Line($"pub const {c.Name}: {RenderTypeBare(c.Type)} = {RenderExpr(c.Value)};");

            if (st.Consts.Count > 0 && st.Methods.Count > 0) Line(string.Empty);

            for (var i = 0; i < st.Methods.Count; i++)
            {
                RenderMethod(st.Methods[i]);
                if (i < st.Methods.Count - 1) Line(string.Empty);
            }

            _indent--;
            Line("}");
        }

        foreach (var im in st.InterfaceImpls)
        {
            // Skip an impl whose inherent method self-kinds don't match the trait (would be E0053/E0596).
            if (im.Methods.Any(m => st.Methods.FirstOrDefault(f => f.Name == (m.InherentName ?? m.Name))?.Self != m.Self))
                continue;

            Line(string.Empty);
            RenderInterfaceImpl(st, im, generics, typeArgs);
        }
        _threadSafeDelegateContext = previousContext;
    }

    // Renders `impl<G> Trait<A> for Type<G> { .. }` whose methods match the TRAIT signature and forward
    // to the inherent method (inherent items win method resolution, so `self.m(..)` does not recurse).
    private void RenderInterfaceImpl(IrStruct st, IrInterfaceImpl im, string generics, string typeArgs)
    {
        var targs = im.TraitArgs.Count == 0
            ? string.Empty
            : $"<{string.Join(", ", im.TraitArgs.Select(RenderTypeBare))}>";
        Line($"impl{generics} {im.TraitName}{targs} for {st.Name}{typeArgs} {{");
        _indent++;
        // `as_any` gives a `Box<dyn Trait>` a route back to this concrete type (`x is T` / `x as T`).
        if (im.NeedsAsAny) Line("fn as_any(&self) -> &dyn std::any::Any { self }");
        // Cross-cast overrides: this type implements the target interface, so `self` coerces to it.
        foreach (var tgt in im.CrossCastImpls)
            Line($"fn {Naming.WithPrefix("as_", Naming.ToSnake(tgt))}(&self) -> Option<&dyn {tgt}> {{ Some(self) }}");
        for (var i = 0; i < im.Methods.Count; i++)
        {
            var m = im.Methods[i];
            var inherentName = m.InherentName ?? m.Name;
            var inherent = st.Methods.First(f => f.Name == inherentName);
            var ps = new List<string>();
            switch (m.Self)
            {
                case SelfKind.Value: ps.Add("self"); break;
                case SelfKind.Ref: ps.Add("&self"); break;
                case SelfKind.RefMut: ps.Add("&mut self"); break;
            }

            // Each trait param is adapted to the inherent param's strategy. Explicit C# ref/out params
            // are already borrowed in the trait signature and forward directly; owned params acquire a
            // local borrow when the inherent method's analysis requires one.
            // `IComparer<T>` is the exception: its trait method takes `&T` (so callers can compare elements
            // borrowed out of a `Vec` without moving them), so its params render as references and forward
            // either as-is (inherent already borrows) or dereferenced (inherent takes the value by Copy).
            var byRefTrait = im.TraitName == "IComparer";
            var args = new List<string>();
            for (var k = 0; k < m.Params.Count; k++)
            {
                var p = m.Params[k];
                var strat = k < inherent.Params.Count ? inherent.Params[k].Strategy : OwnershipStrategy.Move;
                if (byRefTrait)
                {
                    ps.Add($"{p.Name}: &{RenderTypeBare(p.Type)}");
                    args.Add(strat is OwnershipStrategy.Ref or OwnershipStrategy.RefMut ? p.Name : $"*{p.Name}");
                    continue;
                }

                if (p.Strategy is OwnershipStrategy.Ref or OwnershipStrategy.RefMut)
                {
                    ps.Add($"{p.Name}: {RenderTraitParamType(p.Type, p.Strategy)}");
                    args.Add(strat is OwnershipStrategy.Ref or OwnershipStrategy.RefMut ? p.Name : $"*{p.Name}");
                    continue;
                }

                var mut = strat == OwnershipStrategy.RefMut ? "mut " : string.Empty;
                ps.Add($"{mut}{p.Name}: {RenderTraitParamType(p.Type, OwnershipStrategy.Move)}");
                // A `&dyn Fn` trait param forwards straight to the inherent `impl Fn` param (it satisfies
                // the bound directly); other params adapt to the inherent param's borrow strategy.
                if (p.Type is DynFnType)
                {
                    args.Add(p.Name);
                    continue;
                }

                args.Add(strat switch
                {
                    OwnershipStrategy.Ref => $"&{p.Name}",
                    OwnershipStrategy.RefMut => $"&mut {p.Name}",
                    _ => p.Name
                });
            }

            var ret = m.ReturnType is UnitType
                ? string.Empty
                : $" -> {RenderType(m.ReturnType, OwnershipStrategy.Move)}";
            var call = $"self.{inherentName}({string.Join(", ", args)})";
            // A now-fallible trait method whose OWN implementation never throws: the inherent method
            // returns the plain value, so wrap the forwarding call in `Ok(..)` to satisfy `Result`.
            if (m.ReturnType is ResultType && inherent.ReturnType is not ResultType)
                call = m.ReturnType is ResultType { Ok: UnitType } ? $"{{ {call}; Ok(()) }}" : $"Ok({call})";
            Line($"fn {m.Name}({string.Join(", ", ps)}){ret} {{");
            _indent++;
            Line(m.ReturnType is UnitType ? $"{call};" : call);
            _indent--;
            Line("}");
            if (i < im.Methods.Count - 1) Line(string.Empty);
        }

        _indent--;
        Line("}");
    }

    private void RenderFreeFunction(IrFunction fn)
    {
        RenderMethod(fn);
    }

    private void RenderMethod(IrFunction fn)
    {
        var previousParams = _currentParams;
        var previousSelfBorrowed = _selfBorrowed;
        _currentParams = fn.Params.ToDictionary(p => p.Name, StringComparer.Ordinal);
        _selfBorrowed = fn.Self is SelfKind.Ref or SelfKind.RefMut;
        foreach (var attr in fn.Attributes) Line(attr);

        var ps = new List<string>();
        switch (fn.Self)
        {
            case SelfKind.Value: ps.Add("self"); break;
            case SelfKind.Ref: ps.Add("&self"); break;
            case SelfKind.RefMut: ps.Add("&mut self"); break;
        }

        foreach (var p in fn.Params)
        {
            // C# parameters are mutable locals; a reassigned param needs `mut` in Rust regardless
            // of its passing strategy (a Copy `int` param too, not just owned/Move params).
            var mut = p.Mutated ? "mut " : string.Empty;
            ps.Add($"{mut}{p.Name}: {RenderParamType(p)}");
        }

        var vis = fn.IsPublic ? "pub " : string.Empty;
        var ret = fn.ReturnType is UnitType ? string.Empty : $" -> {RenderType(fn.ReturnType, OwnershipStrategy.Move)}";
        Line($"{vis}fn {fn.Name}{Generics(fn.TypeParams)}({string.Join(", ", ps)}){ret} {{");
        _indent++;
        RenderBlock(fn.Body, tail: true);
        _indent--;
        Line("}");
        _currentParams = previousParams;
        _selfBorrowed = previousSelfBorrowed;
    }

    private void RenderBlock(IReadOnlyList<IrStmt> body, bool tail = false)
    {
        for (var idx = 0; idx < body.Count; idx++)
        {
            var isLast = idx == body.Count - 1;
            if (tail && isLast && IsTailConvertible(body[idx]))
                RenderStmtTail(body[idx]);
            else
                RenderStmt(body[idx]);
        }
    }

    // Renders an `if [/ else if / else]` chain. A lone `else { if .. }` collapses into `else if ..`
    // (avoids clippy::collapsible_else_if). In tail position each branch's trailing `return` folds to a
    // bare tail expression.
    private void RenderIfStmt(IrExpr cond, IReadOnlyList<IrStmt> then, IReadOnlyList<IrStmt>? els, bool tail)
    {
        Line($"if {RenderExpr(cond)} {{");
        _indent++;
        RenderBlock(then, tail);
        _indent--;

        while (els is [IfStmt nested])
        {
            Line($"}} else if {RenderExpr(nested.Cond)} {{");
            _indent++;
            RenderBlock(nested.Then, tail);
            _indent--;
            els = nested.Else;
        }

        if (els is null)
        {
            Line("}");
        }
        else
        {
            Line("} else {");
            _indent++;
            RenderBlock(els, tail);
            _indent--;
            Line("}");
        }
    }

    // A statement in tail position whose trailing `return expr;` can be rewritten as a bare tail
    // expression `expr` (dropping the `return` keyword and `;`) without changing semantics — the
    // idiomatic Rust form (avoids clippy::needless_return). Only shapes that are genuinely the block's
    // value qualify: a value-return, or an if/else / match / block all of whose branches also qualify
    // (so both arms yield the same value expression and the construct type-checks as an expression).
    private static bool IsTailConvertible(IrStmt s) => s switch
    {
        ReturnStmt => true,
        // The emptiness guards must come FIRST: `[^1]` on an empty branch threw and aborted the whole
        // file, and an empty branch has no tail value anyway.
        IfStmt { Else: { } els } i => i.Then.Count > 0 && els.Count > 0
                                      && IsTailConvertible(i.Then[^1]) && IsTailConvertible(els[^1]),
        MatchStmt ms => ms.Arms.Count > 0 && ms.Arms.All(a => a.Body.Count > 0 && IsTailConvertible(a.Body[^1])),
        BlockStmt { Transparent: false } blk => blk.Stmts.Count > 0 && IsTailConvertible(blk.Stmts[^1]),
        _ => false,
    };

    // Renders a tail-convertible statement, turning trailing `return`s into bare tail expressions.
    private void RenderStmtTail(IrStmt s)
    {
        switch (s)
        {
            case ReturnStmt { Value: { } v }:
                Line(RenderExpr(v));
                break;

            case ReturnStmt:
                // Bare `return;` in tail position is a no-op — drop it entirely.
                break;

            case IfStmt i:
                RenderIfStmt(i.Cond, i.Then, i.Else!, tail: true);
                break;

            case MatchStmt ms:
                Line($"match {RenderExpr(ms.Scrutinee)} {{");
                _indent++;
                foreach (var arm in ms.Arms)
                {
                    Line($"{arm.Pattern} => {{");
                    _indent++;
                    RenderBlock(arm.Body, tail: true);
                    _indent--;
                    Line("}");
                }

                _indent--;
                Line("}");
                break;

            case BlockStmt blk:
                Line("{");
                _indent++;
                RenderBlock(blk.Stmts, tail: true);
                _indent--;
                Line("}");
                break;
        }
    }

    // Renders a statement to a single inline string (no `Line` buffer) for embedding inside a
    // `BlockExpr`'s `({ ... })` — e.g. a block-bodied closure `|a, b| ({ .. })`. Recursive: nested
    // blocks/control flow render as brace-delimited groups (valid, if unindented, Rust).
    private static string RenderStmtInline(IrStmt s)
    {
        switch (s)
        {
            case LetStmt l:
                return $"let {(l.Mutable ? "mut " : string.Empty)}{l.Name}{LetTypeAnnotation(l)}{(l.Init is null ? string.Empty : $" = {RenderExpr(l.Init)}")};";
            case AssignStmt a when a.Target is IndexAccess
                { Receiver.Type: NamedType { Name: "HashMap" or "ObjectMap" or "StringListMap" } } mapIdx:
                return a.Op == "="
                    ? $"{RenderExpr(mapIdx.Receiver)}.insert({RenderExpr(mapIdx.Index)}, {RenderExpr(a.Value)});"
                    : $"*{RenderExpr(mapIdx.Receiver)}.get_mut(&({RenderExpr(mapIdx.Index)})).unwrap() {a.Op} {RenderExpr(a.Value)};";
            case AssignStmt a:
                return $"{RenderAssign(a.Target, a.Op, a.Value)};";
            case ExprStmt e:
                var inlineExpr = RenderExpr(e.Expr);
                return inlineExpr == "()" ? string.Empty : $"{inlineExpr};";
            case ReturnStmt r:
                return r.Value is null ? "return;" : $"return {RenderExpr(r.Value)};";
            case IfStmt i:
            {
                var thenBlk = $"{{ {RenderStmtsInline(i.Then)} }}";
                return i.Else is null
                    ? $"if {RenderExpr(i.Cond)} {thenBlk}"
                    : $"if {RenderExpr(i.Cond)} {thenBlk} else {{ {RenderStmtsInline(i.Else)} }}";
            }
            case WhileStmt w:
                return $"while {RenderExpr(w.Cond)} {{ {RenderStmtsInline(w.Body)} }}";
            case ForRangeStmt f:
                return $"for {f.Var} in {RenderExpr(f.Start)}{(f.Inclusive ? "..=" : "..")}{RenderExpr(f.End)} {{ {RenderStmtsInline(f.Body)} }}";
            case ForEachStmt fe:
                return $"for {(fe.DerefBind ? "&" : string.Empty)}{fe.Var} in {(fe.ByRef ? "&" : string.Empty)}{RenderExpr(fe.Iter)} {{ {RenderStmtsInline(fe.Body)} }}";
            case BlockStmt blk:
                return blk.Transparent ? RenderStmtsInline(blk.Stmts) : $"{{ {RenderStmtsInline(blk.Stmts)} }}";
            case PanicStmt p:
                return p.LiteralMessage is not null ? $"panic!({p.LiteralMessage});"
                    : p.DynMessage is not null ? $"panic!(\"{{}}\", {RenderExpr(p.DynMessage)});"
                    : "panic!();";
            case ThrowStmt th:
                return th.LiteralMessage is not null ? $"panic!({th.LiteralMessage});"
                    : th.DynMessage is not null ? $"panic!(\"{{}}\", {RenderExpr(th.DynMessage)});"
                    : "panic!();";
            case MatchStmt ms:
                return $"match {RenderExpr(ms.Scrutinee)} {{ {string.Join(" ", ms.Arms.Select(arm => $"{arm.Pattern} => {{ {RenderStmtsInline(arm.Body)} }}"))} }}";
            case RawStmt raw:
                return raw.Rust;
            default:
                return "/* unsupported inline stmt */";
        }
    }

    private static string RenderStmtsInline(IReadOnlyList<IrStmt> stmts, bool tail = false)
    {
        var parts = new string[stmts.Count];
        for (var idx = 0; idx < stmts.Count; idx++)
        {
            var isLast = idx == stmts.Count - 1;
            parts[idx] = tail && isLast && IsTailConvertible(stmts[idx])
                ? RenderStmtInlineTail(stmts[idx])
                : RenderStmtInline(stmts[idx]);
        }

        return string.Join(" ", parts.Where(p => p.Length > 0));
    }

    // Inline analogue of RenderStmtTail: renders a tail-convertible statement with trailing `return`s
    // turned into bare tail expressions (drops clippy::needless_return inside block-bodied closures).
    private static string RenderStmtInlineTail(IrStmt s) => s switch
    {
        ReturnStmt { Value: { } v } => RenderExpr(v),
        ReturnStmt => string.Empty,
        IfStmt i =>
            $"if {RenderExpr(i.Cond)} {{ {RenderStmtsInline(i.Then, true)} }} else {{ {RenderStmtsInline(i.Else!, true)} }}",
        MatchStmt ms =>
            $"match {RenderExpr(ms.Scrutinee)} {{ {string.Join(" ", ms.Arms.Select(arm => $"{arm.Pattern} => {{ {RenderStmtsInline(arm.Body, true)} }}"))} }}",
        BlockStmt blk => $"{{ {RenderStmtsInline(blk.Stmts, true)} }}",
        _ => RenderStmtInline(s),
    };


    // An explicit `let` type annotation for an initializer whose type Rust cannot infer on its own:
    // a bare `None` (unknown Option inner type) or `Default::default()` (unknown target type).
    // Other inits are left un-annotated.
    private static string LetTypeAnnotation(LetStmt l)
    {
        if (l.Init is null || l.DeclaredType is UnitType) return string.Empty;
        return l.Init is LiteralExpr { Text: "None" } or RawExpr { Rust: "Default::default()" }
            ? $": {RenderTypeBare(l.DeclaredType)}"
            : string.Empty;
    }

    private void RenderStmt(IrStmt s)
    {
        switch (s)
        {
            case LetStmt let:
            {
                var mut = let.Mutable ? "mut " : string.Empty;
                var init = let.Init is null ? string.Empty : $" = {RenderExpr(let.Init)}";
                Line($"let {mut}{let.Name}{LetTypeAnnotation(let)}{init};");
                break;
            }

            case AssignStmt a:
                // `dict[k] = v` -> `dict.insert(k, v)`; `dict[k] OP= v` -> `*dict.get_mut(&k).unwrap() OP= v`
                // (HashMap has no IndexMut, so an assignment through `[]` must go via insert/get_mut).
                if (a.Target is IndexAccess
                    { Receiver.Type: NamedType { Name: "HashMap" or "ObjectMap" or "StringListMap" } } mapIdx)
                    Line(a.Op == "="
                        ? $"{RenderExpr(mapIdx.Receiver)}.insert({RenderExpr(mapIdx.Index)}, {RenderExpr(a.Value)});"
                        : $"*{RenderExpr(mapIdx.Receiver)}.get_mut(&({RenderExpr(mapIdx.Index)})).unwrap() {a.Op} {RenderExpr(a.Value)};");
                else
                    Line($"{RenderAssign(a.Target, a.Op, a.Value)};");

                break;

            case ExprStmt e:
                // A statement that lowers to the unit value `()` (e.g. an erased `Task.CompletedTask`)
                // has no effect — skip it rather than emit a bare `();` (clippy::no_effect).
                var exprStr = RenderExpr(e.Expr);
                if (exprStr != "()") Line($"{exprStr};");
                break;

            case ReturnStmt r:
                Line(r.Value is null ? "return;" : $"return {RenderExpr(r.Value)};");
                break;

            case IfStmt i:
                RenderIfStmt(i.Cond, i.Then, i.Else, tail: false);
                break;

            case WhileStmt w:
                // `while(true)` -> Rust `loop`: `while true` is NOT seen as diverging by rustc, so a
                // function whose only exits are `return`s inside the loop would "fall off" to `()`
                // (E0308). `loop` IS divergence-aware, so the trailing unreachable path type-checks.
                var whileCond = RenderExpr(w.Cond);
                Line(whileCond == "true" ? "loop {" : $"while {whileCond} {{");
                _indent++;
                RenderBlock(w.Body);
                _indent--;
                Line("}");
                break;

            case ForRangeStmt f:
            {
                var range = f.Inclusive ? "..=" : "..";
                Line($"for {f.Var} in {RenderExpr(f.Start)}{range}{RenderExpr(f.End)} {{");
                _indent++;
                RenderBlock(f.Body);
                _indent--;
                Line("}");
                break;
            }

            case ForEachStmt fe:
                Line(
                    $"for {(fe.DerefBind ? "&" : string.Empty)}{fe.Var} in {(fe.ByRef ? "&" : string.Empty)}{RenderExpr(fe.Iter)} {{");
                _indent++;
                var reboundRef = fe.ByRef && !fe.DerefBind && _refBindings.Add(fe.Var);
                RenderBlock(fe.Body);
                if (reboundRef) _refBindings.Remove(fe.Var);
                _indent--;
                Line("}");
                break;

            case BlockStmt blk:
                if (blk.Transparent)
                {
                    // Inline: no braces, so the inner bindings stay visible in the enclosing scope.
                    RenderBlock(blk.Stmts);
                }
                else
                {
                    Line("{");
                    _indent++;
                    RenderBlock(blk.Stmts);
                    _indent--;
                    Line("}");
                }

                break;

            case PanicStmt p:
                if (p.LiteralMessage is not null)
                    Line($"panic!({p.LiteralMessage});");
                else if (p.DynMessage is not null)
                    Line($"panic!(\"{{}}\", {RenderExpr(p.DynMessage)});");
                else
                    Line("panic!();");
                break;

            // A throw left un-lowered (non-fallible context / scoreboard) keeps panic semantics.
            case ThrowStmt th:
                if (th.LiteralMessage is not null)
                    Line($"panic!({th.LiteralMessage});");
                else if (th.DynMessage is not null)
                    Line($"panic!(\"{{}}\", {RenderExpr(th.DynMessage)});");
                else
                    Line("panic!();");
                break;

            case RawStmt raw:
                Line(raw.Rust);
                break;

            // try/catch/finally -> a `Result`-boundary: the try body runs in an immediately-invoked
            // closure returning `Result`, and the `match` on it runs the matching `catch` handler
            // (selected by `Error` variant) or re-propagates. `finally` runs on every path.
            case TryCatchStmt tc:
            {
                var retTy = tc.ReturnsValue ? RenderType(tc.ValueType, OwnershipStrategy.Move) : "()";
                var hasGeneral = tc.Catches.Any(c => c.Variant is null);

                Line($"match (|| -> Result<{retTy}> {{");
                _indent++;
                RenderBlock(tc.Try);
                if (!tc.ReturnsValue) Line("Ok(())");
                _indent--;
                Line("})() {");
                _indent++;

                if (tc.ReturnsValue)
                {
                    // The try returned a value: run `finally`, then hand it back to the method.
                    Line("Ok(__v) => {");
                    _indent++;
                    RenderBlock(tc.Finally);
                    Line(tc.MethodFallible ? "return Ok(__v);" : "return __v;");
                    _indent--;
                    Line("}");
                }
                else
                {
                    Line("Ok(_) => {}");
                }

                foreach (var c in tc.Catches)
                {
                    var bind = c.Binding ?? "_";
                    var pat = c.Variant is null ? $"Err({bind})" : $"Err(Error::{c.Variant}({bind}))";
                    Line($"{pat} => {{");
                    _indent++;
                    RenderBlock(c.Handler);
                    if (tc.ReturnsValue) RenderBlock(tc.Finally); // value shape returns in-arm, so run finally here
                    _indent--;
                    Line("}");
                }

                if (!hasGeneral)
                {
                    if (tc.MethodFallible)
                    {
                        // No general catch: an unmatched error is re-propagated (the method is fallible).
                        Line("Err(__e) => {");
                        _indent++;
                        if (tc.ReturnsValue) RenderBlock(tc.Finally);
                        Line("return Err(__e);");
                        _indent--;
                        Line("}");
                    }
                    else
                    {
                        // Non-fallible: the closure can't produce an uncaught error (the analysis proved
                        // the try body has none), but the `match` must still be exhaustive over `Result`.
                        Line(tc.ReturnsValue ? "Err(_) => unreachable!()," : "Err(_) => {}");
                    }
                }

                _indent--;
                Line("}");
                if (!tc.ReturnsValue) RenderBlock(tc.Finally); // side-effect shape falls through, so run finally after
                break;
            }

            case MatchStmt ms:
                Line($"match {RenderExpr(ms.Scrutinee)} {{");
                _indent++;
                foreach (var arm in ms.Arms)
                {
                    Line($"{arm.Pattern} => {{");
                    _indent++;
                    RenderBlock(arm.Body);
                    _indent--;
                    Line("}");
                }

                _indent--;
                Line("}");
                break;
        }
    }

    public static string RenderExpr(IrExpr e)
    {
        return e switch
        {
            LiteralExpr lit => lit.Text,
            LocalRef l => l.Name,
            ParamRef p => _currentParams.TryGetValue(p.Name, out var parameter) && parameter.ByRef
                ? $"(*{p.Name})"
                : p.Name,
            SelfRef => "self",
            FieldAccess fa => $"{RenderExpr(fa.Receiver)}.{fa.Field}",
            // Parenthesize the index: `as` binds tighter than `-`/`+`, so a compound index like
            // `i - 1 as usize` would wrongly cast only the `1` (`i - (1 as usize)` = i32 - usize).
            // A HashMap is keyed by `&K` (no `usize` cast); Vec/array/slice index by `usize`.
            IndexAccess ix => ix.Receiver.Type is NamedType { Name: "HashMap" or "ObjectMap" or "StringListMap" }
                ? $"{RenderExpr(ix.Receiver)}[&({RenderExpr(ix.Index)})]"
                : ix.Index is LiteralExpr { Text: var idxLit } && idxLit.Length > 0 && idxLit.All(char.IsDigit)
                    ? $"{RenderExpr(ix.Receiver)}[{idxLit}]"
                    : $"{RenderExpr(ix.Receiver)}[({RenderExpr(ix.Index)}) as usize]",
            // String concatenation: emit `format!` instead of `+`. Rust's `+` for strings demands an
            // owned `String` on the left and `&str` on the right; `format!` accepts any `Display`
            // operand (owned/borrowed `String`, `&str`, or even a non-string like an int), so it
            // sidesteps every ownership/type mismatch a borrowed `&String` LHS would otherwise hit.
            BinaryExpr b when b.Op == "+" && b.Type is StringType =>
                RenderStringConcat(b),
            BinaryExpr b =>
                $"{RenderOperand(b.Left, Prec(b.Op), false)} {b.Op} {RenderOperand(b.Right, Prec(b.Op), true)}",
            // A unary operator binds tighter than any binary, so a binary operand needs parens (`!(a >> b)`).
            UnaryExpr u => u.Operand is BinaryExpr
                ? $"{u.Op}({RenderExpr(u.Operand)})"
                : $"{u.Op}{RenderExpr(u.Operand)}",
            // `as` binds tighter than any binary operator, so a binary operand must be parenthesized:
            // `(uint)(block & 0xFFFF)` is `(block & 0xFFFF) as u32`, NOT `block & (0xFFFF as u32)`.
            CastExpr c => c.Operand is BinaryExpr
                ? $"(({RenderExpr(c.Operand)}) as {RenderTypeBare(c.Target)})"
                : $"({RenderExpr(c.Operand)} as {RenderTypeBare(c.Target)})",
            // A pattern-binding condition is only valid as the condition of an `if`/`while`,
            // where the surrounding `RenderStmt` prefixes `if `/`while `, yielding `if let`/`while let`.
            LetCondExpr lc => $"let {lc.Pattern}({lc.Binding}) = {RenderExpr(lc.Source)}",
            NewExpr n => $"{n.Target.Name}::new({RenderCallArgs(n.Args, n.Symbol)})",
            StructInitExpr si =>
                $"{si.Target.Name} {{ {string.Join(", ", si.Inits.Select(i => RenderFieldInit(i.Field, i.Value)))} }}",
            IntrinsicExpr ic => RenderIntrinsic(ic),
            ArrayInitExpr a => $"vec![{RenderArgs(a.Elems)}]",
            ArrayRepeatExpr a => $"vec![{RenderExpr(a.Value)}; ({RenderExpr(a.Count)}) as usize]",
            CondExpr c => RenderCond(c),
            ClosureExpr cl => $"|{string.Join(", ", cl.Params.Select((parameter, index) =>
                cl.ExplicitParamTypes is { } types && index < types.Count
                    ? $"mut {parameter}: {RenderTypeBare(types[index])}"
                    : parameter))}| {RenderExpr(cl.Body)}",
            TupleExpr tp => $"({RenderArgs(tp.Items)})",
            RangeExpr r => $"({RenderExpr(r.Start)}..{RenderExpr(r.End)})",
            SliceRangeExpr sr => $"{RenderExpr(sr.Recv)}[..({RenderExpr(sr.End)}) as usize]",
            SliceFromToExpr sft =>
                $"{RenderExpr(sft.Recv)}[({RenderExpr(sft.Start)}) as usize..({RenderExpr(sft.End)}) as usize]",
            SliceExpr s =>
                $"{RenderExpr(s.Recv)}[{(s.Start is null ? string.Empty : RenderExpr(s.Start))}..{(s.End is null ? string.Empty : RenderExpr(s.End))}].{(s.Recv.Type is StringType ? "to_string" : "to_vec")}()",
            LetExpr le => $"({{ let {le.Name} = {RenderExpr(le.Init)}; {RenderExpr(le.Body)} }})",
            // Block-bodied closure / statement block with no trailing value: the last statement is the
            // tail, so render it as a bare block whose final `return` folds into a tail expression.
            BlockExpr be when be.Result is RawExpr { Rust: "" } =>
                $"{{ {RenderStmtsInline(be.Stmts, tail: true)} }}",
            BlockExpr be =>
                $"({{ {RenderStmtsInline(be.Stmts)} {RenderExpr(be.Result)} }})",
            MethodCallExpr { Receiver: ParamRef p, Method: "as_str", Args.Count: 0 }
                when _currentParams.TryGetValue(p.Name, out var stringParam)
                     && stringParam is { Strategy: OwnershipStrategy.Ref, Type: StringType } => p.Name,
            MethodCallExpr { Receiver: ParamRef p, Method: "clone", Args.Count: 0 }
                when _currentParams.TryGetValue(p.Name, out var clonedStringParam)
                     && clonedStringParam is { Strategy: OwnershipStrategy.Ref, Type: StringType } =>
                $"{p.Name}.to_string()",
            // `Option::unwrap` and friends take `self` BY VALUE, so a borrowed receiver has to be
            // cloned first (E0507: cannot move out of a shared reference).
            MethodCallExpr m when ConsumesReceiver.Contains(m.Method) && IsBorrowedByOwningUse(m.Receiver) =>
                $"{RenderExpr(m.Receiver)}.clone().{m.Method}({RenderCallArgs(m.Args, m.Symbol)})",
            MethodCallExpr m => $"{RenderExpr(m.Receiver)}.{m.Method}({RenderCallArgs(m.Args, m.Symbol)})",
            CallExpr { Callee: "Box::new", Receiver: null, Args: [StaticReadExpr sr] } c0 =>
                $"{SmartPtrCtor(c0.Type)}((*{sr.Name}).clone())",
            CallExpr { Callee: "Box::new", Receiver: null, Type: DynTraitType } c1 =>
                $"Arc::new({RenderCallArgs(c1.Args, c1.Symbol)})",
            CallExpr { Callee: "println!", Args: [_, var value] } when value.Type is PrimType { Name: "bool" } =>
                $"println!(\"{{}}\", if {RenderExpr(value)} {{ \"True\" }} else {{ \"False\" }})",
            CallExpr c when c.Receiver is null => $"{c.Callee}({RenderCallArgs(c.Args, c.Symbol)})",
            CallExpr c => $"{RenderExpr(c.Receiver!)}.{c.Callee}({RenderCallArgs(c.Args, c.Symbol)})",
            TryExpr t => $"{RenderExpr(t.Inner)}?",
            RawExpr raw => raw.Rust,
            MatchExpr mx =>
                $"match {RenderExpr(mx.Scrutinee)} {{ {string.Join(", ", mx.Arms.Select(a => $"{a.Pattern}{(a.Guard is null ? string.Empty : $" if {RenderExpr(a.Guard)}")} => {RenderExpr(a.Body)}"))} }}",
            StaticReadExpr sr => sr.Name,
            _ => "todo!()"
        };
    }

    // Rust binary-operator precedence (higher binds tighter). Used to reconstruct the MINIMAL parens
    // that preserve the IR tree's grouping — the flat renderer would otherwise drop the author's
    // explicit parens (`(a-b)*c` -> `a-b*c`) and mis-handle C#/Rust precedence divergences (`&` vs `==`).
    private static int Prec(string op)
    {
        return op switch
        {
            "*" or "/" or "%" => 10,
            "+" or "-" => 9,
            "<<" or ">>" => 8,
            "&" => 7,
            "^" => 6,
            "|" => 5,
            "==" or "!=" or "<" or ">" or "<=" or ">=" => 4,
            "&&" => 3,
            "||" => 2,
            _ => 1
        };
    }

    // Render a binary operand, wrapping it in parens when its own precedence would otherwise let rustc
    // reparse it into a different tree. Left-associative: the right operand also needs parens at EQUAL
    // precedence (`a - (b - c)`).
    private static string RenderOperand(IrExpr e, int parentPrec, bool isRight)
    {
        var s = RenderExpr(e);
        if (e is BinaryExpr b)
        {
            var p = Prec(b.Op);
            if (p < parentPrec || (isRight && p == parentPrec)) return $"({s})";
        }

        return s;
    }

    private static string RenderArgs(IReadOnlyList<IrExpr> args)
    {
        return string.Join(", ", args.Select(RenderValueArg));
    }

    // Render a struct-literal field init, using Rust's field shorthand `{ x }` when the value is just the
    // local `x` of the same name (avoids clippy::redundant_field_names).
    private static string RenderFieldInit(string field, IrExpr value)
    {
        var rendered = RenderExpr(value);
        return rendered == field ? field : $"{field}: {rendered}";
    }

    private static readonly HashSet<string> CompoundOps =
        new() { "+", "-", "*", "/", "%", "&", "|", "^", "<<", ">>" };

    // Render an assignment, folding `x = x OP y` into the compound form `x OP= y`
    // (avoids clippy::assign_op_pattern). Skipped for string concatenation (which renders via `format!`,
    // not `+`); the LHS must be structurally the target (compared by rendered form). No trailing `;`.
    private static string RenderAssign(IrExpr target, string op, IrExpr value)
    {
        target = AsMutPlace(target);
        if (op == "=" && value is BinaryExpr b && b.Type is not StringType && CompoundOps.Contains(b.Op))
        {
            var t = RenderExpr(target);
            if (RenderExpr(b.Left) == t)
                return $"{t} {b.Op}= {RenderExpr(b.Right)}";
        }

        return $"{RenderExpr(target)} {op} {RenderExpr(value)}";
    }

    // An assignment target has to be a MUTABLE place, so any `Option::as_ref` on the path to it must
    // be `as_mut` (`opt.as_ref().unwrap()[i] = v` is E0596).
    private static IrExpr AsMutPlace(IrExpr e) => e switch
    {
        MethodCallExpr { Method: "as_ref" } m => m with { Method = "as_mut" },
        MethodCallExpr m => m with { Receiver = AsMutPlace(m.Receiver) },
        IndexAccess ix => ix with { Receiver = AsMutPlace(ix.Receiver) },
        FieldAccess fa => fa with { Receiver = AsMutPlace(fa.Receiver) },
        _ => e
    };

    // Render a conditional expression as an `if { .. } else if { .. } else { .. }` chain, collapsing a
    // nested `else { if .. }` into `else if ..` (avoids clippy::collapsible_else_if).
    private static string RenderCond(CondExpr c)
    {
        var sb = new StringBuilder();
        sb.Append($"if {RenderExpr(c.Cond)} {{ {RenderExpr(c.Then)} }}");
        var els = c.Else;
        while (els is CondExpr nested)
        {
            sb.Append($" else if {RenderExpr(nested.Cond)} {{ {RenderExpr(nested.Then)} }}");
            els = nested.Else;
        }

        sb.Append($" else {{ {RenderExpr(els)} }}");
        return sb.ToString();
    }

    // Render a string `+` concatenation as a single flat `format!`. Flattening the left-associative
    // chain (`a + b + c` -> one `format!("{}{}{}", ..)` rather than a nested `format!(format!(..))`)
    // avoids clippy::format_in_format_args, and inlining string-literal operands directly into the
    // template avoids clippy::to_string_in_format_args. An all-literal concat collapses to one literal.
    private static string RenderStringConcat(BinaryExpr b)
    {
        var operands = new List<IrExpr>();

        void Flatten(IrExpr e)
        {
            if (e is BinaryExpr { Op: "+", Type: StringType } inner)
            {
                Flatten(inner.Left);
                Flatten(inner.Right);
            }
            else
            {
                operands.Add(e);
            }
        }

        Flatten(b);

        // Literal segments are kept UNDOUBLED until we know the result is a `format!`: an all-literal
        // concat collapses to a plain string literal, where a doubled brace is not an escape but two
        // real braces (it turned `\u{1}` into the invalid `\u{{1}}`).
        var segments = new List<(bool IsLiteral, string Text)>();
        var args = new List<string>();
        foreach (var raw in operands)
        {
            // The concat lowering borrows each right operand (`&x`) for the old `String + &str` path;
            // `format!` borrows implicitly, so strip it — then a string literal inlines into the template.
            var op = raw is UnaryExpr { Op: "&", Operand: var inner } ? inner : raw;
            if (TryStringLiteralContent(op, out var content))
            {
                segments.Add((true, content));
            }
            else
            {
                segments.Add((false, "{}"));
                args.Add(RenderExpr(op));
            }
        }

        if (args.Count == 0)
            return $"\"{string.Concat(segments.Select(s => s.Text))}\".to_string()";

        var template = string.Concat(segments.Select(s =>
            s.IsLiteral ? s.Text.Replace("{", "{{").Replace("}", "}}") : s.Text));
        return $"format!(\"{template}\", {string.Join(", ", args)})";
    }

    // True when `e` is a string literal (`"...".to_string()`); yields the already-Rust-escaped content
    // between the quotes (safe to embed in another Rust string literal after doubling any braces).
    private static bool TryStringLiteralContent(IrExpr e, out string content)
    {
        content = string.Empty;
        const string suffix = "\".to_string()";
        if (e is LiteralExpr { Type: StringType, Text: var t } && t.StartsWith('"') && t.EndsWith(suffix))
        {
            content = t[1..^suffix.Length];
            return true;
        }

        return false;
    }

    // Render an argument in a by-VALUE position. A bare `vec[i]` whose element is a non-Copy owned type
    // (String, struct, Vec, ..) MOVES out of the container (E0507) when consumed by value, so clone it —
    // matching C#'s value/reference-copy semantics (the source collection is left intact). Copy elements
    // (primitives) and reference elements (`&T`, where `.clone()` would change the type) are left as-is,
    // as are already-borrowed args.
    private static string RenderValueArg(IrExpr a)
    {
        if (a is UnaryExpr { Op: "*", Operand: var referenced } && IsCloneNeeded(a.Type))
            return $"{RenderExpr(referenced)}.clone()";

        if (a is IndexAccess { Receiver.Type: VecType or ArrayType or SliceType } ix
                && ix.Type is not (PrimType or RefType or null)
            || IsCloneNeeded(a.Type) && a is FieldAccess)
            return $"{RenderExpr(a)}.clone()";

        return RenderExpr(a);
    }

    /// <summary>
    ///     True when the expression RENDERS as a Rust reference. This is the piece the code generator
    ///     never tracked: strategies say what a callee wants, but nothing said what an argument already
    ///     is, so borrow/clone decisions were made by matching syntax shapes case by case.
    /// </summary>
    private static bool IsBorrowedExpr(IrExpr e) => e switch
    {
        UnaryExpr { Op: "&" or "&mut " } => true,
        // `opt.as_ref().unwrap()` / `.as_mut().unwrap()` yield a reference INTO the option.
        MethodCallExpr { Method: "unwrap", Receiver: MethodCallExpr { Method: "as_ref" or "as_mut" } } => true,
        ParamRef p => _currentParams.TryGetValue(p.Name, out var cp)
                      && cp.Strategy is OwnershipStrategy.Ref or OwnershipStrategy.RefMut,
        // `for x in &items` binds x to a reference.
        LocalRef l => _refBindings.Contains(l.Name),
        // A field read out of `&self` is a place behind a reference, not an owned value. Only counts
        // where the slot owns its value; a by-reference slot takes the place directly.
        FieldAccess { Receiver: SelfRef } => _selfBorrowed && _wantOwned,
        _ => false
    };

    /// <summary>
    ///     Adapts an argument to the shape its parameter slot DECLARES, recursing through `Option`
    ///     so `Some(f)` becomes `Some(Box::new(f))`. Returns null when nothing needs to change.
    ///     This is the (have, want) form of the question; the strategy-only rules elsewhere only ever
    ///     knew the "want" half.
    /// </summary>
    private static string? AdaptToWant(IrExpr e, RustType want, OwnershipStrategy strat)
    {
        _wantOwned = strat is OwnershipStrategy.Move or OwnershipStrategy.Copy;
        switch (want)
        {
            case not null when strat == OwnershipStrategy.Rc && e is NewExpr or StructInitExpr:
                return $"Rc::new({RenderExpr(e)})";
            case not null when strat == OwnershipStrategy.RcRefCell && e is NewExpr or StructInitExpr:
                return $"Rc::new(RefCell::new({RenderExpr(e)}))";
            case not null when strat == OwnershipStrategy.Arc && e is NewExpr or StructInitExpr:
                return $"Arc::new({RenderExpr(e)})";
            case not null when strat == OwnershipStrategy.ArcMutex && e is NewExpr or StructInitExpr:
                return $"Arc::new(Mutex::new({RenderExpr(e)}))";
            // A callable slot is `Box<dyn Fn..>`: a closure literal or a bare function path does not
            // coerce to it on its own, it has to be boxed here.
            case DynFnType when e is ClosureExpr or RawExpr:
                return $"Box::new({RenderExpr(e)})";
            case OptionType o when e is CallExpr { Callee: "Some", Args.Count: 1 } some:
            {
                // The `Some(..)` being built is a fresh owned value, whatever the slot's own strategy.
                var inner = AdaptToWant(some.Args[0], o.Inner, OwnershipStrategy.Move);
                _wantOwned = strat is OwnershipStrategy.Move or OwnershipStrategy.Copy;
                return inner is null ? null : $"Some({inner})";
            }
            // The slot OWNS its value but we only have a reference to one. `Vec`/`String` are left to
            // the `.to_vec()`/`.to_string()` rules below, which also handle a slice-backed reference.
            case not (RefType or VecType or StringType or SliceType)
                when strat is OwnershipStrategy.Move or OwnershipStrategy.Copy
                     && IsBorrowedExpr(e) && e is not UnaryExpr { Op: "&" or "&mut " }:
                return $"{RenderExpr(e)}.clone()";
            default:
                return null;
        }
    }

    // Render call args, inserting `&`/`&mut` when the callee takes a parameter by reference but the
    // argument is an owned value (a literal or already-borrowed arg is left alone).
    private static string RenderCallArgs(IReadOnlyList<IrExpr> args, IMethodSymbol? sym)
    {
        // Look up by the generic DEFINITION: a call to a generic method resolves to a constructed
        // symbol (`Sort<int>`), but the strategy map is keyed by the declaration (`Sort<T>`), and
        // `SymbolEqualityComparer.Default` treats those as distinct.
        IReadOnlyList<OwnershipStrategy>? strategies = null;
        if (sym is not null
            && !CalleeParamStrategies.TryGetValue(sym, out strategies)
            && !SymbolEqualityComparer.Default.Equals(sym, sym.OriginalDefinition))
            CalleeParamStrategies.TryGetValue(sym.OriginalDefinition, out strategies);

        if (strategies is null) return RenderArgs(args);

        // The declared parameter TYPES, so an argument can be adapted from what it IS to what the
        // slot WANTS (rather than guessing from the argument's syntactic shape alone).
        IReadOnlyList<RustType>? wants = null;
        if (sym is not null
            && !CalleeParamTypes.TryGetValue(sym, out wants)
            && !SymbolEqualityComparer.Default.Equals(sym, sym.OriginalDefinition))
            CalleeParamTypes.TryGetValue(sym.OriginalDefinition, out wants);

        var parts = new List<string>(args.Count);
        for (var i = 0; i < args.Count; i++)
        {
            var strat = i < strategies.Count ? strategies[i] : OwnershipStrategy.Move;
            var want = wants is not null && i < wants.Count ? wants[i] : null;
            _wantOwned = strat is OwnershipStrategy.Move or OwnershipStrategy.Copy;
            if (want is not null && AdaptToWant(args[i], want, strat) is { } adapted)
            {
                parts.Add(strat is OwnershipStrategy.Ref ? $"&{adapted}"
                    : strat is OwnershipStrategy.RefMut ? $"&mut {adapted}"
                    : adapted);
                continue;
            }
            // A numeric/bool literal is a Copy value passed by value (no borrow). A STRING literal,
            // however, lowers to an OWNED `"..".to_string()`, and `None` is an owned `Option`, so both
            // still need `&`/`&mut` for a by-reference param (else E0308: expected `&String`/`&Option`).
            var alreadyBorrowed = args[i] is LiteralExpr { Type: not StringType, Text: not "None" }
                                  || IsBorrowedExpr(args[i]);
            string a;
            // Unsizing (`Box<Concrete>` -> `Box<dyn Trait>`) happens at a coercion site, and taking a
            // reference is NOT one: `&Box::new(Sq{})` stays `&Box<Sq>` and fails against `&Box<dyn IShape>`.
            // Coerce through an annotated binding FIRST, then borrow the result.
            if (!alreadyBorrowed && want is DynTraitType
                                 && strat is OwnershipStrategy.Ref or OwnershipStrategy.RefMut)
            {
                var amp = strat == OwnershipStrategy.Ref ? "&" : "&mut ";
                parts.Add($"{amp}({{ let __dyn: {RenderTypeBare(want)} = {RenderExpr(args[i])}; __dyn }})");
                continue;
            }

            if (!alreadyBorrowed && strat == OwnershipStrategy.Ref)
                a = $"&{RenderExpr(args[i])}";
            else if (!alreadyBorrowed && strat == OwnershipStrategy.RefMut)
                a = $"&mut {RenderExpr(args[i])}";
            else if (strat == OwnershipStrategy.Move
                     && args[i] is ParamRef p
                     && _currentParams.TryGetValue(p.Name, out var callerParam)
                     && callerParam is { Strategy: OwnershipStrategy.Ref, Type: VecType })
                a = $"{RenderExpr(args[i])}.to_vec()";
            else if (strat == OwnershipStrategy.Move
                     && args[i] is ParamRef stringRef
                     && _currentParams.TryGetValue(stringRef.Name, out var callerStringParam)
                     && callerStringParam is { Strategy: OwnershipStrategy.Ref, Type: StringType })
                a = $"{RenderExpr(args[i])}.to_string()";
            // The general case the special cases above were standing in for: we HAVE a reference and
            // the callee wants an owned value. `.clone()` is the adaptation for every non-Copy type
            // (and works through a reference for Copy ones too).
            else if (strat == OwnershipStrategy.Move && IsBorrowedExpr(args[i])
                                                    && args[i] is not UnaryExpr { Op: "&" or "&mut " })
                a = $"{RenderExpr(args[i])}.clone()";
            else
                a = RenderValueArg(args[i]);

            parts.Add(a);
        }

        return string.Join(", ", parts);
    }

    private static string RenderIntrinsic(IntrinsicExpr ic)
    {
        string A(int i)
        {
            return RenderExpr(ic.Args[i]);
        }

        return ic.Name switch
        {
            // Work on ints and floats alike.
            "abs" or "signum" or "floor" or "ceil" or "round" or "trunc" => $"({A(0)}).{ic.Name}()",
            "max" or "min" => $"({A(0)}).{ic.Name}({A(1)})",
            "powf" or "log" or "atan2" => $"({A(0)} as f64).{ic.Name}({A(1)} as f64)",
            "hash_code" => $"stable_hash_code(&{A(0)})",
            "round_ties_even" => $"({A(0)} as f64).round_ties_even()",
            "float_sign" => $"{{ let __s = ({A(0)}) as f64; if __s.is_nan() {{ panic!(\"ArithmeticException: Sign of NaN\") }} else if __s > 0.0 {{ 1i32 }} else if __s < 0.0 {{ -1i32 }} else {{ 0i32 }} }}",
            "float_compare" => $"{{ let __a = ({A(0)}) as f64; let __b = ({A(1)}) as f64; if __a < __b {{ -1i32 }} else if __a > __b {{ 1i32 }} else if __a == __b {{ 0i32 }} else if __a.is_nan() && __b.is_nan() {{ 0i32 }} else if __a.is_nan() {{ -1i32 }} else {{ 1i32 }} }}",
            "nullable_bool_string" => $"{{ let __value = &({A(0)}); __value.as_ref().map(|__item| if *__item {{ \"True\".to_string() }} else {{ \"False\".to_string() }}).unwrap_or_default() }}",
            "nullable_to_string" => $"{{ let __value = &({A(0)}); __value.as_ref().map(|__item| __item.to_string()).unwrap_or_default() }}",
            "string_length_utf16" => $"{{ let __text = &({A(0)}); if __text.is_ascii() {{ __text.len() as i32 }} else {{ __text.encode_utf16().count() as i32 }} }}",
            "enumerable_range" => $"{{ let __start = ({A(0)}) as i64; let __count = ({A(1)}) as i64; if __count < 0 || (__count > 0 && __start + __count - 1 > i32::MAX as i64) {{ panic!(\"ArgumentOutOfRangeException: Enumerable.Range\") }} (__start..__start + __count).map(|__value| __value as i32) }}",
            "nonnegative_usize" => $"std::cmp::max(({A(0)}), 0) as usize",
            "string_compare_utf16" => $"{{ let __a = &({A(0)}); let __b = &({A(1)}); let mut __ai = __a.encode_utf16(); let mut __bi = __b.encode_utf16(); loop {{ match (__ai.next(), __bi.next()) {{ (Some(__x), Some(__y)) if __x != __y => break __x as i32 - __y as i32, (Some(_), None) => break 1, (None, Some(_)) => break -1, (None, None) => break 0, _ => {{}} }} }} }}",
            "bool_string" => $"if {A(0)} {{ \"True\".to_string() }} else {{ \"False\".to_string() }}",
            "substring_utf16" => $"{{ let __text = &({A(0)}); let __start_i = {A(1)}; if __start_i < 0 {{ panic!(\"ArgumentOutOfRangeException: start\") }} let __start = __start_i as usize; if __text.is_ascii() {{ if __start > __text.len() {{ panic!(\"ArgumentOutOfRangeException: start\") }} __text[__start..].to_string() }} else {{ let __units: Vec<u16> = __text.encode_utf16().collect(); if __start > __units.len() {{ panic!(\"ArgumentOutOfRangeException: start\") }} String::from_utf16(&__units[__start..]).unwrap() }} }}",
            "substring_utf16_len" => $"{{ let __text = &({A(0)}); let __start_i = {A(1)}; let __len_i = {A(2)}; if __start_i < 0 || __len_i < 0 {{ panic!(\"ArgumentOutOfRangeException: start or length\") }} let __start = __start_i as usize; let __len = __len_i as usize; if __text.is_ascii() {{ if __start > __text.len() || __len > __text.len() - __start {{ panic!(\"ArgumentOutOfRangeException: length\") }} __text[__start..__start + __len].to_string() }} else {{ let __units: Vec<u16> = __text.encode_utf16().collect(); if __start > __units.len() || __len > __units.len() - __start {{ panic!(\"ArgumentOutOfRangeException: length\") }} String::from_utf16(&__units[__start..__start + __len]).unwrap() }} }}",
            "index_of_utf16" => $"{{ let __text = &({A(0)}); __text.find(std::borrow::Borrow::<str>::borrow(&({A(1)}))).map(|__byte| if __text.is_ascii() {{ __byte as i32 }} else {{ __text[..__byte].encode_utf16().count() as i32 }}).unwrap_or(-1) }}",
            "string_index_utf16" => $"{{ let __text = &({A(0)}); let __index = {A(1)}; if __index < 0 {{ panic!(\"IndexOutOfRangeException\") }} let __index = __index as usize; if __text.is_ascii() {{ if __index >= __text.len() {{ panic!(\"IndexOutOfRangeException\") }} __text.as_bytes()[__index] as char }} else {{ let __unit = __text.encode_utf16().nth(__index).unwrap_or_else(|| panic!(\"IndexOutOfRangeException\")); if (0xD800..=0xDFFF).contains(&__unit) {{ panic!(\"UTF-16 surrogate cannot be represented as Rust char\") }} char::from_u32(__unit as u32).unwrap() }} }}",
            "clone_deref" => $"(*{A(0)}).clone()",
            _ => $"({A(0)} as f64).{ic.Name}()" // sqrt, exp, ln, sin, cos, ...
        };
    }

    // ---- Types ------------------------------------------------------------

    // A field type whose Rust `Default` needs NO trait bound on any element/inner type: `Vec`/`Option`/
    // the map & deque containers default to empty/None regardless of element type, and primitives/`String`
    // are `Default`. Deriving `Default` on a struct of only these fields is therefore always sound.
    private static bool IsLeafDefaultable(RustType t)
    {
        return t switch
        {
            PrimType => true,
            StringType => true,
            VecType => true,
            OptionType => true,
            NamedType n => n.Name is "HashMap" or "HashSet" or "VecDeque" or "BTreeMap" or "BTreeSet"
                or "Guid" or "DateTime" or "TimeSpan",
            _ => false
        };
    }

    private static bool IsLeafCloneable(RustType t)
    {
        return t switch
        {
            PrimType => true,
            StringType => true,
            VecType v => IsLeafCloneable(v.Elem),
            OptionType o => IsLeafCloneable(o.Inner),
            NamedType n => n.Name is "Guid" or "DateTime" or "TimeSpan",
            _ => false
        };
    }

    private static bool IsCloneable(RustType type, string ownerName) => type switch
    {
        PrimType or StringType => true,
        VecType vector => IsCloneable(vector.Elem, ownerName),
        OptionType option => IsCloneable(option.Inner, ownerName),
        BoxType box => IsCloneable(box.Inner, ownerName),
        NamedType named => named.Name == ownerName || CloneTypeNames.Contains(named.Name)
            || named.Name is "Guid" or "DateTime" or "TimeSpan",
        _ => false
    };

    // A by-reference `&Vec<T>` parameter is idiomatically a slice `&[T]`: callers pass `&vec` unchanged
    // (deref coercion) and every read the body performs (`len`, index, `iter`) works on the slice
    // (avoids clippy::ptr_arg). Only the immutable-borrow (`Ref`) form is narrowed — a param whose value
    // is mutated (`RefMut` -> `&mut Vec`, needs push/insert) or escapes (`Move` -> owned `Vec`) keeps its
    // concrete type, so a slice can never reach a position that requires the owned `Vec`. (`&String` is
    // String reads are likewise narrowed to `&str`; RenderExpr erases generated `.as_str()` calls on
    // those params, while escaping/mutated strings remain owned `String`/`&mut String`.
    private string RenderParamType(IrParam p)
    {
        if (p is { Strategy: OwnershipStrategy.Ref, Type: VecType v })
            return $"&[{RenderTypeBare(v.Elem)}]";
        if (p is { Strategy: OwnershipStrategy.Ref, Type: StringType }) return "&str";
        if (_threadSafeDelegateContext && ContainsDelegate(p.Type))
            return RenderTypeWithThreadSafeDelegate(p.Type, p.Strategy);

        return RenderType(p.Type, p.Strategy);
    }

    private static bool ContainsDelegate(RustType type) => type switch
    {
        DynFnType => true,
        OptionType option => ContainsDelegate(option.Inner),
        _ => false
    };

    private static string RenderTypeWithThreadSafeDelegate(RustType type, OwnershipStrategy strategy)
    {
        string Bare(RustType nested) => nested switch
        {
            DynFnType function => function.Ret is UnitType
                ? $"Box<dyn Fn({string.Join(", ", function.Params.Select(RenderTypeBare))}) + Send + Sync>"
                : $"Box<dyn Fn({string.Join(", ", function.Params.Select(RenderTypeBare))}) -> {RenderTypeBare(function.Ret)} + Send + Sync>",
            OptionType option => $"Option<{Bare(option.Inner)}>",
            _ => RenderTypeBare(nested)
        };

        var bare = Bare(type);
        // A borrowed closure is `&dyn Fn(..)`; only NESTED positions need the sized boxed form.
        if (type is DynFnType top && strategy is OwnershipStrategy.Ref or OwnershipStrategy.RefMut)
        {
            var args = string.Join(", ", top.Params.Select(RenderTypeBare));
            return top.Ret is UnitType
                ? $"&(dyn Fn({args}) + Send + Sync)"
                : $"&(dyn Fn({args}) -> {RenderTypeBare(top.Ret)} + Send + Sync)";
        }

        return strategy switch
        {
            OwnershipStrategy.Ref => $"&{bare}",
            OwnershipStrategy.RefMut => $"&mut {bare}",
            _ => bare
        };
    }

    private static string RenderType(RustType t, OwnershipStrategy strategy)
    {
        // A borrowed closure is `&dyn Fn(..)`, not `&Box<dyn Fn(..)>` -- the boxed form in
        // RenderTypeBare is for NESTED positions (a field, an `Option<..>`), where a sized type is
        // required. Trait signatures already use `&dyn Fn`, so this keeps the two in agreement.
        if (t is DynFnType fn && strategy is OwnershipStrategy.Ref or OwnershipStrategy.RefMut)
        {
            var args = string.Join(", ", fn.Params.Select(RenderTypeBare));
            return fn.Ret is UnitType
                ? $"&(dyn Fn({args}))"
                : $"&(dyn Fn({args}) -> {RenderTypeBare(fn.Ret)})";
        }

        return strategy switch
        {
            OwnershipStrategy.Ref => $"&{RenderTypeBare(t)}",
            OwnershipStrategy.RefMut => $"&mut {RenderTypeBare(t)}",
            OwnershipStrategy.Box => $"Box<{RenderTypeBare(t)}>",
            OwnershipStrategy.Rc => $"Rc<{RenderTypeBare(t)}>",
            OwnershipStrategy.RcRefCell => $"Rc<RefCell<{RenderTypeBare(t)}>>",
            OwnershipStrategy.Arc => $"Arc<{RenderTypeBare(t)}>",
            OwnershipStrategy.ArcMutex => $"Arc<Mutex<{RenderTypeBare(t)}>>",
            _ => RenderTypeBare(t)
        };
    }

    public static string RenderTypeBare(RustType t)
    {
        return t switch
        {
            PrimType p => p.Name,
            StringType => "String",
            UnitType => "()",
            VecType v => $"Vec<{RenderTypeBare(v.Elem)}>",
            SliceType s => s.Mutable ? $"&mut [{RenderTypeBare(s.Elem)}]" : $"&[{RenderTypeBare(s.Elem)}]",
            ArrayType a => $"[{RenderTypeBare(a.Elem)}; {a.Size}]",
            OptionType o => $"Option<{RenderTypeBare(o.Inner)}>",
            BoxType b => $"Box<{RenderTypeBare(b.Inner)}>",
            ResultType rt => $"Result<{RenderTypeBare(rt.Ok)}>",
            RefType r => r.Mutable ? $"&mut {RenderTypeBare(r.Inner)}" : $"&{RenderTypeBare(r.Inner)}",
            PtrType p => p.Mutable ? $"*mut {RenderTypeBare(p.Inner)}" : $"*const {RenderTypeBare(p.Inner)}",
            // `Arc`, not `Box`: a C# interface value is SHARED, and `Box<dyn T>` is not clonable, so a
            // holder that only has a borrow could never satisfy an owning slot. Trait methods are all
            // `&self` (see TraitParamStrategy), so nothing needs to mutate through the pointer.
            DynTraitType d => d.TypeArgs.Count == 0
                ? $"Arc<dyn {d.Name}{ThreadSafeTraitBounds(d)}>"
                : $"Arc<dyn {d.Name}<{string.Join(", ", d.TypeArgs.Select(RenderTypeBare))}>{ThreadSafeTraitBounds(d)}>",
            // NESTED delegate position (`Option<..>`, `Vec<..>`, a type argument): `impl Trait` here is
            // not a concrete type — the CALLER would have to pick one, so `None` cannot infer it and two
            // call sites passing different closures conflict. A boxed trait object is the usable form.
            DynFnType f => f.Ret is UnitType
                ? $"Box<dyn Fn({string.Join(", ", f.Params.Select(RenderTypeBare))})>"
                : $"Box<dyn Fn({string.Join(", ", f.Params.Select(RenderTypeBare))}) -> {RenderTypeBare(f.Ret)}>",
            TupleType tt => $"({string.Join(", ", tt.Elems.Select(RenderTypeBare))})",
            ImplIteratorType it => $"impl Iterator<Item = {RenderTypeBare(it.Item)}>",
            NamedType n => n.TypeArgs.Count == 0
                ? n.Name
                : $"{n.Name}<{string.Join(", ", n.TypeArgs.Select(RenderTypeBare))}>",
            _ => "()"
        };
    }

    private static string ThreadSafeTraitBounds(DynTraitType type) =>
        ThreadSafeTraitNames.Contains(type.Name) ? " + Send + Sync" : string.Empty;

    private static string SmartPtrCtor(RustType? t) => t is DynTraitType ? "Arc::new" : "Box::new";

    // Render a generic parameter/argument list (`<T, U>`), or empty when there are none.
    private static string Generics(IReadOnlyList<string> typeParams)
    {
        return typeParams.Count == 0 ? string.Empty : $"<{string.Join(", ", typeParams)}>";
    }

    // Bare type-argument list (`<T, U>`) with any trait bounds (`T: Copy`) stripped, for use in type
    // positions like `impl<..> Name<HERE>` and `.. for Name<HERE>` where bounds are illegal.
    private static string GenericArgs(IReadOnlyList<string> typeParams)
    {
        return typeParams.Count == 0
            ? string.Empty
            : $"<{string.Join(", ", typeParams.Select(StripBound))}>";
    }

    private static string StripBound(string typeParam)
    {
        var colon = typeParam.IndexOf(':');
        return colon < 0 ? typeParam : typeParam[..colon].TrimEnd();
    }

    private void Line(string text)
    {
        if (text.Length == 0)
        {
            _sb.Append('\n');
            return;
        }

        _sb.Append(new string(' ', _indent * 4)).Append(text).Append('\n');
    }
}