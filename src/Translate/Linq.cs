using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace cs2r.Pipeline;

internal sealed partial class Translate
{
    // True for `System.Linq.Enumerable` extension methods (`.Sum()`, `.Zip()`, ...).
    private static bool IsLinqMethod(IMethodSymbol s)
    {
        return s.ContainingType?.Name == "Enumerable"
               && s.ContainingType.ContainingNamespace?.ToDisplayString() == "System.Linq";
    }

    // Lower a LINQ receiver to a Rust ITERATOR: a materialized collection gets `.iter()`, but a value
    // that is ALREADY an iterator (a nested LINQ call or `Enumerable.Range`) passes through unchanged.
    private IrExpr LowerToIterator(ExpressionSyntax recvSyntax)
    {
        var recv = LowerExpr(recvSyntax);
        // An already-lazy iterator (a `Sequence` getter result, a `.Take(..)`, a chained adapter)
        // is passed through unchanged — calling `.iter()` on it would be E0599 (it is an iterator,
        // not a collection).
        if (recv.Type is ImplIteratorType) return recv;

        // Range/Zip yield lazy iterators (pass through); Select/Where/ToList/ToArray now eagerly
        // produce a `Vec`, so they need `.iter()` like any materialized collection.
        var alreadyIterator = recvSyntax is InvocationExpressionSyntax rinv
                              && _model.GetSymbolInfo(rinv).Symbol is IMethodSymbol rs
                              && IsLinqMethod(rs)
                              && rs.Name is not ("Select" or "Where" or "ToList" or "ToArray");
        if (alreadyIterator) return recv;

        // LINQ over a C# `string` iterates its CHARS -> Rust `.chars()` (a `String` has no `.iter()`).
        var iterMethod = _model.GetTypeInfo(recvSyntax).Type?.SpecialType == SpecialType.System_String
            ? "chars"
            : "iter";
        return new MethodCallExpr(recv, iterMethod, Array.Empty<IrExpr>(), null) { Type = recv.Type };
    }

    // True for a LINQ call whose Rust lowering is a `Vec` (not a lazy iterator): used to keep ToList
    // idempotent and to decide when a receiver still needs `.iter()`.
    private bool IsVecReturningLinq(ExpressionSyntax e)
    {
        return e is InvocationExpressionSyntax i
               && _model.GetSymbolInfo(i).Symbol is IMethodSymbol m
               && IsLinqMethod(m)
               && m.Name is "Select" or "Where" or "ToList" or "ToArray"
                   or "OrderBy" or "OrderByDescending";
    }

    // A 2+-parameter lambda (e.g. indexed `Select((x, i) => ..)`): bail rather than emit a 1-arg map.
    private static bool IsIndexedLambda(ExpressionSyntax e)
    {
        return e is ParenthesizedLambdaExpressionSyntax pl && pl.ParameterList.Parameters.Count != 1;
    }

    // `x => x` — a single-parameter lambda whose body is just that parameter (an identity key selector).
    private static bool IsIdentitySelector(ExpressionSyntax e)
    {
        return e is SimpleLambdaExpressionSyntax { Parameter.Identifier.Text: var p, Body: IdentifierNameSyntax id }
               && id.Identifier.Text == p;
    }

    // A single-param key selector `x => <expr>` whose key is an integer/char type — Rust `Ord` + `Copy`,
    // so `sort_by_key` works without cloning the key out of the `&T` the closure receives. A float key
    // (not `Ord`) or a non-`Copy` key (e.g. `String`) returns false (left to the unmapped path).
    private bool IsOrdCopyKeySelector(ExpressionSyntax e)
    {
        var body = e switch
        {
            SimpleLambdaExpressionSyntax sl => sl.ExpressionBody,
            ParenthesizedLambdaExpressionSyntax pl => pl.ExpressionBody,
            _ => null
        };
        if (body is null) return false;
        return _model.GetTypeInfo(body).Type?.SpecialType is
            SpecialType.System_Int32 or SpecialType.System_Int64 or SpecialType.System_UInt32
            or SpecialType.System_UInt64 or SpecialType.System_Int16 or SpecialType.System_UInt16
            or SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Char;
    }

    // `Enumerable.Repeat(value, count)` — lowered to `vec![value; count]`, so a following
    // `.ToList()`/`.ToArray()` is idempotent (no re-collect).
    private static bool IsEnumerableRepeat(ExpressionSyntax e)
    {
        return e is InvocationExpressionSyntax
        {
            Expression: MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.Text: "Enumerable" }, Name.Identifier.Text: "Repeat"
            }
        };
    }

    // `Enumerable.Range(start, count)` — lowered to a Rust `Range` that yields OWNED `i32` items
    // (so a following `.find(..)` produces `Option<i32>`, not `Option<&i32>`).
    private static bool IsEnumerableRange(ExpressionSyntax e)
    {
        return e is InvocationExpressionSyntax
        {
            Expression: MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.Text: "Enumerable" }, Name.Identifier.Text: "Range"
            }
        };
    }

    // True when <paramref name="lambda"/> is a direct argument of a `System.Linq.Enumerable` method.
    // Those lower to Rust iterator adapters over `.iter()`, which hand the closure a `&T`; a lambda
    // passed to a user `Fn(i32)` param instead receives `i32` by value (deref-binding would break it).
    private bool IsLinqByRefLambdaArg(LambdaExpressionSyntax lambda)
    {
        if (lambda.Parent is not ArgumentSyntax arg
            || arg.Parent is not ArgumentListSyntax argList
            || argList.Parent is not InvocationExpressionSyntax inv)
            return false;

        if (_model.GetSymbolInfo(inv).Symbol is not IMethodSymbol m) return false;

        var container = (m.ReducedFrom ?? m).ContainingType;
        return container is { Name: "Enumerable" } && container.ContainingNamespace?.Name == "Linq";
    }

    // Lower a LINQ selector/predicate argument to a Rust closure. A lambda passes through LowerExpr
    // (already -> ClosureExpr); a method group `Foo` becomes `|__x| <Foo>(__x)`.
    private IrExpr LowerLinqSelector(ExpressionSyntax arg)
    {
        if (arg is SimpleLambdaExpressionSyntax or ParenthesizedLambdaExpressionSyntax) return LowerExpr(arg);

        if (_model.GetSymbolInfo(arg).Symbol is IMethodSymbol mg)
        {
            var param = new List<IrExpr> { new LocalRef("__x") };
            var name = MethodName(mg, Naming.ToSnake(mg.Name));
            IrExpr call = mg.IsStatic
                ? mg.ContainingType.IsStatic
                    ? new CallExpr(name, param)
                    : new CallExpr($"{mg.ContainingType.Name}::{name}", param)
                : new MethodCallExpr(SelfExpr(), name, param, mg);
            return new ClosureExpr(new List<string> { "__x" }, call);
        }

        return LowerExpr(arg);
    }

    // Maps a scoped, ref-safe subset of LINQ to Rust iterator adapters/terminals. Returns false (bail to
    // the generic call) for anything outside the subset — preserving the clean=correct invariant.
    private bool TryLowerLinq(InvocationExpressionSyntax inv, MemberAccessExpressionSyntax ma, RustType t,
        out IrExpr? result)
    {
        result = null;
        var a = inv.ArgumentList.Arguments;
        switch (ma.Name.Identifier.Text)
        {
            case "Sum":
            {
                var ty = t is PrimType ps ? ps.Name : "i32";
                result = new MethodCallExpr(LowerToIterator(ma.Expression), $"sum::<{ty}>", Array.Empty<IrExpr>(), null)
                    { Type = t };
                return true;
            }
            case "Max" or "Min" when a.Count <= 1:
            {
                var m = ma.Name.Identifier.Text == "Max" ? "max" : "min";
                var src = LowerToIterator(ma.Expression);
                var srcIsCollection = LowerType(_model.GetTypeInfo(ma.Expression).Type) is VecType or ArrayType;

                if (t is StringType)
                {
                    result = TodoGap("Max/Min with culture-sensitive String comparison", inv, t);
                    return true;
                }

                if (t is not PrimType)
                {
                    result = TodoGap("Max/Min over non-primitive type", inv, t);
                    return true;
                }

                if (a.Count == 1)
                {
                    src = new MethodCallExpr(src, "map",
                        [LowerLinqSelector(a[0].Expression)], null);
                }
                else if (srcIsCollection)
                {
                    src = new MethodCallExpr(src, t is PrimType ? "copied" : "cloned",
                        Array.Empty<IrExpr>(), null);
                }

                IrExpr inner;
                if (t is PrimType { Name: "f64" or "f32" })
                {
                    // f64/f32 are not `Ord`, so use `max_by`/`min_by` with `partial_cmp`.
                    var cmp = new ClosureExpr(new List<string> { "a", "b" },
                        new MethodCallExpr(
                            new MethodCallExpr(new LocalRef("a"), "partial_cmp", new List<IrExpr> { new LocalRef("b") },
                                null), "unwrap", Array.Empty<IrExpr>(), null));
                    inner = new MethodCallExpr(src, $"{m}_by", new List<IrExpr> { cmp }, null);
                }
                else
                {
                    inner = new MethodCallExpr(src, m, Array.Empty<IrExpr>(), null);
                }

                result = new MethodCallExpr(inner, "unwrap", Array.Empty<IrExpr>(), null) { Type = t };
                return true;
            }
            case "Max" or "Min":
                result = TodoGap("Max/Min overload", inv, t);
                return true;
            case "Count" when a.Count == 0:
            {
                var c = new MethodCallExpr(LowerToIterator(ma.Expression), "count", Array.Empty<IrExpr>(), null);
                result = new CastExpr(c, new PrimType("i32")) { Type = t };
                return true;
            }
            // `Enumerable.Count(pred)` -> `.iter().filter(pred).count() as i32` (reusing the `Where` filter
            // machinery, which binds the closure to the iterator's `&T` element).
            case "Count" when a.Count == 1 && !IsIndexedLambda(a[0].Expression):
            {
                var filtered = new MethodCallExpr(LowerToIterator(ma.Expression), "filter",
                    new List<IrExpr> { LowerLinqSelector(a[0].Expression) }, null);
                var counted = new MethodCallExpr(filtered, "count", Array.Empty<IrExpr>(), null);
                result = new CastExpr(counted, new PrimType("i32")) { Type = t };
                return true;
            }
            case "ToList" or "ToArray":
            {
                // Idempotent on a value that is ALREADY a freshly-materialized `Vec` temporary (a prior
                // Select/Where/ToList/ToArray, or `Enumerable.Repeat` -> `vec![..]`): re-collecting
                // would be `vec.collect()` (E0599) or yield `Vec<&T>`. A plain Vec-typed variable/field
                // is NOT idempotent — `.ToArray()` must COPY it, so it still goes through collect.
                // Decided syntactically so the receiver is lowered exactly once (double-lowering would
                // duplicate temp counters / gap notes).
                if (IsVecReturningLinq(ma.Expression) || IsEnumerableRepeat(ma.Expression))
                {
                    result = LowerExpr(ma.Expression) with { Type = t };
                    return true;
                }

                var materialized = LowerToIterator(ma.Expression);
                if (IsBorrowingCollectionChain(ma.Expression))
                    materialized = new MethodCallExpr(materialized, "cloned", Array.Empty<IrExpr>(), null);
                result = new MethodCallExpr(materialized, "collect::<Vec<_>>", Array.Empty<IrExpr>(), null)
                    { Type = t };
                return true;
            }
            // `.Select(f)` / `.Where(p)` -> eager `iter().map|filter(closure).collect::<Vec<_>>()`. Only
            // the single-param form (indexed `Select((x,i)=>..)` bails to keep param order honest). The
            // selector is a lambda (already a closure) or a method group `Foo` -> `|__x| <Foo>(__x)`.
            case "Select" when a.Count == 1 && !IsIndexedLambda(a[0].Expression):
            {
                var mapped = new MethodCallExpr(LowerToIterator(ma.Expression), "map",
                    new List<IrExpr> { LowerLinqSelector(a[0].Expression) }, null);
                result = new MethodCallExpr(mapped, "collect::<Vec<_>>", Array.Empty<IrExpr>(), null) { Type = t };
                return true;
            }
            // Indexed `.Select((x, i) => body)` -> `.iter().enumerate().map(|(i, x)| body).collect()`.
            // C# yields (element, index); Rust `enumerate` yields (index, &element), so the tuple pattern
            // is `(i, x)` (index first) and the element binds by reference (matching `.iter()`).
            case "Select" when a.Count == 1 && a[0].Expression is ParenthesizedLambdaExpressionSyntax
            {
                ExpressionBody: { } iselBody, ParameterList.Parameters.Count: 2
            } isel:
            {
                var elemName = Naming.ToSnake(isel.ParameterList.Parameters[0].Identifier.Text);
                var idxName = Naming.ToSnake(isel.ParameterList.Parameters[1].Identifier.Text);
                var enumerated = new MethodCallExpr(LowerToIterator(ma.Expression), "enumerate",
                    Array.Empty<IrExpr>(), null);
                var indexedMap = new MethodCallExpr(enumerated, "map",
                    new List<IrExpr>
                    {
                        new ClosureExpr(new List<string> { $"({idxName}, {elemName})" },
                            LowerExpr(iselBody))
                    }, null);
                result = new MethodCallExpr(indexedMap, "collect::<Vec<_>>", Array.Empty<IrExpr>(), null) { Type = t };
                return true;
            }
            case "Where" when a.Count == 1 && !IsIndexedLambda(a[0].Expression):
            {
                var filtered = new MethodCallExpr(LowerToIterator(ma.Expression), "filter",
                    new List<IrExpr> { LowerLinqSelector(a[0].Expression) }, null);
                // Over a Vec/array `.iter()` yields `&T`, so `.filter(..).collect()` would build `Vec<&T>`
                // (E0308 vs the owned `Vec<T>` result). `.cloned()` materializes owned elements. (A
                // Range/lazy source yields owned `T` already, so only clone for a collection receiver.)
                if (LowerType(_model.GetTypeInfo(ma.Expression).Type) is VecType or ArrayType)
                    filtered = new MethodCallExpr(filtered, "cloned", Array.Empty<IrExpr>(), null);
                result = new MethodCallExpr(filtered, "collect::<Vec<_>>", Array.Empty<IrExpr>(), null) { Type = t };
                return true;
            }
            // `Enumerable.Range(s, n).FirstOrDefault(pred)` -> `(s..s+n).find(pred).unwrap_or_default()`.
            // Restricted to a `Range` receiver: it yields OWNED `i32`, so `.find` gives `Option<i32>` and
            // `.unwrap_or_default()` matches C#'s `default(int)` (0) on no match. (A `Vec.iter()` receiver
            // would yield `&T`, needing a `.copied()` that is unsound for non-`Copy` elements — left unmapped.)
            case "FirstOrDefault" when a.Count == 1 && !IsIndexedLambda(a[0].Expression)
                                                    && IsEnumerableRange(ma.Expression):
            {
                var found = new MethodCallExpr(LowerToIterator(ma.Expression), "find",
                    new List<IrExpr> { LowerLinqSelector(a[0].Expression) }, null);
                result = new MethodCallExpr(found, "unwrap_or_default", Array.Empty<IrExpr>(), null) { Type = t };
                return true;
            }
            // `vec.FirstOrDefault(pred)` on a `Vec`/array -> `.iter().find(pred).cloned().unwrap_or_default()`.
            // `.iter()` yields `&T`, so `.cloned()` materializes an owned `T` (Copy or Clone: prims, String,
            // most value types) before `.unwrap_or_default()` supplies `default(T)` on no match.
            case "FirstOrDefault" when a.Count == 1 && !IsIndexedLambda(a[0].Expression)
                                                    && LowerType(_model.GetTypeInfo(ma.Expression).Type)
                                                        is VecType or ArrayType:
            {
                var found = new MethodCallExpr(LowerToIterator(ma.Expression), "find",
                    new List<IrExpr> { LowerLinqSelector(a[0].Expression) }, null);
                var cloned = new MethodCallExpr(found, "cloned", Array.Empty<IrExpr>(), null);
                result = new MethodCallExpr(cloned, "unwrap_or_default", Array.Empty<IrExpr>(), null) { Type = t };
                return true;
            }
            // `vec.FirstOrDefault()` (no predicate) on a `Vec`/array -> `.first().cloned().unwrap_or_default()`.
            // C# returns `default(T)` (0 / null) when empty; for a `Clone + Default` element (string, prims,
            // most value types) this matches. Restricted to a Vec/array receiver so `.first()` is valid.
            case "FirstOrDefault" when a.Count == 0
                                       && LowerType(_model.GetTypeInfo(ma.Expression).Type) is VecType or ArrayType:
            {
                var first = new MethodCallExpr(LowerExpr(ma.Expression), "first", Array.Empty<IrExpr>(), null);
                var cloned = new MethodCallExpr(first, "cloned", Array.Empty<IrExpr>(), null);
                result = new MethodCallExpr(cloned, "unwrap_or_default", Array.Empty<IrExpr>(), null) { Type = t };
                return true;
            }
            case "Zip" when a.Count == 2 && a[1].Expression is ParenthesizedLambdaExpressionSyntax
            {
                ExpressionBody: not null
            } pl:
            {
                var zip = new MethodCallExpr(LowerToIterator(ma.Expression), "zip",
                    new List<IrExpr> { LowerToIterator(a[0].Expression) }, null);
                // `(x1, x2) => body` -> a single tuple-pattern closure `|(x1, x2)| body` (zip yields tuples).
                var tupleParam = "(" + string.Join(", ",
                    pl.ParameterList.Parameters.Select(p => Naming.ToSnake(p.Identifier.Text))) + ")";
                var closure = new ClosureExpr(new List<string> { tupleParam }, LowerExpr(pl.ExpressionBody));
                result = new MethodCallExpr(zip, "map", new List<IrExpr> { closure }, null) { Type = t };
                return true;
            }
            // `.Take(n)` treats negative counts as zero.
            case "Take" when a.Count == 1:
            {
                var src = LowerToIterator(ma.Expression);
                var n = new IntrinsicExpr("nonnegative_usize", [LowerExpr(a[0].Expression)])
                    { Type = PrimType.USize };
                var item = src.Type is ImplIteratorType iit ? iit.Item
                    : src.Type is VecType vt ? vt.Elem
                    : LowerType((_model.GetTypeInfo(ma.Expression).Type as INamedTypeSymbol)?.TypeArguments
                        .FirstOrDefault());
                result = new MethodCallExpr(src, "take", new List<IrExpr> { n }, null)
                    { Type = new ImplIteratorType(item) };
                return true;
            }
            // `.Skip(n)` treats negative counts as zero.
            case "Skip" when a.Count == 1:
            {
                var src = LowerToIterator(ma.Expression);
                var n = new IntrinsicExpr("nonnegative_usize", [LowerExpr(a[0].Expression)])
                    { Type = PrimType.USize };
                var item = src.Type is ImplIteratorType iit ? iit.Item
                    : src.Type is VecType vt ? vt.Elem
                    : LowerType((_model.GetTypeInfo(ma.Expression).Type as INamedTypeSymbol)?.TypeArguments
                        .FirstOrDefault());
                result = new MethodCallExpr(src, "skip", new List<IrExpr> { n }, null)
                    { Type = new ImplIteratorType(item) };
                return true;
            }
            // `.TakeWhile(p)` -> `.take_while(closure)`, staying a lazy iterator. The predicate closure
            // receives the iterator's `&T` (matching `LowerLinqSelector`'s borrow-aware body).
            case "TakeWhile" when a.Count == 1 && !IsIndexedLambda(a[0].Expression):
            {
                var src = LowerToIterator(ma.Expression);
                var item = src.Type is ImplIteratorType iit ? iit.Item
                    : src.Type is VecType vt ? vt.Elem
                    : LowerType((_model.GetTypeInfo(ma.Expression).Type as INamedTypeSymbol)?.TypeArguments
                        .FirstOrDefault());
                result = new MethodCallExpr(src, "take_while",
                        new List<IrExpr> { LowerLinqSelector(a[0].Expression) }, null)
                    { Type = new ImplIteratorType(item) };
                return true;
            }
            // `.OrderBy(x => x)` / `.OrderByDescending(x => x)` with an IDENTITY selector -> materialize an
            // owned, sorted `Vec<T>` (`{ let mut v = recv...collect(); v.sort(); [v.reverse();] v }`). Only the
            // identity shape is mapped (covers the common `OrderBy(i => i)` / `OrderBy(c => c)` cases); a
            // key-selector or `_ => random.Next()` shuffle is left to the unmapped path (no mistranslation).
            case "OrderBy" or "OrderByDescending"
                when a.Count == 1 && IsIdentitySelector(a[0].Expression):
            {
                var recv = LowerExpr(ma.Expression);
                var item = recv.Type is VecType vt ? vt.Elem
                    : recv.Type is ImplIteratorType iit ? iit.Item
                    : LowerType((_model.GetTypeInfo(ma.Expression).Type as INamedTypeSymbol)?.TypeArguments
                        .FirstOrDefault());
                var recvR = RustCodeGen.RenderExpr(recv);
                // An iterator receiver already yields owned items; a Vec/collection is copied via
                // `.to_vec()` (source is not mutated, matching LINQ). `.sort()` requires `T: Ord`.
                var collected = recv.Type is ImplIteratorType
                    ? $"{recvR}.collect::<Vec<_>>()"
                    : $"{recvR}.to_vec()";
                var rev = ma.Name.Identifier.Text == "OrderByDescending" ? " __ob.reverse();" : string.Empty;
                result = new RawExpr($"{{ let mut __ob = {collected}; __ob.sort();{rev} __ob }}")
                    { Type = new VecType(item) };
                return true;
            }
            // `.OrderBy(x => x.Key)` / `OrderByDescending` with a NON-identity key selector whose key is an
            // integer/char (Rust `Ord` + `Copy`) -> materialize an owned `Vec<T>` sorted by `sort_by_key`.
            // Restricted to Copy-Ord keys: a float key is not `Ord` and a non-`Copy` key would move out of
            // the `&T` the closure receives — both left unmapped (no mistranslation).
            case "OrderBy" or "OrderByDescending"
                when a.Count == 1 && !IsIdentitySelector(a[0].Expression) && !IsIndexedLambda(a[0].Expression)
                     && IsOrdCopyKeySelector(a[0].Expression):
            {
                var recv = LowerExpr(ma.Expression);
                var item = recv.Type is VecType vt ? vt.Elem
                    : recv.Type is ImplIteratorType iit ? iit.Item
                    : LowerType((_model.GetTypeInfo(ma.Expression).Type as INamedTypeSymbol)?.TypeArguments
                        .FirstOrDefault());
                var recvR = RustCodeGen.RenderExpr(recv);
                var collected = recv.Type is ImplIteratorType
                    ? $"{recvR}.collect::<Vec<_>>()"
                    : $"{recvR}.to_vec()";
                var keyClosure = RustCodeGen.RenderExpr(LowerLinqSelector(a[0].Expression));
                var rev = ma.Name.Identifier.Text == "OrderByDescending" ? " __ob.reverse();" : string.Empty;
                result = new RawExpr($"{{ let mut __ob = {collected}; __ob.sort_by_key({keyClosure});{rev} __ob }}")
                    { Type = new VecType(item) };
                return true;
            }
            // so its items match the iterator's by value). Receiver passed through as an iterator.
            case "SequenceEqual" when a.Count == 1:
            {
                var src = LowerToIterator(ma.Expression);
                result = new MethodCallExpr(src, "eq", new List<IrExpr> { LowerExpr(a[0].Expression) }, null)
                    { Type = new PrimType("bool") };
                return true;
            }
            // No mapping for the comparer overload: `Iterator::eq_by` is unstable, and `zip`+`all`
            // silently returns true for a prefix, so there is no faithful stable form to emit.
            // `.All(p)` / `.Any(p)` -> `iter().all|any(closure)`; the predicate closure receives the
            // iterator's `&T`, matching `LowerLinqSelector`'s borrow-aware body. Arg-less `.Any()` ->
            // `iter().next().is_some()` (non-empty probe).
            case "All" when a.Count == 1:
            {
                result = new MethodCallExpr(LowerToIterator(ma.Expression), "all",
                    new List<IrExpr> { LowerLinqSelector(a[0].Expression) }, null) { Type = new PrimType("bool") };
                return true;
            }
            case "Any" when a.Count == 1:
            {
                result = new MethodCallExpr(LowerToIterator(ma.Expression), "any",
                    new List<IrExpr> { LowerLinqSelector(a[0].Expression) }, null) { Type = new PrimType("bool") };
                return true;
            }
            case "Any" when a.Count == 0:
            {
                var next = new MethodCallExpr(LowerToIterator(ma.Expression), "next", Array.Empty<IrExpr>(), null);
                result = new MethodCallExpr(next, "is_some", Array.Empty<IrExpr>(), null)
                    { Type = new PrimType("bool") };
                return true;
            }
            default:
                return false;
        }
    }

    private bool IsBorrowingCollectionChain(ExpressionSyntax expression)
    {
        while (expression is InvocationExpressionSyntax
               {
                   Expression: MemberAccessExpressionSyntax
                   {
                       Name.Identifier.Text: "Skip" or "Take" or "TakeWhile", Expression: var source
                   }
               })
            expression = source;
        if (IsEnumerableRange(expression)) return false;
        return LowerType(_model.GetTypeInfo(expression).Type) is VecType or ArrayType;
    }
}