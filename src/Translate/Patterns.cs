using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace cs2r.Pipeline;

internal sealed partial class Translate
{
    // A C# `switch` expression lowers to a nested `if/else` expression (`CondExpr`). A non-trivial
    // scrutinee is bound to a temp (`LetExpr`) so it is evaluated once. Requires a discard/var
    // catch-all arm; otherwise bails to keep the mapping correct.
    private bool TryLowerSwitchExpr(SwitchExpressionSyntax swx, out IrExpr? result)
    {
        result = null;

        // A type-pattern switch over a closed class hierarchy (`r switch { AndRestriction a => .. }`)
        // lowers to a Rust `match` over the sum-type enum, not the if/else chain below (Rust has no
        // runtime downcast — the variant pattern IS the downcast).
        if (_model.GetTypeInfo(swx.GoverningExpression).Type is INamedTypeSymbol govTy
            && IsClosedHierarchyBase(govTy)
            && TryLowerHierarchyMatchExpr(swx, govTy, out result))
            return true;

        // A switch over a user enum with constant enum-member arms lowers to a Rust `match`, not an
        // `if x == Enum::Variant` chain: the scrutinee is often `&Enum` (enums aren't modelled as Copy
        // for by-value params), and `&Enum == Enum` is E0277 — whereas a `match` binds through the
        // reference via match ergonomics.
        if (_model.GetTypeInfo(swx.GoverningExpression).Type is INamedTypeSymbol { TypeKind: TypeKind.Enum } enumTy
            && enumTy.DeclaringSyntaxReferences.Length > 0
            && TryLowerEnumMatchExpr(swx, enumTy, out result))
            return true;

        var scrut = LowerExpr(swx.GoverningExpression);

        // A non-trivial scrutinee (a call / computed property) is bound to a temp so the if/else chain
        // evaluates it once: `({ let __se = <scrut>; <chain> })`.
        var dupSafe = scrut is LocalRef or ParamRef or SelfRef or FieldAccess or IndexAccess or LiteralExpr;
        var tempName = dupSafe ? null : $"__se{_switchTemp++}";
        var scrutRef = tempName is null ? scrut : new LocalRef(tempName) { Type = scrut.Type };

        var arms = new List<(IrExpr Cond, IrExpr Value)>();
        IrExpr? elseValue = null;

        foreach (var arm in swx.Arms)
        {
            // `var r when <cond>` binds the scrutinee to `r` and guards on it.
            if (arm.Pattern is VarPatternSyntax { Designation: SingleVariableDesignationSyntax vd } &&
                arm.WhenClause is not null)
            {
                _patternAliases[vd.Identifier.Text] = scrutRef;
                var guard = LowerExpr(arm.WhenClause.Condition);
                var guardedValue = LowerExpr(arm.Expression);
                _patternAliases.Remove(vd.Identifier.Text);
                arms.Add((guard, guardedValue));
                continue;
            }

            var value = LowerExpr(arm.Expression);
            switch (arm.Pattern)
            {
                case ConstantPatternSyntax cpat when arm.WhenClause is null:
                    arms.Add((new BinaryExpr("==", scrutRef, LowerExpr(cpat.Expression)), value));
                    break;
                case DiscardPatternSyntax when arm.WhenClause is null:
                case VarPatternSyntax when arm.WhenClause is null:
                    elseValue = value;
                    break;
                default:
                {
                    // Relational / `and` / `or` / `not` / `{ }` arms (e.g. `< 0 => -1`), optionally with
                    // a `when` guard (`{ } when v > 0 => ..`) -> `(pattern) && (guard)`.
                    var pcond = LowerPatternCondition(scrutRef, arm.Pattern, true);
                    if (pcond is null) return false;

                    if (arm.WhenClause is not null)
                        pcond = new BinaryExpr("&&", Paren(pcond), Paren(LowerExpr(arm.WhenClause.Condition)));

                    arms.Add((pcond, value));
                    break;
                }
            }
        }

        // An exhaustive switch expression (every case enumerated, e.g. over all enum members) has no
        // discard/`var` catch-all arm. C# throws `SwitchExpressionException` if no arm matches, so a
        // final `unreachable!()` else is the faithful Rust equivalent (it coerces to any arm type via
        // `!`). Only synthesised when there is at least one real arm; a switch with no arms still bails.
        if (elseValue is null)
        {
            if (arms.Count == 0) return false;
            elseValue = new RawExpr("unreachable!()") { Type = arms[^1].Value.Type };
        }

        var chain = elseValue;
        for (var i = arms.Count - 1; i >= 0; i--)
            chain = new CondExpr(arms[i].Cond, arms[i].Value, chain) { Type = arms[i].Value.Type };

        result = tempName is null ? chain : new LetExpr(tempName, scrut, chain) { Type = chain.Type };
        return true;
    }

    // Lower a type-pattern switch EXPRESSION over a closed hierarchy to a Rust `match` over its
    // sum-type enum. Each arm is a leaf-type pattern (`AndRestriction a`), an open type pattern
    // (`AndRestriction`), a `var x` / discard catch-all, optionally with a `when` guard. Bails (so the
    // generic if/else path runs, then gaps) on any arm shape that isn't a clean variant/catch-all.
    private bool TryLowerHierarchyMatchExpr(SwitchExpressionSyntax swx, INamedTypeSymbol baseTy, out IrExpr? result)
    {
        result = null;
        var scrut = LowerExpr(swx.GoverningExpression);
        var arms = new List<MatchArm>();
        RustType? bodyType = null;

        foreach (var arm in swx.Arms)
        {
            if (!TryHierarchyArmPattern(arm.Pattern, baseTy, out var pat)) return false;
            var guard = arm.WhenClause is null ? null : LowerExpr(arm.WhenClause.Condition);
            var body = LowerExpr(arm.Expression);
            bodyType ??= body.Type;
            arms.Add(new MatchArm(pat, guard, body));
        }

        if (arms.Count == 0) return false;
        result = new MatchExpr(scrut, arms) { Type = bodyType ?? UnitType.Instance };
        return true;
    }

    // Lower a switch EXPRESSION over a user (C-like) enum to a Rust `match`. Each arm must be a
    // constant enum-member pattern (`Direction.North => ..`) or a discard/`var _` catch-all, optionally
    // with a `when` guard. Bails (so the generic if/else path runs) on any other arm shape.
    private bool TryLowerEnumMatchExpr(SwitchExpressionSyntax swx, INamedTypeSymbol enumTy, out IrExpr? result)
    {
        result = null;
        var scrut = LowerExpr(swx.GoverningExpression);
        var arms = new List<MatchArm>();
        RustType? bodyType = null;
        var hasCatchAll = false;

        foreach (var arm in swx.Arms)
        {
            string pat;
            switch (arm.Pattern)
            {
                case ConstantPatternSyntax cpat
                    when _model.GetSymbolInfo(cpat.Expression).Symbol is IFieldSymbol { IsStatic: true } member
                         && SymbolEqualityComparer.Default.Equals(member.ContainingType, enumTy):
                    pat = $"{enumTy.Name}::{member.Name}";
                    break;
                case DiscardPatternSyntax:
                case VarPatternSyntax { Designation: DiscardDesignationSyntax }:
                    pat = "_";
                    hasCatchAll = true;
                    break;
                default:
                    return false;
            }

            var guard = arm.WhenClause is null ? null : LowerExpr(arm.WhenClause.Condition);
            var body = LowerExpr(arm.Expression);
            bodyType ??= body.Type;
            arms.Add(new MatchArm(pat, guard, body));
        }

        if (arms.Count == 0) return false;

        // A C# switch expression is exhaustive; if the source enumerated members without a discard arm,
        // add `_ => unreachable!()` so the Rust `match` is exhaustive too (the `!` coerces to any type).
        if (!hasCatchAll)
            arms.Add(new MatchArm("_", null, new RawExpr("unreachable!()") { Type = bodyType ?? UnitType.Instance }));

        result = new MatchExpr(scrut, arms) { Type = bodyType ?? UnitType.Instance };
        return true;
    }

    // Render one closed-hierarchy switch/case pattern to its Rust form: a leaf type-pattern becomes the
    // enum-variant downcast `Enum::Variant(binding)` (or `Enum::Variant(_)` when unnamed); a discard /
    // `var x` becomes the catch-all `_` / `x`. Returns false for anything else (e.g. a constant or a
    // type outside this hierarchy).
    private bool TryHierarchyArmPattern(PatternSyntax pattern, INamedTypeSymbol baseTy, out string rendered)
    {
        rendered = string.Empty;
        switch (pattern)
        {
            case DeclarationPatternSyntax { Designation: SingleVariableDesignationSyntax svd } dp:
                if (_model.GetTypeInfo(dp.Type).Type is not INamedTypeSymbol leaf
                    || !TryGetHierarchyVariant(leaf, out var en, out var variant) || en != baseTy.Name)
                    return false;
                rendered = $"{en}::{variant}({Naming.ToSnake(svd.Identifier.Text)})";
                return true;
            case DeclarationPatternSyntax { Designation: DiscardDesignationSyntax } dpd:
                if (_model.GetTypeInfo(dpd.Type).Type is not INamedTypeSymbol leafD
                    || !TryGetHierarchyVariant(leafD, out var enD, out var variantD) || enD != baseTy.Name)
                    return false;
                rendered = $"{enD}::{variantD}(_)";
                return true;
            case TypePatternSyntax tp:
                if (_model.GetTypeInfo(tp.Type).Type is not INamedTypeSymbol leaf2
                    || !TryGetHierarchyVariant(leaf2, out var en2, out var variant2) || en2 != baseTy.Name)
                    return false;
                rendered = $"{en2}::{variant2}(_)";
                return true;
            case DiscardPatternSyntax:
                rendered = "_";
                return true;
            case VarPatternSyntax { Designation: SingleVariableDesignationSyntax vsd }:
                rendered = Naming.ToSnake(vsd.Identifier.Text);
                return true;
            case VarPatternSyntax { Designation: DiscardDesignationSyntax }:
                rendered = "_";
                return true;
            default:
                return false;
        }
    }

    // A C# `is` pattern lowers to a boolean test for the shapes with a clean mechanical
    // mapping: `null` / `not null` / an empty property pattern `{ }` (null tests on an
    // Option<T>), and relational/literal constant patterns combined with `and`/`or`/`not`.
    // Type, `var`, binding (`is { } v`), and named-constant patterns bail to a gap note.
    private bool TryLowerIsPattern(IsPatternExpressionSyntax expr, out IrExpr? result)
    {
        result = null;
        // `a?.b is null` / `a.b?.c is not null` — a null test over a conditional-access CHAIN. Only
        // the chain's PRESENCE is needed, never the value, so build a borrow chain
        // (`recv.as_ref().and_then(|__x| __x.b.as_ref())`) — NO clone, ownership-safe for Box/Rc node
        // members — and test `.is_some()`/`.is_none()`. Intercepted BEFORE lowering the scrutinee,
        // since a value-context conditional access on an Option member would otherwise gap. Covers the
        // common linked-list / tree guard `node.Next?.Next is not null`.
        if (expr.Expression is ConditionalAccessExpressionSyntax condAccess
            && TryNullTestPolarity(expr.Pattern, out var caNotNull)
            && TryLowerConditionalAccessPresence(condAccess, out var presence) && presence is not null)
        {
            result = new MethodCallExpr(presence, caNotNull ? "is_some" : "is_none", Array.Empty<IrExpr>(), null)
                { Type = PrimType.Bool };
            return true;
        }

        var scrut = LowerExpr(expr.Expression);

        // `x is null` / `x is not null` on anything we model WITHOUT an Option (a generic type
        // parameter `T`, an array/collection `T[]`, a `string`, a mapped struct, ...): the Rust
        // value is never null, so the test is vacuously `false` / `true`. This is the faithful Rust
        // equivalent of C#'s reference-type null guard (`if (arg is null) throw ...` becomes dead
        // code), not a mistranslation. Option-typed scrutinees keep the real `is_none`/`is_some`.
        // Key on the scrutinee's DECLARED type, not `scrut.Type`: inside `x is null` Roslyn
        // flow-types `x` as maybe-null (`T[]?`), which would spuriously model a non-nullable array
        // or reference as Option and emit `is_none` on a `Vec`.
        var declaredScrutType = _model.GetSymbolInfo(expr.Expression).Symbol switch
        {
            IParameterSymbol p => p.Type,
            ILocalSymbol l => l.Type,
            IFieldSymbol f => f.Type,
            IPropertySymbol pr => pr.Type,
            _ => null
        };
        var scrutIsOption = declaredScrutType is not null
            ? LowerType(declaredScrutType) is OptionType
            : scrut.Type is OptionType;

        // A param de-nullabled to match a prelude comparer trait (`IComparer<T>` takes `&T`) is never
        // Option in Rust, regardless of its nullable C# declared type — so its `is null` guard is dead.
        if (scrutIsOption
            && _model.GetSymbolInfo(expr.Expression).Symbol is IParameterSymbol ps
            && _nonNullableParams.Contains(Naming.ToSnake(ps.Name)))
            scrutIsOption = false;

        if (!scrutIsOption && TryNullTestPolarity(expr.Pattern, out var notNull))
        {
            result = new LiteralExpr(notNull ? "true" : "false") { Type = PrimType.Bool };
            return true;
        }

        // Object downcast. The scrutinee is a trait object (`Box<dyn Trait>`); the interface trait
        // carries `as_any`, so a concrete-type test becomes an `Any` downcast:
        //   `x is ConcreteType v` (whole if/while condition) -> `if let Some(v) = x.as_any()
        //       .downcast_ref::<ConcreteType>()` (LetCondExpr; the binding is confined to the branch),
        //   `x is ConcreteType`  (no binding)               -> `x.as_any().is::<ConcreteType>()`.
        // The scrutinee is only borrowed (`as_any`/`as_iface` take `&self`), so any operand is safe.
        if (scrut.Type is DynTraitType)
        {
            var scrutRust = RustCodeGen.RenderExpr(scrut);

            if (expr.Pattern is DeclarationPatternSyntax { Designation: SingleVariableDesignationSyntax dvar } declP
                && !IsSelfDowncast(declP, expr.Expression)
                && WholeConditionScope(expr, out var branch)
                && _model.GetTypeInfo(declP.Type).Type is INamedTypeSymbol
                    { DeclaringSyntaxReferences.Length: > 0 } targetT
                && OutVarConfined(dvar, branch))
            {
                var binding = Naming.ToSnake(dvar.Identifier.Text);
                // Concrete target -> `Any` downcast; interface target -> the `as_iface` cross-cast method.
                var src = targetT.TypeKind == TypeKind.Interface
                    ? new RawExpr($"{scrutRust}.{Naming.WithPrefix("as_", Naming.ToSnake(targetT.Name))}()")
                        { Type = new OptionType(LowerType(targetT)) }
                    : new RawExpr($"{scrutRust}.as_any().downcast_ref::<{RustCodeGen.RenderTypeBare(LowerType(targetT))}>()")
                        { Type = new OptionType(LowerType(targetT)) };
                result = new LetCondExpr(binding, LowerType(targetT), src) { Type = PrimType.Bool };
                return true;
            }

            if (expr.Pattern is TypePatternSyntax typeP
                && _model.GetTypeInfo(typeP.Type).Type is INamedTypeSymbol
                    { DeclaringSyntaxReferences.Length: > 0 } isT)
            {
                result = isT.TypeKind == TypeKind.Interface
                    ? new RawExpr($"{scrutRust}.{Naming.WithPrefix("as_", Naming.ToSnake(isT.Name))}().is_some()") { Type = PrimType.Bool }
                    : new RawExpr($"{scrutRust}.as_any().is::<{RustCodeGen.RenderTypeBare(LowerType(isT))}>()")
                        { Type = PrimType.Bool };
                return true;
            }
        }

        // `and`/`or` patterns re-test the scrutinee, so they may only duplicate a cheap,
        // side-effect-free reference. Single-test shapes (null / not-null / `{ }` / a lone
        // constant or relational compare) read the scrutinee once, so any expression is fine
        // there (e.g. `Search(..) is not null`).
        var dupSafe = scrut is LocalRef or ParamRef or SelfRef or FieldAccess or IndexAccess or LiteralExpr;

        var cond = LowerPatternCondition(scrut, expr.Pattern, dupSafe);
        if (cond is null && !dupSafe)
        {
            // A re-testing shape (`and`/`or`) on a side-effecting scrutinee (e.g. `stack.Peek()
            // is '(' or ')'`): bind it to a temp once, then the pattern may duplicate the temp.
            // `({ let __is = <scrut>; __is == '(' || __is == ')' })`.
            var temp = $"__is{_switchTemp++}";
            var tempRef = new LocalRef(temp) { Type = scrut.Type };
            var boundCond = LowerPatternCondition(tempRef, expr.Pattern, true);
            if (boundCond is not null)
            {
                result = new LetExpr(temp, scrut, boundCond) { Type = PrimType.Bool };
                return true;
            }
        }

        if (cond is null) return false;

        result = cond;
        return true;
    }

    /// <summary>
    ///     An `is T binding` pattern we cannot model still BINDS a name that the branch body uses. Gap
    ///     the test but keep the binding, as an `if let Some(binding) = { let __t: T = todo!(); __t }`,
    ///     so the body still resolves. Without it the condition was honestly gap-noted while every use
    ///     of the binding dangled (E0425) — the body's errors outnumbered the pattern itself.
    /// </summary>
    private bool TryBindUnmappedIsPattern(IsPatternExpressionSyntax expr, out IrExpr? result)
    {
        result = null;
        if (expr.Pattern is not DeclarationPatternSyntax { Designation: SingleVariableDesignationSyntax svd } dp)
            return false;

        var bindType = LowerType(_model.GetTypeInfo(dp.Type).Type);
        var rendered = RustCodeGen.RenderTypeBare(bindType);
        // Parenthesised: a bare block as an `if let` scrutinee is ambiguous with the `if let` BODY.
        var source = new RawExpr($"({{ let __t: Option<{rendered}> = todo!(\"unmapped: is pattern\"); __t }})")
            { Type = new OptionType(bindType) };
        result = new LetCondExpr(Naming.ToSnake(svd.Identifier.Text), bindType, source) { Type = PrimType.Bool };
        return true;
    }

    // True when `expr` is the WHOLE condition of an `if`/`while` (so an object-downcast can lower to a
    // scoped `if let`/`while let`); `branch` is the statement whose scope the binding is confined to.
    private static bool WholeConditionScope(IsPatternExpressionSyntax expr, out StatementSyntax branch)
    {
        switch (expr.Parent)
        {
            case IfStatementSyntax ifs when ifs.Condition == expr:
                branch = ifs.Statement;
                return true;
            case WhileStatementSyntax ws when ws.Condition == expr:
                branch = ws.Statement;
                return true;
            default:
                branch = null!;
                return false;
        }
    }

    // Detects a bare null test pattern: `null` (notNull=false) or `not null` (notNull=true).
    private static bool TryNullTestPolarity(PatternSyntax pattern, out bool notNull)
    {
        switch (pattern)
        {
            case ConstantPatternSyntax { Expression: LiteralExpressionSyntax lit }
                when lit.IsKind(SyntaxKind.NullLiteralExpression):
                notNull = false;
                return true;
            case UnaryPatternSyntax un when un.OperatorToken.IsKind(SyntaxKind.NotKeyword)
                                            && un.Pattern is ConstantPatternSyntax
                                            {
                                                Expression: LiteralExpressionSyntax nlit
                                            } && nlit.IsKind(SyntaxKind.NullLiteralExpression):
                notNull = true;
                return true;
            default:
                notNull = false;
                return false;
        }
    }

    // Translates a relational/literal-constant pattern (and `and`/`or`/`not` combinations)
    // into a boolean test on `scrut`. Returns null for any pattern shape with no mapping.
    private IrExpr? LowerPatternCondition(IrExpr scrut, PatternSyntax pattern, bool dupSafe)
    {
        switch (pattern)
        {
            case ConstantPatternSyntax c when c.Expression is LiteralExpressionSyntax lit:
                if (lit.IsKind(SyntaxKind.NullLiteralExpression))
                    // `x is null` -> `x.is_none()`, but only when `x` is modelled as Option<T>.
                    return scrut.Type is OptionType
                        ? new MethodCallExpr(scrut, "is_none", Array.Empty<IrExpr>(), null) { Type = PrimType.Bool }
                        : null;

                return new BinaryExpr("==", scrut, LowerExpr(c.Expression));

            case ConstantPatternSyntax c
                when _model.GetTypeInfo(c.Expression).Type?.TypeKind == TypeKind.Enum:
                return new BinaryExpr("==", scrut, LowerExpr(c.Expression));

            case RelationalPatternSyntax rel:
                return new BinaryExpr(rel.OperatorToken.Text, scrut, LowerExpr(rel.Expression));

            // An empty property pattern `x is { }` (no subpatterns, no binding) matches any
            // non-null reference -> `x.is_some()` when `x` is modelled as Option<T>.
            case RecursivePatternSyntax
            {
                PositionalPatternClause: null, Designation: null, PropertyPatternClause.Subpatterns.Count: 0
            }:
                return scrut.Type is OptionType
                    ? new MethodCallExpr(scrut, "is_some", Array.Empty<IrExpr>(), null) { Type = PrimType.Bool }
                    : null;

            case ParenthesizedPatternSyntax par:
            {
                var inner = LowerPatternCondition(scrut, par.Pattern, dupSafe);
                return inner is null ? null : Paren(inner);
            }

            case UnaryPatternSyntax un when un.OperatorToken.IsKind(SyntaxKind.NotKeyword):
            {
                // `x is not null` -> `x.is_some()` (cleaner than negating `is_none()`).
                if (un.Pattern is ConstantPatternSyntax { Expression: LiteralExpressionSyntax notLit } &&
                    notLit.IsKind(SyntaxKind.NullLiteralExpression))
                    return scrut.Type is OptionType
                        ? new MethodCallExpr(scrut, "is_some", Array.Empty<IrExpr>(), null) { Type = PrimType.Bool }
                        : null;

                var inner = LowerPatternCondition(scrut, un.Pattern, dupSafe);
                return inner is null ? null : new UnaryExpr("!", Paren(inner));
            }

            case BinaryPatternSyntax bin when bin.OperatorToken.IsKind(SyntaxKind.AndKeyword) ||
                                              bin.OperatorToken.IsKind(SyntaxKind.OrKeyword):
            {
                // `and`/`or` reference the scrutinee twice; only safe for a cheap, side-effect-free ref.
                if (!dupSafe) return null;

                var left = LowerPatternCondition(scrut, bin.Left, dupSafe);
                var right = LowerPatternCondition(scrut, bin.Right, dupSafe);
                if (left is null || right is null) return null;

                var op = bin.OperatorToken.IsKind(SyntaxKind.AndKeyword) ? "&&" : "||";
                return new BinaryExpr(op, Paren(left), Paren(right));
            }

            default:
                return null;
        }
    }

    // Wraps a rendered boolean sub-expression in parentheses to preserve precedence
    // (the code generator emits binary/unary operators without grouping).
    private static IrExpr Paren(IrExpr inner)
    {
        return new RawExpr($"({RustCodeGen.RenderExpr(inner)})") { Type = inner.Type };
    }

    // `a?.b` / `a?.M(args)` (null-conditional access) -> `a.as_ref().map(|__x| __x.b)`
    // (yielding `Option<R>`), or `.and_then(..)` when the member is itself nullable. Combined
    // with the existing `??` (-> `unwrap_or_else`) and `is null` / `is not null`
    // (-> `is_none` / `is_some`) lowerings, this covers the common `a?.M() ?? d` and
    // `a?.X is null` shapes. Only a single method call or a Copy-typed member is mapped:
    // anything else would have to move/clone out of the `&` borrow `as_ref()` produces, and
    // generated structs do not derive `Clone`, so those shapes bail to a gap note.
    private bool TryLowerConditionalAccess(ConditionalAccessExpressionSyntax ca, RustType t, out IrExpr? result)
    {
        result = null;
        var recv = LowerExpr(ca.Expression);

        // A receiver that is NOT `Option<_>` in Rust is provably non-null (a value type, array,
        // collection, or owned struct), so `a?.b` ≡ `a.b` / `a?.m()` ≡ `a.m()`. The C# expression type
        // is lifted to nullable, but the bound MEMBER's own (non-lifted) type is what the surrounding
        // code needs (a `== x` comparison, an arithmetic use, ...), so use that.
        if (recv.Type is not OptionType)
            return TryLowerNonNullBound(recv, ca.WhenNotNull, out result);

        if (!TryLowerBoundChain(ca.WhenNotNull, out var body) || body is null) return false;

        // A nullable member (`a?.NullableProp`) is already `Option<..>`, so flatten with
        // `and_then`; a non-nullable member is wrapped once with `map`.
        var bodyIsOption = body.Type is OptionType;
        var asRef = new MethodCallExpr(recv, "as_ref", Array.Empty<IrExpr>(), null) { Type = recv.Type };
        var closure = new ClosureExpr(new List<string> { "__x" }, body);
        result = new MethodCallExpr(asRef, bodyIsOption ? "and_then" : "map", new List<IrExpr> { closure }, null)
            { Type = t };
        return true;
    }

    // Builds an `Option<&_>` PRESENCE chain for a null-test over a conditional access (the value is
    // never read, only its existence). `recv?.member` where both `recv` and `member` are `Option<_>`
    // becomes `recv.as_ref().and_then(|__x| __x.member.as_ref())` — a borrow chain with no clone, so
    // it is sound regardless of the member's ownership strategy (`Box`/`Rc`/owned). Restricted to a
    // single `?.Member` whose member is itself `Option<_>`; any other shape returns false (left to gap).
    private bool TryLowerConditionalAccessPresence(ConditionalAccessExpressionSyntax ca, out IrExpr? result)
    {
        result = null;
        var recv = LowerExpr(ca.Expression);
        if (recv.Type is not OptionType) return false;

        if (ca.WhenNotNull is not MemberBindingExpressionSyntax mb) return false;
        var memberType = LowerType(TypeOf(ca.WhenNotNull));
        if (memberType is not OptionType) return false;

        var sym = _model.GetSymbolInfo(mb).Symbol;
        if (sym is not (IFieldSymbol or IPropertySymbol)) return false;

        var snake = Naming.ToSnake(mb.Name.Identifier.Text);
        var ph = new LocalRef("__x") { Type = UnitType.Instance };
        IrExpr memberAccess = sym is IPropertySymbol prop
            ? LowerPropertyRef(ph, prop, snake, memberType)
            : new FieldAccess(ph, snake) { Type = memberType };
        var memberAsRef = new MethodCallExpr(memberAccess, "as_ref", Array.Empty<IrExpr>(), null) { Type = memberType };
        var closure = new ClosureExpr(new List<string> { "__x" }, memberAsRef);
        var asRef = new MethodCallExpr(recv, "as_ref", Array.Empty<IrExpr>(), null) { Type = recv.Type };
        result = new MethodCallExpr(asRef, "and_then", new List<IrExpr> { closure }, null) { Type = recv.Type };
        return true;
    }


    // `a?.b` / `a?.m(args)` on a provably non-null receiver: lower to a plain `recv.b` / `recv.m(args)`,
    // typed by the bound member (non-lifted). Bails on shapes outside this single-bind subset.
    private bool TryLowerNonNullBound(IrExpr recv, ExpressionSyntax whenNotNull, out IrExpr? result)
    {
        result = null;
        var memberType = LowerType(TypeOf(whenNotNull));
        switch (whenNotNull)
        {
            case InvocationExpressionSyntax { Expression: MemberBindingExpressionSyntax mbInv } inv:
            {
                var args = inv.ArgumentList.Arguments.Select(a => LowerExpr(a.Expression)).ToList();
                result = new MethodCallExpr(recv, Naming.ToSnake(mbInv.Name.Identifier.Text), args,
                    _model.GetSymbolInfo(inv).Symbol as IMethodSymbol) { Type = memberType };
                return true;
            }

            case MemberBindingExpressionSyntax mb:
            {
                var member = mb.Name.Identifier.Text;
                if ((member == "Length" || member == "Count") && IsCollectionType(recv.Type))
                {
                    var len = new MethodCallExpr(recv, "len", Array.Empty<IrExpr>(), null) { Type = PrimType.USize };
                    result = new CastExpr(len, PrimType.I32) { Type = PrimType.I32 };
                    return true;
                }
                var snake = Naming.ToSnake(mb.Name.Identifier.Text);
                var sym = _model.GetSymbolInfo(mb).Symbol;
                result = sym is IPropertySymbol prop
                    ? LowerPropertyRef(recv, prop, snake, memberType)
                    : new FieldAccess(recv, snake) { Type = memberType };
                return true;
            }

            default:
                return false;
        }
    }

    // Lowers the post-`?.` chain against the closure placeholder `__x`. Handles a single
    // bound method call (`?.M(args)`) or a Copy-typed bound member (`?.X`); returns false for
    // every other shape (owned/Option members, further chaining) so the caller bails.
    private bool TryLowerBoundChain(ExpressionSyntax whenNotNull, out IrExpr? result)
    {
        result = null;
        var ph = new LocalRef("__x") { Type = UnitType.Instance };
        switch (whenNotNull)
        {
            case InvocationExpressionSyntax { Expression: MemberBindingExpressionSyntax mbInv } inv:
            {
                var args = inv.ArgumentList.Arguments.Select(a => LowerExpr(a.Expression)).ToList();
                result = new MethodCallExpr(ph, Naming.ToSnake(mbInv.Name.Identifier.Text), args,
                    _model.GetSymbolInfo(inv).Symbol as IMethodSymbol)
                {
                    Type = LowerType(TypeOf(inv))
                };
                return true;
            }

            case MemberBindingExpressionSyntax mb:
            {
                var memberType = LowerType(TypeOf(whenNotNull));

                // A primitive can be copied out of the `&__x` borrow. Known cloneable value models
                // (String/Guid/etc.) are cloned explicitly; arbitrary generated structs still bail.
                var cloneMember = memberType is StringType
                    or NamedType { Name: "Guid" or "DateTime" or "TimeSpan" };
                if (memberType is not PrimType && !cloneMember) return false;

                var snake = Naming.ToSnake(mb.Name.Identifier.Text);
                var sym = _model.GetSymbolInfo(mb).Symbol;
                var member = sym is IPropertySymbol prop
                    ? LowerPropertyRef(ph, prop, snake, memberType)
                    : new FieldAccess(ph, snake) { Type = memberType };
                result = cloneMember
                    ? new MethodCallExpr(member, "clone", Array.Empty<IrExpr>(), null) { Type = memberType }
                    : member;
                return true;
            }

            default:
                return false;
        }
    }
}