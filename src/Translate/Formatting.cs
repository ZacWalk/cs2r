using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace cs2r.Pipeline;

internal sealed partial class Translate
{
    // `$"a {x:F2} b"` -> `format!("a {:.2} b", x)`.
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
                    var value = LowerExpr(ip.Expression);
                    var specialType = _model.GetTypeInfo(ip.Expression).Type?.SpecialType;
                    var formatSpec = ip.FormatClause?.FormatStringToken.ValueText ?? string.Empty;
                    var rustSpec = string.Empty;

                    if (specialType is SpecialType.System_Single or SpecialType.System_Double)
                    {
                        Notes.Add($"floating interpolation depends on C# culture: `{Trunc(ip.ToString())}`");
                        return new RawExpr("todo!(\"floating interpolation culture\")") { Type = t };
                    }

                    if (formatSpec.Length > 0)
                    {
                        var numeric = specialType is SpecialType.System_SByte or SpecialType.System_Byte
                            or SpecialType.System_Int16 or SpecialType.System_UInt16
                            or SpecialType.System_Int32 or SpecialType.System_UInt32
                            or SpecialType.System_Int64 or SpecialType.System_UInt64
                            or SpecialType.System_Single or SpecialType.System_Double
                            or SpecialType.System_Decimal;
                        if (!numeric
                            || (specialType is not SpecialType.System_Single
                                and not SpecialType.System_Double
                                and not SpecialType.System_Decimal
                                && char.ToUpperInvariant(formatSpec[0]) == 'F')
                            || !TryTranslateNumericSpec(formatSpec, out rustSpec))
                        {
                            Notes.Add($"interpolation format: `{Trunc(ip.ToString())}`");
                            return new RawExpr("todo!(\"interpolation format\")") { Type = t };
                        }
                    }

                    if (ip.AlignmentClause is { } alignment)
                    {
                        var widthValue = _model.GetConstantValue(alignment.Value);
                        if (!widthValue.HasValue || widthValue.Value is not int width
                            || (rustSpec.Length > 0 && rustSpec[0] == '0'))
                        {
                            Notes.Add($"interpolation alignment: `{Trunc(ip.ToString())}`");
                            return new RawExpr("todo!(\"interpolation alignment\")") { Type = t };
                        }

                        rustSpec = (width < 0 ? "<" : ">") + Math.Abs(width) + rustSpec;
                    }

                    fmt.Append(rustSpec.Length > 0 ? $"{{:{rustSpec}}}" : "{}");
                    if (value.Type is OptionType { Inner: PrimType { Name: "bool" } })
                        value = new IntrinsicExpr("nullable_bool_string", [value]) { Type = new StringType() };
                    else if (value.Type is OptionType)
                        value = new IntrinsicExpr("nullable_to_string", [value]) { Type = new StringType() };
                    else if (specialType == SpecialType.System_Boolean)
                        value = new IntrinsicExpr("bool_string", [value]) { Type = new StringType() };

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
    // the common, faithful cases: hex `X`/`x[n]` and fixed-point `F[n]`. Decimal/all-zero padding is
    // refused because Rust counts a leading sign inside the width, while C# pads only the digits.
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
                // Rust's zero padding counts the sign in the width, while C# D/n pads digits after it.
                // Without a signedness check here, negative values would silently become `-05` vs `-005`.
                return false;
            case 'F' or 'f':
                if (rest.Length == 0)
                {
                    rust = ".2";
                    return true;
                }

                if (rest.Length > 0 && rest.All(char.IsDigit))
                {
                    rust = "." + rest;
                    return true;
                }

                return false;
        }

        if (spec.All(c => c == '0'))
            return false; // same sign/width mismatch as D/n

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