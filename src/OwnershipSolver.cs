namespace cs2r.Pipeline;

/// <summary>
///     Phase 4 — whole-program ownership solver. Decides each field's smart-pointer
///     wrapping by computing three facts per user type and picking the LOWEST strategy
///     on the lattice that satisfies them:
///     Move/Box  &lt;  Rc&lt;T&gt;  &lt;  Rc&lt;RefCell&lt;T&gt;&gt;  &lt;  Arc&lt;T&gt;  &lt;  Arc&lt;Mutex&lt;T&gt;&gt;
///     Facts:
///     • shared    — a value of the type is aliased (stored into ≥2 field/owner slots),
///     • mutated   — the type is mutated through a reference (field write / ++/-- on a field),
///     • threaded  — a value of the type crosses a thread/Task boundary (set by the lowerer).
///     A field of a non-shared, non-threaded type stays unwrapped (`T`), or `Box
///     <T>
///         ` only
///         when it is recursive (would otherwise be infinitely sized). This is what keeps
///         `Arc`/`Mutex`/`RefCell` out of the output unless an analysis proves they're required.
/// </summary>
internal static class OwnershipSolver
{
    // Per-body scratch: binding name -> the named type it holds (for sharing facts).
    private static readonly Dictionary<string, string?> TypeByLocal = new();

    public static void Solve(IReadOnlyList<IrModule> modules)
    {
        var shared = new HashSet<string>();
        var mutated = new HashSet<string>();
        var threaded = new HashSet<string>();
        var enumNames = modules.SelectMany(module => module.Enums)
            .Select(enumType => enumType.Name).ToHashSet(StringComparer.Ordinal);

        foreach (var m in modules)
        foreach (var t in m.ThreadEscapingTypeNames)
            threaded.Add(t);

        // Collect sharing + mutation facts from every method body.
        foreach (var m in modules)
        {
            foreach (var st in m.Structs)
            {
                // A type mutated through `&mut self` anywhere is mutable when shared.
                if (st.Methods.Any(fn => fn.Self == SelfKind.RefMut)) mutated.Add(st.Name);

                foreach (var fn in st.Methods) CollectFacts(fn.Body, fn.Params, shared, mutated);
            }

            foreach (var fn in m.Functions) CollectFacts(fn.Body, fn.Params, shared, mutated);
        }

        // Inline-embedding graph: owner -> types of its NamedType fields. `Vec`/collection
        // fields are heap pointers and don't contribute to a type's inline size, so they are
        // excluded here — only directly-embedded named types can form an infinite-size cycle.
        var inlineEdges = BuildInlineEdges(modules);

        // Assign field strategies (fixpoint is trivial here: facts are type-global).
        foreach (var m in modules)
        foreach (var st in m.Structs)
        foreach (var f in st.Fields)
            f.Strategy = Decide(f, st, shared, mutated, threaded, inlineEdges, enumNames);
    }

    // The inline-embedding graph over a set of modules: owner type -> the inner named types it
    // embeds INLINE. A bare named field (`Proposer p`) and a nullable one (`Proposer? p` ->
    // `Option<Proposer>`) both embed the inner type inline, so each is an edge in the infinite-size
    // graph. `Vec`/`Box`/`Rc` fields are heap pointers and intentionally do not contribute.
    private static Dictionary<string, List<string>> BuildInlineEdges(IReadOnlyList<IrModule> modules)
    {
        var inlineEdges = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var m in modules)
        foreach (var st in m.Structs)
        foreach (var f in st.Fields)
        {
            var embedded = f.Type switch
            {
                NamedType nt => nt.Name,
                OptionType { Inner: NamedType ont } => ont.Name,
                _ => null
            };
            if (embedded is null) continue;

            if (!inlineEdges.TryGetValue(st.Name, out var targets))
            {
                targets = new List<string>();
                inlineEdges[st.Name] = targets;
            }

            targets.Add(embedded);
        }

        return inlineEdges;
    }

    /// <summary>
    ///     Whole-program recursion pass for harnesses that solve ownership one module at a time (so a
    ///     single module's edge graph can't see a cycle that closes through ANOTHER file — e.g.
    ///     `Accepter.engaged_to: Proposer` where `Proposer` lives in its own file and embeds `Accepter`
    ///     back). Builds the inline-embedding graph across ALL given modules and upgrades any still-inline
    ///     (Move/Copy) field that participates in an infinite-size cycle to <see cref="OwnershipStrategy.Box" />.
    ///     Only genuinely cyclic fields are touched; every other field keeps its per-module strategy, and
    ///     a field already wrapped in a heap pointer (Box/Rc/Arc) already breaks the cycle, so it's left
    ///     alone. Idempotent and safe to call after a per-module <see cref="Solve" />.
    /// </summary>
    public static void BoxCrossModuleRecursion(IReadOnlyList<IrModule> modules)
    {
        var inlineEdges = BuildInlineEdges(modules);
        foreach (var m in modules)
        foreach (var st in m.Structs)
        foreach (var f in st.Fields)
        {
            // Heap-pointer strategies already break the cycle; only inline fields can be infinitely sized.
            if (f.Strategy is not (OwnershipStrategy.Move or OwnershipStrategy.Copy)) continue;

            var inner = f.Type switch
            {
                NamedType nt => nt.Name,
                OptionType { Inner: NamedType ont } => ont.Name,
                _ => null
            };
            if (inner is null) continue;

            if (inner == st.Name || CanReach(inner, st.Name, inlineEdges))
                f.Strategy = OwnershipStrategy.Box;
        }
    }

    // True if `start` can reach `target` by following inline-embedding edges — i.e. an inline
    // field of `start`'s type (transitively) embeds `target`, forming an infinite-size cycle
    // when `target` also (directly or indirectly) embeds `start`.
    private static bool CanReach(string start, string target, Dictionary<string, List<string>> edges)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        stack.Push(start);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (cur == target) return true;

            if (!visited.Add(cur)) continue;

            if (edges.TryGetValue(cur, out var next))
                foreach (var n in next)
                    stack.Push(n);
        }

        return false;
    }

    private static OwnershipStrategy Decide(IrField f, IrStruct owner, HashSet<string> shared, HashSet<string> mutated,
        HashSet<string> threaded, Dictionary<string, List<string>> inlineEdges, HashSet<string> enumNames)
    {
        // Nullable recursive field (`Proposer? engaged_to` -> `Option<Proposer>`): box it so
        // the enclosing Option stays finitely sized (`Box<Option<T>>`). The recursion rule is
        // the only one that fires through an Option wrapper.
        if (f.Type is OptionType { Inner: NamedType ont }
            && (ont.Name == owner.Name || CanReach(ont.Name, owner.Name, inlineEdges)))
            return OwnershipStrategy.Box;

        if (f.Type is not NamedType nt) return OwnershipStrategy.Move; // primitives, Vec, String: no wrapping
        if (enumNames.Contains(nt.Name)) return OwnershipStrategy.Copy;

        var isMutated = mutated.Contains(nt.Name);
        if (threaded.Contains(nt.Name)) return isMutated ? OwnershipStrategy.ArcMutex : OwnershipStrategy.Arc;

        if (shared.Contains(nt.Name)) return isMutated ? OwnershipStrategy.RcRefCell : OwnershipStrategy.Rc;

        // Recursive ownership must be boxed to keep the type finitely sized. This covers
        // direct self-recursion (`next: Node` inside `Node`) and mutual recursion through
        // other types (`Accepter.engaged_to: Proposer` where `Proposer` embeds `Accepter`):
        // box this field if its type can reach the owner again via inline-embedding edges.
        if (nt.Name == owner.Name || CanReach(nt.Name, owner.Name, inlineEdges)) return OwnershipStrategy.Box;

        return OwnershipStrategy.Move;
    }

    // ---- Fact collection --------------------------------------------------

    private static void CollectFacts(
        IReadOnlyList<IrStmt> body,
        IReadOnlyList<IrParam> parameters,
        HashSet<string> shared,
        HashSet<string> mutated)
    {
        foreach (var parameter in parameters)
            RecordType(parameter.Name, parameter.Type);

        // storeCounts: how many times a given binding is stored into an owner slot
        // within this body. ≥2 distinct stores of the same binding ⇒ aliasing.
        var storeCounts = new Dictionary<string, int>();

        foreach (var s in body) WalkStmt(s, storeCounts, mutated);

        foreach (var (name, count) in storeCounts)
            if (count >= 2 && TypeByLocal.TryGetValue(name, out var tn) && tn is not null)
                shared.Add(tn);

        TypeByLocal.Clear();
    }

    private static void WalkStmt(IrStmt s, Dictionary<string, int> storeCounts, HashSet<string> mutated)
    {
        switch (s)
        {
            case LetStmt let:
                RecordType(let.Name, let.DeclaredType);
                if (let.Init is not null) WalkExpr(let.Init, storeCounts, mutated);

                break;

            case AssignStmt a:
                // Mutating a field through a reference marks the receiver type as mutated.
                if (a.Target is FieldAccess fa)
                {
                    MarkMutated(fa.Receiver, mutated);
                    RecordStore(a.Value, storeCounts);
                }
                else if (a.Target is IndexAccess)
                {
                    RecordStore(a.Value, storeCounts);
                }

                WalkExpr(a.Value, storeCounts, mutated);
                break;

            case ExprStmt e:
                WalkExpr(e.Expr, storeCounts, mutated);
                break;

            case ReturnStmt { Value: { } v }:
                WalkExpr(v, storeCounts, mutated);
                break;

            case IfStmt i:
                WalkExpr(i.Cond, storeCounts, mutated);
                foreach (var t in i.Then) WalkStmt(t, storeCounts, mutated);
                if (i.Else is not null)
                    foreach (var el in i.Else)
                        WalkStmt(el, storeCounts, mutated);

                break;

            case WhileStmt w:
                foreach (var b in w.Body) WalkStmt(b, storeCounts, mutated);
                break;

            case ForRangeStmt f:
                foreach (var b in f.Body) WalkStmt(b, storeCounts, mutated);
                break;

            case ForEachStmt fe:
                WalkExpr(fe.Iter, storeCounts, mutated);
                foreach (var b in fe.Body) WalkStmt(b, storeCounts, mutated);
                break;

            case MatchStmt ms:
                WalkExpr(ms.Scrutinee, storeCounts, mutated);
                foreach (var arm in ms.Arms)
                    foreach (var statement in arm.Body)
                        WalkStmt(statement, storeCounts, mutated);
                break;

            case BlockStmt blk:
                foreach (var b in blk.Stmts) WalkStmt(b, storeCounts, mutated);
                break;
        }
    }

    private static void WalkExpr(IrExpr e, Dictionary<string, int> storeCounts, HashSet<string> mutated)
    {
        switch (e)
        {
            case NewExpr n:
                // Constructor arguments are owner slots: a binding passed here is stored.
                foreach (var arg in n.Args)
                {
                    RecordStore(arg, storeCounts);
                    WalkExpr(arg, storeCounts, mutated);
                }

                break;

            case StructInitExpr si:
                // Each field initializer is an owner slot.
                foreach (var (_, v) in si.Inits)
                {
                    RecordStore(v, storeCounts);
                    WalkExpr(v, storeCounts, mutated);
                }

                break;

            case MethodCallExpr m:
                WalkExpr(m.Receiver, storeCounts, mutated);
                foreach (var arg in m.Args) WalkExpr(arg, storeCounts, mutated);
                break;

            case CallExpr c:
                if (c.Receiver is not null) WalkExpr(c.Receiver, storeCounts, mutated);
                foreach (var arg in c.Args) WalkExpr(arg, storeCounts, mutated);
                break;

            case BinaryExpr b:
                WalkExpr(b.Left, storeCounts, mutated);
                WalkExpr(b.Right, storeCounts, mutated);
                break;

            case LetCondExpr lc:
                WalkExpr(lc.Source, storeCounts, mutated);
                break;

            case CondExpr cnd:
                WalkExpr(cnd.Cond, storeCounts, mutated);
                WalkExpr(cnd.Then, storeCounts, mutated);
                WalkExpr(cnd.Else, storeCounts, mutated);
                break;

            case TupleExpr tp:
                foreach (var it in tp.Items) WalkExpr(it, storeCounts, mutated);
                break;

            case ArrayInitExpr ai:
                foreach (var el in ai.Elems) WalkExpr(el, storeCounts, mutated);
                break;

            case ArrayRepeatExpr ar:
                WalkExpr(ar.Value, storeCounts, mutated);
                WalkExpr(ar.Count, storeCounts, mutated);
                break;

            case BlockExpr be:
                foreach (var statement in be.Stmts)
                    WalkStmt(statement, storeCounts, mutated);
                WalkExpr(be.Result, storeCounts, mutated);
                break;

            case MatchExpr me:
                WalkExpr(me.Scrutinee, storeCounts, mutated);
                foreach (var arm in me.Arms)
                {
                    if (arm.Guard is not null)
                        WalkExpr(arm.Guard, storeCounts, mutated);
                    WalkExpr(arm.Body, storeCounts, mutated);
                }
                break;

            case LetExpr le:
                WalkExpr(le.Init, storeCounts, mutated);
                WalkExpr(le.Body, storeCounts, mutated);
                break;

            case UnaryExpr { Op: "++" or "--" } u when u.Operand is FieldAccess fa:
                MarkMutated(fa.Receiver, mutated);
                break;
        }
    }

    private static void RecordStore(IrExpr value, Dictionary<string, int> storeCounts)
    {
        var name = value switch
        {
            LocalRef l => l.Name,
            ParamRef p => p.Name,
            _ => null
        };
        if (name is not null) storeCounts[name] = storeCounts.GetValueOrDefault(name) + 1;
    }

    private static void RecordType(string name, RustType t)
    {
        TypeByLocal[name] = (t as NamedType)?.Name;
    }

    private static void MarkMutated(IrExpr receiver, HashSet<string> mutated)
    {
        if (receiver.Type is NamedType nt) mutated.Add(nt.Name);
    }
}