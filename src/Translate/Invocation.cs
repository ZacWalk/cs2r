using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace cs2r.Pipeline;

internal sealed partial class Translate
{
    /// <summary>
    /// Types the generated <c>prelude</c> module defines (see <see cref="StructuredCrate"/>). A static
    /// call on one of these resolves; a static call on any other external type does not, so it must be
    /// gap-noted rather than emitted as a plausible-looking name rustc will reject.
    /// </summary>
    private static readonly HashSet<string> PreludeShimTypes = new(StringComparer.Ordinal)
    {
        "ArgumentValidator", "ArraySegment", "BigInteger", "BinaryReader", "BinaryWriter", "DateTime",
        "DefaultComparer", "Exception", "Guid", "IComparer", "IEqualityComparer", "IntoF64",
        "MemoryStream", "Object", "ObjectMap", "Random", "ReadOnlySpan", "Regex", "SKBitmap", "SKCanvas",
        "SKColor", "SKColors", "SKPaint", "SKPoint", "SKRect", "Span", "StringListMap", "TimeSpan"
    };

    /// <summary>
    /// External type names reached in type position that the output crate does not declare. Verified
    /// against the rendered Rust before being reported (see <see cref="Converter"/>).
    /// </summary>
    public HashSet<string> UnmappedTypeCandidates { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// True when <paramref name="type"/> is declared outside the converted sources and has no prelude
    /// shim — so nothing in the output crate declares it.
    /// </summary>
    private static bool IsUnmappedExternalType(INamedTypeSymbol? type) =>
        type is { DeclaringSyntaxReferences.Length: 0 } && !PreludeShimTypes.Contains(type.Name);

    /// <summary>
    /// Records an unmapped BCL/third-party static call as a gap and emits a <c>todo!()</c> marker.
    /// Previously these snake-cased into a call to a function that was never generated, which is exactly
    /// the "plausible but wrong Rust" this transpiler exists to avoid — and it made a file report zero
    /// gaps while producing E0425/E0433 at build time.
    /// </summary>
    private IrExpr UnmappedStaticCall(string typeName, string memberName, RustType t)
    {
        Notes.Add($"unmapped static: `{typeName}.{memberName}`");
        return new RawExpr($"todo!(\"unmapped: {typeName}.{memberName}\")") { Type = t };
    }

    /// <summary>True for a C# discard argument: bare <c>_</c> or <c>out _</c>.</summary>
    private static bool IsDiscard(ExpressionSyntax e) =>
        e is DeclarationExpressionSyntax { Designation: DiscardDesignationSyntax }
            or IdentifierNameSyntax { Identifier.Text: "_" };

    // Async is lowered to blocking/sync code, so the awaiting/scheduling calls are stripped to their
    // underlying value: `x.ConfigureAwait(false)` -> x; `x.GetAwaiter().GetResult()` -> x;
    // `Task.FromResult(x)`/`ValueTask.FromResult(x)` -> x; `Task.Yield()`/`Task.Delay(..)` -> ().
    private bool TryMapAsync(InvocationExpressionSyntax inv, out IrExpr? result)
    {
        result = null;
        if (inv.Expression is not MemberAccessExpressionSyntax ma) return false;

        switch (ma.Name.Identifier.Text)
        {
            // `expr.ConfigureAwait(false)` -> `expr` (drop the scheduling hint).
            case "ConfigureAwait":
                result = LowerExpr(ma.Expression);
                return true;

            // `x.GetAwaiter().GetResult()` -> `x` (a blocking wait is a no-op in sync code).
            case "GetResult"
                when ma.Expression is InvocationExpressionSyntax
                    { Expression: MemberAccessExpressionSyntax { Name.Identifier.Text: "GetAwaiter" } gaMa }:
                result = LowerExpr(gaMa.Expression);
                return true;

            // `Task.FromResult(x)` / `ValueTask.FromResult(x)` -> `x` (the awaited value).
            case "FromResult"
                when ma.Expression is IdentifierNameSyntax { Identifier.Text: "Task" or "ValueTask" }:
                result = inv.ArgumentList.Arguments.Count == 1
                    ? LowerExpr(inv.ArgumentList.Arguments[0].Expression)
                    : new RawExpr("()") { Type = UnitType.Instance };
                return true;

            // `Task.Yield()` / `Task.Delay(..)` / `Task.CompletedTask` (invoked) -> `()` (no scheduling).
            case "Yield" or "Delay"
                when ma.Expression is IdentifierNameSyntax { Identifier.Text: "Task" }:
                result = new RawExpr("()") { Type = UnitType.Instance };
                return true;

            default:
                return false;
        }
    }

    // Static `string.X(...)` / `String.X(...)` calls -> Rust equivalents. Rust `String` is never
    // null, so the C# null-checks collapse to emptiness checks.
    private bool TryMapStringStatic(InvocationExpressionSyntax inv, out IrExpr? result)
    {
        result = null;
        if (inv.Expression is not MemberAccessExpressionSyntax ma
            || (ma.Expression is not PredefinedTypeSyntax { Keyword.Text: "string" }
                && ma.Expression is not IdentifierNameSyntax { Identifier.Text: "String" }))
            return false;

        var args = inv.ArgumentList.Arguments;
        switch (ma.Name.Identifier.Text)
        {
            case "IsNullOrEmpty" when args.Count == 1:
                result = new MethodCallExpr(LowerExpr(args[0].Expression), "is_empty", Array.Empty<IrExpr>(), null)
                    { Type = PrimType.Bool };
                return true;
            case "IsNullOrWhiteSpace" when args.Count == 1:
                var trimmed = new MethodCallExpr(LowerExpr(args[0].Expression), "trim", Array.Empty<IrExpr>(), null)
                    { Type = new StringType() };
                result = new MethodCallExpr(trimmed, "is_empty", Array.Empty<IrExpr>(), null) { Type = PrimType.Bool };
                return true;
            case "Concat" when args.Count >= 2:
                var concatArgs = new List<IrExpr>
                {
                    new RawExpr("\"" + string.Concat(Enumerable.Repeat("{}", args.Count)) + "\"")
                        { Type = new StringType() }
                };
                concatArgs.AddRange(args.Select(a => LowerExpr(a.Expression)));
                result = new CallExpr("format!", concatArgs) { Type = new StringType() };
                return true;
            // `string.Join(sep, items)` -> `items.iter().map(|e| e.to_string()).collect::<Vec<String>>()
            // .join(sep.as_str())`. The `map(to_string)` renders each element via its `Display` impl (so a
            // collection of ints/strings/etc. all work), then Rust's slice `join` interleaves the separator.
            case "Join" when args.Count == 2:
            {
                var sep = LowerExpr(args[0].Expression);
                var items = LowerExpr(args[1].Expression);
                var iter = new MethodCallExpr(items, "iter", Array.Empty<IrExpr>(), null);
                var mapped = new MethodCallExpr(iter, "map",
                    new List<IrExpr>
                    {
                        new ClosureExpr(new List<string> { "__e" },
                            new MethodCallExpr(new LocalRef("__e"), "to_string", Array.Empty<IrExpr>(), null)
                                { Type = new StringType() })
                    }, null);
                var collected = new MethodCallExpr(mapped, "collect::<Vec<String>>", Array.Empty<IrExpr>(), null);
                var sepStr = new MethodCallExpr(sep, "as_str", Array.Empty<IrExpr>(), null) { Type = new StringType() };
                result = new MethodCallExpr(collected, "join", new List<IrExpr> { sepStr }, null)
                    { Type = new StringType() };
                return true;
            }
            // `string.Equals(a, b)` (static 2-arg) -> `a == b` (Rust structural `PartialEq` for `String`).
            case "Equals" when args.Count == 2:
                result = new BinaryExpr("==", LowerExpr(args[0].Expression), LowerExpr(args[1].Expression))
                    { Type = PrimType.Bool };
                return true;
            // `string.Equals(a, b, StringComparison.Ordinal|OrdinalIgnoreCase)` (static 3-arg). Ordinal
            // is Rust's structural `String` equality; OrdinalIgnoreCase compares the `.to_lowercase()` of
            // both sides (a culture-independent case fold). Culture-aware modes fall through to a gap.
            case "Equals" when args.Count == 3
                && _model.GetTypeInfo(args[2].Expression).Type?.Name == "StringComparison"
                && args[2].Expression is MemberAccessExpressionSyntax
                    { Name.Identifier.Text: "Ordinal" or "OrdinalIgnoreCase" } cmpArg:
            {
                var sa = LowerExpr(args[0].Expression);
                var sb = LowerExpr(args[1].Expression);
                if (cmpArg.Name.Identifier.Text == "OrdinalIgnoreCase")
                {
                    sa = new MethodCallExpr(sa, "to_lowercase", Array.Empty<IrExpr>(), null) { Type = new StringType() };
                    sb = new MethodCallExpr(sb, "to_lowercase", Array.Empty<IrExpr>(), null) { Type = new StringType() };
                }
                result = new BinaryExpr("==", sa, sb) { Type = PrimType.Bool };
                return true;
            }
            case "Equals" when args.Count == 3
                && args[0].Expression is IdentifierNameSyntax
                && args[1].Expression is IdentifierNameSyntax
                && _model.GetTypeInfo(args[2].Expression).Type?.Name == "StringComparison"
                && args[2].Expression is ConditionalExpressionSyntax
                {
                    WhenTrue: MemberAccessExpressionSyntax { Name.Identifier.Text: "OrdinalIgnoreCase" },
                    WhenFalse: MemberAccessExpressionSyntax { Name.Identifier.Text: "Ordinal" }
                } comparison:
            {
                var exactLeft = LowerExpr(args[0].Expression);
                var exactRight = LowerExpr(args[1].Expression);
                var foldedLeft = new MethodCallExpr(LowerExpr(args[0].Expression), "to_lowercase",
                    Array.Empty<IrExpr>(), null) { Type = new StringType() };
                var foldedRight = new MethodCallExpr(LowerExpr(args[1].Expression), "to_lowercase",
                    Array.Empty<IrExpr>(), null) { Type = new StringType() };
                result = new CondExpr(LowerExpr(comparison.Condition),
                    new BinaryExpr("==", foldedLeft, foldedRight) { Type = PrimType.Bool },
                    new BinaryExpr("==", exactLeft, exactRight) { Type = PrimType.Bool }) { Type = PrimType.Bool };
                return true;
            }
            // `string.Compare(a, b, StringComparison.Ordinal|OrdinalIgnoreCase)` (static 3-arg) -> a
            // lexicographic byte comparison, `a.as_str().cmp(b.as_str()) as i32` (-1 / 0 / 1). IgnoreCase
            // folds both to `.to_lowercase()` first. Culture-aware modes fall through to a gap.
            case "Compare" when args.Count == 3
                && _model.GetTypeInfo(args[2].Expression).Type?.Name == "StringComparison"
                && args[2].Expression is MemberAccessExpressionSyntax
                    { Name.Identifier.Text: "Ordinal" or "OrdinalIgnoreCase" } cmpCompare:
            {
                var ca = LowerExpr(args[0].Expression);
                var cb = LowerExpr(args[1].Expression);
                if (cmpCompare.Name.Identifier.Text == "OrdinalIgnoreCase")
                {
                    ca = new MethodCallExpr(ca, "to_lowercase", Array.Empty<IrExpr>(), null) { Type = new StringType() };
                    cb = new MethodCallExpr(cb, "to_lowercase", Array.Empty<IrExpr>(), null) { Type = new StringType() };
                }

                result = new IntrinsicExpr("string_compare_utf16", [ca, cb]) { Type = PrimType.I32 };
                return true;
            }
            default:
                return false;
        }
    }

    // `BitConverter.GetBytes(x)` -> `x.to_le_bytes().to_vec()` (a little-endian `Vec<u8>`, matching the
    // .NET default endianness on the little-endian targets the corpus runs on).
    private bool TryMapBitConverter(InvocationExpressionSyntax inv, out IrExpr? result)
    {
        result = null;
        if (inv.Expression is not MemberAccessExpressionSyntax
            {
                Name.Identifier.Text: var method,
                Expression: IdentifierNameSyntax { Identifier.Text: "BitConverter" }
            })
            return false;

        var args = inv.ArgumentList.Arguments;
        switch (method)
        {
            case "GetBytes" when args.Count == 1:
            {
                var value = LowerExpr(args[0].Expression);
                var leBytes = new MethodCallExpr(value, "to_le_bytes", Array.Empty<IrExpr>(), null);
                result = new MethodCallExpr(leBytes, "to_vec", Array.Empty<IrExpr>(), null)
                    { Type = new VecType(new PrimType("u8")) };
                return true;
            }
            // `BitConverter.ToInt32(bytes, offset)` -> `i32::from_le_bytes(bytes[off..off+4].try_into().unwrap())`.
            case "ToInt32" when args.Count == 2:
            {
                result = ReadLeInt(args, "i32::from_le_bytes", 4, PrimType.I32);
                return true;
            }
            case "ToInt16" when args.Count == 2:
            {
                result = ReadLeInt(args, "i16::from_le_bytes", 2, new PrimType("i16"));
                return true;
            }
            case "ToInt64" when args.Count == 2:
            {
                result = ReadLeInt(args, "i64::from_le_bytes", 8, PrimType.I64);
                return true;
            }
            default:
                return false;
        }
    }

    // `<prim>::from_le_bytes(bytes[off..off+width].try_into().unwrap())` for a BitConverter.ToXxx read.
    private IrExpr ReadLeInt(SeparatedSyntaxList<ArgumentSyntax> args, string fromLe, int width, PrimType ty)
    {
        var bytes = LowerExpr(args[0].Expression);
        var offU = new CastExpr(LowerExpr(args[1].Expression), PrimType.USize) { Type = PrimType.USize };
        var end = new BinaryExpr("+", offU, new LiteralExpr(width.ToString()) { Type = PrimType.USize })
            { Type = PrimType.USize };
        var slice = new SliceExpr(bytes, offU, end) { Type = new VecType(new PrimType("u8")) };
        var arr = new MethodCallExpr(new MethodCallExpr(slice, "try_into", Array.Empty<IrExpr>(), null),
            "unwrap", Array.Empty<IrExpr>(), null);
        return new CallExpr(fromLe, new List<IrExpr> { arr }) { Type = ty };
    }

    // `Debug.Assert(cond[, msg])` -> `debug_assert!`; `Convert.ToBase64String/FromBase64String` -> the
    // prelude base64 helpers. Bare `Debug`/`Convert` receiver (the corpus never fully-qualifies them).
    private bool TryMapDebugAndConvert(InvocationExpressionSyntax inv, out IrExpr? result)
    {
        result = null;
        if (inv.Expression is not MemberAccessExpressionSyntax { Name.Identifier.Text: var method, Expression: var recvExpr })
            return false;

        var args = inv.ArgumentList.Arguments;
        // The receiver may be a bare `Debug`/`Convert` or a fully-qualified `System.Diagnostics.Debug` —
        // take the rightmost identifier either way.
        var recvName = recvExpr switch
        {
            IdentifierNameSyntax id => id.Identifier.Text,
            MemberAccessExpressionSyntax ma => ma.Name.Identifier.Text,
            _ => null
        };
        if (recvName is null) return false;

        // `Debug.Assert(cond[, msg])` -> `debug_assert!(cond[, msg])` (a macro; the `!` renders through).
        if (recvName == "Debug" && method == "Assert" && args.Count >= 1)
        {
            var callArgs = new List<IrExpr> { LowerExpr(args[0].Expression) };
            if (args.Count >= 2)
            {
                // The macro's message must be a literal FORMAT string, not an owned `String` and not an
                // arbitrary expression (`debug_assert!(c, format!(..))` is "format argument must be a
                // string literal"). A brace-free string literal can be passed bare; anything else is
                // rendered through a `"{}"` placeholder.
                if (args[1].Expression is LiteralExpressionSyntax { Token.Value: string lit }
                    && !HasUnpairedSurrogate(lit)
                    && !lit.Contains('{') && !lit.Contains('}'))
                {
                    callArgs.Add(new RawExpr(EscapeRustString(lit)) { Type = new StringType() });
                }
                else
                {
                    callArgs.Add(new RawExpr("\"{}\"") { Type = new StringType() });
                    callArgs.Add(LowerExpr(args[1].Expression));
                }
            }

            result = new CallExpr("debug_assert!", callArgs) { Type = UnitType.Instance };
            return true;
        }

        // `ArgumentValidator.ThrowIf*(..)` is a defensive no-op guard in the runtime shim; drop the call
        // entirely rather than pass its args by value (which would MOVE a still-needed argument). The
        // arguments are plain field/param reads with no side effects, so eliding them is behaviour-safe.
        if (recvName == "ArgumentValidator" && method.StartsWith("ThrowIf", StringComparison.Ordinal))
        {
            result = new RawExpr("()") { Type = UnitType.Instance };
            return true;
        }

        // `Enum.IsDefined(typeof(E), val)` -> `E::is_defined(val as i32)` (the generated discriminant test).
        if (recvName == "Enum" && method == "IsDefined" && args.Count == 2
            && args[0].Expression is TypeOfExpressionSyntax tof
            && LowerType(TypeOf(tof.Type)) is NamedType enTy)
        {
            var val = new CastExpr(LowerExpr(args[1].Expression), PrimType.I32) { Type = PrimType.I32 };
            result = new CallExpr($"{enTy.Name}::is_defined", new List<IrExpr> { val }) { Type = new PrimType("bool") };
            return true;
        }

        if (recvName == "Convert" && method == "ToBase64String" && args.Count == 1)
        {
            result = new CallExpr("base64_encode", new List<IrExpr> { LowerExpr(args[0].Expression) })
                { Type = new StringType() };
            return true;
        }

        if (recvName == "Convert" && method == "ToBase64String" && args.Count == 3)
        {
            var bytes = LowerExpr(args[0].Expression);
            var offU = new CastExpr(LowerExpr(args[1].Expression), PrimType.USize) { Type = PrimType.USize };
            var cntU = new CastExpr(LowerExpr(args[2].Expression), PrimType.USize) { Type = PrimType.USize };
            var end = new BinaryExpr("+", offU, cntU) { Type = PrimType.USize };
            var slice = new SliceExpr(bytes, offU, end) { Type = new VecType(new PrimType("u8")) };
            result = new CallExpr("base64_encode", new List<IrExpr> { slice }) { Type = new StringType() };
            return true;
        }

        if (recvName == "Convert" && method == "FromBase64String" && args.Count == 1)
        {
            result = new CallExpr("base64_decode", new List<IrExpr> { LowerExpr(args[0].Expression) })
                { Type = new VecType(new PrimType("u8")) };
            return true;
        }

        return false;
    }

    // `Encoding.UTF8.GetBytes(s)` -> `s.as_bytes().to_vec()`; `.GetByteCount(s)` -> `s.len() as i32`
    // (Rust `String` is UTF-8, so its byte length matches); `.GetString(b)` -> `String::from_utf8(b)
    // .unwrap()`; `.GetString(b, offset, count)` -> the same over the `b[offset..offset+count]` slice.
    // Mapped directly (not via a shim type) because `GetString` has 1- and 3-arg overloads that would
    // collide as two same-named Rust methods.
    private bool TryMapEncoding(InvocationExpressionSyntax inv, out IrExpr? result)
    {
        result = null;
        if (inv.Expression is not MemberAccessExpressionSyntax
            {
                Name.Identifier.Text: var method,
                Expression: MemberAccessExpressionSyntax
                {
                    Name.Identifier.Text: "UTF8" or "ASCII" or "Unicode"
                } encRecv
            }
            // The receiver before `.UTF8` must be the `System.Text.Encoding` type (matches both a bare
            // `Encoding.UTF8` and a fully-qualified `System.Text.Encoding.UTF8`).
            || _model.GetSymbolInfo(encRecv.Expression).Symbol is not INamedTypeSymbol { Name: "Encoding" })
            return false;

        var args = inv.ArgumentList.Arguments;
        switch (method)
        {
            case "GetBytes" when args.Count == 1:
            {
                var s = LowerExpr(args[0].Expression);
                var bytes = new MethodCallExpr(s, "as_bytes", Array.Empty<IrExpr>(), null);
                result = new MethodCallExpr(bytes, "to_vec", Array.Empty<IrExpr>(), null)
                    { Type = new VecType(new PrimType("u8")) };
                return true;
            }
            case "GetBytes" when args.Count == 5:
            {
                var s = LowerExpr(args[0].Expression);
                var sourceStart = new CastExpr(LowerExpr(args[1].Expression), PrimType.USize)
                    { Type = PrimType.USize };
                var sourceCount = new CastExpr(LowerExpr(args[2].Expression), PrimType.USize)
                    { Type = PrimType.USize };
                var sourceEnd = new BinaryExpr("+", sourceStart, sourceCount) { Type = PrimType.USize };
                var sourceBytes = new MethodCallExpr(s, "as_bytes", Array.Empty<IrExpr>(), null)
                    { Type = new SliceType(new PrimType("u8"), false) };
                var encoded = new SliceExpr(sourceBytes, sourceStart, sourceEnd)
                    { Type = new VecType(new PrimType("u8")) };

                var destination = LowerExpr(args[3].Expression);
                var destinationStart = LowerExpr(args[4].Expression);
                var encodedRef = new LocalRef("__encoded") { Type = new VecType(new PrimType("u8")) };
                var encodedLength = new CastExpr(
                    new MethodCallExpr(encodedRef, "len", Array.Empty<IrExpr>(), null), PrimType.I32)
                    { Type = PrimType.I32 };
                var destinationEnd = new BinaryExpr("+", destinationStart, encodedLength) { Type = PrimType.I32 };
                var destinationSlice = new SliceFromToExpr(destination, destinationStart, destinationEnd)
                    { Type = new SliceType(new PrimType("u8"), true) };
                var encodedSlice = new UnaryExpr("&", encodedRef)
                    { Type = new RefType(new VecType(new PrimType("u8")), false) };
                var copy = new MethodCallExpr(destinationSlice, "copy_from_slice",
                    new List<IrExpr> { encodedSlice }, null) { Type = UnitType.Instance };

                result = new BlockExpr(
                    new IrStmt[]
                    {
                        new LetStmt("__encoded", new VecType(new PrimType("u8")), encoded, false),
                        new ExprStmt(copy)
                    },
                    encodedLength) { Type = PrimType.I32 };
                return true;
            }
            case "GetByteCount" when args.Count == 1:
            {
                var s = LowerExpr(args[0].Expression);
                result = new CastExpr(new MethodCallExpr(s, "len", Array.Empty<IrExpr>(), null), PrimType.I32)
                    { Type = PrimType.I32 };
                return true;
            }
            case "GetString" when args.Count == 1:
            {
                var b = LowerExpr(args[0].Expression);
                var fromUtf8 = new CallExpr("String::from_utf8", new List<IrExpr> { b });
                result = new MethodCallExpr(fromUtf8, "unwrap", Array.Empty<IrExpr>(), null)
                    { Type = new StringType() };
                return true;
            }
            case "GetString" when args.Count == 3:
            {
                var b = LowerExpr(args[0].Expression);
                var offU = new CastExpr(LowerExpr(args[1].Expression), PrimType.USize) { Type = PrimType.USize };
                var cntU = new CastExpr(LowerExpr(args[2].Expression), PrimType.USize) { Type = PrimType.USize };
                var end = new BinaryExpr("+", offU, cntU) { Type = PrimType.USize };
                var slice = new SliceExpr(b, offU, end) { Type = new VecType(new PrimType("u8")) };
                var fromUtf8 = new CallExpr("String::from_utf8", new List<IrExpr> { slice });
                result = new MethodCallExpr(fromUtf8, "unwrap", Array.Empty<IrExpr>(), null)
                    { Type = new StringType() };
                return true;
            }
            default:
                return false;
        }
    }

    // `BinaryPrimitives.ReadUInt64BigEndian(span)` / `.WriteUInt64BigEndian(span, value)` ->
    // Rust `u64::from_be_bytes` / `to_be_bytes` over an 8-byte slice. A `byteStream.AsSpan(offset)`
    // argument is read as the owned tail slice `byte_stream[(offset as usize)..].to_vec()`; the read
    // copies, so that owning copy is harmless. The write target slice (`span[..8].copy_from_slice(..)`)
    // is recognized by the mutability analysis as mutating its binding, so `span` borrows `&mut`.
    private bool TryMapBinaryPrimitives(InvocationExpressionSyntax inv, RustType t, out IrExpr? result)
    {
        result = null;
        if (inv.Expression is not MemberAccessExpressionSyntax ma
            || ma.Expression is not IdentifierNameSyntax { Identifier.Text: "BinaryPrimitives" })
            return false;

        var args = inv.ArgumentList.Arguments;
        switch (ma.Name.Identifier.Text)
        {
            case "ReadUInt64BigEndian" when args.Count == 1:
            {
                var src = LowerSpanArg(args[0].Expression);
                var first8 = new SliceRangeExpr(src, new LiteralExpr("8") { Type = PrimType.USize });
                var conv = new MethodCallExpr(first8, "try_into", Array.Empty<IrExpr>(), null) { Type = t };
                var unwrapped = new MethodCallExpr(conv, "unwrap", Array.Empty<IrExpr>(), null) { Type = t };
                result = new CallExpr("u64::from_be_bytes", new List<IrExpr> { unwrapped }) { Type = t };
                return true;
            }
            case "WriteUInt64BigEndian" when args.Count == 2:
            {
                var dst = LowerExpr(args[0].Expression);
                var val = LowerExpr(args[1].Expression);
                var dstSlice = new SliceRangeExpr(dst, new LiteralExpr("8") { Type = PrimType.USize });
                var beBytes = new MethodCallExpr(val, "to_be_bytes", Array.Empty<IrExpr>(), null) { Type = t };
                var srcRef = new UnaryExpr("&", beBytes);
                result = new MethodCallExpr(dstSlice, "copy_from_slice", new List<IrExpr> { srcRef }, null)
                    { Type = UnitType.Instance };
                return true;
            }
            default:
                return false;
        }
    }

    // `System.Random` instance calls. Overloads of `Next` collide by arity in Rust, so they map to
    // distinct PRNG methods (`next`/`next_max`/`next_range`); `NextDouble` -> `next_double`.
    private bool TryMapRandom(InvocationExpressionSyntax inv, RustType t, out IrExpr? result)
    {
        result = null;
        if (inv.Expression is not MemberAccessExpressionSyntax ma)
            return false;

        // NUnit `Randomizer.CreateRandomizer()` -> the prelude PRNG ctor. The receiver is a type name
        // (no value type info), so it's matched syntactically.
        if (ma.Name.Identifier.Text == "CreateRandomizer"
            && ma.Expression is IdentifierNameSyntax { Identifier.Text: "Randomizer" })
        {
            result = new CallExpr("Random::new", new List<IrExpr>()) { Type = t };
            return true;
        }

        // `System.Random` and NUnit's `Randomizer` share the prelude `Random` instance API.
        if (_model.GetTypeInfo(ma.Expression).Type?.Name is not ("Random" or "Randomizer"))
            return false;

        var rargs = inv.ArgumentList.Arguments;
        var method = ma.Name.Identifier.Text switch
        {
            "Next" when rargs.Count == 0 => "next",
            "Next" when rargs.Count == 1 => "next_max",
            "Next" when rargs.Count == 2 => "next_range",
            "NextDouble" when rargs.Count == 0 => "next_double",
            _ => null
        };
        if (method is null) return false;

        var recv = LowerExpr(ma.Expression);
        var loweredArgs = rargs.Select(a => LowerExpr(a.Expression)).ToList();
        result = new MethodCallExpr(recv, method, loweredArgs, null) { Type = t };
        return true;
    }

    // True when `arrayArg` has a CONCRETE element type (not a generic type parameter), so a slice
    // op like `copy_from_slice`/`fill`/`copy_within` (which needs `T: Copy`/`Default`) type-checks.
    private bool HasConcreteElement(ExpressionSyntax arrayArg)
    {
        return _model.GetTypeInfo(arrayArg).Type is IArrayTypeSymbol { ElementType: { } el }
               && el is not ITypeParameterSymbol;
    }

    // When `arrayArg` is a `T[]` whose element is a struct type PARAMETER, records `bound` as required
    // on that param (so the enclosing generic struct gets e.g. `T: Copy`). Concrete-element arrays
    // (where the bound is already satisfied) record nothing.
    // True if `arg`'s static type is (or implements) `IComparer<T>` -- distinguishing the
    // `Array.Sort(arr, comparer)` overload from the parallel `Array.Sort(keys, items)` overload.
    private bool IsComparerArg(ExpressionSyntax arg)
    {
        var ty = _model.GetTypeInfo(arg).Type;
        if (ty is null) return false;
        return ty.Name == "IComparer" || ty.AllInterfaces.Any(i => i.Name == "IComparer");
    }

    // True for a call to `IComparer<T>.Compare(x, y)` (directly on the interface or any implementing
    // type). The Rust trait takes `&T`, so such call sites borrow their arguments rather than moving
    // the compared elements (which would be E0507 when they live in a `Vec`).
    private static bool IsComparerCompareCall(IMethodSymbol? sym)
    {
        if (sym is not { Name: "Compare", Parameters.Length: 2 }) return false;
        var ct = sym.ContainingType;
        return ct is not null && (ct.Name == "IComparer" || ct.AllInterfaces.Any(i => i.Name == "IComparer"));
    }

    private void RecordArrayBound(ExpressionSyntax arrayArg, params string[] bounds)
    {
        if (_model.GetTypeInfo(arrayArg).Type is IArrayTypeSymbol { ElementType: ITypeParameterSymbol tp })
        {
            if (!_pendingStructBounds.TryGetValue(tp.Name, out var set))
                _pendingStructBounds[tp.Name] = set = new HashSet<string>(StringComparer.Ordinal);

            foreach (var b in bounds) set.Add(b);
        }
    }

    // Merges the accumulated `_pendingStructBounds` for a struct type param into its declaration string,
    // e.g. `"T"` + {Copy} -> `"T: Copy"`, or `"T: Ord"` + {PartialEq} -> `"T: Ord + PartialEq"`.
    private string ApplyPendingBound(string typeParam)
    {
        var colon = typeParam.IndexOf(':');
        var name = colon < 0 ? typeParam : typeParam[..colon].TrimEnd();
        if (!_pendingStructBounds.TryGetValue(name, out var bounds) || bounds.Count == 0) return typeParam;

        var all = new SortedSet<string>(StringComparer.Ordinal);
        if (colon >= 0)
            foreach (var existing in typeParam[(colon + 1)..]
                         .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                all.Add(existing);

        foreach (var b in bounds) all.Add(b);

        return $"{name}: {string.Join(" + ", all)}";
    }

    // True when two array arguments are syntactically the same place (so an `Array.Copy` is an
    // in-place, possibly overlapping, shift -> must use `copy_within`, not `copy_from_slice`).
    private static bool SameArrayArg(ExpressionSyntax a, ExpressionSyntax b)
    {
        return a.ToString() == b.ToString();
    }

    // Lowers a span argument in a read context. `recv.AsSpan(offset)` becomes the owned tail slice
    // `recv[(offset as usize)..].to_vec()`; anything else lowers normally.
    private IrExpr LowerSpanArg(ExpressionSyntax arg)
    {
        if (arg is InvocationExpressionSyntax
            {
                Expression: MemberAccessExpressionSyntax { Name.Identifier.Text: "AsSpan" } asMa
            } asInv
            && asInv.ArgumentList.Arguments.Count == 1)
        {
            var recv = LowerExpr(asMa.Expression);
            IrExpr off = new CastExpr(LowerExpr(asInv.ArgumentList.Arguments[0].Expression), PrimType.USize)
                { Type = PrimType.USize };
            return new SliceExpr(recv, off, null);
        }

        return LowerExpr(arg);
    }

    private IrExpr LowerInvocation(InvocationExpressionSyntax inv, RustType t)
    {
        // Detect thread/Task boundaries and record captured user types as thread-escaping.
        DetectThreadEscape(inv);

        if (_model.GetSymbolInfo(inv).Symbol is IMethodSymbol
            { Name: "WriteLine", IsStatic: true, ContainingType.DeclaringSyntaxReferences.Length: 0 } write
            && write.ContainingType.ToDisplayString() == "System.Console")
        {
            if (write.Parameters.Length == 0)
                return new CallExpr("println!", []) { Type = t };
            if (write.Parameters is [var parameter] && parameter.Type.SpecialType is
                SpecialType.System_String or SpecialType.System_Int32 or SpecialType.System_Boolean)
            {
                var value = LowerExpr(inv.ArgumentList.Arguments[0].Expression);
                if (parameter.Type.SpecialType == SpecialType.System_Boolean)
                    value = new IntrinsicExpr("bool_string", [value]) { Type = new StringType() };
                return new CallExpr("println!", [new LiteralExpr("\"{}\""), value]) { Type = t };
            }
            return UnmappedStaticCall("Console", "WriteLine", t);
        }

        // A call to a hoisted local function -> static associated fn with its captures threaded.
        if (_model.GetSymbolInfo(inv).Symbol is IMethodSymbol lfCall && _localFns.TryGetValue(lfCall, out var lfInfo))
            return LowerLocalFnCall(inv, lfInfo, t);

        // An inlined local fn: re-lower its body expression in place (it has no params and its captures
        // are still in scope at this call site).
        if (_model.GetSymbolInfo(inv).Symbol is IMethodSymbol inlSym && _inlineLocalFns.TryGetValue(inlSym, out var inlBody))
            return LowerExpr(inlBody);

        // `base.Method(args)` from a class overriding a trait-abstract-base method. A VIRTUAL base method
        // was split into `method` (the overridable default) + `method_super` (the base body), so
        // `base.M()` -> `self.method_super(args)`; a non-virtual base method -> `self.method(args)`.
        if (inv.Expression is MemberAccessExpressionSyntax { Expression: BaseExpressionSyntax } baseMa
            && _model.GetSymbolInfo(inv).Symbol is IMethodSymbol baseTarget
            && IsTraitAbstractBase(baseTarget.ContainingType))
        {
            var baseArgs = inv.ArgumentList.Arguments.Select(a => LowerExpr(a.Expression)).ToList();
            var mname = MethodName(baseTarget, Naming.ToSnake(baseMa.Name.Identifier.Text));
            if (baseTarget.IsVirtual) mname += "_super";
            return new MethodCallExpr(SelfExpr(), mname, baseArgs, null) { Type = t };
        }

        // Async->sync: strip the awaiting/scheduling wrappers (`x.ConfigureAwait(..)` -> x;
        // `Task.FromResult(x)` -> x; `x.GetAwaiter().GetResult()` -> x; `Task.Yield()`/`Delay(..)` -> ()).
        if (TryMapAsync(inv, out var asyncCall)) return asyncCall!;

        // NUnit / FluentAssertions assertions -> Rust `assert!` / `assert_eq!` macros.
        if (TryLowerAssert(inv, out var assertion)) return assertion!;

        // An assertion shape we recognize but do NOT yet map (e.g. `Assert.Multiple`, an unhandled
        // `Is.*` constraint, an unmapped `.Should()` matcher). Emit a gap NOTE rather than letting it
        // fall through to generic lowering, which would render invalid `assert`-referencing Rust. The
        // note makes the test porter skip JUST this method, so the rest of the test file still
        // compiles -- instead of one unmapped assertion pruning every test in the file.
        if (IsAssertionCall(inv))
        {
            Notes.Add($"assert: `{Trunc(inv.ToString())}`");
            return new RawExpr("()") { Type = UnitType.Instance };
        }

        // Math.* intrinsics -> an IntrinsicExpr the code generator renders as f64 methods.
        if (TryMapMath(inv, out var intrinsic)) return intrinsic! with { Type = t };

        // `BigInteger.Multiply(a,b)` / `.Parse` / `.Pow` / ... -> i128 ops.
        if (TryMapBigIntegerCall(inv, t, out var bigCall)) return bigCall!;

        // `string.IsNullOrEmpty(s)` / `.IsNullOrWhiteSpace(s)` / `string.Concat(a,b,..)` -> Rust.
        if (TryMapStringStatic(inv, out var strStatic)) return strStatic!;

        // `BinaryPrimitives.ReadUInt64BigEndian(..)` / `.WriteUInt64BigEndian(..)` -> be-bytes ops.
        if (TryMapBinaryPrimitives(inv, t, out var binPrim)) return binPrim!;

        // `BitConverter.GetBytes(x)` -> `x.to_le_bytes().to_vec()` (a `Vec<u8>`, little-endian).
        if (TryMapBitConverter(inv, out var bitConv)) return bitConv!;

        // `Encoding.UTF8.GetBytes/GetString/GetByteCount(..)` -> Rust `String`/`Vec<u8>` conversions.
        if (TryMapEncoding(inv, out var enc)) return enc!;

        // `Debug.Assert(..)` -> `debug_assert!`; `Convert.ToBase64String/FromBase64String(..)` -> base64.
        if (TryMapDebugAndConvert(inv, out var misc)) return misc!;

        // `rng.Next()` / `.Next(max)` / `.Next(min,max)` / `.NextDouble()` -> the prelude PRNG methods.
        if (TryMapRandom(inv, t, out var rngCall)) return rngCall!;

        // `RandomNumberGenerator.GetInt32(max)` / `(min, max)` -> the prelude thread-local secure PRNG.
        if (inv.Expression is MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.Text: "RandomNumberGenerator" },
                Name.Identifier.Text: "GetInt32"
            })
        {
            var rngArgs = inv.ArgumentList.Arguments.Select(a => LowerExpr(a.Expression)).ToList();
            return rngArgs.Count == 2
                ? new CallExpr("rng_range_i32", rngArgs) { Type = t }
                : new CallExpr("rng_next_i32", rngArgs) { Type = t };
        }

        // NUnit `TestContext.CurrentContext.Random.Next(...)` -> the prelude thread-local PRNG (the
        // corpus test helpers seed random arrays with it; uniform randomness suffices).
        if (inv.Expression is MemberAccessExpressionSyntax
            {
                Name.Identifier.Text: "Next",
                Expression: MemberAccessExpressionSyntax
                {
                    Name.Identifier.Text: "Random",
                    Expression: MemberAccessExpressionSyntax
                    {
                        Name.Identifier.Text: "CurrentContext",
                        Expression: IdentifierNameSyntax { Identifier.Text: "TestContext" }
                    }
                }
            })
        {
            var tcArgs = inv.ArgumentList.Arguments.Select(a => LowerExpr(a.Expression)).ToList();
            return tcArgs.Count switch
            {
                2 => new CallExpr("rng_range_i32", tcArgs) { Type = t },
                1 => new CallExpr("rng_next_i32", tcArgs) { Type = t },
                _ => new CallExpr("rng_next_i32", new List<IrExpr> { new RawExpr("i32::MAX") }) { Type = t }
            };
        }

        // `EqualityComparer<T>.Default.Equals(a, b)` -> `a == b` (Rust structural equality).
        if (inv.Expression is MemberAccessExpressionSyntax
            {
                Name.Identifier.Text: "Equals",
                Expression: MemberAccessExpressionSyntax
                {
                    Name.Identifier.Text: "Default",
                    Expression: GenericNameSyntax { Identifier.Text: "EqualityComparer" }
                }
            }
            && inv.ArgumentList.Arguments.Count == 2)
        {
            var eqLeft = LowerExpr(inv.ArgumentList.Arguments[0].Expression);
            var eqRight = LowerExpr(inv.ArgumentList.Arguments[1].Expression);
            return new BinaryExpr("==", eqLeft, eqRight) { Type = PrimType.Bool };
        }

        // `EqualityComparer<T>.Default.GetHashCode(value)` and `value.GetHashCode()` use Rust's
        // structural `Hash` implementation. The helper truncates the platform hash to C#'s i32 shape.
        if (inv.Expression is MemberAccessExpressionSyntax
            {
                Name.Identifier.Text: "GetHashCode",
                Expression: MemberAccessExpressionSyntax
                {
                    Name.Identifier.Text: "Default",
                    Expression: GenericNameSyntax { Identifier.Text: "EqualityComparer" }
                }
            }
            && inv.ArgumentList.Arguments.Count == 1)
        {
            var value = LowerExpr(inv.ArgumentList.Arguments[0].Expression);
            return new IntrinsicExpr("hash_code", new List<IrExpr> { value }) { Type = PrimType.I32 };
        }

        if (inv.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "GetHashCode" } hash
            && inv.ArgumentList.Arguments.Count == 0
            && _model.GetSymbolInfo(inv).Symbol is IMethodSymbol { ContainingType: { } hashType }
            && (hashType.SpecialType != SpecialType.None || hashType.TypeKind == TypeKind.Enum))
        {
            var value = LowerExpr(hash.Expression);
            return new IntrinsicExpr("hash_code", new List<IrExpr> { value }) { Type = PrimType.I32 };
        }

        if (_model.GetSymbolInfo(inv).Symbol is IMethodSymbol
            {
                Name: "Equals", IsStatic: true,
                ContainingType.SpecialType: SpecialType.System_Object
            }
            && inv.ArgumentList.Arguments.Count == 2)
        {
            var left = LowerExpr(inv.ArgumentList.Arguments[0].Expression);
            var right = LowerExpr(inv.ArgumentList.Arguments[1].Expression);
            var leftType = _model.GetTypeInfo(inv.ArgumentList.Arguments[0].Expression).Type;
            var rightType = _model.GetTypeInfo(inv.ArgumentList.Arguments[1].Expression).Type;
            if (leftType is INamedTypeSymbol { TypeKind: TypeKind.Class } sourceType
                && SymbolEqualityComparer.Default.Equals(leftType, rightType)
                && sourceType.GetMembers("Equals").OfType<IMethodSymbol>().FirstOrDefault(method =>
                    method is { IsOverride: true, Parameters.Length: 1 }
                    && method.Parameters[0].Type.SpecialType == SpecialType.System_Object) is { } equalsOverride)
                return new MethodCallExpr(left,
                    MethodName(equalsOverride, Naming.ToSnake(equalsOverride.Name)),
                    new List<IrExpr> { right }, equalsOverride) { Type = PrimType.Bool };
            return new BinaryExpr("==", left, right) { Type = PrimType.Bool };
        }

        // `int.Parse(s)` / `double.Parse(s)` -> `s.parse::<T>().unwrap()`.
        if (inv.Expression is MemberAccessExpressionSyntax pmi
            && pmi.Expression is PredefinedTypeSyntax pty
            && pmi.Name.Identifier.Text == "Parse"
            && inv.ArgumentList.Arguments.Count >= 1)
        {
            var parseArg = LowerExpr(inv.ArgumentList.Arguments[0].Expression);
            var parsed = new MethodCallExpr(parseArg, $"parse::<{PredefRust(pty)}>", Array.Empty<IrExpr>(), null)
                { Type = t };
            return new MethodCallExpr(parsed, "unwrap", Array.Empty<IrExpr>(), null) { Type = t };
        }

        // `char.IsDigit(c)` / `double.IsNaN(x)` / ... -> a Rust receiver-method call.
        if (TryMapPredefinedCall(inv, t, out var predefCall)) return predefCall!;

        // `s.ToUpper(CultureInfo...)` / `s.ToUpperInvariant()` -> `s.to_uppercase()` (and lower).
        if (TryMapStringCaseCall(inv, out var caseCall)) return caseCall!;

        // `s.EndsWith/StartsWith/Contains/Equals(v, StringComparison.Ordinal)` -> the ordinal Rust
        // form with the comparison argument dropped.
        if (TryMapStringComparisonCall(inv, out var strCmpCall)) return strCmpCall!;

        // `s.Substring(start[, len])` -> `s[start..start+len].to_string()`.
        if (TryMapStringSubstring(inv, out var substr)) return substr!;

        // `s.Split(string[], options)` needs substring separators (not Rust's single `Pattern`) and
        // must preserve empty entries unless RemoveEmptyEntries is requested.
        if (inv.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "Split" } split
            && _model.GetSymbolInfo(inv).Symbol is IMethodSymbol
            {
                ContainingType.SpecialType: SpecialType.System_String,
                Parameters: { Length: 2 } splitParams
            }
            && splitParams[0].Type is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_String }
            && splitParams[1].Type.Name == "StringSplitOptions")
        {
            var text = LowerExpr(split.Expression);
            var separators = LowerExpr(inv.ArgumentList.Arguments[0].Expression);
            separators = new MethodCallExpr(separators, "clone", Array.Empty<IrExpr>(), null)
                { Type = separators.Type };
            var option = _model.GetConstantValue(inv.ArgumentList.Arguments[1].Expression);
            if (!option.HasValue || option.Value is null)
                return TodoGap("Split with non-constant options", inv, t);

            var optionBits = System.Convert.ToInt64(option.Value);
            if ((optionBits & 2) != 0)
                return TodoGap("Split with TrimEntries", inv, t);

            var removeEmpty = (optionBits & 1) != 0;
            return new CallExpr("split_strings", new List<IrExpr>
            {
                new UnaryExpr("&", text) { Type = text.Type },
                separators,
                new LiteralExpr(removeEmpty ? "true" : "false") { Type = PrimType.Bool }
            }) { Type = t };
        }

        // `a.Equals(b)` on a primitive / string / enum receiver -> `a == b` (Rust `PartialEq` matches
        // C# value equality). Restricted to `SpecialType`/enum receivers so a USER type's overridden
        // `Equals` still lowers to its generated `.equals` method instead of being bypassed.
        if (inv.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "Equals" } eqMa
            && inv.ArgumentList.Arguments.Count == 1
            && _model.GetTypeInfo(eqMa.Expression).Type is { } eqRecvTy
            && (eqRecvTy.SpecialType != SpecialType.None || eqRecvTy.TypeKind == TypeKind.Enum))
        {
            var eqL = LowerExpr(eqMa.Expression);
            var eqR = LowerExpr(inv.ArgumentList.Arguments[0].Expression);
            return new BinaryExpr("==", eqL, eqR) { Type = PrimType.Bool };
        }


        // `nameof(x)` / `nameof(a.B)` -> the (final) identifier as a string literal.
        if (inv.Expression is IdentifierNameSyntax { Identifier.Text: "nameof" } &&
            inv.ArgumentList.Arguments.Count == 1)
        {
            var nm = inv.ArgumentList.Arguments[0].Expression switch
            {
                MemberAccessExpressionSyntax m => m.Name.Identifier.Text,
                IdentifierNameSyntax argId => argId.Identifier.Text,
                var other => other.ToString()
            };
            return new LiteralExpr($"\"{nm}\"") { Type = new StringType() };
        }

        // `ArgumentNullException.ThrowIfNull(x)` -> `()`. The guarded value lowers to a non-nullable
        // Rust type (`&String`, owned struct, primitive), which can never be null, so the runtime guard
        // is dead code. Dropping it is faithful (Rust's type system enforces what the guard checked).
        if (inv.Expression is MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.Text: "ArgumentNullException" },
                Name.Identifier.Text: "ThrowIfNull"
            }) return new RawExpr("()") { Type = UnitType.Instance };

        // `Array.Empty<T>()` -> `Vec::new()`.
        if (inv.Expression is MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.Text: "Array" }, Name.Identifier.Text: "Empty"
            }) return new CallExpr("Vec::new", new List<IrExpr>()) { Type = t };

        // `Array.Fill(arr, value)` -> `arr.fill(value)` (slice fill).
        if (inv.Expression is MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.Text: "Array" }, Name.Identifier.Text: "Fill"
            }
            && inv.ArgumentList.Arguments.Count == 2)
        {
            var fillArr = LowerExpr(inv.ArgumentList.Arguments[0].Expression);
            var fillVal = LowerExpr(inv.ArgumentList.Arguments[1].Expression);
            return new MethodCallExpr(fillArr, "fill", new List<IrExpr> { fillVal }, null) { Type = t };
        }

        // `Array.Copy(src, dst, n)` -> `dst[..n].copy_from_slice(&src[..n])`.
        if (inv.Expression is MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.Text: "Array" }, Name.Identifier.Text: "Copy"
            }
            && inv.ArgumentList.Arguments.Count == 3)
        {
            RecordArrayBound(inv.ArgumentList.Arguments[1].Expression, "Copy");
            var copySrc = UnwrapIfOption(LowerExpr(inv.ArgumentList.Arguments[0].Expression));
            var copyDst = UnwrapMutableIfOption(LowerExpr(inv.ArgumentList.Arguments[1].Expression));
            var copyN = LowerExpr(inv.ArgumentList.Arguments[2].Expression);
            var srcSlice = new UnaryExpr("&", new SliceRangeExpr(copySrc, copyN));
            return new MethodCallExpr(new SliceRangeExpr(copyDst, copyN), "copy_from_slice",
                new List<IrExpr> { srcSlice }, null) { Type = UnitType.Instance };
        }

        // `Array.Copy(src, srcOff, dst, dstOff, len)`. Same-array shifts use `copy_within` (overlap-safe
        // like memmove); distinct arrays use `copy_from_slice`. Both need `T: Copy`: for a concrete
        // element that's already satisfied, for a generic element the bound is recorded onto the struct.
        if (inv.Expression is MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.Text: "Array" }, Name.Identifier.Text: "Copy"
            }
            && inv.ArgumentList.Arguments.Count == 5)
        {
            var srcArg = inv.ArgumentList.Arguments[0].Expression;
            var dstArg = inv.ArgumentList.Arguments[2].Expression;
            RecordArrayBound(dstArg, "Copy");
            RecordArrayBound(srcArg, "Copy");
            var cSrc = UnwrapIfOption(LowerExpr(srcArg));
            var cSrcOff = LowerExpr(inv.ArgumentList.Arguments[1].Expression);
            var cDst = UnwrapMutableIfOption(LowerExpr(dstArg));
            var cDstOff = LowerExpr(inv.ArgumentList.Arguments[3].Expression);
            var cLen = LowerExpr(inv.ArgumentList.Arguments[4].Expression);
            IrExpr srcEnd = new BinaryExpr("+", cSrcOff, cLen) { Type = new PrimType("i32") };
            if (SameArrayArg(srcArg, dstArg))
            {
                var range = new RangeExpr(
                    new CastExpr(cSrcOff, PrimType.USize) { Type = PrimType.USize },
                    new CastExpr(srcEnd, PrimType.USize) { Type = PrimType.USize });
                var destIdx = new CastExpr(cDstOff, PrimType.USize) { Type = PrimType.USize };
                return new MethodCallExpr(cDst, "copy_within", new List<IrExpr> { range, destIdx }, null)
                    { Type = UnitType.Instance };
            }

            IrExpr dstEnd = new BinaryExpr("+", cDstOff, cLen) { Type = new PrimType("i32") };
            var src5 = new UnaryExpr("&", new SliceFromToExpr(cSrc, cSrcOff, srcEnd));
            return new MethodCallExpr(new SliceFromToExpr(cDst, cDstOff, dstEnd), "copy_from_slice",
                new List<IrExpr> { src5 }, null) { Type = UnitType.Instance };
        }

        // `Array.Fill(arr, value, start, count)` -> `arr[start..start+count].fill(value)` (`T: Clone`).
        if (inv.Expression is MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.Text: "Array" }, Name.Identifier.Text: "Fill"
            }
            && inv.ArgumentList.Arguments.Count == 4)
        {
            RecordArrayBound(inv.ArgumentList.Arguments[0].Expression, "Clone");
            var fArr = LowerExpr(inv.ArgumentList.Arguments[0].Expression);
            var fVal = LowerExpr(inv.ArgumentList.Arguments[1].Expression);
            var fStart = LowerExpr(inv.ArgumentList.Arguments[2].Expression);
            var fCount = LowerExpr(inv.ArgumentList.Arguments[3].Expression);
            IrExpr fEnd = new BinaryExpr("+", fStart, fCount) { Type = new PrimType("i32") };
            return new MethodCallExpr(new SliceFromToExpr(fArr, fStart, fEnd), "fill", new List<IrExpr> { fVal }, null)
                { Type = UnitType.Instance };
        }

        // `Array.Clear(arr, index, length)` -> `arr[index..index+length].fill(Default::default())`
        // (needs `T: Default + Clone`; recorded onto the struct for a generic element type).
        if (inv.Expression is MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.Text: "Array" }, Name.Identifier.Text: "Clear"
            }
            && inv.ArgumentList.Arguments.Count == 3)
        {
            RecordArrayBound(inv.ArgumentList.Arguments[0].Expression, "Default", "Clone");
            var clArr = LowerExpr(inv.ArgumentList.Arguments[0].Expression);
            var clIdx = LowerExpr(inv.ArgumentList.Arguments[1].Expression);
            var clLen = LowerExpr(inv.ArgumentList.Arguments[2].Expression);
            IrExpr clEnd = new BinaryExpr("+", clIdx, clLen) { Type = new PrimType("i32") };
            var dflt = new CallExpr("Default::default", new List<IrExpr>());
            return new MethodCallExpr(new SliceFromToExpr(clArr, clIdx, clEnd), "fill", new List<IrExpr> { dflt }, null)
                { Type = UnitType.Instance };
        }

        // `Array.IndexOf(arr, item, start, count)` -> a position search over the sub-slice, offset back
        // to the full-array index, with -1 for "not found" (needs `T: PartialEq`).
        if (inv.Expression is MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.Text: "Array" }, Name.Identifier.Text: "IndexOf"
            }
            && inv.ArgumentList.Arguments.Count == 4)
        {
            RecordArrayBound(inv.ArgumentList.Arguments[0].Expression, "PartialEq");
            var ioArr = LowerExpr(inv.ArgumentList.Arguments[0].Expression);
            var ioItem = LowerExpr(inv.ArgumentList.Arguments[1].Expression);
            var ioStart = LowerExpr(inv.ArgumentList.Arguments[2].Expression);
            var ioCount = LowerExpr(inv.ArgumentList.Arguments[3].Expression);
            IrExpr ioEnd = new BinaryExpr("+", ioStart, ioCount) { Type = new PrimType("i32") };
            var iter = new MethodCallExpr(new SliceFromToExpr(ioArr, ioStart, ioEnd), "iter", Array.Empty<IrExpr>(),
                null);
            var posClosure = new ClosureExpr(new List<string> { "x" },
                new BinaryExpr("==", new UnaryExpr("*", new LocalRef("x")), ioItem));
            var pos = new MethodCallExpr(iter, "position", new List<IrExpr> { posClosure }, null);
            var mapClosure = new ClosureExpr(new List<string> { "i" },
                new BinaryExpr("+", new CastExpr(new LocalRef("i"), PrimType.I32) { Type = PrimType.I32 }, ioStart));
            var mapped = new MethodCallExpr(pos, "map", new List<IrExpr> { mapClosure }, null);
            return new MethodCallExpr(mapped, "unwrap_or", new List<IrExpr> { new LiteralExpr("-1") }, null)
                { Type = t };
        }


        // `Array.Reverse(arr)` -> `arr.reverse()`.
        if (inv.Expression is MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.Text: "Array" }, Name.Identifier.Text: "Reverse"
            }
            && inv.ArgumentList.Arguments.Count == 1)
            return new MethodCallExpr(LowerExpr(inv.ArgumentList.Arguments[0].Expression), "reverse",
                Array.Empty<IrExpr>(), null) { Type = UnitType.Instance };

        // `Array.Empty<T>()` -> `Vec::new()` (an empty owned sequence).
        if (inv.Expression is MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.Text: "Array" }, Name.Identifier.Text: "Empty"
            }
            && inv.ArgumentList.Arguments.Count == 0)
            return new CallExpr("Vec::new", Array.Empty<IrExpr>()) { Type = t };

        // `Array.Fill(arr, value)` -> `arr.fill(value)`.
        if (inv.Expression is MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.Text: "Array" }, Name.Identifier.Text: "Fill"
            }
            && inv.ArgumentList.Arguments.Count == 2)
            return new MethodCallExpr(
                    LowerExpr(inv.ArgumentList.Arguments[0].Expression), "fill",
                    new List<IrExpr> { LowerExpr(inv.ArgumentList.Arguments[1].Expression) }, null)
                { Type = UnitType.Instance };

        // `Array.Sort(arr, StringComparer.Ordinal)` -> `arr.sort()`. Rust's `String`/`str` ordering is
        // bytewise lexicographic, which is exactly `StringComparer.Ordinal` -> the comparer is redundant.
        if (inv.Expression is MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.Text: "Array" }, Name.Identifier.Text: "Sort"
            }
            && inv.ArgumentList.Arguments.Count == 2
            && inv.ArgumentList.Arguments[1].Expression is MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.Text: "StringComparer" },
                Name.Identifier.Text: "Ordinal"
            })
        {
            var ordSortArr = LowerExpr(inv.ArgumentList.Arguments[0].Expression);
            return new MethodCallExpr(ordSortArr, "sort", Array.Empty<IrExpr>(), null) { Type = UnitType.Instance };
        }

        // `Array.Sort(arr, comparer)` with an `IComparer<T>` -> `arr.sort_by(|a, b| comparer.compare(*a, *b).cmp(&0))`.
        // A C# comparer's `Compare` returns a sign-int (lowered to `-> i32`); `.cmp(&0)` turns that into the
        // `Ordering` that `sort_by` wants. Guarded by an IComparer type check so the parallel-array overload
        // `Array.Sort(keys, items)` (arg1 is a second array, not a comparer) is left as a gap, not mistranslated.
        if (inv.Expression is MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.Text: "Array" }, Name.Identifier.Text: "Sort"
            }
            && inv.ArgumentList.Arguments.Count == 2
            && IsComparerArg(inv.ArgumentList.Arguments[1].Expression))
        {
            var cmpSortArr = LowerExpr(inv.ArgumentList.Arguments[0].Expression);
            var cmpObj = LowerExpr(inv.ArgumentList.Arguments[1].Expression);
            var compareCall = new MethodCallExpr(cmpObj, "compare",
                    new List<IrExpr>
                    {
                        new UnaryExpr("*", new LocalRef("a")), new UnaryExpr("*", new LocalRef("b"))
                    }, null)
                { Type = new PrimType("i32") };
            var ordering = new MethodCallExpr(compareCall, "cmp",
                new List<IrExpr> { new UnaryExpr("&", new LiteralExpr("0")) }, null);
            var cmpClosure = new ClosureExpr(new List<string> { "a", "b" }, ordering);
            return new MethodCallExpr(cmpSortArr, "sort_by", new List<IrExpr> { cmpClosure }, null)
                { Type = UnitType.Instance };
        }

        // `Array.Sort(arr)` -> `arr.sort_by(|a, b| a.partial_cmp(b).unwrap())` (works for ints and floats alike).
        if (inv.Expression is MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.Text: "Array" }, Name.Identifier.Text: "Sort"
            }
            && inv.ArgumentList.Arguments.Count == 1)
        {
            var sortArr = LowerExpr(inv.ArgumentList.Arguments[0].Expression);
            var partialCmp = new MethodCallExpr(new LocalRef("a"), "partial_cmp",
                new List<IrExpr> { new LocalRef("b") }, null);
            var cmp = new ClosureExpr(new List<string> { "a", "b" },
                new MethodCallExpr(partialCmp, "unwrap", Array.Empty<IrExpr>(), null));
            return new MethodCallExpr(sortArr, "sort_by", new List<IrExpr> { cmp }, null) { Type = UnitType.Instance };
        }

        // `Array.IndexOf(arr, val)` -> `arr.iter().position(|x| *x == val).map(|i| i as i32).unwrap_or(-1)`.
        if (inv.Expression is MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.Text: "Array" }, Name.Identifier.Text: "IndexOf"
            }
            && inv.ArgumentList.Arguments.Count == 2)
        {
            var idxArr = LowerExpr(inv.ArgumentList.Arguments[0].Expression);
            var idxVal = LowerExpr(inv.ArgumentList.Arguments[1].Expression);
            var iter = new MethodCallExpr(idxArr, "iter", Array.Empty<IrExpr>(), null);
            var posClosure = new ClosureExpr(new List<string> { "x" },
                new BinaryExpr("==", new UnaryExpr("*", new LocalRef("x")), idxVal));
            var pos = new MethodCallExpr(iter, "position", new List<IrExpr> { posClosure }, null);
            var mapClosure = new ClosureExpr(new List<string> { "i" }, new CastExpr(new LocalRef("i"), PrimType.I32));
            var mapped = new MethodCallExpr(pos, "map", new List<IrExpr> { mapClosure }, null);
            return new MethodCallExpr(mapped, "unwrap_or", new List<IrExpr> { new LiteralExpr("-1") }, null)
                { Type = t };
        }

        // `Convert.ToHexString(bytes)` / `(bytes, offset, length)` -> the uppercase hex of the bytes
        // (a slice for the 3-arg overload): `slice.iter().map(|b| format!("{:02X}", b)).collect::<String>()`.
        if (inv.Expression is MemberAccessExpressionSyntax
            {
                Name.Identifier.Text: "ToHexString",
                Expression: IdentifierNameSyntax { Identifier.Text: "Convert" }
            }
            && inv.ArgumentList.Arguments.Count is 1 or 3)
        {
            var hexArgs = inv.ArgumentList.Arguments;
            IrExpr hexSrc = LowerExpr(hexArgs[0].Expression);
            if (hexArgs.Count == 3)
            {
                IrExpr hexStart = new CastExpr(LowerExpr(hexArgs[1].Expression), PrimType.USize)
                    { Type = PrimType.USize };
                var hexLen = new CastExpr(LowerExpr(hexArgs[2].Expression), PrimType.USize)
                    { Type = PrimType.USize };
                IrExpr hexEnd = new BinaryExpr("+", hexStart, hexLen) { Type = PrimType.USize };
                hexSrc = new SliceExpr(hexSrc, hexStart, hexEnd);
            }
            var hexIter = new MethodCallExpr(hexSrc, "iter", Array.Empty<IrExpr>(), null);
            var hexClosure = new ClosureExpr(new List<string> { "b" },
                new CallExpr("format!", new List<IrExpr> { new RawExpr("\"{:02X}\""), new LocalRef("b") }));
            var hexMapped = new MethodCallExpr(hexIter, "map", new List<IrExpr> { hexClosure }, null);
            return new MethodCallExpr(hexMapped, "collect::<String>", Array.Empty<IrExpr>(), null)
                { Type = new StringType() };
        }

        // `Convert.ToInt32(x)` / `ToByte` / `ToDouble` / ... -> a Rust cast; `ToString` -> `.to_string()`.
        if (inv.Expression is MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.Text: "Convert" }
            } convertAccess
            && inv.ArgumentList.Arguments.Count == 1)
        {
            var arg = LowerExpr(inv.ArgumentList.Arguments[0].Expression);
            var m = convertAccess.Name.Identifier.Text;
            if (m == "ToString"
                && _model.GetTypeInfo(inv.ArgumentList.Arguments[0].Expression).Type?.SpecialType
                    is SpecialType.System_Single or SpecialType.System_Double)
                return TodoGap("default floating ToString", inv, new StringType());
            if (m == "ToString"
                && _model.GetTypeInfo(inv.ArgumentList.Arguments[0].Expression).Type?.SpecialType
                    == SpecialType.System_Boolean)
                return new IntrinsicExpr("bool_string", [arg]) { Type = new StringType() };
            if (m == "ToString")
                return new MethodCallExpr(arg, "to_string", Array.Empty<IrExpr>(), null) { Type = new StringType() };

            var prim = m switch
            {
                "ToByte" => "u8",
                "ToSByte" => "i8",
                "ToInt16" => "i16",
                "ToUInt16" => "u16",
                "ToInt32" => "i32",
                "ToUInt32" => "u32",
                "ToInt64" => "i64",
                "ToUInt64" => "u64",
                "ToSingle" => "f32",
                "ToDouble" => "f64",
                _ => null
            };
            if (prim is not null && m is not ("ToSingle" or "ToDouble")
                && (_model.GetTypeInfo(inv.ArgumentList.Arguments[0].Expression).Type?.SpecialType
                    is SpecialType.System_Double or SpecialType.System_Single))
            {
                var rounded = new IntrinsicExpr("round_ties_even", [arg]) { Type = PrimType.F64 };
                return new CastExpr(rounded, new PrimType(prim)) { Type = t };
            }

            if (prim is not null) return new CastExpr(arg, new PrimType(prim)) { Type = t };
        }

        // `Convert.ToString(x, base)` -> radix formatting (`format!("{:b}", x)` etc. for 2/8/16/10);
        // `Convert.ToInt32(s, base)` -> `i32::from_str_radix(&s, base as u32).unwrap()`.
        if (inv.Expression is MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.Text: "Convert" }
            } convRadix
            && inv.ArgumentList.Arguments.Count == 2)
        {
            var m2 = convRadix.Name.Identifier.Text;
            var val = LowerExpr(inv.ArgumentList.Arguments[0].Expression);
            var baseExpr = LowerExpr(inv.ArgumentList.Arguments[1].Expression);

            if (m2 == "ToString")
            {
                var radixFmt = inv.ArgumentList.Arguments[1].Expression is LiteralExpressionSyntax lit
                    ? lit.Token.ValueText switch
                    {
                        "2" => "{:b}", "8" => "{:o}", "16" => "{:x}", "10" => "{}", _ => null
                    }
                    : null;
                if (radixFmt is not null)
                    return new CallExpr("format!", new List<IrExpr> { new RawExpr($"\"{radixFmt}\""), val })
                        { Type = new StringType() };
            }

            var radixPrim = m2 switch
            {
                "ToByte" => "u8",
                "ToInt16" => "i16",
                "ToInt32" => "i32",
                "ToInt64" => "i64",
                "ToUInt32" => "u32",
                "ToUInt64" => "u64",
                _ => null
            };
            if (radixPrim is not null)
            {
                var parsed = new CallExpr($"{radixPrim}::from_str_radix",
                    new List<IrExpr> { new UnaryExpr("&", val), new CastExpr(baseExpr, new PrimType("u32")) });
                return new MethodCallExpr(parsed, "unwrap", Array.Empty<IrExpr>(), null)
                    { Type = new PrimType(radixPrim) };
            }
        }

        // `string.Format("{0} ...", a, ...)` -> `format!("{0} ...", a, ...)`. C# composite-format
        // placeholders are translated to Rust's mini-language (`{0:X16}` -> `{0:016X}`, `{0:F2}` ->
        // `{0:.2}`, `{0,5}` -> `{0:>5}`). A specifier we can't safely translate becomes a gap note
        // (honest skip) rather than a verbatim placeholder rustc would reject.
        if (inv.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "Format" }
            && _model.GetSymbolInfo(inv).Symbol is IMethodSymbol
            {
                ContainingType.SpecialType: SpecialType.System_String
            }
            && inv.ArgumentList.Arguments.Count >= 1
            && inv.ArgumentList.Arguments[0].Expression is LiteralExpressionSyntax { Token.Value: string fmtStr })
        {
            if (!TryTranslateCompositeFormat(fmtStr, out var rustFmt))
            {
                Notes.Add($"format: `{Trunc(fmtStr)}`");
                return new RawExpr("todo!(\"format\")") { Type = new StringType() };
            }

            var fmtArgs = new List<IrExpr>
                { new RawExpr($"\"{rustFmt}\"") { Type = new StringType() } };
            fmtArgs.AddRange(inv.ArgumentList.Arguments.Skip(1).Select(a => LowerExpr(a.Expression)));
            return new CallExpr("format!", fmtArgs) { Type = new StringType() };
        }


        // `x.CompareTo(y)` -> `(x.cmp(&y) as i32)`. C# `IComparable.CompareTo` returns -1/0/1, which
        // matches the discriminants of std `Ordering` (Less/Equal/Greater).
        if (inv.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "CompareTo" } cmpAccess
            && inv.ArgumentList.Arguments.Count == 1
            && _model.GetSymbolInfo(inv).Symbol is IMethodSymbol)
        {
            var compareReceiverType = _model.GetTypeInfo(cmpAccess.Expression).Type?.SpecialType;
            if (compareReceiverType == SpecialType.System_String)
                return TodoGap("string.CompareTo uses the current culture", inv, PrimType.I32);

            if (compareReceiverType is SpecialType.System_Double or SpecialType.System_Single)
            {
                return new IntrinsicExpr("float_compare",
                    [LowerExpr(cmpAccess.Expression), LowerExpr(inv.ArgumentList.Arguments[0].Expression)])
                    { Type = PrimType.I32 };
            }

            var cmpRecv = UnwrapIfOption(LowerExpr(cmpAccess.Expression));
            var cmpOther = LowerExpr(inv.ArgumentList.Arguments[0].Expression);
            var cmp = new MethodCallExpr(cmpRecv, "cmp", new List<IrExpr> { new UnaryExpr("&", cmpOther) }, null)
                { Type = new PrimType("i32") };
            return new CastExpr(cmp, new PrimType("i32")) { Type = new PrimType("i32") };
        }

        // BCL collection methods (`stack.Push`, `queue.Dequeue`, `set.Contains`) -> Rust container methods.
        if (TryMapCollectionCall(inv, t, out var collExpr)) return collExpr!;

        // `Enumerable.Range(start, count)` -> `(start..start + count)` (a Rust iterator).
        if (inv.Expression is MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.Text: "Enumerable" }, Name.Identifier.Text: "Range"
            }
            && inv.ArgumentList.Arguments.Count == 2)
        {
            return new IntrinsicExpr(
                "enumerable_range",
                [LowerExpr(inv.ArgumentList.Arguments[0].Expression),
                 LowerExpr(inv.ArgumentList.Arguments[1].Expression)])
                { Type = t };
        }

        // `Enumerable.Repeat(value, count)` -> `vec![value; count as usize]`. The result is an
        // iterable sequence; downstream `.ToList()`/`.ToArray()`/iteration all work on a `Vec`.
        if (inv.Expression is MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.Text: "Enumerable" }, Name.Identifier.Text: "Repeat"
            }
            && inv.ArgumentList.Arguments.Count == 2)
        {
            var repVal = LowerExpr(inv.ArgumentList.Arguments[0].Expression);
            var repCount = LowerExpr(inv.ArgumentList.Arguments[1].Expression);
            return new ArrayRepeatExpr(repVal, repCount) { Type = t };
        }

        // `Enumerable.Empty<T>()` -> `Vec::new()` (an empty, iterable collection). Downstream usage
        // (`.ToList()`, iteration, `??=`) treats it as a sequence, which a `Vec` satisfies.
        if (inv.Expression is MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.Text: "Enumerable" }, Name.Identifier.Text: "Empty"
            }
            && inv.ArgumentList.Arguments.Count == 0)
            return new CallExpr("Vec::new", new List<IrExpr>()) { Type = t };

        // `Encoding.ASCII.GetBytes(s)` / `Encoding.UTF8.GetBytes(s)` -> `s.as_bytes().to_vec()`.
        // Rust `String`/`str` is UTF-8; for ASCII/UTF-8 inputs the byte sequence is identical, so the
        // round-trip is faithful (callers consume a `Vec<u8>`).
        if (inv.Expression is MemberAccessExpressionSyntax
            {
                Expression: MemberAccessExpressionSyntax
                {
                    Expression: IdentifierNameSyntax { Identifier.Text: "Encoding" },
                    Name.Identifier.Text: "ASCII" or "UTF8"
                },
                Name.Identifier.Text: "GetBytes"
            }
            && inv.ArgumentList.Arguments.Count == 1)
        {
            var strArg = LowerExpr(inv.ArgumentList.Arguments[0].Expression);
            var asBytes = new MethodCallExpr(strArg, "as_bytes", Array.Empty<IrExpr>(), null);
            return new MethodCallExpr(asBytes, "to_vec", Array.Empty<IrExpr>(), null) { Type = t };
        }

        // `BitOperations.RotateLeft(x, n)` / `RotateRight(x, n)` -> Rust's integer intrinsics
        // `x.rotate_left(n as u32)` / `x.rotate_right(n as u32)` (the distance is a C# `int`).
        if (inv.Expression is MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.Text: "BitOperations" },
                Name.Identifier.Text: "RotateLeft" or "RotateRight"
            } rotMa
            && inv.ArgumentList.Arguments.Count == 2)
        {
            var rotVal = LowerExpr(inv.ArgumentList.Arguments[0].Expression);
            var rotDist = new CastExpr(LowerExpr(inv.ArgumentList.Arguments[1].Expression), new PrimType("u32"));
            var rotMethod = rotMa.Name.Identifier.Text == "RotateLeft" ? "rotate_left" : "rotate_right";
            return new MethodCallExpr(rotVal, rotMethod, new List<IrExpr> { rotDist }, null) { Type = t };
        }

        // LINQ (`System.Linq.Enumerable` extension methods) -> Rust iterator chains. A scoped, ref-safe
        // subset (Zip/Sum/Max/Min/Count/ToList/ToArray); anything else bails to the generic call.
        if (inv.Expression is MemberAccessExpressionSyntax linqMa
            && _model.GetSymbolInfo(inv).Symbol is IMethodSymbol linqSym
            && IsLinqMethod(linqSym)
            && TryLowerLinq(inv, linqMa, t, out var linqExpr))
            return linqExpr!;

        var symbolInfo = _model.GetSymbolInfo(inv);
        var resolvedMethod = symbolInfo.Symbol as IMethodSymbol
                             ?? symbolInfo.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault()
                             ?? ResolveReceiverMethod(inv);
        if (resolvedMethod is not null && IsInactiveConditionalCall(resolvedMethod, inv.SyntaxTree))
            return new RawExpr("()") { Type = UnitType.Instance };

        var args = inv.ArgumentList.Arguments.Select(a => LowerExpr(a.Expression)).ToList();
        var sym = resolvedMethod;
        t = DeclaredReturnType(sym, t);
        AppendOmittedDefaults(args, sym, inv.ArgumentList);
        // Recover the callee even when overload resolution "failed" because an argument is error-typed
        // (e.g. NUnit `[Random]` params lowered from an unresolved helper) so nullable lifting still fires.
        CoerceNullableArgs(args, sym);
        CoerceArgsToParams(args, sym, inv.ArgumentList);
        if (inv.Expression is MemberAccessExpressionSyntax
            {
                Name.Identifier.Text: "Chunk", Expression: var chunkerReceiver
            }
            && args.Count == 1 && args[0].Type is StringType
            && _model.GetSymbolInfo(chunkerReceiver).Symbol switch
            {
                IParameterSymbol { Type.Name: "IChunker" } => true,
                IFieldSymbol { Type.Name: "IChunker" } => true,
                IPropertySymbol { Type.Name: "IChunker" } => true,
                ILocalSymbol { Type.Name: "IChunker" } => true,
                _ => false
            })
            args[0] = new MethodCallExpr(args[0], "to_string", Array.Empty<IrExpr>(), null)
                { Type = new StringType() };
        for (var index = 0; index < args.Count && index < inv.ArgumentList.Arguments.Count; index++)
        {
            var argSyntax = inv.ArgumentList.Arguments[index];
            if (argSyntax.RefKindKeyword.Kind() is not (SyntaxKind.RefKeyword or SyntaxKind.OutKeyword))
                continue;

            // `out _` discards the written value. `&mut _` is not an expression in Rust; a `&mut`
            // borrow of a fresh default lives for the call and is then dropped, which is exactly what
            // the discard means.
            args[index] = IsDiscard(argSyntax.Expression)
                ? new RawExpr("&mut Default::default()") { Type = args[index].Type }
                : new UnaryExpr("&mut ", args[index]) { Type = args[index].Type };
        }

        if (inv.Expression is MemberAccessExpressionSyntax ma)
        {
            // A static method lowers to a FREE function only when its class is `static` (those become
            // free fns); a static method of a REGULAR class is an associated fn -> `Type::method(..)`.
            if (sym is { IsStatic: true })
            {
                if (IsUnmappedExternalType(sym.ContainingType))
                    return UnmappedStaticCall(sym.ContainingType.Name, ma.Name.Identifier.Text, t);

                var sm = MethodName(sym, Naming.ToSnake(ma.Name.Identifier.Text));
                return sym.ContainingType.IsStatic
                    ? new CallExpr(sm, args) { Type = t, Symbol = sym }
                    : new CallExpr($"{sym.ContainingType.Name}::{sm}", args) { Type = t, Symbol = sym };
            }

            // Unresolved static call on an external type we don't generate (e.g. `SKRect.Create(..)`,
            // `DateTime.Parse(..)`). Overload resolution yields no symbol, so emit a `Type::method(..)`
            // associated call rather than snake-casing the type into an unresolved value receiver.
            if (sym is null && IsExternalStaticReceiver(ma.Expression, out var extType))
                return PreludeShimTypes.Contains(extType)
                    ? new CallExpr($"{extType}::{Naming.ToSnake(ma.Name.Identifier.Text)}", args) { Type = t }
                    : UnmappedStaticCall(extType, ma.Name.Identifier.Text, t);

            if (sym is { Name: "ToString", Parameters.Length: 0 }
                && _model.GetTypeInfo(ma.Expression).Type?.SpecialType
                    is SpecialType.System_Single or SpecialType.System_Double)
                return TodoGap("default floating ToString", inv, new StringType());

            if (sym is
                {
                    Name: "ToString", Parameters.Length: 0,
                    ContainingType.SpecialType: SpecialType.System_Boolean
                })
                return new IntrinsicExpr("bool_string", [LowerExpr(ma.Expression)]) { Type = new StringType() };

            var recv = UnwrapIfOption(LowerExpr(ma.Expression));
            // `IComparer<T>.Compare` takes `&T` in Rust; borrow the args so comparing two elements that
            // live in a `Vec` doesn't move them out (E0507). Already-borrowed args are left alone.
            if (IsComparerCompareCall(sym))
                args = args
                    .Select(a => a is UnaryExpr { Op: "&" } ? a : new UnaryExpr("&", a) { Type = a.Type })
                    .ToList();
            return new MethodCallExpr(recv, MethodName(sym, Naming.ToSnake(ma.Name.Identifier.Text)), args, sym)
                { Type = t };
        }

        // Bare call: instance method on `self` or a free function.
        if (sym is { IsStatic: false, MethodKind: MethodKind.Ordinary })
            return new MethodCallExpr(SelfExpr(),
                    MethodName(sym, Naming.ToSnake(((SimpleNameSyntax)inv.Expression).Identifier.Text)), args, sym)
                { Type = t };

        // An unqualified call to a static method of a (non-static) class -> `Type::method(..)`. Both a
        // plain `Foo(..)` (IdentifierName) and a generic `Foo<T>(..)` (GenericName) are `SimpleNameSyntax`.
        if (sym is { IsStatic: true } && !sym.ContainingType.IsStatic && inv.Expression is SimpleNameSyntax sidn)
            return new CallExpr($"{sym.ContainingType.Name}::{MethodName(sym, Naming.ToSnake(sidn.Identifier.Text))}",
                args) { Type = t, Symbol = sym };

        // Invoking a delegate-typed FIELD/param/local (`customChunkerFunc(text)`): the receiver is a
        // stored `Box<dyn Fn(..)>`, called as `(self.field)(args)` (a field) or `(local)(args)`. The
        // `Fn(..)` takes owned args, so clone a non-Copy (`String`/`Vec`) arg passed from a borrow.
        if (inv.Expression is IdentifierNameSyntax dlgId
            && _model.GetSymbolInfo(inv.Expression).Symbol is { } dlgSym
            && DelegateTypeOf(dlgSym) is { TypeKind: TypeKind.Delegate })
        {
            var dlgName = Naming.ToSnake(dlgId.Identifier.Text);
            var receiver = dlgSym is IFieldSymbol ? $"self.{dlgName}" : dlgName;
            // A NULLABLE delegate is `Option<Box<dyn Fn..>>`, which is not callable; the C# call site is
            // already guarded by a null check, so unwrap the borrow to reach the closure.
            if (IsNullableModeledMember(dlgSym)
                || (dlgSym is IParameterSymbol dlgParam && IsNullableModeledParameter(dlgParam))
                || DelegateTypeOf(dlgSym)?.NullableAnnotation == NullableAnnotation.Annotated)
                receiver = $"{receiver}.as_ref().unwrap()";
            var dlgArgs = args.Select(a => a.Type is StringType or VecType
                ? new MethodCallExpr(a, "clone", Array.Empty<IrExpr>(), null) { Type = a.Type }
                : a).ToList();
            return new CallExpr($"({receiver})", dlgArgs) { Type = t };
        }

        var callee = inv.Expression switch
        {
            // Both `Foo(..)` (IdentifierName) and a generic `Foo<T>(..)` (GenericName) are SimpleNameSyntax;
            // a generic call needs an explicit turbofish so `Foo<T>(..)` isn't parsed as `Foo < T > (..)`.
            SimpleNameSyntax sn => MethodName(sym, Naming.ToSnake(sn.Identifier.Text)) + GenericTurbofish(sn),
            _ => inv.Expression.ToString()
        };
        return new CallExpr(callee, args) { Type = t, Symbol = sym };
    }

    private IMethodSymbol? ResolveReceiverMethod(InvocationExpressionSyntax invocation)
    {
        if (invocation.Expression is not MemberAccessExpressionSyntax access) return null;
        var receiverType = _model.GetTypeInfo(access.Expression).Type
                           ?? _model.GetSymbolInfo(access.Expression).Symbol switch
                           {
                               IParameterSymbol parameter => parameter.Type,
                               ILocalSymbol local => local.Type,
                               IFieldSymbol field => field.Type,
                               IPropertySymbol property => property.Type,
                               _ => null
                           };
        if (receiverType is null) return null;
        var matches = receiverType.GetMembers(access.Name.Identifier.Text)
            .OfType<IMethodSymbol>()
            .Where(method => method.Parameters.Length == invocation.ArgumentList.Arguments.Count)
            .ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    private static bool IsInactiveConditionalCall(IMethodSymbol method, SyntaxTree callSite)
    {
        var conditions = method.GetAttributes()
            .Where(attribute => attribute.AttributeClass?.ToDisplayString() == "System.Diagnostics.ConditionalAttribute")
            .Select(attribute => attribute.ConstructorArguments.FirstOrDefault().Value as string)
            .Where(symbol => symbol is not null)
            .Cast<string>()
            .ToList();
        if (conditions.Count == 0) return false;

        var defined = callSite.Options is CSharpParseOptions options
            ? options.PreprocessorSymbolNames.ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        return conditions.All(condition => !defined.Contains(condition));
    }

    // The `::<T, U>` turbofish for an unqualified generic call whose type arguments must be explicit at
    // the call site (a bare `Foo<T>(..)` otherwise parses in Rust as the comparison `Foo < T > (..)`).
    // Empty for a non-generic name.
    private string GenericTurbofish(SimpleNameSyntax sn)
    {
        if (sn is not GenericNameSyntax gn || gn.TypeArgumentList.Arguments.Count == 0)
            return string.Empty;

        var typeArgs = gn.TypeArgumentList.Arguments
            .Select(a => RustCodeGen.RenderTypeBare(LowerType(_model.GetTypeInfo(a).Type)));
        return $"::<{string.Join(", ", typeArgs)}>";
    }

    // The declared type of a field/param/local symbol, used to spot delegate-typed call receivers.
    private static ITypeSymbol? DelegateTypeOf(ISymbol s) => s switch
    {
        IFieldSymbol f => f.Type,
        IParameterSymbol p => p.Type,
        ILocalSymbol l => l.Type,
        _ => null
    };
}