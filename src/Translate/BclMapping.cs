using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace cs2r.Pipeline;

internal sealed partial class Translate
{
    // BCL collection instance methods -> Rust container methods. Detected via the method's containing
    // type (`Stack`/`Queue`/`HashSet`). Stack is backed by `Vec`, Queue by `VecDeque`. Returns false
    // (bail to the generic call) for any unmapped method, preserving clean=correct.
    private bool TryMapCollectionCall(InvocationExpressionSyntax inv, RustType t, out IrExpr? result)
    {
        result = null;
        if (inv.Expression is not MemberAccessExpressionSyntax ma
            || _model.GetSymbolInfo(inv).Symbol is not IMethodSymbol sym)
            return false;

        var coll = sym.ContainingType?.ConstructedFrom.Name ?? string.Empty;
        var method = ma.Name.Identifier.Text;

        IrExpr Recv()
        {
            return UnwrapIfOption(LowerExpr(ma.Expression));
        }

        List<IrExpr> Args()
        {
            return inv.ArgumentList.Arguments.Select(a => LowerExpr(a.Expression)).ToList();
        }

        IrExpr Call(IrExpr recv, string m, List<IrExpr> args)
        {
            return new MethodCallExpr(recv, m, args, sym) { Type = t };
        }

        // `recv.pop()` etc. return `Option<T>`; C# Pop/Dequeue/Peek return T (panicking when empty).
        IrExpr CallUnwrap(string m)
        {
            return new MethodCallExpr(new MethodCallExpr(Recv(), m, Array.Empty<IrExpr>(), null), "unwrap",
                Array.Empty<IrExpr>(), null) { Type = t };
        }

        // `.last()`/`.front()` yield `&T`, but C# `Peek` returns the element by value. For a `Copy`
        // element, deref so the result is usable by value (indexing, arithmetic, comparison) instead
        // of `&T` (`&i32 as usize` is E0606). A non-`Copy` element keeps the borrow (deref-moving out
        // of the container would be E0507).
        IrExpr CallUnwrapPeek(string m)
        {
            var inner = new MethodCallExpr(new MethodCallExpr(Recv(), m, Array.Empty<IrExpr>(), null), "unwrap",
                Array.Empty<IrExpr>(), null) { Type = t };
            return t is PrimType ? new UnaryExpr("*", inner) { Type = t } : inner;
        }

        // `set.contains(&x)` / `.remove(&x)` borrow the argument.
        List<IrExpr> RefArgs()
        {
            return inv.ArgumentList.Arguments.Select(a => (IrExpr)new UnaryExpr("&", LowerExpr(a.Expression))).ToList();
        }

        // `&format!("{}", x)` -> a `&str` of the Display form (universal StringBuilder.Append arg).
        IrExpr FmtArg(IrExpr a, string fmtLit)
        {
            return new UnaryExpr("&", new CallExpr("format!", new List<IrExpr> { new RawExpr(fmtLit), a }));
        }

        // C# 2-D array `arr.GetLength(dim)` -> a Rust `Vec<Vec<T>>` dimension. dim 0 is rows
        // (`arr.len()`); dim 1 is cols (`arr[0].len()`, assuming a rectangular jagged Vec). C#
        // `GetLength` returns `int`, so cast the `usize` length to `i32`.
        if (method == "GetLength" && inv.ArgumentList.Arguments.Count == 1
                                  && inv.ArgumentList.Arguments[0].Expression is LiteralExpressionSyntax
                                  {
                                      Token.ValueText: "0" or "1"
                                  } dimLit)
        {
            var recvE = Recv();
            var lenRecv = dimLit.Token.ValueText == "0"
                ? recvE
                : new IndexAccess(recvE, new LiteralExpr("0") { Type = PrimType.USize });
            var lenCall = new MethodCallExpr(lenRecv, "len", Array.Empty<IrExpr>(), null) { Type = PrimType.USize };
            result = new CastExpr(lenCall, new PrimType("i32")) { Type = t };
            return true;
        }

        (string Coll, string Method) key = (coll, method);
        switch (key)
        {
            case ("Stack", "Push"):
                result = Call(Recv(), "push", Args());
                return true;
            case ("Stack", "Pop"):
                result = CallUnwrap("pop");
                return true;
            case ("Stack", "Peek"):
                result = CallUnwrapPeek("last");
                return true;

            case ("Queue", "Enqueue"):
                result = Call(Recv(), "push_back", Args());
                return true;
            case ("Queue", "Dequeue"):
                result = CallUnwrap("pop_front");
                return true;
            case ("Queue", "Peek"):
                result = CallUnwrapPeek("front");
                return true;

            case ("HashSet", "Add"):
                result = Call(Recv(), "insert", Args());
                return true;
            case ("HashSet", "Contains"):
                result = Call(Recv(), "contains", RefArgs());
                return true;
            case ("HashSet", "Remove"):
                result = Call(Recv(), "remove", RefArgs());
                return true;

            case ("Dictionary", "Add"):
                result = Call(Recv(), "insert", Args());
                return true;
            case ("Dictionary", "ContainsKey"):
                result = Call(Recv(), "contains_key", RefArgs());
                return true;
            case ("Dictionary", "Remove"):
                if (inv.ArgumentList.Arguments.Count != 1)
                {
                    result = TodoGap("Dictionary.Remove(key, out value)", inv, PrimType.Bool);
                    return true;
                }

                var removed = new MethodCallExpr(Recv(), "remove", RefArgs(), null);
                result = new MethodCallExpr(removed, "is_some", Array.Empty<IrExpr>(), null) { Type = PrimType.Bool };
                return true;
            case ("Dictionary", "Clear"):
                result = Call(Recv(), "clear", Args());
                return true;

            case ("LinkedList", "AddFirst"):
                result = Call(Recv(), "push_front", Args());
                return true;
            case ("LinkedList", "AddLast"):
                result = Call(Recv(), "push_back", Args());
                return true;
            case ("LinkedList", "RemoveFirst"):
                result = Call(Recv(), "pop_front", Args());
                return true;
            case ("LinkedList", "RemoveLast"):
                result = Call(Recv(), "pop_back", Args());
                return true;

            // `List<T>` is modelled as `Vec<T>`. `Add` appends; `ToArray` produces an owned copy
            // (C# ToArray allocates a fresh array, so `.clone()` matches the value semantics);
            // `Contains`/`Clear` map to the same-named Vec methods.
            case ("List", "Add"):
                result = Call(Recv(), "push", Args());
                return true;
            case ("List", "AddRange"):
            {
                // C# `list.AddRange(items)` appends a copy of each element. `Vec::extend` takes an
                // `IntoIterator`; `items.iter().cloned()` works whether `items` is owned or borrowed
                // (the generated element types are `Clone`), matching C#'s copy-append semantics.
                var rangeIter = new MethodCallExpr(Args()[0], "iter", Array.Empty<IrExpr>(), null);
                var rangeCloned = new MethodCallExpr(rangeIter, "cloned", Array.Empty<IrExpr>(), null);
                result = Call(Recv(), "extend", new List<IrExpr> { rangeCloned });
                return true;
            }
            case ("List", "RemoveAt"):
            {
                // C# `list.RemoveAt(i)` -> Rust `vec.remove(i as usize)` (index is `usize`).
                var rmIdx = new CastExpr(Args()[0], PrimType.USize) { Type = PrimType.USize };
                result = Call(Recv(), "remove", new List<IrExpr> { rmIdx });
                return true;
            }
            case ("List", "Insert"):
            {
                // C# `list.Insert(i, val)` -> Rust `vec.insert(i as usize, val)`.
                var insArgs = Args();
                var insIdx = new CastExpr(insArgs[0], PrimType.USize) { Type = PrimType.USize };
                result = Call(Recv(), "insert", new List<IrExpr> { insIdx, insArgs[1] });
                return true;
            }
            case ("List", "ToArray"):
                result = Call(Recv(), "clone", Args());
                return true;
            case ("List", "Contains"):
                result = Call(Recv(), "contains", RefArgs());
                return true;
            case ("List", "Clear"):
                result = Call(Recv(), "clear", Args());
                return true;
            // `list.IndexOf(val)` -> `list.iter().position(|x| *x == val).map(|i| i as i32).unwrap_or(-1)`
            // (C# returns the 0-based index or -1; the element type gains `PartialEq` via the same
            // machinery that backs `Array.IndexOf`).
            case ("List", "IndexOf") when inv.ArgumentList.Arguments.Count == 1:
            {
                var idxIter = new MethodCallExpr(Recv(), "iter", Array.Empty<IrExpr>(), null);
                var posClosure = new ClosureExpr(new List<string> { "x" },
                    new BinaryExpr("==", new UnaryExpr("*", new LocalRef("x")), Args()[0]));
                var pos = new MethodCallExpr(idxIter, "position", new List<IrExpr> { posClosure }, null);
                var mapClosure =
                    new ClosureExpr(new List<string> { "i" }, new CastExpr(new LocalRef("i"), PrimType.I32));
                var mapped = new MethodCallExpr(pos, "map", new List<IrExpr> { mapClosure }, null);
                result = new MethodCallExpr(mapped, "unwrap_or", new List<IrExpr> { new LiteralExpr("-1") }, null)
                    { Type = t };
                return true;
            }

            // StringBuilder is a Rust `String`. `Append(x)`/`AppendLine(x)` push the Display form;
            // `ToString`/`Clear`/`Length` fall through to the generic path (to_string/clear/len).
            case ("StringBuilder", "Append") when inv.ArgumentList.Arguments.Count == 1:
                result = Call(Recv(), "push_str", new List<IrExpr> { FmtArg(Args()[0], "\"{}\"") });
                return true;
            case ("StringBuilder", "AppendLine") when inv.ArgumentList.Arguments.Count == 0:
                result = Call(Recv(), "push_str", new List<IrExpr> { new RawExpr("\"\\n\"") });
                return true;
            case ("StringBuilder", "AppendLine") when inv.ArgumentList.Arguments.Count == 1:
                result = Call(Recv(), "push_str", new List<IrExpr> { FmtArg(Args()[0], "\"{}\\n\"") });
                return true;

            default: return false;
        }
    }

    // `s.ToUpper(CultureInfo...)` / `s.ToUpperInvariant()` -> `s.to_uppercase()` (and the lower
    // variants). The trailing `CultureInfo` argument (if any) is dropped: Rust's
    // `to_uppercase`/`to_lowercase` carry no culture, and the corpus only passes the invariant or
    // current culture, so the result is faithful for the ASCII-centric algorithm inputs.
    private bool TryMapStringCaseCall(InvocationExpressionSyntax inv, out IrExpr? result)
    {
        result = null;
        if (inv.Expression is not MemberAccessExpressionSyntax ma) return false;
        if (_model.GetTypeInfo(ma.Expression).Type?.SpecialType != SpecialType.System_String) return false;

        var rust = ma.Name.Identifier.Text switch
        {
            "ToUpper" or "ToUpperInvariant" => "to_uppercase",
            "ToLower" or "ToLowerInvariant" => "to_lowercase",
            _ => null
        };
        if (rust is null) return false;

        result = new MethodCallExpr(LowerExpr(ma.Expression), rust, Array.Empty<IrExpr>(), null)
            { Type = new StringType() };
        return true;
    }

    // `s.EndsWith/StartsWith/Contains/Equals(v, StringComparison.Ordinal|OrdinalIgnoreCase)` -> the
    // Rust form, DROPPING the comparison argument: Rust's `ends_with`/`starts_with`/`contains` and `==`
    // are byte-ordinal, which is exactly `StringComparison.Ordinal`. `OrdinalIgnoreCase` is a
    // culture-INDEPENDENT case fold, faithfully modelled by comparing the `.to_lowercase()` of both
    // sides. The culture-aware (`InvariantCulture`/`CurrentCulture` and their IgnoreCase) modes have
    // locale-specific semantics, so they bail to generic lowering rather than being silently treated
    // as ordinal. The string argument is borrowed (`&v`): `&String` satisfies the `Pattern` trait and
    // avoids moving the value out of a borrowed receiver (E0507).
    private bool TryMapStringComparisonCall(InvocationExpressionSyntax inv, out IrExpr? result)
    {
        result = null;
        if (inv.Expression is not MemberAccessExpressionSyntax ma) return false;
        if (_model.GetTypeInfo(ma.Expression).Type?.SpecialType != SpecialType.System_String) return false;

        var args = inv.ArgumentList.Arguments;
        if (args.Count != 2) return false;
        if (_model.GetTypeInfo(args[1].Expression).Type?.Name != "StringComparison") return false;
        if (args[1].Expression is not MemberAccessExpressionSyntax { Name.Identifier.Text: var cmpMode }) return false;

        bool ignoreCase;
        switch (cmpMode)
        {
            case "Ordinal": ignoreCase = false; break;
            case "OrdinalIgnoreCase": ignoreCase = true; break;
            default: return false; // culture-aware modes are not faithfully mappable
        }

        var recv = LowerExpr(ma.Expression);
        var arg = LowerExpr(args[0].Expression);
        if (ignoreCase)
        {
            recv = new MethodCallExpr(recv, "to_lowercase", Array.Empty<IrExpr>(), null) { Type = new StringType() };
            arg = new MethodCallExpr(arg, "to_lowercase", Array.Empty<IrExpr>(), null) { Type = new StringType() };
        }

        IrExpr Pattern(string m) =>
            new MethodCallExpr(recv, m,
                new List<IrExpr>
                {
                    // `str::{starts_with,ends_with,contains}` take a `Pattern`: `&str` satisfies it but
                    // `&String` does NOT, so pass `arg.as_str()` (works for an owned `String`, a
                    // `&String` param via auto-deref, and a string literal) rather than `&arg`.
                    new MethodCallExpr(arg, "as_str", Array.Empty<IrExpr>(), null) { Type = new StringType() }
                }, null) { Type = PrimType.Bool };

        IrExpr IndexOf()
        {
            return new IntrinsicExpr("index_of_utf16", [recv, arg]) { Type = PrimType.I32 };
        }

        result = ma.Name.Identifier.Text switch
        {
            "EndsWith" => Pattern("ends_with"),
            "StartsWith" => Pattern("starts_with"),
            "Contains" => Pattern("contains"),
            "IndexOf" => IndexOf(),
            "Equals" => new BinaryExpr("==", recv, arg) { Type = PrimType.Bool },
            _ => null
        };
        return result is not null;
    }

    // C# string indices count UTF-16 code units. Encode and decode around the slice so non-ASCII
    // strings keep C#'s position semantics instead of Rust's byte offsets.
    private bool TryMapStringSubstring(InvocationExpressionSyntax inv, out IrExpr? result)
    {
        result = null;
        if (inv.Expression is not MemberAccessExpressionSyntax ma
            || ma.Name.Identifier.Text != "Substring") return false;
        if (_model.GetTypeInfo(ma.Expression).Type?.SpecialType != SpecialType.System_String) return false;

        var args = inv.ArgumentList.Arguments;
        if (args.Count is not (1 or 2)) return false;

        var recv = LowerExpr(ma.Expression);
        var intrinsicArgs = new List<IrExpr>
        {
            recv,
            LowerExpr(args[0].Expression)
        };
        if (args.Count == 2)
            intrinsicArgs.Add(LowerExpr(args[1].Expression));

        result = new IntrinsicExpr(
            args.Count == 1 ? "substring_utf16" : "substring_utf16_len", intrinsicArgs)
            { Type = new StringType() };
        return true;
    }

    private bool TryMapPredefinedCall(InvocationExpressionSyntax inv, RustType t, out IrExpr? result)
    {
        result = null;
        if (inv.Expression is not MemberAccessExpressionSyntax ma
            || ma.Expression is not PredefinedTypeSyntax pt
            || inv.ArgumentList.Arguments.Count < 1)
            return false;

        var method = (pt.Keyword.Text, ma.Name.Identifier.Text) switch
        {
            ("char", "IsDigit") => "is_ascii_digit",
            ("char", "IsLetter") => "is_alphabetic",
            ("char", "IsLetterOrDigit") => "is_alphanumeric",
            ("char", "IsUpper") => "is_uppercase",
            ("char", "IsLower") => "is_lowercase",
            ("char", "IsWhiteSpace") => "is_whitespace",
            ("char", "IsControl") => "is_control",
            ("char", "IsNumber") => "is_numeric",
            ("char", "ToUpper") => "to_ascii_uppercase",
            ("char", "ToLower") => "to_ascii_lowercase",
            ("double" or "float", "IsNaN") => "is_nan",
            ("double" or "float", "IsInfinity") => "is_infinite",
            ("double" or "float", "IsFinite") => "is_finite",
            _ => null
        };

        if (method is null) return false;

        var recv = LowerExpr(inv.ArgumentList.Arguments[0].Expression);
        result = new MethodCallExpr(recv, method, Array.Empty<IrExpr>(), null) { Type = t };
        return true;
    }

    // `BigInteger.Multiply/Add/Subtract/Divide/Remainder(a,b)` -> i128 operators; `.Parse`,
    // `.Pow`, `.Compare`, `.Min`/`.Max`, `.Abs` -> the matching i128 method. (BigInteger is
    // modelled as i128.) Returns false for any unmapped BigInteger static.
    private bool TryMapBigIntegerCall(InvocationExpressionSyntax inv, RustType t, out IrExpr? result)
    {
        result = null;
        if (inv.Expression is not MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.Text: "BigInteger" }
            } ma) return false;

        var args = inv.ArgumentList.Arguments.Select(a => LowerExpr(a.Expression)).ToList();
        var i128 = new PrimType("i128");

        IrExpr? Bin(string op)
        {
            return args.Count == 2 ? new BinaryExpr(op, args[0], args[1]) { Type = i128 } : null;
        }

        IrExpr? Mth(string m)
        {
            return args.Count == 2
                ? new MethodCallExpr(args[0], m, new List<IrExpr> { args[1] }, null) { Type = i128 }
                : null;
        }

        result = ma.Name.Identifier.Text switch
        {
            "Parse" when args.Count >= 1 => new MethodCallExpr(
                new MethodCallExpr(args[0], "parse::<i128>", Array.Empty<IrExpr>(), null), "unwrap",
                Array.Empty<IrExpr>(), null) { Type = i128 },
            "Multiply" => Bin("*"),
            "Add" => Bin("+"),
            "Subtract" => Bin("-"),
            "Divide" => Bin("/"),
            "Remainder" => Bin("%"),
            "Min" => Mth("min"),
            "Max" => Mth("max"),
            "Pow" when args.Count == 2 => new MethodCallExpr(args[0], "pow",
                new List<IrExpr> { new CastExpr(args[1], new PrimType("u32")) }, null) { Type = i128 },
            "Log" when args.Count == 2 => new MethodCallExpr(new CastExpr(args[0], new PrimType("f64")), "log",
                new List<IrExpr> { new CastExpr(args[1], new PrimType("f64")) }, null) { Type = new PrimType("f64") },
            "ModPow" when args.Count == 3 => new CallExpr("big_mod_pow", args) { Type = i128 },
            "Compare" when args.Count == 2 => new CastExpr(
                new MethodCallExpr(args[0], "cmp", new List<IrExpr> { new UnaryExpr("&", args[1]) }, null),
                new PrimType("i32")) { Type = new PrimType("i32") },
            "Abs" when args.Count == 1 => new MethodCallExpr(args[0], "abs", Array.Empty<IrExpr>(), null)
                { Type = i128 },
            _ => null
        };

        return result is not null;
    }

    private RawExpr TodoGap(string what, ExpressionSyntax site, RustType type)
    {
        Notes.Add($"{what}: `{Trunc(site.ToString())}`");
        return new RawExpr($"todo!(\"{what}\")") { Type = type };
    }

    private bool TryMapMathRoundSign(InvocationExpressionSyntax invocation, string name, out IrExpr? result)
    {
        result = null;
        var arguments = invocation.ArgumentList.Arguments;
        var symbol = _model.GetSymbolInfo(invocation).Symbol as IMethodSymbol;
        var parameterType = symbol is { Parameters.Length: >= 1 }
            ? symbol.Parameters[0].Type.SpecialType
            : SpecialType.None;

        if (name == "Round")
        {
            if (parameterType != SpecialType.System_Double)
            {
                result = TodoGap("Math.Round (decimal overload)", invocation, PrimType.F64);
                return true;
            }

            if (arguments.Count == 1)
            {
                result = new IntrinsicExpr("round_ties_even", [LowerExpr(arguments[0].Expression)])
                    { Type = PrimType.F64 };
                return true;
            }

            if (arguments.Count == 2
                && symbol?.Parameters is [_, { Type.Name: "MidpointRounding" }]
                && _model.GetConstantValue(arguments[1].Expression) is
                    { HasValue: true, Value: 0 or 1 } mode)
            {
                result = new IntrinsicExpr(
                    Convert.ToInt32(mode.Value) == 1 ? "round" : "round_ties_even",
                    [LowerExpr(arguments[0].Expression)]) { Type = PrimType.F64 };
                return true;
            }

            result = TodoGap("Math.Round (digits or unsupported MidpointRounding)", invocation, PrimType.F64);
            return true;
        }

        if (parameterType is SpecialType.System_Double or SpecialType.System_Single)
        {
            result = new IntrinsicExpr("float_sign", [LowerExpr(arguments[0].Expression)]) { Type = PrimType.I32 };
            return true;
        }

        if (parameterType == SpecialType.System_Decimal)
        {
            result = TodoGap("Math.Sign (decimal overload)", invocation, PrimType.I32);
            return true;
        }

        return false;
    }

    // Recognizes `Math.X(...)` / `System.Math.X(...)` and maps to an IntrinsicExpr.
    private bool TryMapMath(InvocationExpressionSyntax inv, out IrExpr? result)
    {
        result = null;
        if (inv.Expression is not MemberAccessExpressionSyntax m) return false;

        var qualifier = m.Expression switch
        {
            IdentifierNameSyntax idn => idn.Identifier.Text,
            MemberAccessExpressionSyntax qm => qm.Name.Identifier.Text,
            _ => string.Empty
        };
        if (qualifier != "Math") return false;

        var name = m.Name.Identifier.Text;
        if (name is "Round" or "Sign" && TryMapMathRoundSign(inv, name, out result))
            return true;

        var rust = name switch
        {
            "Sign" => "signum",
            "Abs" => "abs",
            "Sqrt" => "sqrt",
            "Floor" => "floor",
            "Ceiling" => "ceil",
            "Truncate" => "trunc",
            "Max" => "max",
            "Min" => "min",
            "Pow" => "powf",
            "Exp" => "exp",
            "Log" => inv.ArgumentList.Arguments.Count == 2 ? "log" : "ln",
            "Log10" => "log10",
            "Log2" => "log2",
            "Sin" => "sin",
            "Cos" => "cos",
            "Tan" => "tan",
            "Tanh" => "tanh",
            "Sinh" => "sinh",
            "Cosh" => "cosh",
            "Atan2" => "atan2",
            "Atan" => "atan",
            "Asin" => "asin",
            "Acos" => "acos",
            "Cbrt" => "cbrt",
            _ => null
        };
        if (rust is null) return false;

        var args = inv.ArgumentList.Arguments.Select(a => LowerExpr(a.Expression)).ToList();
        // `(0.0).max(x)` is an ambiguous `{float}` receiver at method lookup. `max`/`min` are
        // commutative, so if the first arg is a bare literal and the second is not, swap them to make
        // the typed expression the receiver (`(x).max(0.0)`), letting the literal infer its type.
        if (rust is "max" or "min" && args.Count == 2 && args[0] is LiteralExpr && args[1] is not LiteralExpr)
            (args[0], args[1]) = (args[1], args[0]);

        result = new IntrinsicExpr(rust, args);
        return true;
    }

    // Wrap a field-typed identifier coercion point (kept simple for now).
    private IrExpr Coerce(IrExpr expr, ExpressionSyntax _)
    {
        return expr;
    }

    // C# optional parameters have no Rust equivalent, so a call that OMITS trailing optional args is
    // completed here by appending each default value explicitly. Scoped to user-defined methods/ctors
    // (a BCL optional param is handled by its own mapping) and skipped when named args are present.
    // C# implicitly lifts an argument `T` into a nullable parameter slot `T?`; Rust needs `Some(..)`.
    // Keyed off the resolved callee parameter type (not the argument's own C# type) so it still fires
    // when the argument's type is unresolved (e.g. NUnit `Random` helpers absent from the compilation).
    private static void CoerceNullableArgs(List<IrExpr> args, IMethodSymbol? sym)
    {
        if (sym is null) return;
        var ps = sym.Parameters;
        for (var i = 0; i < args.Count && i < ps.Length; i++)
            if (ps[i].Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T }
                && args[i].Type is not OptionType
                && args[i] is not LiteralExpr { Text: "None" }
                && args[i] is not CallExpr { Callee: "Some" })
                args[i] = new CallExpr("Some", new List<IrExpr> { args[i] }) { Type = new OptionType(args[i].Type) };
    }

    // Coerce each argument to the (user-defined) callee parameter's Rust type, mirroring C#'s implicit
    // conversions that Rust requires to be explicit: an `Option<T>` value passed where the inner `T` is
    // expected is unwrapped (`arg.clone().unwrap()` — owned, so the call-arg renderer re-borrows as
    // needed); a narrower integer is widened to the parameter's integer type (`arg as i32`). The integer
    // check uses the argument's UNCONVERTED type (Roslyn already widened the converted type to match the
    // parameter, which would hide the gap — Rust performs no implicit widening).
    private void CoerceArgsToParams(List<IrExpr> args, IMethodSymbol? sym, BaseArgumentListSyntax? argList)
    {
        if (sym is null) return;
        var ps = sym.Parameters;
        for (var i = 0; i < args.Count && i < ps.Length; i++)
        {
            var pt = ps[i].ContainingSymbol.ContainingType.TypeKind == TypeKind.Interface
                ? InterfaceParameterType(ps[i])
                : DeclaredParameterType(ps[i], LowerType(ps[i].Type));
            var a = args[i];

            // Only USER callees are coerced: their parameters render as an owned `String`, so a borrowed
            // argument needs `.to_string()`. A BCL callee is either mapped explicitly elsewhere or takes a
            // `Pattern`/`&str`, where an inserted `.to_string()` would be wrong (E0277: `String: Pattern`).
            if (sym.DeclaringSyntaxReferences.Length == 0) continue;

            if (pt is StringType && a.Type is StringType)
            {
                args[i] = new MethodCallExpr(a, "to_string", Array.Empty<IrExpr>(), null) { Type = pt };
                continue;
            }

            if (pt is OptionType { Inner: StringType } && a.Type is OptionType { Inner: StringType })
            {
                args[i] = new MethodCallExpr(a, "clone", Array.Empty<IrExpr>(), null) { Type = pt };
                continue;
            }


            if (ps[i].RefKind == RefKind.None
                && ps[i].Type.SpecialType == SpecialType.System_Object
                && argList is not null && i < argList.Arguments.Count
                && _model.GetTypeInfo(argList.Arguments[i].Expression).Type?.SpecialType != SpecialType.System_Object
                && a is not CallExpr { Callee: "Object::from" })
            {
                args[i] = new CallExpr("Object::from", new List<IrExpr> { a }) { Type = new NamedType("Object") };
                continue;
            }

            if (ps[i].RefKind == RefKind.None && pt is OptionType option && a.Type is not OptionType
                && a is not LiteralExpr { Text: "None" } && a is not CallExpr { Callee: "Some" })
            {
                args[i] = new CallExpr("Some", new List<IrExpr> { CoerceOwnedOptionValue(a, option.Inner) })
                    { Type = pt };
                continue;
            }

            if (pt is not OptionType && a.Type is OptionType opt
                && a is not LiteralExpr { Text: "None" } && a is not CallExpr { Callee: "Some" })
            {
                var optionValue = ParameterIsMutated(ps[i])
                    ? new MethodCallExpr(a, "as_mut", Array.Empty<IrExpr>(), null) { Type = opt.Inner }
                    : new MethodCallExpr(a, "as_ref", Array.Empty<IrExpr>(), null) { Type = opt.Inner };
                args[i] = new MethodCallExpr(optionValue, "unwrap", Array.Empty<IrExpr>(), null) { Type = opt.Inner };
                continue;
            }

            if (pt is PrimType pp && IsIntName(pp.Name)
                && argList is not null && i < argList.Arguments.Count
                && LowerType(_model.GetTypeInfo(argList.Arguments[i].Expression).Type) is PrimType ap
                && IsIntName(ap.Name)
                && pp.Name != ap.Name && IntWidthRank(pp.Name) > IntWidthRank(ap.Name))
                args[i] = new CastExpr(a, pt) { Type = pt };
        }
    }

    private bool ParameterIsMutated(IParameterSymbol parameter)
    {
        foreach (var syntaxRef in parameter.DeclaringSyntaxReferences)
        {
            if (syntaxRef.GetSyntax() is not ParameterSyntax syntax) continue;
            var method = syntax.FirstAncestorOrSelf<BaseMethodDeclarationSyntax>();
            if (method is null) continue;
            var model = syntax.SyntaxTree == _model.SyntaxTree
                ? _model
                : _compilation?.GetSemanticModel(syntax.SyntaxTree);
            if (model is null) continue;

            foreach (var invocation in method.DescendantNodes().OfType<InvocationExpressionSyntax>())
                if (invocation.Expression is MemberAccessExpressionSyntax access
                    && IsMutatingMethodName(access.Name.Identifier.Text)
                    && SymbolEqualityComparer.Default.Equals(
                        model.GetSymbolInfo(access.Expression).Symbol?.OriginalDefinition,
                        parameter.OriginalDefinition))
                    return true;
        }

        return false;
    }

    private static IrExpr CoerceOwnedOptionValue(IrExpr value, RustType inner) =>
        inner switch
        {
            StringType => new MethodCallExpr(value, "to_string", Array.Empty<IrExpr>(), null) { Type = inner },
            VecType when value.Type is VecType or SliceType =>
                new MethodCallExpr(value, "to_vec", Array.Empty<IrExpr>(), null) { Type = inner },
            _ => value
        };

    private void AppendOmittedDefaults(List<IrExpr> args, IMethodSymbol? sym, BaseArgumentListSyntax? argList)
    {
        if (sym is null || sym.DeclaringSyntaxReferences.Length == 0) return;

        if (argList is not null && argList.Arguments.Any(a => a.NameColon is not null))
        {
            var aligned = new IrExpr?[sym.Parameters.Length];
            var nextPositional = 0;
            for (var i = 0; i < argList.Arguments.Count && i < args.Count; i++)
            {
                var name = argList.Arguments[i].NameColon?.Name.Identifier.Text;
                var ordinal = name is null
                    ? nextPositional
                    : Array.FindIndex(sym.Parameters.ToArray(), parameter => parameter.Name == name);
                if (ordinal < 0 || ordinal >= aligned.Length) return;
                aligned[ordinal] = args[i];
                if (name is null) nextPositional = ordinal + 1;
            }

            for (var i = 0; i < aligned.Length; i++)
            {
                if (aligned[i] is not null) continue;
                var parameter = sym.Parameters[i];
                if (!parameter.HasExplicitDefaultValue || parameter.IsParams) return;
                aligned[i] = DefaultArgExpr(parameter);
            }

            args.Clear();
            args.AddRange(aligned.Select(argument => argument!));
            return;
        }

        for (var i = args.Count; i < sym.Parameters.Length; i++)
        {
            var p = sym.Parameters[i];
            if (!p.HasExplicitDefaultValue || p.IsParams) return;

            args.Add(DefaultArgExpr(p));
        }
    }

    // The IR for a C# optional parameter's default value: `null` -> `None`/`Default::default()`, an
    // enum constant -> its `Enum::Variant` path, and a literal constant -> the Rust literal.
    private IrExpr DefaultArgExpr(IParameterSymbol p)
    {
        var pt = DeclaredParameterType(p, LowerType(p.Type));
        var val = p.ExplicitDefaultValue;
        if (val is null)
            return pt is OptionType ? new LiteralExpr("None") { Type = pt } : DefaultValueExpr(pt) with { Type = pt };

        if (p.Type.TypeKind == TypeKind.Enum && p.Type is INamedTypeSymbol { DeclaringSyntaxReferences.Length: > 0 } en)
        {
            var target = Convert.ToInt64(val);
            var member = en.GetMembers().OfType<IFieldSymbol>()
                .FirstOrDefault(f => f.HasConstantValue && Convert.ToInt64(f.ConstantValue) == target);
            if (member is not null) return new RawExpr($"{en.Name}::{member.Name}") { Type = pt };
        }

        return new LiteralExpr(FormatDefaultConstant(val)) { Type = pt };
    }

    private static string FormatDefaultConstant(object val)
    {
        return val switch
        {
            bool b => b ? "true" : "false",
            string s => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\".to_string()",
            char c => $"'{c}'",
            double d => FormatF64(d),
            float f => FormatF64(f),
            _ => Convert.ToString(val, CultureInfo.InvariantCulture) ?? "0"
        };
    }

    // A C# `double`/`float` default rendered as a valid Rust float literal (an integral value gains a
    // `.0`, since a bare integer literal would not coerce to `f64` in argument position).
    private static string FormatF64(double d)
    {
        if (double.IsNaN(d)) return "f64::NAN";

        if (double.IsInfinity(d)) return d > 0 ? "f64::INFINITY" : "f64::NEG_INFINITY";

        var s = d.ToString("R", CultureInfo.InvariantCulture);
        return s.IndexOfAny(new[] { '.', 'e', 'E' }) >= 0 ? s : s + ".0";
    }

    // Recognizes `Task.Run(...)`, `Task.Factory.StartNew(...)`, `Parallel.*(...)` and
    // records the user types captured by the work lambda as crossing a thread boundary.
    private void DetectThreadEscape(InvocationExpressionSyntax inv)
    {
        var isThreadBoundary = inv.Expression is MemberAccessExpressionSyntax ma
                               && ma.Name.Identifier.Text is "Run" or "StartNew" or "For" or "ForEach" or "Invoke"
                               && ma.Expression.ToString() is "Task" or "Task.Factory" or "Parallel" or "ThreadPool";
        if (!isThreadBoundary) return;

        foreach (var id in inv.ArgumentList.Arguments
                     .SelectMany(a => a.DescendantNodes().OfType<IdentifierNameSyntax>()))
        {
            var type = _model.GetSymbolInfo(id).Symbol switch
            {
                ILocalSymbol l => l.Type,
                IParameterSymbol p => p.Type,
                IFieldSymbol f => f.Type,
                _ => null
            };
            if (type is { TypeKind: TypeKind.Class, SpecialType: SpecialType.None })
                ThreadEscapingTypeNames.Add(type.Name);
        }
    }

    // ---- Types ------------------------------------------------------------
}