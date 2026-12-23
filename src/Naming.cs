using System.Text;

namespace cs2r.Pipeline;

/// <summary>Identifier-casing helpers for C# -> Rust naming conventions.</summary>
internal static class Naming
{
    // Rust reserved words that a C# identifier may snake to (`Where`->`where`, `Match`->`match`, `Type`->
    // `type`). They are escaped so the generated Rust parses: most via a raw identifier (`r#where`),
    // and the few that cannot be raw (`self`/`crate`/`super`) via a trailing underscore.
    private static readonly HashSet<string> RustKeywords = new(StringComparer.Ordinal)
    {
        "as", "break", "const", "continue", "crate", "dyn", "else", "enum", "extern", "false", "fn", "for",
        "if", "impl", "in", "let", "loop", "match", "mod", "move", "mut", "pub", "ref", "return", "self",
        "static", "struct", "super", "trait", "true", "type", "unsafe", "use", "where", "while", "async",
        "await", "abstract", "become", "box", "do", "final", "macro", "override", "priv", "typeof", "unsized",
        "virtual", "yield", "try"
    };

    /// <summary>PascalCase / camelCase -> snake_case (methods, locals, parameters, fields).</summary>
    public static string ToSnake(string name)
    {
        if (string.IsNullOrEmpty(name)) return name;

        // C# verbatim identifiers (`@class`, `@byte`) escape keywords; drop the `@` for Rust.
        if (name[0] == '@') name = name[1..];

        var sb = new StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            // Nothing may reach the output that isn't a legal Rust identifier character. An explicit
            // interface implementation arrives here as `IFace.Member`, and a leaked `.` does not parse.
            if (!char.IsLetterOrDigit(c) && c != '_')
            {
                sb.Append('_');
                continue;
            }

            if (char.IsUpper(c))
            {
                if (i > 0 && (char.IsLower(name[i - 1]) || char.IsDigit(name[i - 1]))) sb.Append('_');

                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(c);
            }
        }

        return EscapeKeyword(sb.ToString());
    }

    private static string EscapeKeyword(string name)
    {
        return !RustKeywords.Contains(name) ? name
            : name is "self" or "crate" or "super" ? name + "_"
            : "r#" + name;
    }

    /// <summary>
    ///     Prefixes an already-snaked name. A raw-identifier escape (<c>r#type</c>) is only valid at the
    ///     START of an identifier, so <c>"__" + "r#type"</c> produced the unparseable <c>__r#type</c>.
    ///     The escape is dropped: the prefix already makes the result a non-keyword.
    /// </summary>
    public static string WithPrefix(string prefix, string snake) =>
        prefix + (snake.StartsWith("r#", StringComparison.Ordinal) ? snake[2..] : snake);

    /// <summary>
    ///     The member's own name, without an explicit-interface-implementation qualifier. Roslyn reports
    ///     <c>void IGeoJsonWriter.AddValue()</c> as <c>"IGeoJsonWriter.AddValue"</c>; snaking that whole
    ///     string yields <c>igeo_json_writer.add_value</c>, which is not a legal Rust identifier — and the
    ///     method belongs in <c>impl IGeoJsonWriter for T</c> under its plain trait-method name anyway.
    /// </summary>
    public static string UnqualifiedMemberName(string name)
    {
        var dot = name.LastIndexOf('.');
        return dot < 0 ? name : name[(dot + 1)..];
    }

    /// <summary>
    ///     A single flat Rust module identifier built by joining already-snaked parts (namespace
    ///     segments + file stem) with <c>_</c>. A raw-identifier escape (<c>r#in</c>) is only valid as a
    ///     STANDALONE keyword; once joined into a larger name (<c>humanizer_r#in</c>) the <c>r#</c> lands
    ///     mid-identifier and won't parse, and a C# file whose name has inner dots (<c>In.Months.cs</c>)
    ///     leaves a <c>.</c> that is illegal in an identifier. This drops interior raw escapes, maps every
    ///     non-identifier character to <c>_</c>, and re-escapes the FINAL name (a trailing <c>_</c>, never
    ///     <c>r#</c>) only if the whole thing is itself a keyword — so the written <c>&lt;name&gt;.rs</c>
    ///     file always matches its <c>mod &lt;name&gt;;</c> declaration.
    /// </summary>
    public static string ToFlatModule(string joined)
    {
        // `#` only ever originates from a raw-identifier escape, so dropping `r#` is safe.
        var bare = joined.Replace("r#", string.Empty);

        var sb = new StringBuilder(bare.Length);
        foreach (var ch in bare)
            sb.Append(char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_');

        var name = sb.ToString();
        if (name.Length == 0) return "_";
        if (char.IsDigit(name[0])) name = "_" + name;

        return RustKeywords.Contains(name) ? name + "_" : name;
    }

    /// <summary>Enum member -> SCREAMING_SNAKE_CASE (Rust associated-const convention).</summary>
    public static string ToScreaming(string name)
    {
        // A raw-identifier escape is pointless here (Rust keywords are all lowercase, so the
        // upper-cased name is never one) and upper-casing it produced the unparseable `R#FALSE`.
        return WithPrefix(string.Empty, ToSnake(name)).ToUpperInvariant();
    }
}