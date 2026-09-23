using System.Text;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace cs2r.Pipeline;

internal sealed partial class Translate
{
    // `$"a {x} b"` -> `format!("a {} b", x)`. Format/alignment clauses are dropped (Display).
    private IrExpr LowerInterpolatedString(InterpolatedStringExpressionSyntax interp, RustType t)
    {
        var fmt = new StringBuilder("\"");
        var args = new List<IrExpr>();
        foreach (var content in interp.Contents)
            switch (content)
            {
                case InterpolatedStringTextSyntax text:
                    fmt.Append(EscapeForRustFormat(text.TextToken.ValueText));
                    break;
                case InterpolationSyntax ip:
                    fmt.Append("{}");
                    var value = LowerExpr(ip.Expression);
                    if (value.Type is OptionType { Inner: StringType })
                    {
                        var borrowed = new MethodCallExpr(value, "as_deref", Array.Empty<IrExpr>(), null)
                            { Type = value.Type };
                        value = new MethodCallExpr(borrowed, "unwrap_or",
                            new List<IrExpr> { new RawExpr("\"\"") { Type = new StringType() } }, null)
                            { Type = new StringType() };
                    }
                    args.Add(value);
                    break;
            }

        fmt.Append('"');
        var all = new List<IrExpr> { new RawExpr(fmt.ToString()) };
        all.AddRange(args);
        return new CallExpr("format!", all) { Type = t };
    }

    // Translates a C# composite format string (`string.Format` / `{0:X16}`) into Rust's `format!`
    // mini-language. Returns false (caller emits a gap note) if any placeholder uses a specifier we
    // can't faithfully translate, so we never emit a verbatim spec rustc would reject.
    private static bool TryTranslateCompositeFormat(string s, out string rust)
    {
        var sb = new StringBuilder();
        rust = "";
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '{')
            {
                if (i + 1 < s.Length && s[i + 1] == '{')
                {
                    sb.Append("{{");
                    i++;
                    continue;
                }

                var end = s.IndexOf('}', i + 1);
                if (end < 0) return false;

                if (!TryTranslatePlaceholder(s.Substring(i + 1, end - i - 1), out var rp)) return false;

                sb.Append(rp);
                i = end;
                continue;
            }

            if (c == '}')
            {
                if (i + 1 < s.Length && s[i + 1] == '}')
                {
                    sb.Append("}}");
                    i++;
                    continue;
                }

                return false; // unmatched `}`
            }

            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append(c); break;
            }
        }

        rust = sb.ToString();
        return true;
    }

    // Translates one C# placeholder body `index[,alignment][:spec]` into a Rust `{index[:spec]}`.
    private static bool TryTranslatePlaceholder(string inner, out string rust)
    {
        rust = "";
        var idxAlign = inner;
        string? spec = null;
        var colon = inner.IndexOf(':');
        if (colon >= 0)
        {
            idxAlign = inner.Substring(0, colon);
            spec = inner.Substring(colon + 1);
        }

        var idx = idxAlign;
        string? align = null;
        var comma = idxAlign.IndexOf(',');
        if (comma >= 0)
        {
            idx = idxAlign.Substring(0, comma);
            align = idxAlign.Substring(comma + 1);
        }

        idx = idx.Trim();
        if (idx.Length == 0 || !idx.All(char.IsDigit)) return false; // positional numeric indices only

        var rustSpec = "";
        if (!string.IsNullOrEmpty(spec) && !TryTranslateNumericSpec(spec!, out rustSpec)) return false;

        if (align is not null)
        {
            if (rustSpec.Length > 0) return false; // combining alignment + a numeric spec is rare → bail

            align = align.Trim();
            var leftAlign = align.StartsWith("-");
            if (leftAlign) align = align.Substring(1);
            if (!int.TryParse(align, out var width)) return false;

            rust = $"{{{idx}:{(leftAlign ? "<" : ">")}{width}}}";
            return true;
        }

        rust = rustSpec.Length > 0 ? $"{{{idx}:{rustSpec}}}" : $"{{{idx}}}";
        return true;
    }

    // Translates a C# standard numeric format specifier (the part after `:`) to a Rust one. Handles
    // the common, faithful cases: hex `X`/`x[n]`, decimal pad `D[n]`, fixed-point `F[n]`, and an
    // all-zeros custom width (`0000`). Anything else returns false (the caller gap-notes it).
    private static bool TryTranslateNumericSpec(string spec, out string rust)
    {
        rust = "";
        if (spec.Length == 0) return true;

        var first = spec[0];
        var rest = spec.Substring(1);
        switch (first)
        {
            case 'X' or 'x':
                if (rest.Length == 0)
                {
                    rust = first.ToString();
                    return true;
                }

                if (rest.All(char.IsDigit))
                {
                    rust = "0" + rest + first;
                    return true;
                }

                return false;
            case 'D' or 'd':
                if (rest.Length == 0) return true; // plain decimal → no spec
                if (rest.All(char.IsDigit))
                {
                    rust = "0" + rest;
                    return true;
                }

                return false;
            case 'F' or 'f':
                if (rest.Length > 0 && rest.All(char.IsDigit))
                {
                    rust = "." + rest;
                    return true;
                }

                return false;
        }

        if (spec.All(c => c == '0')) // custom all-zeros pad, e.g. `0000` → width 4 zero-pad
        {
            rust = "0" + spec.Length;
            return true;
        }

        return false;
    }


    private static string EscapeForRustFormat(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in s)
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '{': sb.Append("{{"); break;
                case '}': sb.Append("}}"); break;
                default: sb.Append(c); break;
            }

        return sb.ToString();
    }
}