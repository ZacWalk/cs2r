using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace cs2r.Pipeline;

internal sealed partial class Translate
{
    // A Rust type whose length is read via `.len()` (so C# `.Length` / `.Count` maps onto it).
    private static bool IsCollectionType(RustType t)
    {
        return t is VecType or ArrayType or StringType or SliceType
               || t is NamedType
               {
                   Name: "VecDeque" or "HashSet" or "HashMap" or "ObjectMap" or "StringListMap" or "Span"
                       or "ReadOnlySpan"
               };
    }

    // The Rust container constructor for a BCL collection type, or null if `type` isn't one.
    private string? CollectionCtor(ITypeSymbol? type)
    {
        var lowered = LowerType(type);
        if (lowered is NamedType { Name: "ObjectMap" }) return "ObjectMap::new";
        if (lowered is NamedType { Name: "StringListMap" }) return "StringListMap::new";

        return (type as INamedTypeSymbol)?.ConstructedFrom.Name switch
        {
            "List" or "Stack" => "Vec::new",
            "Queue" or "LinkedList" => "VecDeque::new",
            "HashSet" => "HashSet::new",
            "Dictionary" => "HashMap::new",
            "StringBuilder" => "String::new",
            _ => null
        };
    }

    // The Rust collection kind for a C# generic collection with an initializer (`null` = unsupported).
    private static string? CollectionKind(ITypeSymbol? type)
    {
        return (type as INamedTypeSymbol)?.ConstructedFrom.Name switch
        {
            "List" => "Vec",
            "HashSet" => "HashSet",
            "Dictionary" => "HashMap",
            _ => null
        };
    }

    // Lowers a populated collection initializer to a Rust literal: `vec![..]` for List and
    // hasher-pinned `collect` calls for HashSet/HashMap.
    private IrExpr LowerCollectionInit(string kind, InitializerExpressionSyntax init)
    {
        if (kind == "HashMap")
        {
            var pairs = init.Expressions.Select(e => (IrExpr)(e switch
            {
                InitializerExpressionSyntax { Expressions.Count: 2 } ie
                    => new TupleExpr(new List<IrExpr> { LowerExpr(ie.Expressions[0]), LowerExpr(ie.Expressions[1]) }),
                AssignmentExpressionSyntax
                    {
                        Left: ImplicitElementAccessSyntax { ArgumentList.Arguments.Count: 1 } ix
                    } asn
                    => new TupleExpr(new List<IrExpr>
                        { LowerExpr(ix.ArgumentList.Arguments[0].Expression), LowerExpr(asn.Right) }),
                _ => new TupleExpr(new List<IrExpr> { LowerExpr(e) })
            })).ToList();
            var mapInto = new MethodCallExpr(new ArrayInitExpr(pairs), "into_iter", Array.Empty<IrExpr>(), null);
            return new MethodCallExpr(mapInto, "collect::<HashMap<_, _>>", Array.Empty<IrExpr>(), null);
        }

        var elems = init.Expressions.Select(LowerExpr).ToList();
        if (kind != "HashSet") return new ArrayInitExpr(elems);

        // `vec![..].into_iter().collect::<HashSet<_>>()` rather than `HashSet::from_iter(vec![..])`:
        // the turbofish pins the hasher to the default `RandomState`, avoiding E0283 (`from_iter` is
        // generic over the hasher `S`, which inference can't otherwise resolve at the init site).
        var into = new MethodCallExpr(new ArrayInitExpr(elems), "into_iter", Array.Empty<IrExpr>(), null);
        return new MethodCallExpr(into, "collect::<HashSet<_>>", Array.Empty<IrExpr>(), null);
    }

    // The declared generic parameter names (`["T", "U"]`) of a type or method, or empty.
    private static IReadOnlyList<string> TypeParamNames(TypeParameterListSyntax? list)
    {
        return list is null ? Array.Empty<string>() : list.Parameters.Select(p => p.Identifier.Text).ToList();
    }

    // True if `param` (a generic type-parameter name) appears anywhere inside the Rust type.
    private static bool RustTypeUsesParam(RustType t, string param)
    {
        return t switch
        {
            NamedType n => n.Name == param || n.TypeArgs.Any(a => RustTypeUsesParam(a, param)),
            VecType v => RustTypeUsesParam(v.Elem, param),
            SliceType s => RustTypeUsesParam(s.Elem, param),
            ArrayType ar => RustTypeUsesParam(ar.Elem, param),
            OptionType o => RustTypeUsesParam(o.Inner, param),
            BoxType b => RustTypeUsesParam(b.Inner, param),
            RefType r => RustTypeUsesParam(r.Inner, param),
            ResultType rs => RustTypeUsesParam(rs.Ok, param),
            DynTraitType d => d.TypeArgs.Any(a => RustTypeUsesParam(a, param)),
            DynFnType f => f.Params.Any(a => RustTypeUsesParam(a, param)) || RustTypeUsesParam(f.Ret, param),
            TupleType tup => tup.Elems.Any(a => RustTypeUsesParam(a, param)),
            _ => false
        };
    }

    // Maps C# `where` constraints to Rust trait bounds (the subset the corpus needs). `IComparable`
    // -> `Ord` (so the CompareTo -> `.cmp()` mapping resolves); `IEquatable` -> `PartialEq`.
    private static Dictionary<string, string> ExtractConstraints(
        SyntaxList<TypeParameterConstraintClauseSyntax> clauses)
    {
        var map = new Dictionary<string, string>();
        foreach (var clause in clauses)
        {
            var bounds = new List<string>();
            foreach (var c in clause.Constraints)
            {
                if (c is not TypeConstraintSyntax tc) continue;

                var name = tc.Type is GenericNameSyntax g ? g.Identifier.Text : tc.Type.ToString();
                var rust = name switch
                {
                    "IComparable" => "Ord",
                    "IEquatable" => "PartialEq",
                    _ => null
                };
                if (rust is not null && !bounds.Contains(rust)) bounds.Add(rust);
            }

            if (bounds.Count > 0) map[clause.Name.Identifier.Text] = string.Join(" + ", bounds);
        }

        return map;
    }

    private static IReadOnlyDictionary<string, string> MergeConstraints(IReadOnlyDictionary<string, string> a,
        IReadOnlyDictionary<string, string> b)
    {
        if (b.Count == 0) return a;

        var merged = new Dictionary<string, string>(a);
        foreach (var kv in b) merged[kv.Key] = kv.Value;

        return merged;
    }

    // Renders a generic param with its bound if any (`T` -> `T: Ord`).
    private static string WithBound(string param, IReadOnlyDictionary<string, string> constraints)
    {
        return constraints.TryGetValue(param, out var bound) ? $"{param}: {bound}" : param;
    }

    private string LowerLiteral(LiteralExpressionSyntax lit)
    {
        if (lit.IsKind(SyntaxKind.TrueLiteralExpression)) return "true";

        if (lit.IsKind(SyntaxKind.FalseLiteralExpression)) return "false";

        if (lit.IsKind(SyntaxKind.StringLiteralExpression))
        {
            if (HasUnpairedSurrogate(lit.Token.ValueText))
            {
                Notes.Add("literal: unpaired UTF-16 surrogate");
                return "todo!(\"unpaired UTF-16 surrogate literal\")";
            }

            return EscapeRustString(lit.Token.ValueText) + ".to_string()";
        }

        if (lit.IsKind(SyntaxKind.CharacterLiteralExpression) && lit.Token.Value is char ch)
        {
            if (char.IsSurrogate(ch))
            {
                Notes.Add("literal: UTF-16 surrogate is not a Rust char");
                return "todo!(\"UTF-16 surrogate char literal\")";
            }

            return EscapeRustChar(ch);
        }

        if (lit.IsKind(SyntaxKind.NullLiteralExpression)) return "None";

        if (lit.IsKind(SyntaxKind.NumericLiteralExpression)) return MapNumericLiteral(lit.Token.Text);

        return lit.Token.Text;
    }

    private static bool HasUnpairedSurrogate(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1])) return true;
                i++;
            }
            else if (char.IsLowSurrogate(value[i]))
            {
                return true;
            }
        }

        return false;
    }

    // Renders a Rust double-quoted string literal from a DECODED C# string value. We must not pass the
    // raw C# token text through (it may carry a verbatim `@` prefix, doubled `""` quotes, or C# escapes
    // like `\s` that Rust rejects). Re-escaping from the decoded value is the only faithful path.
    private static string EscapeRustString(string value)
    {
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        foreach (var c in value) AppendRustEscaped(sb, c, '"');
        sb.Append('"');
        return sb.ToString();
    }

    // Renders a Rust char literal from a decoded C# char (handles `\n`, `\\`, `\'`, and non-printables).
    private static string EscapeRustChar(char c)
    {
        var sb = new StringBuilder(4);
        sb.Append('\'');
        AppendRustEscaped(sb, c, '\'');
        sb.Append('\'');
        return sb.ToString();
    }

    private static void AppendRustEscaped(StringBuilder sb, char c, char quote)
    {
        switch (c)
        {
            case '\\': sb.Append("\\\\"); break;
            case '\n': sb.Append("\\n"); break;
            case '\r': sb.Append("\\r"); break;
            case '\t': sb.Append("\\t"); break;
            case '\0': sb.Append("\\0"); break;
            default:
                if (c == quote) sb.Append('\\').Append(c);
                else if (c < 0x20) sb.Append("\\u{").Append(((int)c).ToString("x")).Append('}');
                else sb.Append(c);
                break;
        }
    }

    // C# numeric type suffixes (`0.0d`, `1.5f`, `5m`, `100L`, `7u`) are not valid Rust; map them to the
    // Rust suffix (`f64`/`i64`/`u64`) or strip. Hex/binary literals are passed through (Rust accepts those;
    // a `u`/`l` suffix on them is rare and would tangle with hex digits a-f).
    private static string MapNumericLiteral(string text)
    {
        // Hex/binary literals: the ONLY valid C# suffixes are `u`/`U`/`l`/`L` (and combos) — `d`/`f` are
        // HEX DIGITS, never float suffixes here — so strip only those, keeping all digits intact. Rust
        // infers the integer type from context; only `long`/`ulong` get a suffix (avoids default-i32).
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("0b", StringComparison.OrdinalIgnoreCase))
        {
            var j = text.Length;
            while (j > 0 && "uUlL".IndexOf(text[j - 1]) >= 0) j--;
            var hexNum = text[..j];
            return text[j..].ToLowerInvariant() switch
            {
                "l" => hexNum + "i64",
                "ul" or "lu" => hexNum + "u64",
                _ => hexNum
            };
        }

        // Decimal/float: strip a trailing C# type suffix (`d/f/m/l/u` and combos). Rust infers the type
        // from context (or a later PrimType pass re-suffixes a wide literal); only long/ulong get a suffix.
        var i = text.Length;
        while (i > 0 && "dDfFmMlLuU".IndexOf(text[i - 1]) >= 0) i--;
        var num = text[..i];
        var suffix = text[i..].ToLowerInvariant();

        if (num.StartsWith(".",
                StringComparison.Ordinal)) num = "0" + num; // `.5` -> `0.5` (Rust floats need an integer part)

        if (suffix.Length == 0) return num;

        return suffix switch
        {
            "d" or "m" => num + "f64",
            "f" => num + "f32",
            "l" => num + "i64",
            "ul" or "lu" => num + "u64",
            _ => num
        };
    }

    private bool IsFloating(ITypeSymbol? t)
    {
        return t?.SpecialType is SpecialType.System_Double or SpecialType.System_Single;
    }

    private static bool IsArithmeticOrComparison(string op)
    {
        return op is "+" or "-" or "*" or "/" or "%" or "<" or ">" or "<=" or ">=" or "==" or "!=";
    }

    // C# binary numeric promotion: these narrow types become `int` in any binary operation.
    // Uses the UNCONVERTED expression type (TypeInfo.Type), since C# reports the promoted `int`
    // as the ConvertedType that the IR otherwise carries.
    private bool IsSmallIntOrCharOperand(ExpressionSyntax e)
    {
        return _model.GetTypeInfo(e).Type?.SpecialType is SpecialType.System_Byte or SpecialType.System_SByte
            or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Char;
    }

    private static string Trunc(string s)
    {
        return s.Length <= 50 ? s : s[..47] + "...";
    }

    // ---- Local-function hoisting ------------------------------------------
}