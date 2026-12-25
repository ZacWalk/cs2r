namespace cs2r.Pipeline;

/// <summary>
///     Phase 4b — smart-pointer lowering. After the ownership solver has labelled each
///     field with a strategy, this pass rewrites construction, sharing, and access sites
///     so the generated Rust actually type-checks:
///     • constructor params that feed a wrapped field inherit that field's strategy,
///     • a local that flows into a wrapped slot is constructed wrapped
///     (`Rc::new(RefCell::new(..))` / `Arc::new(Mutex::new(..))`),
///     • a wrapped value used more than once is `.clone()`d (cheap ref-count bump),
///     • a method call / field read through a wrapped value gets the right accessor
///     (`.borrow()` / `.borrow_mut()` / `.lock().unwrap()`).
///     Everything is expressed with existing IR nodes (method/array calls with `null`
///     symbols and `::`-qualified callee strings), so the code generator is unchanged.
/// </summary>
internal sealed class SmartPointerLowering
{
    private readonly Dictionary<(string Type, string Field), OwnershipStrategy> _fieldStrat = new();
    private readonly Dictionary<(string Type, string Field), string?> _fieldType = new();
    private readonly Dictionary<string, OwnershipStrategy> _localStrat = new();
    private readonly Dictionary<string, string?> _localType = new();
    private readonly Dictionary<string, IReadOnlyList<OwnershipStrategy>> _newParams = new();
    private readonly Dictionary<string, OwnershipStrategy> _paramStrat = new();
    private readonly Dictionary<string, string?> _paramType = new();
    private readonly Dictionary<(string Type, string Method), SelfKind> _selfKind = new();

    // Per-method scratch.
    private string _enclosing = string.Empty;

    public static void Run(IReadOnlyList<IrModule> modules)
    {
        new SmartPointerLowering().Execute(modules);
    }

    private void Execute(IReadOnlyList<IrModule> modules)
    {
        // Pass 1: index fields and method self-kinds.
        foreach (var m in modules)
        foreach (var st in m.Structs)
        {
            foreach (var f in st.Fields)
            {
                _fieldStrat[(st.Name, f.Name)] = f.Strategy;
                _fieldType[(st.Name, f.Name)] = (f.Type as NamedType)?.Name;
            }

            foreach (var fn in st.Methods) _selfKind[(st.Name, fn.Name)] = fn.Self;
        }

        // Pass 2: propagate wrapped field strategies onto the matching constructor params.
        foreach (var m in modules)
        foreach (var st in m.Structs)
        foreach (var fn in st.Methods)
            if (IsCtor(fn, out var si))
            {
                foreach (var (field, value) in si!.Inits)
                    if (value is ParamRef p
                        && _fieldStrat.TryGetValue((st.Name, field), out var s)
                        && IsWrapped(s))
                    {
                        var param = fn.Params.FirstOrDefault(x => x.Name == p.Name);
                        if (param is not null) param.Strategy = s;
                    }

                _newParams[st.Name] = fn.Params.Select(x => x.Strategy).ToList();
            }

        // Pass 3: rewrite every method body.
        foreach (var m in modules)
        foreach (var st in m.Structs)
        {
            _enclosing = st.Name;
            for (var i = 0; i < st.Methods.Count; i++)
            {
                var fn = st.Methods[i];
                BeginMethod(fn);
                var body = fn.Body.Select(RewriteStmt).ToList();
                st.Methods[i] = fn with { Body = body };
            }
        }

        foreach (var module in modules)
        {
            _enclosing = string.Empty;
            for (var i = 0; i < module.Functions.Count; i++)
            {
                var function = module.Functions[i];
                BeginMethod(function);
                module.Functions[i] = function with
                {
                    Body = function.Body.Select(RewriteStmt).ToList()
                };
            }
        }
    }

    // ---- Per-method setup -------------------------------------------------

    private void BeginMethod(IrFunction fn)
    {
        _localType.Clear();
        _localStrat.Clear();
        _paramType.Clear();
        _paramStrat.Clear();

        foreach (var p in fn.Params)
        {
            _paramType[p.Name] = (p.Type as NamedType)?.Name;
            _paramStrat[p.Name] = p.Strategy;
        }

        SeedLocalTypes(fn.Body);
        foreach (var s in fn.Body) InferLocalStrategies(s);

        bool changed;
        do
        {
            changed = false;
            PropagateAliasStrategies(fn.Body, ref changed);
        } while (changed);

        foreach (var parameter in fn.Params)
            if (_paramStrat.TryGetValue(parameter.Name, out var strategy))
                parameter.Strategy = strategy;
    }

    private void PropagateAliasStrategies(IReadOnlyList<IrStmt> body, ref bool changed)
    {
        foreach (var statement in body)
        {
            switch (statement)
            {
                case LetStmt letStmt when _localStrat.TryGetValue(letStmt.Name, out var wanted)
                                          && IsWrapped(wanted):
                    switch (letStmt.Init)
                    {
                        case ParamRef parameter
                            when _paramStrat.TryGetValue(parameter.Name, out var currentParam)
                                 && currentParam != wanted:
                            _paramStrat[parameter.Name] = wanted;
                            changed = true;
                            break;
                        case LocalRef local
                            when _localStrat.TryGetValue(local.Name, out var currentLocal)
                                 && currentLocal != wanted:
                            _localStrat[local.Name] = wanted;
                            changed = true;
                            break;
                    }
                    break;
                case IfStmt ifStatement:
                    PropagateAliasStrategies(ifStatement.Then, ref changed);
                    if (ifStatement.Else is not null)
                        PropagateAliasStrategies(ifStatement.Else, ref changed);
                    break;
                case WhileStmt whileStatement:
                    PropagateAliasStrategies(whileStatement.Body, ref changed);
                    break;
                case ForRangeStmt forStatement:
                    PropagateAliasStrategies(forStatement.Body, ref changed);
                    break;
                case ForEachStmt forEachStatement:
                    PropagateAliasStrategies(forEachStatement.Body, ref changed);
                    break;
                case BlockStmt block:
                    PropagateAliasStrategies(block.Stmts, ref changed);
                    break;
            }
        }
    }

    private void SeedLocalTypes(IReadOnlyList<IrStmt> body)
    {
        foreach (var s in body)
            switch (s)
            {
                case LetStmt let:
                    _localType[let.Name] = (let.DeclaredType as NamedType)?.Name;
                    break;
                case IfStmt i:
                    SeedLocalTypes(i.Then);
                    if (i.Else is not null) SeedLocalTypes(i.Else);
                    break;
                case WhileStmt w: SeedLocalTypes(w.Body); break;
                case ForRangeStmt f: SeedLocalTypes(f.Body); break;
                case ForEachStmt fe: SeedLocalTypes(fe.Body); break;
                case BlockStmt blk: SeedLocalTypes(blk.Stmts); break;
            }
    }

    // A local is wrapped if it flows into a wrapped constructor param or a wrapped field.
    private void InferLocalStrategies(IrStmt s)
    {
        switch (s)
        {
            case LetStmt { Init: { } init }:
                InferFromExpr(init);
                break;
            case AssignStmt a:
                if (a.Target is FieldAccess fa && a.Value is LocalRef lr)
                {
                    var ts = StrategyOf(fa);
                    if (IsWrapped(ts)) _localStrat[lr.Name] = ts;
                }

                InferFromExpr(a.Value);
                break;
            case ExprStmt e: InferFromExpr(e.Expr); break;
            case ReturnStmt { Value: { } v }: InferFromExpr(v); break;
            case IfStmt i:
                InferFromExpr(i.Cond);
                foreach (var t in i.Then) InferLocalStrategies(t);
                if (i.Else is not null)
                    foreach (var el in i.Else)
                        InferLocalStrategies(el);

                break;
            case WhileStmt w:
                foreach (var b in w.Body) InferLocalStrategies(b);
                break;
            case ForRangeStmt f:
                foreach (var b in f.Body) InferLocalStrategies(b);
                break;
            case ForEachStmt fe:
                foreach (var b in fe.Body) InferLocalStrategies(b);
                break;
            case BlockStmt blk:
                foreach (var b in blk.Stmts) InferLocalStrategies(b);
                break;
        }
    }

    private void InferFromExpr(IrExpr e)
    {
        switch (e)
        {
            case NewExpr n:
                if (_newParams.TryGetValue(n.Target.Name, out var ps))
                    for (var i = 0; i < n.Args.Count && i < ps.Count; i++)
                        if (n.Args[i] is LocalRef l && IsWrapped(ps[i]))
                            _localStrat[l.Name] = ps[i];

                foreach (var a in n.Args) InferFromExpr(a);
                break;
            case MethodCallExpr m:
                InferFromExpr(m.Receiver);
                foreach (var a in m.Args) InferFromExpr(a);
                break;
            case CallExpr c:
                if (c.Receiver is not null) InferFromExpr(c.Receiver);
                foreach (var argument in c.Args) InferFromExpr(argument);
                break;
            case FieldAccess field:
                InferFromExpr(field.Receiver);
                break;
            case IndexAccess index:
                InferFromExpr(index.Receiver);
                InferFromExpr(index.Index);
                break;
            case BinaryExpr b:
                InferFromExpr(b.Left);
                InferFromExpr(b.Right);
                break;
            case CastExpr c: InferFromExpr(c.Operand); break;
            case LetCondExpr lc: InferFromExpr(lc.Source); break;
            case CondExpr conditional:
                InferFromExpr(conditional.Cond);
                InferFromExpr(conditional.Then);
                InferFromExpr(conditional.Else);
                break;
            case TupleExpr tuple:
                foreach (var item in tuple.Items) InferFromExpr(item);
                break;
            case ArrayInitExpr array:
                foreach (var item in array.Elems) InferFromExpr(item);
                break;
            case BlockExpr block:
                foreach (var statement in block.Stmts) InferLocalStrategies(statement);
                InferFromExpr(block.Result);
                break;
        }
    }

    // ---- Statement rewriting ----------------------------------------------

    private IrStmt RewriteStmt(IrStmt s)
    {
        switch (s)
        {
            case LetStmt let:
            {
                var init = let.Init is null ? null : RewriteValue(let.Init);
                if (init is not null && _localStrat.TryGetValue(let.Name, out var ls)
                                     && IsWrapped(ls) && IsFreshConstruct(let.Init!))
                    init = WrapConstruct(init, ls);

                return let with { Init = init };
            }

            case AssignStmt a:
            {
                var value = RewriteValue(a.Value);
                var ts = StrategyOf(a.Target);
                if (IsWrapped(ts) && IsFreshConstruct(a.Value)) value = WrapConstruct(value, ts);

                return a with { Value = value };
            }

            case ExprStmt e:
                return e with { Expr = RewriteValue(e.Expr) };

            case ReturnStmt r:
                return r with { Value = r.Value is null ? null : RewriteValue(r.Value) };

            case IfStmt i:
                return i with
                {
                    Cond = RewriteValue(i.Cond),
                    Then = i.Then.Select(RewriteStmt).ToList(),
                    Else = i.Else?.Select(RewriteStmt).ToList()
                };

            case WhileStmt w:
                return w with { Cond = RewriteValue(w.Cond), Body = w.Body.Select(RewriteStmt).ToList() };

            case ForRangeStmt f:
                return f with { Body = f.Body.Select(RewriteStmt).ToList() };

            case ForEachStmt fe:
                return fe with { Iter = RewriteValue(fe.Iter), Body = fe.Body.Select(RewriteStmt).ToList() };

            case BlockStmt blk:
                return blk with { Stmts = blk.Stmts.Select(RewriteStmt).ToList() };

            default:
                return s;
        }
    }

    // ---- Expression rewriting ---------------------------------------------

    // An expression used as an r-value: wrapped bindings/fields are `.clone()`d.
    private IrExpr RewriteValue(IrExpr e)
    {
        switch (e)
        {
            case MethodCallExpr m:
                return RewriteCall(m);

            case FieldAccess fa:
            {
                var baseExpr = StrategyAdaptedBase(fa.Receiver);
                var result = (IrExpr)(fa with { Receiver = baseExpr });
                return IsWrapped(StrategyOf(fa)) ? Clone(result) : result;
            }

            case LocalRef l:
                return IsWrapped(StrategyOf(l)) ? Clone(l) : l;

            case ParamRef p:
                return IsWrapped(StrategyOf(p)) ? Clone(p) : p;

            case BinaryExpr b:
                return b with { Left = RewriteValue(b.Left), Right = RewriteValue(b.Right) };

            case CastExpr c:
                return c with { Operand = RewriteValue(c.Operand) };

            case LetCondExpr lc:
                return lc with { Source = RewriteValue(lc.Source) };

            case NewExpr n:
                return n with { Args = n.Args.Select(RewriteValue).ToList() };

            case IntrinsicExpr ic:
                return ic with { Args = ic.Args.Select(RewriteValue).ToList() };

            case CondExpr cnd:
                return cnd with
                {
                    Cond = RewriteValue(cnd.Cond), Then = RewriteValue(cnd.Then), Else = RewriteValue(cnd.Else)
                };

            case TupleExpr tp:
                return tp with { Items = tp.Items.Select(RewriteValue).ToList() };

            case ArrayInitExpr ai:
                return ai with { Elems = ai.Elems.Select(RewriteValue).ToList() };

            case ArrayRepeatExpr ar:
                return ar with { Value = RewriteValue(ar.Value), Count = RewriteValue(ar.Count) };

            case SliceExpr s:
                return s with
                {
                    Recv = RewriteValue(s.Recv),
                    Start = s.Start is null ? null : RewriteValue(s.Start),
                    End = s.End is null ? null : RewriteValue(s.End)
                };

            case SliceFromToExpr sf:
                return sf with
                {
                    Recv = RewriteValue(sf.Recv),
                    Start = RewriteValue(sf.Start),
                    End = RewriteValue(sf.End)
                };

            case LetExpr le:
                return le with { Init = RewriteValue(le.Init), Body = RewriteValue(le.Body) };

            default:
                return e;
        }
    }

    // A receiver/base: wrapped values are adapted (borrow/lock) by the caller, not cloned.
    private IrExpr StrategyAdaptedBase(IrExpr e)
    {
        switch (e)
        {
            case FieldAccess fa:
            {
                var inner = StrategyAdaptedBase(fa.Receiver);
                var access = (IrExpr)(fa with { Receiver = inner });
                var s = StrategyOf(fa);
                return IsWrapped(s) ? Adapt(access, s, false) : access;
            }

            default:
                return e; // locals / params / self handled at the call/read site
        }
    }

    private IrExpr RewriteCall(MethodCallExpr m)
    {
        var recvStrat = StrategyOf(m.Receiver);
        var innerType = NamedTypeOf(m.Receiver);
        var callee = innerType is not null && _selfKind.TryGetValue((innerType, m.Method), out var sk)
            ? sk
            : SelfKind.Ref;

        // Rewrite the receiver's *base* (reading through any wrapped prefix) but do
        // NOT adapt the receiver's own wrapped layer here — that is applied below
        // using the callee's self-kind (borrow vs borrow_mut).
        var receiverExpr = m.Receiver is FieldAccess rfa
            ? rfa with { Receiver = StrategyAdaptedBase(rfa.Receiver) }
            : m.Receiver;

        var receiver = IsWrapped(recvStrat)
            ? Adapt(receiverExpr, recvStrat, callee == SelfKind.RefMut)
            : receiverExpr;

        return m with { Receiver = receiver, Args = m.Args.Select(RewriteValue).ToList() };
    }

    // ---- Strategy / type lookups ------------------------------------------

    private OwnershipStrategy StrategyOf(IrExpr e)
    {
        return e switch
        {
            LocalRef l => _localStrat.GetValueOrDefault(l.Name, OwnershipStrategy.Move),
            ParamRef p => _paramStrat.GetValueOrDefault(p.Name, OwnershipStrategy.Move),
            FieldAccess fa => _fieldStrat.GetValueOrDefault((NamedTypeOf(fa.Receiver) ?? _enclosing, fa.Field),
                OwnershipStrategy.Move),
            _ => OwnershipStrategy.Move
        };
    }

    private string? NamedTypeOf(IrExpr e)
    {
        return e switch
        {
            SelfRef => _enclosing,
            LocalRef l => _localType.GetValueOrDefault(l.Name),
            ParamRef p => _paramType.GetValueOrDefault(p.Name),
            FieldAccess fa => _fieldType.GetValueOrDefault((NamedTypeOf(fa.Receiver) ?? _enclosing, fa.Field)),
            _ => null
        };
    }

    // ---- Construction / accessor builders ---------------------------------

    private static IrExpr WrapConstruct(IrExpr inner, OwnershipStrategy s)
    {
        return s switch
        {
            OwnershipStrategy.Rc => Call("Rc::new", inner),
            OwnershipStrategy.RcRefCell => Call("Rc::new", Call("RefCell::new", inner)),
            OwnershipStrategy.Arc => Call("Arc::new", inner),
            OwnershipStrategy.ArcMutex => Call("Arc::new", Call("Mutex::new", inner)),
            _ => inner
        };
    }

    private static IrExpr Adapt(IrExpr value, OwnershipStrategy s, bool wantMut)
    {
        return s switch
        {
            OwnershipStrategy.RcRefCell => new MethodCallExpr(value, wantMut ? "borrow_mut" : "borrow",
                Array.Empty<IrExpr>(), null),
            OwnershipStrategy.ArcMutex => new MethodCallExpr(
                new MethodCallExpr(value, "lock", Array.Empty<IrExpr>(), null), "unwrap", Array.Empty<IrExpr>(), null),
            _ => value // Rc<T> / Arc<T> deref transparently for &self access
        };
    }

    private static IrExpr Clone(IrExpr value)
    {
        return new MethodCallExpr(value, "clone", Array.Empty<IrExpr>(), null) { Type = value.Type };
    }

    private static IrExpr Call(string callee, IrExpr arg)
    {
        return new CallExpr(callee, new[] { arg });
    }

    private static bool IsWrapped(OwnershipStrategy s)
    {
        return s is OwnershipStrategy.Rc or OwnershipStrategy.RcRefCell or OwnershipStrategy.Arc
            or OwnershipStrategy.ArcMutex;
    }

    private static bool IsFreshConstruct(IrExpr e)
    {
        return e is NewExpr or StructInitExpr;
    }

    private static bool IsCtor(IrFunction fn, out StructInitExpr? si)
    {
        if (fn.Name == "new" && fn.Body.Count == 1 && fn.Body[0] is ReturnStmt { Value: StructInitExpr s })
        {
            si = s;
            return true;
        }

        si = null;
        return false;
    }
}