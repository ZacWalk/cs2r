namespace cs2r.Pipeline;

/// <summary>
///     Phase 3 — mutability &amp; borrow analysis (intra-procedural).
///     Walks each function body to find which bindings are written, then assigns:
///     • `let mut` for reassigned locals,
///     • `&self` vs `&mut self` from whether any field of `self` is mutated,
///     • `&T` / `&mut T` / owned for reference-type parameters from mutation + escape.
///     Value-type (Copy) parameters are always passed by value.
/// </summary>
internal static class MutabilityAnalysis
{
    // Names of C-like enums that are `Copy` (derive `Copy`), so a value of the type passes by value
    // (and equality is `a == b`, not `&a == b`). Populated before analysis; currently the synthesized
    // BCL enums (`JsonValueKind`, `DayOfWeek`, ...), which are always emitted with `#[derive(.. Copy ..)]`.
    public static HashSet<string> CopyEnumNames { get; set; } = new(StringComparer.Ordinal);
    public static HashSet<Microsoft.CodeAnalysis.ISymbol> MutableReceiverMethods { get; set; }
        = new(Microsoft.CodeAnalysis.SymbolEqualityComparer.Default);

    public static void Run(IrFunction fn)
    {
        var mutatedNames = new HashSet<string>();
        var selfMutated = false;
        var escaping = new HashSet<string>();

        foreach (var s in fn.Body) Visit(s, mutatedNames, ref selfMutated, escaping);

        // self kind: keep None for static; otherwise &mut self iff self is mutated.
        if (fn.Self != SelfKind.None) fn.Self = selfMutated ? SelfKind.RefMut : SelfKind.Ref;

        // Apply to locals.
        foreach (var s in fn.Body) ApplyLetMut(s, mutatedNames);

        // Parameter strategies.
        foreach (var p in fn.Params)
        {
            var mutated = mutatedNames.Contains(p.Name);
            var escapes = escaping.Contains(p.Name);
            p.Mutated = mutated;
            p.Escapes = escapes;

            if (p.ByRef)
                p.Strategy = OwnershipStrategy.RefMut;
            else if (IsCopy(p.Type))
                p.Strategy = OwnershipStrategy.Copy;
            else if (escapes)
                p.Strategy = OwnershipStrategy.Move; // ownership transferred in
            else
                p.Strategy = mutated ? OwnershipStrategy.RefMut : OwnershipStrategy.Ref;
        }
    }

    private static void Visit(IrStmt s, HashSet<string> mutated, ref bool selfMutated, HashSet<string> escaping)
    {
        switch (s)
        {
            case AssignStmt a:
                MarkTarget(a.Target, mutated, ref selfMutated);
                CollectEscapes(a.Target, a.Value, escaping);
                // The target's own sub-expressions are evaluated too (e.g. the index in
                // `buffer[post_inc!(index)] = x` mutates `index`), so visit them for reads/mutations.
                VisitExpr(a.Target, mutated, ref selfMutated);
                VisitExpr(a.Value, mutated, ref selfMutated);
                break;
            case LetStmt { Init: { } init }:
                VisitExpr(init, mutated, ref selfMutated);
                break;
            case ExprStmt e:
                VisitExpr(e.Expr, mutated, ref selfMutated);
                break;
            case ReturnStmt { Value: { } v }:
                VisitExpr(v, mutated, ref selfMutated);
                MarkEscape(v, escaping);
                break;
            case IfStmt i:
                VisitExpr(i.Cond, mutated, ref selfMutated);
                foreach (var t in i.Then) Visit(t, mutated, ref selfMutated, escaping);
                if (i.Else is not null)
                    foreach (var el in i.Else)
                        Visit(el, mutated, ref selfMutated, escaping);

                break;
            case WhileStmt w:
                VisitExpr(w.Cond, mutated, ref selfMutated);
                foreach (var b in w.Body) Visit(b, mutated, ref selfMutated, escaping);
                break;
            case ForRangeStmt f:
                foreach (var b in f.Body) Visit(b, mutated, ref selfMutated, escaping);
                break;
            case ForEachStmt fe:
                VisitExpr(fe.Iter, mutated, ref selfMutated);
                foreach (var b in fe.Body) Visit(b, mutated, ref selfMutated, escaping);
                break;
            case TryCatchStmt tc:
                foreach (var b in tc.Try) Visit(b, mutated, ref selfMutated, escaping);
                foreach (var c in tc.Catches)
                foreach (var b in c.Handler)
                    Visit(b, mutated, ref selfMutated, escaping);
                foreach (var b in tc.Finally) Visit(b, mutated, ref selfMutated, escaping);
                break;
            case BlockStmt blk:
                foreach (var b in blk.Stmts) Visit(b, mutated, ref selfMutated, escaping);
                break;
            case PanicStmt { DynMessage: { } dm }:
                VisitExpr(dm, mutated, ref selfMutated);
                break;
            case MatchStmt ms:
                VisitExpr(ms.Scrutinee, mutated, ref selfMutated);
                foreach (var arm in ms.Arms)
                    foreach (var statement in arm.Body)
                        Visit(statement, mutated, ref selfMutated, escaping);
                break;
            case ThrowStmt { DynMessage: { } tdm }:
                VisitExpr(tdm, mutated, ref selfMutated);
                break;
        }
    }

    // Rust container/string methods that take `&mut self`, used to mark a receiver binding mutable
    // when the synthesized call carries no C# symbol (e.g. `Array.Fill` -> `arr.fill(..)`).
    private static bool IsMutatingRustMethod(string name)
    {
        return name is
            "fill" or "push" or "pop" or "insert" or "remove" or "push_back" or "pop_front"
            or "push_str" or "sort" or "sort_by" or "clear" or "swap" or "truncate" or "extend" or "reverse"
            or "copy_from_slice" or "copy_within"
            or "next" or "next_max" or "next_range" or "next_double";
    }

    private static void MarkTarget(IrExpr target, HashSet<string> mutated, ref bool selfMutated)
    {
        switch (target)
        {
            case LocalRef l: mutated.Add(l.Name); break;
            case ParamRef p: mutated.Add(p.Name); break;
            case FieldAccess { Receiver: SelfRef }: selfMutated = true; break;
            // A field write mutates whatever holds the object: `local.f`, `list[i].f`, `a.b.f`.
            case FieldAccess fa: MarkTarget(fa.Receiver, mutated, ref selfMutated); break;
            // An index-assignment (`arr[i] = x`) mutates the underlying binding; recurse so
            // `local[i]`, `param[i]`, `self.field[i]`, and nested `m[i][j]` are all marked.
            case IndexAccess ix: MarkTarget(ix.Receiver, mutated, ref selfMutated); break;
            // A slice target (`dst[..n].copy_from_slice(..)`) mutates the underlying binding.
            case SliceRangeExpr sr: MarkTarget(sr.Recv, mutated, ref selfMutated); break;
            // A bounded slice target (`dst[a..b].copy_from_slice(..)` / `.fill(..)`) likewise.
            case SliceFromToExpr sf: MarkTarget(sf.Recv, mutated, ref selfMutated); break;
        }
    }

    private static void VisitExpr(IrExpr e, HashSet<string> mutated, ref bool selfMutated)
    {
        switch (e)
        {
            case UnaryExpr { Op: "++" or "--" } u:
                MarkTarget(u.Operand, mutated, ref selfMutated);
                VisitExpr(u.Operand, mutated, ref selfMutated);
                break;
            case UnaryExpr { Op: "&mut " } u:
                MarkTarget(u.Operand, mutated, ref selfMutated);
                VisitExpr(u.Operand, mutated, ref selfMutated);
                break;
            case UnaryExpr u:
                VisitExpr(u.Operand, mutated, ref selfMutated);
                break;
            case BinaryExpr b:
                VisitExpr(b.Left, mutated, ref selfMutated);
                VisitExpr(b.Right, mutated, ref selfMutated);
                break;
            case CastExpr c:
                VisitExpr(c.Operand, mutated, ref selfMutated);
                break;
            case LetCondExpr lc:
                VisitExpr(lc.Source, mutated, ref selfMutated);
                break;
            case MethodCallExpr m:
                // Synthesized container methods carry no C# symbol. User methods are marked by the
                // whole-program fixpoint once their body proves they require `&mut self`.
                var userDefined = m.Symbol is not null
                    && m.Symbol.OriginalDefinition.Locations.Any(location => location.IsInSource);
                if (userDefined
                        ? IsMutableReceiverMethod(m.Symbol)
                        : IsMutatingRustMethod(m.Method) || IsMutableReceiverMethod(m.Symbol))
                    MarkTarget(m.Receiver, mutated, ref selfMutated);

                VisitExpr(m.Receiver, mutated, ref selfMutated);
                foreach (var a in m.Args) VisitExpr(a, mutated, ref selfMutated);
                break;
            case CallExpr c:
                // The synthesized `post_inc!`/`pre_inc!` (and `--`) macros assign to their
                // operand place, so mark its underlying binding mutable.
                if (c.Callee is "post_inc!" or "post_dec!" or "pre_inc!" or "pre_dec!" && c.Args.Count == 1)
                    MarkTarget(c.Args[0], mutated, ref selfMutated);

                if (c.Receiver is not null) VisitExpr(c.Receiver, mutated, ref selfMutated);
                foreach (var a in c.Args) VisitExpr(a, mutated, ref selfMutated);
                break;
            case NewExpr n:
                foreach (var a in n.Args) VisitExpr(a, mutated, ref selfMutated);
                break;
            case StructInitExpr si:
                foreach (var (_, v) in si.Inits) VisitExpr(v, mutated, ref selfMutated);
                break;
            case IntrinsicExpr ic:
                foreach (var a in ic.Args) VisitExpr(a, mutated, ref selfMutated);
                break;
            case FieldAccess fa:
                VisitExpr(fa.Receiver, mutated, ref selfMutated);
                break;
            case IndexAccess ix:
                VisitExpr(ix.Receiver, mutated, ref selfMutated);
                VisitExpr(ix.Index, mutated, ref selfMutated);
                break;
            case SliceExpr s:
                VisitExpr(s.Recv, mutated, ref selfMutated);
                if (s.Start is not null) VisitExpr(s.Start, mutated, ref selfMutated);
                if (s.End is not null) VisitExpr(s.End, mutated, ref selfMutated);
                break;
            case SliceFromToExpr sf:
                VisitExpr(sf.Recv, mutated, ref selfMutated);
                VisitExpr(sf.Start, mutated, ref selfMutated);
                VisitExpr(sf.End, mutated, ref selfMutated);
                break;
            case LetExpr le:
                VisitExpr(le.Init, mutated, ref selfMutated);
                VisitExpr(le.Body, mutated, ref selfMutated);
                break;
            case MatchExpr me:
                VisitExpr(me.Scrutinee, mutated, ref selfMutated);
                foreach (var arm in me.Arms)
                {
                    if (arm.Guard is not null)
                        VisitExpr(arm.Guard, mutated, ref selfMutated);
                    VisitExpr(arm.Body, mutated, ref selfMutated);
                }
                break;
            case BlockExpr be:
                foreach (var bs in be.Stmts)
                    switch (bs)
                    {
                        case AssignStmt a:
                            MarkTarget(a.Target, mutated, ref selfMutated);
                            VisitExpr(a.Value, mutated, ref selfMutated);
                            break;
                        case LetStmt { Init: { } li }:
                            VisitExpr(li, mutated, ref selfMutated);
                            break;
                        case ExprStmt es:
                            VisitExpr(es.Expr, mutated, ref selfMutated);
                            break;
                    }

                VisitExpr(be.Result, mutated, ref selfMutated);
                break;
            case CondExpr cnd:
                VisitExpr(cnd.Cond, mutated, ref selfMutated);
                VisitExpr(cnd.Then, mutated, ref selfMutated);
                VisitExpr(cnd.Else, mutated, ref selfMutated);
                break;
            case TupleExpr tp:
                foreach (var it in tp.Items) VisitExpr(it, mutated, ref selfMutated);
                break;
            case ArrayInitExpr ai:
                foreach (var el in ai.Elems) VisitExpr(el, mutated, ref selfMutated);
                break;
            case ArrayRepeatExpr ar:
                VisitExpr(ar.Value, mutated, ref selfMutated);
                VisitExpr(ar.Count, mutated, ref selfMutated);
                break;
            case ClosureExpr cl:
                // A block-bodied closure (`|a, b| ({ .. })`) is its OWN scope: run an isolated let-mut
                // pass over its statements so its locals get `let mut` from their own reassignments,
                // without leaking those names to the enclosing function's mutated set.
                if (cl.Body is BlockExpr cbe)
                    RunOnClosureBlock(cbe);
                else
                    VisitExpr(cl.Body, mutated, ref selfMutated);
                break;
        }
    }

    private static bool IsMutableReceiverMethod(Microsoft.CodeAnalysis.IMethodSymbol? symbol) =>
        symbol is not null && (MutableReceiverMethods.Contains(symbol)
                               || MutableReceiverMethods.Contains(symbol.OriginalDefinition));

    // Isolated mutability pass for a block-bodied closure: collect its own reassigned locals and
    // flip their `let mut`, in a fresh scope (nested closures recurse via VisitExpr -> ClosureExpr).
    private static void RunOnClosureBlock(BlockExpr be)
    {
        var mutated = new HashSet<string>();
        var selfMutated = false;
        var escaping = new HashSet<string>();
        foreach (var st in be.Stmts) Visit(st, mutated, ref selfMutated, escaping);
        VisitExpr(be.Result, mutated, ref selfMutated);
        foreach (var st in be.Stmts) ApplyLetMut(st, mutated);
    }

    // A value escapes if it is returned or stored into a field.
    private static void CollectEscapes(IrExpr target, IrExpr value, HashSet<string> escaping)
    {
        if (WritesIntoOwnedPlace(target)) MarkEscape(value, escaping);
    }

    // True when assigning to `target` stores the value into an owned place (a field, or an element/slice
    // of a field) — so a param/local used as the value escapes by ownership. `self.field = v`,
    // `self.list[i] = v`, and `self.buf[a..b] = v` all qualify.
    private static bool WritesIntoOwnedPlace(IrExpr target) => target switch
    {
        FieldAccess => true,
        IndexAccess ix => WritesIntoOwnedPlace(ix.Receiver),
        SliceRangeExpr sr => WritesIntoOwnedPlace(sr.Recv),
        SliceFromToExpr sf => WritesIntoOwnedPlace(sf.Recv),
        _ => false
    };

    private static void MarkEscape(IrExpr value, HashSet<string> escaping)
    {
        switch (value)
        {
            case LocalRef l: escaping.Add(l.Name); break;
            case ParamRef p: escaping.Add(p.Name); break;

            // A value placed into a fresh construction (struct literal / `new`) is moved in,
            // so any param/local used as a field value or constructor argument escapes by value.
            case StructInitExpr si:
                foreach (var (_, v) in si.Inits) MarkEscape(v, escaping);
                break;
            case NewExpr ne:
                foreach (var a in ne.Args) MarkEscape(a, escaping);
                break;

            // A nullable-oblivious field assignment lifts the value into `Some(..)`; the payload is
            // moved into the field, so a param/local wrapped in that `Some` escapes by value too.
            case CallExpr { Callee: "Some", Args: { Count: 1 } someArgs }:
                MarkEscape(someArgs[0], escaping);
                break;
            case CallExpr { Callee: "Box::new", Args: { Count: 1 } boxArgs }:
                MarkEscape(boxArgs[0], escaping);
                break;
            case MethodCallExpr { Method: "unwrap" or "unwrap_or" or "unwrap_or_else" } unwrap:
                MarkEscape(unwrap.Receiver, escaping);
                foreach (var argument in unwrap.Args) MarkEscape(argument, escaping);
                break;
        }
    }

    private static void ApplyLetMut(IrStmt s, HashSet<string> mutated)
    {
        switch (s)
        {
            case LetStmt let when mutated.Contains(let.Name):
                let.Mutable = true;
                break;
            case IfStmt i:
                foreach (var t in i.Then) ApplyLetMut(t, mutated);
                if (i.Else is not null)
                    foreach (var el in i.Else)
                        ApplyLetMut(el, mutated);

                break;
            case WhileStmt w:
                foreach (var b in w.Body) ApplyLetMut(b, mutated);
                break;
            case ForRangeStmt f:
                foreach (var b in f.Body) ApplyLetMut(b, mutated);
                break;
            case ForEachStmt fe:
                foreach (var b in fe.Body) ApplyLetMut(b, mutated);
                break;
            case TryCatchStmt tc:
                foreach (var b in tc.Try) ApplyLetMut(b, mutated);
                foreach (var c in tc.Catches)
                foreach (var b in c.Handler)
                    ApplyLetMut(b, mutated);
                foreach (var b in tc.Finally) ApplyLetMut(b, mutated);
                break;
            case MatchStmt ms:
                foreach (var arm in ms.Arms)
                    foreach (var statement in arm.Body)
                        ApplyLetMut(statement, mutated);
                break;
            case BlockStmt blk:
                foreach (var b in blk.Stmts) ApplyLetMut(b, mutated);
                break;
        }
    }

    private static bool IsCopy(RustType t)
    {
        // `Option<T>` is `Copy` exactly when `T` is (e.g. `Option<i32>`), so a small nullable value
        // can pass by value instead of being borrowed. `Option<Box<_>>` stays non-`Copy`. A synthesized
        // C-like enum derives `Copy`, so it too passes by value (and compares with `==`, not `&a == b`).
        // `std::any::TypeId` (a `System.Type` token) is also `Copy`.
        return t is PrimType
               || (t is OptionType o && IsCopy(o.Inner))
               || (t is NamedType n && (n.Name == "std::any::TypeId" || CopyEnumNames.Contains(n.Name)));
    }
}