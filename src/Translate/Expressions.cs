using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace cs2r.Pipeline;

internal sealed partial class Translate
{
    // Wraps core lowering with an interface UPCAST: when C# implicitly converts a concrete value to
    // an interface that lowers to `Box<dyn ..>`, Rust needs an explicit `Box::new(..)`. One hook here
    // covers assignments, arguments, and returns.
    private IrExpr LowerExpr(ExpressionSyntax e)
    {
        var value = LowerExprCore(e);
        var ti = _model.GetTypeInfo(e);

        if (ti.Type is not null
            && ti.ConvertedType is not null
            && IsNumericSpecialType(ti.Type.SpecialType)
            && IsNumericSpecialType(ti.ConvertedType.SpecialType)
            && ti.Type.SpecialType != ti.ConvertedType.SpecialType)
        {
            var source = LowerType(ti.Type);
            var target = LowerType(ti.ConvertedType);
            if (source is PrimType && target is PrimType && source != target)
                value = new CastExpr(value, target) { Type = target };
        }

        if (ti.Type is INamedTypeSymbol leaf
            && ti.ConvertedType is INamedTypeSymbol convertedBase
            && TryGetHierarchyVariant(leaf, out var enumName, out var variantName)
            && SymbolEqualityComparer.Default.Equals(
                leaf.BaseType?.OriginalDefinition, convertedBase.OriginalDefinition))
        {
            var boxed = new CallExpr("Box::new", [value]) { Type = new BoxType(value.Type) };
            return new CallExpr($"{enumName}::{variantName}", [boxed]) { Type = new NamedType(enumName) };
        }

        if (ti.Type is { TypeKind: not (TypeKind.Interface or TypeKind.Error) }
            && ti.ConvertedType is INamedTypeSymbol { TypeKind: TypeKind.Interface } conv
            && !SymbolEqualityComparer.Default.Equals(ti.Type, ti.ConvertedType)
            && IsBoxableInterface(conv)
            && LowerType(conv) is DynTraitType dyn
            && value is not CallExpr { Callee: "Box::new" })
            return new CallExpr("Box::new", new List<IrExpr> { value }) { Type = dyn };

        // C# implicitly lifts a non-null value `T` into a nullable slot `T?`; the IR value is still the
        // bare `T` (its IR type may already read `Option<T>` because `TypeOf` uses the converted type),
        // so emit `Some(..)`. Keyed off the C# `Type` vs `ConvertedType`, not the IR type.
        if (ti.Type is { TypeKind: not TypeKind.Error, IsValueType: true } und
            && und.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T
            && ti.ConvertedType is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T }
            && value is not CallExpr { Callee: "Some" }
            && value is not LiteralExpr { Text: "None" })
            return new CallExpr("Some", new List<IrExpr> { value }) { Type = new OptionType(LowerType(und)) };

        return value;
    }

    private static bool IsNumericSpecialType(SpecialType type) =>
        type is SpecialType.System_SByte or SpecialType.System_Byte
            or SpecialType.System_Int16 or SpecialType.System_UInt16
            or SpecialType.System_Int32 or SpecialType.System_UInt32
            or SpecialType.System_Int64 or SpecialType.System_UInt64
            or SpecialType.System_Char
            or SpecialType.System_Single or SpecialType.System_Double
            or SpecialType.System_Decimal;

    private static bool IsOverflowCheckedCast(RustType? source, RustType target)
    {
        if (source is not PrimType sourcePrim || target is not PrimType targetPrim
            || sourcePrim.Name == targetPrim.Name)
            return false;

        if (sourcePrim.Name is "f32" or "f64")
            return targetPrim.Name != "f64";
        if (targetPrim.Name is "f32")
            return sourcePrim.Name == "f64";
        if (targetPrim.Name == "f64")
            return false;
        var sourceName = sourcePrim.Name == "char" ? "u16" : sourcePrim.Name;
        var targetName = targetPrim.Name == "char" ? "u16" : targetPrim.Name;
        if (!IsIntName(sourceName) || !IsIntName(targetName))
            return false;

        var sourceRank = IntWidthRank(sourceName);
        var targetRank = IntWidthRank(targetName);
        return sourceRank > targetRank
               || sourceRank == targetRank
               && (sourceName.StartsWith('u') != targetName.StartsWith('u'));
    }

    private IrExpr LowerExprCore(ExpressionSyntax e)
    {
        var t = LowerType(TypeOf(e));
        switch (e)
        {
            case LiteralExpressionSyntax lit:
            {
                // The bare `default` literal (`x = default;`) carries its type from context, so map it
                // to the type's Rust default (`0` / `false` / `String::new()` / `Default::default()`).
                if (lit.IsKind(SyntaxKind.DefaultLiteralExpression)) return DefaultValueExpr(t) with { Type = t };

                var litText = LowerLiteral(lit);
                // A numeric literal converted to a wide type (int -> BigInteger=i128) needs the
                // Rust suffix, else inference defaults it to i32 and mismatches the i128 context.
                if (lit.IsKind(SyntaxKind.NumericLiteralExpression) && t is PrimType { Name: "i128" } &&
                    !litText.Contains("i128")) litText += "i128";

                // A `long`/`ulong` literal needs its width suffix; without it Rust infers `i32` and a
                // value past `i32::MAX` (e.g. FNV-1a's `14695981039346656037` ulong) overflows / mismatches.
                if (lit.IsKind(SyntaxKind.NumericLiteralExpression) && t is PrimType { Name: "u64" or "i64" } np
                    && !litText.Contains("i64") && !litText.Contains("u64") && !litText.Contains("i128"))
                    litText += np.Name;

                // A bare integer literal whose CONVERTED type is floating (e.g. `step <= 0` where
                // `step: double`, C# promotes `0` -> `0.0`) must render as a Rust float literal, else
                // it stays `i32` and mismatches the `f64`/`f32` context (E0308).
                if (lit.IsKind(SyntaxKind.NumericLiteralExpression) && t is PrimType { Name: "f64" or "f32" } &&
                    litText.All(c => char.IsDigit(c) || c == '-')) litText += ".0";

                return new LiteralExpr(litText) { Type = t };
            }

            case IdentifierNameSyntax id:
            {
                // A switch-expression `var r when ..` arm binds `r` to the scrutinee.
                if (_patternAliases.TryGetValue(id.Identifier.Text, out var aliasExpr)) return aliasExpr;

                var sym = _model.GetSymbolInfo(id).Symbol;
                var name = Naming.ToSnake(id.Identifier.Text);
                // A local holding a lazy iterator keeps its `impl Iterator` type (see `_iterLocals`).
                if (sym is ILocalSymbol && _iterLocals.TryGetValue(name, out var iterTy))
                    return new LocalRef(name) { Type = iterTy };
                // An `as`-cast local is `Option<T>` in Rust; keep that so null tests / member access unwrap.
                if (sym is ILocalSymbol && _optionLocals.TryGetValue(name, out var optTy))
                    return new LocalRef(name) { Type = optTy };
                // A deref-bound `foreach` var is the owned ELEMENT in Rust; carry its element type so
                // integer-width casts fire on it (the use-site `t` is the C#-widened type). See `_foreachVarTypes`.
                if (sym is ILocalSymbol && _foreachVarTypes.TryGetValue(name, out var feElemTy))
                    return new LocalRef(name) { Type = feElemTy };
                return sym switch
                {
                    // A CAPTURED primary-ctor param read from a member body -> its hidden `self.<field>`.
                    IParameterSymbol pp when _primaryCtorActive && IsPrimaryCtorParam(pp) =>
                        new FieldAccess(SelfExpr(), name) { Type = LowerType(pp.Type) is OptionType opt ? opt : t },
                    IParameterSymbol parameter => new ParamRef(name)
                    {
                        Type = _nonNullableParams.Contains(name)
                            ? StripTopOption(DeclaredParameterType(parameter, LowerType(parameter.Type)))
                            : DeclaredParameterType(parameter, LowerType(parameter.Type))
                    },
                    // A ported NUnit fixture field resolves to a `let mut` local, not `self.field`.
                    IFieldSymbol when _fixtureFields.Contains(name) => new LocalRef(name) { Type = t },
                    // A C# `const` reads as a Rust associated const: `Type::NAME` (no `self`).
                    // In a `static class` (lowered to free functions) the const becomes a bare
                    // module-level static, so it is referenced by its bare SCREAMING name.
                    IFieldSymbol { IsConst: true } cf => cf.ContainingType.IsStatic
                        ? new RawExpr(Naming.ToScreaming(id.Identifier.Text)) { Type = t }
                        : new RawExpr($"{cf.ContainingType.Name}::{Naming.ToScreaming(id.Identifier.Text)}")
                            { Type = t },
                    // A `static` field reads as a bare module-level path (no `self`); Deref coercion
                    // on the `LazyLock` lets method calls (e.g. `.contains`) resolve on the inner value.
                    // In a move position the clone pass derefs+clones it to an owned value.
                    IFieldSymbol { IsStatic: true } => new StaticReadExpr(Naming.ToScreaming(id.Identifier.Text))
                        { Type = DeclaredOptionType(sym, t) },
                    // A read of a base readonly field from inside an abstract-class-as-trait default body
                    // -> the trait accessor call `self.__field()` (a trait can't touch struct fields).
                    IFieldSymbol { IsStatic: false, IsConst: false } when _baseFieldAccessors.Contains(name) =>
                        new MethodCallExpr(SelfExpr(), Naming.WithPrefix("__", name), Array.Empty<IrExpr>(), null) { Type = t },
                    IFieldSymbol field =>
                        Coerce(new FieldAccess(SelfExpr(), FieldRustName(field, name))
                            { Type = DeclaredOptionType(sym, t) }, e),
                    // A bare read of a STATIC property of the enclosing type has no receiver: it lowers
                    // to the same receiver-less function its `Type.Prop` reads use. Without this it
                    // emitted `self.prop()` inside a static fn (E0424).
                    IPropertySymbol { IsStatic: true, GetMethod: not null } staticProp =>
                        staticProp.ContainingType.IsStatic
                            ? new CallExpr(StaticPropertyFnName(staticProp), new List<IrExpr>()) { Type = t }
                            : new CallExpr($"{staticProp.ContainingType.Name}::{StaticPropertyFnName(staticProp)}",
                                new List<IrExpr>()) { Type = t },
                    IPropertySymbol prop => LowerPropertyRef(SelfExpr(), prop, name, t),
                    // A method GROUP naming a `static class` method (passed as a fn value, e.g.
                    // `ErrorTermWrapper(x, e, ExpTerm)`) must use the same qualified free-fn name as
                    // its definition, not the bare snake name (which would be `cannot find` E0425).
                    IMethodSymbol { MethodKind: MethodKind.Ordinary, ContainingType.IsStatic: true } mg
                        when mg.ContainingType.TypeKind == TypeKind.Class =>
                        LowerMethodGroup(mg, t, StaticFreeFnName(mg)),
                    IMethodSymbol { MethodKind: MethodKind.Ordinary, IsStatic: true } mg =>
                        LowerMethodGroup(mg, t,
                            $"{mg.ContainingType.Name}::{MethodName(mg, Naming.ToSnake(mg.Name))}"),
                    IMethodSymbol { MethodKind: MethodKind.Ordinary, IsStatic: false } mg =>
                        LowerMethodGroup(mg, t, null),
                    _ => new LocalRef(name) { Type = t }
                };
            }
            case MemberAccessExpressionSyntax ma when ma.Expression is ThisExpressionSyntax:
            {
                var snake = Naming.ToSnake(ma.Name.Identifier.Text);
                if (_fixtureFields.Contains(snake)) return new LocalRef(snake) { Type = t };
                if (_baseFieldAccessors.Contains(snake) && _model.GetSymbolInfo(ma).Symbol is IFieldSymbol)
                    return new MethodCallExpr(SelfExpr(), Naming.WithPrefix("__", snake), Array.Empty<IrExpr>(), null) { Type = t };

                var msym = _model.GetSymbolInfo(ma).Symbol;
                return msym is IPropertySymbol prop
                    ? LowerPropertyRef(SelfExpr(), prop, snake, t)
                    : new FieldAccess(SelfExpr(), FieldRustName(msym, snake))
                        { Type = DeclaredOptionType(msym, t) };
            }

            // `int.MaxValue` / `double.Epsilon` / ... -> Rust associated constants.
            case MemberAccessExpressionSyntax pma when pma.Expression is PredefinedTypeSyntax ptype:
            {
                var mapped = MapPredefinedConst(ptype, pma.Name.Identifier.Text);
                if (mapped is not null) return new RawExpr(mapped) { Type = t };

                Notes.Add($"expr: PredefinedType `{Trunc(pma.ToString())}`");
                return new RawExpr($"todo!(/* PredefinedType {pma.Name.Identifier.Text} */)") { Type = t };
            }

            // `Comparer<T>.Default` -> the prelude's natural-order `DefaultComparer`, boxed as
            // `Box<dyn IComparer<T>>` (the stored-comparer pattern in the ordered collections). The
            // `DefaultComparer` impl is `impl<T: Ord>`, so the enclosing struct's `T` needs `T: Ord`
            // to coerce; record that pending bound when the type argument is a struct type param.
            case MemberAccessExpressionSyntax
            {
                Name.Identifier.Text: "Default", Expression: GenericNameSyntax { Identifier.Text: "Comparer" } cmpGen
            }:
                if (cmpGen.TypeArgumentList.Arguments.Count == 1
                    && _model.GetTypeInfo(cmpGen.TypeArgumentList.Arguments[0]).Type is ITypeParameterSymbol cmpTp)
                {
                    if (!_pendingStructBounds.TryGetValue(cmpTp.Name, out var cmpSet))
                        _pendingStructBounds[cmpTp.Name] = cmpSet = new HashSet<string>(StringComparer.Ordinal);
                    cmpSet.Add("Ord");
                }

                return new CallExpr("Box::new", new List<IrExpr> { new RawExpr("DefaultComparer") }) { Type = t };

            case MemberAccessExpressionSyntax ma:
            {
                // Async->sync: `task.Result` (a blocking wait) -> the task's value; `Task.CompletedTask`
                // -> `()`. The awaitable type is erased (`Task<T>` -> `T`), so these are no-ops.
                if (ma.Name.Identifier.Text == "Result"
                    && TypeOf(ma.Expression) is INamedTypeSymbol { Name: "Task" or "ValueTask", IsGenericType: true })
                    return LowerExpr(ma.Expression);
                if (ma.Name.Identifier.Text == "CompletedTask"
                    && ma.Expression is IdentifierNameSyntax { Identifier.Text: "Task" })
                    return new RawExpr("()") { Type = UnitType.Instance };

                // `EnumType.Member` (a user-defined enum) -> `EnumType::Member` variant path.
                // Without this the type receiver lowers to a bare value identifier that rustc
                // can't resolve. Restricted to enums declared in source so we never emit a path
                // to a BCL enum that isn't part of the generated crate.
                if (_model.GetSymbolInfo(ma).Symbol is IFieldSymbol { ContainingType.TypeKind: TypeKind.Enum } enumField
                    && enumField.ContainingType.DeclaringSyntaxReferences.Length > 0)
                    return new RawExpr($"{enumField.ContainingType.Name}::{enumField.Name}") { Type = t };

                // `EnumType.Member` for a BCL enum we DON'T model (StringComparison, DateTimeKind,
                // MidpointRounding, JsonValueKind, ...): it has no source declaration, but its member
                // values are compile-time constants, so synthesize a faithful C-like Rust enum for it
                // (emitted once into the prelude) and path into it. The BCL-enum *uses* we map specially
                // (e.g. `StringComparison.Ordinal` in a string compare, a `DateTimeKind` in a `DateTime`
                // ctor) consume the member access before it reaches here, so they are unaffected.
                if (_model.GetSymbolInfo(ma).Symbol is IFieldSymbol { ContainingType.TypeKind: TypeKind.Enum } bclEnum
                    && bclEnum.ContainingType.DeclaringSyntaxReferences.Length == 0)
                {
                    var enumName = SynthesizeBclEnum(bclEnum.ContainingType);
                    return new RawExpr($"{enumName}::{bclEnum.Name}") { Type = t };
                }

                // `Math.PI` / `Math.E` / `Math.Tau` -> Rust f64 associated constants.
                if (ma.Expression is IdentifierNameSyntax { Identifier.Text: "Math" })
                {
                    var mathConst = ma.Name.Identifier.Text switch
                    {
                        "PI" => "std::f64::consts::PI",
                        "E" => "std::f64::consts::E",
                        "Tau" => "std::f64::consts::TAU",
                        _ => null
                    };
                    if (mathConst is not null) return new RawExpr(mathConst) { Type = t };
                }

                // `BigInteger.Zero` / `.One` / `.MinusOne` -> i128 literals (suffixed to fix inference).
                if (ma.Expression is IdentifierNameSyntax { Identifier.Text: "BigInteger" })
                {
                    var bigConst = ma.Name.Identifier.Text switch
                    {
                        "Zero" => "0i128",
                        "One" => "1i128",
                        "MinusOne" => "-1i128",
                        _ => null
                    };
                    if (bigConst is not null) return new LiteralExpr(bigConst) { Type = new PrimType("i128") };
                }

                // `ExternalType.StaticMember` (e.g. `DateTime.Now`, `SKColors.Black`) where the receiver
                // is a type we don't generate. Emit a `Type::member()` associated call instead of treating
                // the type name as a value (which snake-cases it into an unresolved identifier, E0425).
                // Restricted to EXTERNAL types so resolved user-type members keep their existing lowering.
                if (IsExternalStaticReceiver(ma.Expression, out var staticType))
                    return new RawExpr($"{staticType}::{Naming.ToSnake(ma.Name.Identifier.Text)}()") { Type = t };

                // `StaticClass.StaticField` / `.CONST` where the receiver is a corpus type we DO
                // generate (so not caught by IsExternalStaticReceiver). The receiver is a TYPE, not a
                // value — mirror the bare-identifier static/const lowering (screaming name, glob-imported
                // from the defining module) instead of snake-casing the type name into a phantom value
                // receiver like `edm_constants.edm_version4` (E0425). Structs carry statics too
                // (`SourceSpan.Empty`), so both kinds are matched.
                if (_model.GetSymbolInfo(ma.Expression).Symbol is INamedTypeSymbol
                    { TypeKind: TypeKind.Class or TypeKind.Struct } sRecvType)
                {
                    var staticMem = _model.GetSymbolInfo(ma).Symbol;
                    var screaming = Naming.ToScreaming(ma.Name.Identifier.Text);
                    switch (staticMem)
                    {
                        case IFieldSymbol { IsConst: true }:
                            return sRecvType.IsStatic
                                ? new RawExpr(screaming) { Type = t }
                                : new RawExpr($"{sRecvType.Name}::{screaming}") { Type = t };
                        case IFieldSymbol { IsStatic: true }:
                            return new StaticReadExpr(screaming) { Type = DeclaredOptionType(staticMem, t) };
                        // A static auto-property singleton (`static X Instance { get; } = new X();`) is
                        // lowered to a module-level static named `{CLASS}_{PROP}` (see LowerPropertyMembers);
                        // read it by that qualified name, not as a phantom `recv.instance` value access.
                        case IPropertySymbol { IsStatic: true } sProp when IsStaticSingletonProperty(sProp):
                            return new StaticReadExpr(
                                    $"{Naming.ToScreaming(sRecvType.Name)}_{Naming.ToScreaming(sProp.Name)}")
                                { Type = t };
                        // Any other static computed property is emitted as a receiver-less function (see
                        // LowerPropertyMembers); call it by that name rather than through a value receiver.
                        case IPropertySymbol { IsStatic: true, GetMethod: not null } sGetProp:
                        {
                            var propFn = StaticPropertyFnName(sGetProp);
                            return sRecvType.IsStatic
                                ? new CallExpr(propFn, new List<IrExpr>()) { Type = t }
                                : new CallExpr($"{sRecvType.Name}::{propFn}", new List<IrExpr>()) { Type = t };
                        }
                    }
                }

                var recv = UnwrapIfOption(LowerExpr(ma.Expression));
                var member = ma.Name.Identifier.Text;

                // `arr.Length` / `list.Count` -> `(recv.len() as i32)`. C# treats these as `int`;
                // the cast keeps the i32 model consistent (array indexing already casts to usize).
                // `BigInteger.IsEven` / `.IsZero` / `.IsOne` (properties) -> arithmetic on the i128
                // model; without this they lower to a field access on `i128` (E0610).
                if (TypeOf(ma.Expression)?.Name == "BigInteger")
                {
                    IrExpr? bigProp = member switch
                    {
                        "IsEven" => new BinaryExpr("==", new BinaryExpr("%", recv, new LiteralExpr("2")),
                            new LiteralExpr("0")),
                        "IsZero" => new BinaryExpr("==", recv, new LiteralExpr("0")),
                        "IsOne" => new BinaryExpr("==", recv, new LiteralExpr("1")),
                        _ => null
                    };
                    if (bigProp is not null) return bigProp with { Type = new PrimType("bool") };
                }

                if ((member == "Length" || member == "Count") && IsCollectionType(recv.Type))
                {
                    if (member == "Length" && recv.Type is StringType)
                    {
                        return new IntrinsicExpr("string_length_utf16", [recv]) { Type = PrimType.I32 };
                    }

                    var len = new MethodCallExpr(recv, "len", Array.Empty<IrExpr>(), null) { Type = PrimType.USize };
                    return new CastExpr(len, PrimType.I32) { Type = PrimType.I32 };
                }

                // `tuple.Item1` / `.Item2` -> positional `tuple.0` / `.1`.
                if (recv.Type is TupleType && member.StartsWith("Item", StringComparison.Ordinal)
                                           && int.TryParse(member.AsSpan(4), out var itemNum) && itemNum >= 1)
                    return new FieldAccess(recv, (itemNum - 1).ToString()) { Type = t };

                // `KeyValuePair<K,V>` lowers to the `(K, V)` tuple a Rust map iteration already yields.
                if (recv.Type is TupleType { Elems.Count: 2 }
                    && _model.GetTypeInfo(ma.Expression).Type?.OriginalDefinition.Name == "KeyValuePair"
                    && member is "Key" or "Value")
                    return new FieldAccess(recv, member == "Key" ? "0" : "1") { Type = t };

                var snake = Naming.ToSnake(member);
                var msym = _model.GetSymbolInfo(ma).Symbol;

                // `anon.Member` where `anon` is a C# anonymous type (lowered to a tuple) -> the
                // positional `.idx` matching the property's declaration order.
                if (msym is IPropertySymbol { ContainingType.IsAnonymousType: true } anonProp)
                {
                    var props = anonProp.ContainingType.GetMembers().OfType<IPropertySymbol>().ToList();
                    var idx = props.FindIndex(p => SymbolEqualityComparer.Default.Equals(p, anonProp));
                    return new FieldAccess(recv, idx.ToString()) { Type = t };
                }


                // `Option<T>` in Rust. `UnwrapIfOption` above stripped the Option to `&T` for `.Value`,
                // so deref to the (Copy) value; `.HasValue` is `is_some()` on the original Option.
                if (msym is IPropertySymbol
                    {
                        ContainingType.OriginalDefinition.SpecialType: SpecialType.System_Nullable_T
                    })
                    return member == "HasValue"
                        ? new MethodCallExpr(LowerExpr(ma.Expression), "is_some", Array.Empty<IrExpr>(), null)
                            { Type = PrimType.Bool }
                        : new UnaryExpr("*", recv) { Type = t };

                return msym is IPropertySymbol prop
                    ? LowerPropertyRef(recv, prop, snake, t)
                    : new FieldAccess(recv, FieldRustName(msym, snake))
                        { Type = DeclaredOptionType(msym, t) };
            }

            case ThisExpressionSyntax:
                return SelfExpr() with { Type = t };

            case ParenthesizedExpressionSyntax par:
                return LowerExpr(par.Expression);

            case CheckedExpressionSyntax checkedExpression:
            {
                var previous = _checkedContext;
                _checkedContext = checkedExpression.Keyword.IsKind(SyntaxKind.CheckedKeyword)
                    ? Math.Max(previous, 0) + 1
                    : -1;
                try
                {
                    return LowerExpr(checkedExpression.Expression);
                }
                finally
                {
                    _checkedContext = previous;
                }
            }

            // `await expr` -> `expr`. The transpiler lowers to blocking, single-threaded code, so an
            // await is a no-op: the awaited value (with `Task<T>` erased to `T`) is already the result.
            case AwaitExpressionSyntax aw:
                return LowerExpr(aw.Expression);

            // `a ?? b` (null-coalescing). A cheap constant `b` uses `unwrap_or(b)` (eager, no closure —
            // avoids clippy::unnecessary_lazy_evaluations); anything else stays lazy as `unwrap_or_else(|| b)`.
            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression } coalesce:
            {
                var fallback = LowerExpr(coalesce.Right);
                var cheap = fallback is LiteralExpr or UnaryExpr { Operand: LiteralExpr };
                var optional = LowerExpr(coalesce.Left);
                if (optional is ParamRef { Type: OptionType { Inner: StringType } })
                    optional = new MethodCallExpr(optional, "clone", Array.Empty<IrExpr>(), null)
                        { Type = optional.Type };
                return cheap
                    ? new MethodCallExpr(optional, "unwrap_or", new List<IrExpr> { fallback }, null)
                        { Type = t }
                    : new MethodCallExpr(optional, "unwrap_or_else",
                            new List<IrExpr> { new ClosureExpr(Array.Empty<string>(), fallback) }, null)
                        { Type = t };
            }

            // `x is Type` (a type test with no binding) over a trait object -> `x.as_iface().is_some()`
            // (interface target, via the cross-cast method) or `x.as_any().is::<T>()` (concrete target).
            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.IsExpression } isTypeExpr
                when LowerExpr(isTypeExpr.Left) is { Type: DynTraitType } isOperand
                     && isTypeExpr.Right is TypeSyntax isRt
                     && _model.GetTypeInfo(isRt).Type is INamedTypeSymbol { DeclaringSyntaxReferences.Length: > 0 } isTt:
            {
                var scrutRust = RustCodeGen.RenderExpr(isOperand);
                return isTt.TypeKind == TypeKind.Interface
                    ? new RawExpr($"{scrutRust}.{Naming.WithPrefix("as_", Naming.ToSnake(isTt.Name))}().is_some()") { Type = PrimType.Bool }
                    : new RawExpr($"{scrutRust}.as_any().is::<{RustCodeGen.RenderTypeBare(LowerType(isTt))}>()")
                        { Type = PrimType.Bool };
            }

            // `y as Type` (safe downcast) over a trait object -> `Option<..>`: the `as_iface()` cross-cast
            // (interface target) or an `Any` downcast `y.as_any().downcast_ref::<C>().cloned()` (concrete
            // target, cloned to an owned `Option<C>`). Locals bound to it inherit the `Option` type.
            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AsExpression } asExpr
                when LowerExpr(asExpr.Left) is { Type: DynTraitType } asOperand
                     && asExpr.Right is TypeSyntax asRt
                     && _model.GetTypeInfo(asRt).Type is INamedTypeSymbol { DeclaringSyntaxReferences.Length: > 0 } asTt:
            {
                var scrutRust = RustCodeGen.RenderExpr(asOperand);
                var inner = LowerType(asTt);
                return asTt.TypeKind == TypeKind.Interface
                    ? new RawExpr($"{scrutRust}.{Naming.WithPrefix("as_", Naming.ToSnake(asTt.Name))}()") { Type = new OptionType(inner) }
                    : new RawExpr(
                            $"{scrutRust}.as_any().downcast_ref::<{RustCodeGen.RenderTypeBare(inner)}>().cloned()")
                        { Type = new OptionType(inner) };
            }

            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AsExpression } objectAs
                when TryLowerObjectAs(objectAs, out var objectCast):
                return objectCast!;

            case BinaryExpressionSyntax bin:
                return LowerBinary(
                    bin,
                    _model.GetTypeInfo(bin).Type is { } operationType ? LowerType(operationType) : t);

            case PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } preInc:
            {
                var target = LowerExpr(preInc.Operand);
                var op = preInc.OperatorToken.Text == "++" ? "+" : "-";
                return LowerUpdateValue(target, op, new LiteralExpr("1") { Type = PrimType.I32 }, false, t)
                       ?? new CallExpr(op == "+" ? "pre_inc!" : "pre_dec!", new List<IrExpr> { target }) { Type = t };
            }

            case PrefixUnaryExpressionSyntax pre:
                if (pre.IsKind(SyntaxKind.UnaryMinusExpression)
                    && t is PrimType integer
                    && IsIntName(integer.Name))
                {
                    if (integer.Name == "i32"
                        && _model.GetConstantValue(pre) is { HasValue: true, Value: int.MinValue })
                        return new LiteralExpr("i32::MIN") { Type = t };

                    var operand = new CastExpr(LowerExpr(pre.Operand), integer) { Type = integer };
                    var receiver = new CallExpr($"std::borrow::Borrow::<{integer.Name}>::borrow",
                        [new UnaryExpr("&", operand) { Type = integer }]) { Type = integer };
                    var negative = new MethodCallExpr(
                        receiver, ArithmeticChecked() ? "checked_neg" : "wrapping_neg",
                        Array.Empty<IrExpr>(), null)
                        { Type = ArithmeticChecked() ? new OptionType(integer) : integer };
                    return ArithmeticChecked()
                        ? new MethodCallExpr(
                            negative,
                            "expect",
                            [new RawExpr("\"OverflowException\"") { Type = new StringType() }],
                            null) { Type = t }
                        : negative;
                }
                // C# `~x` (bitwise complement) is Rust `!x` (Rust `!` is bitwise NOT on integers).
                return new UnaryExpr(pre.OperatorToken.Text == "~" ? "!" : pre.OperatorToken.Text,
                    LowerExpr(pre.Operand)) { Type = t };

            case CastExpressionSyntax cast:
            {
                var castTarget = LowerType(TypeOf(cast.Type));
                var castOperand = LowerExpr(cast.Expression);

                if (ArithmeticChecked()
                    && IsOverflowCheckedCast(castOperand.Type, castTarget))
                {
                    Notes.Add($"checked conversion: `{Trunc(cast.ToString())}`");
                    return new RawExpr("todo!(\"checked numeric conversion\")") { Type = t };
                }

                // A cast to a DELEGATE type (`(Func<T,R>)expr`) has no Rust `as` form: delegates lower
                // to `Box<dyn Fn..>`, and `x as impl Fn(..) + 'static` does not even parse. The value is
                // already the callable, so the cast is a no-op.
                if (castTarget is DynFnType) return castOperand;

                // `(EnumType)intExpr`: Rust forbids an `int as Enum` cast. Route to the generated
                // `EnumType::from_i32(..)` helper (a discriminant match) when the target is a user
                // C-like enum and the source is an integer.
                if (TypeOf(cast.Type) is INamedTypeSymbol { TypeKind: TypeKind.Enum } enumSym
                    && enumSym.DeclaringSyntaxReferences.Length > 0
                    && castTarget is NamedType enumRt
                    && castOperand.Type is PrimType { Name: not "char" and not "f32" and not "f64" })
                {
                    var toI32 = castOperand.Type is PrimType { Name: "i32" }
                        ? castOperand
                        : new CastExpr(castOperand, PrimType.I32) { Type = PrimType.I32 };
                    return new CallExpr($"{enumRt.Name}::from_i32", new List<IrExpr> { toI32 })
                        { Type = t };
                }

                // `(char)intExpr` is illegal in Rust (only `u8 as char`). Funnel any non-`u8`
                // integer source through `u8` first so the cast compiles for the ASCII corpus.
                // (We key off the IR operand type, not the C# type, because synthetic sources such
                // as the NUnit `Random.Next` mapping have an unresolved C# type.)
                if (castTarget is PrimType { Name: "char" }
                    && castOperand.Type is not PrimType { Name: "u8" }
                    && castOperand.Type is not PrimType { Name: "char" })
                    castOperand = new CastExpr(castOperand, new PrimType("u8")) { Type = new PrimType("u8") };

                // `(IFace)concreteValue` upcasts to a trait object -> `Box::new(value) as Box<dyn IFace>`,
                // not an `as`-cast of the value (E0605). The explicit `as Box<dyn ..>` unsizing coercion
                // also lets both arms of a `?:` unify to the trait-object type. A `LazyLock` static
                // singleton operand is deref-cloned to an owned value first.
                if (castTarget is DynTraitType)
                {
                    var inner = castOperand is StaticReadExpr
                        ? new MethodCallExpr(castOperand, "clone", Array.Empty<IrExpr>(), null) { Type = castOperand.Type }
                        : castOperand;
                    var boxed = new CallExpr("Box::new", new List<IrExpr> { inner }) { Type = castTarget };
                    return new CastExpr(boxed, castTarget) { Type = castTarget };
                }

                return new CastExpr(castOperand, castTarget) { Type = t };
            }

            case ObjectCreationExpressionSyntax oc:
            {
                // Constructor selection must use the CREATED type, not the contextual converted type.
                // In `object value = new Dictionary<...>()`, ConvertedType is System.Object while Type
                // remains Dictionary; using ConvertedType would incorrectly emit `Object::new()`.
                var createdType = _model.GetTypeInfo(oc).Type;
                var createdRustType = LowerType(createdType);

                // `new BigInteger(x)` -> `(x as i128)` (BigInteger is modelled as i128).
                if (TypeOf(oc)?.Name == "BigInteger")
                {
                    var bigArg = oc.ArgumentList?.Arguments.FirstOrDefault()?.Expression;
                    return bigArg is null
                        ? new LiteralExpr("0i128") { Type = new PrimType("i128") }
                        : new CastExpr(LowerExpr(bigArg), new PrimType("i128")) { Type = new PrimType("i128") };
                }

                // `new Random()` / `new Random(seed)` -> the prelude PRNG ctor.
                if (TypeOf(oc)?.Name == "Random")
                {
                    var seedArg = oc.ArgumentList?.Arguments.FirstOrDefault()?.Expression;
                    return seedArg is null
                        ? new CallExpr("Random::new", new List<IrExpr>()) { Type = t }
                        : new CallExpr("Random::with_seed", new List<IrExpr> { LowerExpr(seedArg) }) { Type = t };
                }

                // `new DateTime(y,m,d)` / `new DateTime(y,m,d,h,min,s)` (optionally a trailing
                // `DateTimeKind`) -> the prelude ctor. The kind argument is DROPPED: the prelude
                // DateTime is a single kind-free tick line, so it carries no UTC/Local distinction.
                // Only the unambiguous 3- and 6-component shapes are special-cased; any other arity
                // (e.g. the millisecond overloads) falls through to the generic path.
                if (TypeOf(oc)?.Name == "DateTime" && oc.ArgumentList is { } dtArgs)
                {
                    var comps = dtArgs.Arguments
                        .Where(a => TypeOf(a.Expression)?.Name != "DateTimeKind")
                        .Select(a => LowerExpr(a.Expression)).ToList();
                    if (comps.Count == 3)
                        return new CallExpr("DateTime::new", comps) { Type = t };
                    if (comps.Count == 6)
                        return new CallExpr("DateTime::with_time", comps) { Type = t };
                }

                // `new MemoryStream(capacity)` (int) -> an empty stream (the capacity hint is dropped);
                // `new MemoryStream(bytes)` (byte[]) -> a stream over those bytes. Distinguished by the
                // argument's type (the two ctor overloads would otherwise both map to `MemoryStream::new`).
                if (TypeOf(oc)?.Name == "MemoryStream")
                {
                    var msArg = oc.ArgumentList?.Arguments.FirstOrDefault()?.Expression;
                    if (msArg is not null && TypeOf(msArg)?.SpecialType != SpecialType.System_Int32)
                        return new CallExpr("MemoryStream::from_bytes", new List<IrExpr> { LowerExpr(msArg) })
                            { Type = t };
                    return new CallExpr("MemoryStream::new", new List<IrExpr>()) { Type = t };
                }

                // `new string(chars)` (the `char[]` / `ReadOnlySpan<char>` ctor) -> collect the chars
                // into a `String`. C# has no other single-arg string ctor, so 1 arg is unambiguous.
                if (TypeOf(oc)?.SpecialType == SpecialType.System_String
                    && oc.ArgumentList?.Arguments.Count == 1)
                {
                    var chars = new MethodCallExpr(LowerExpr(oc.ArgumentList.Arguments[0].Expression), "iter",
                        Array.Empty<IrExpr>(), null);
                    return new MethodCallExpr(chars, "collect::<String>", Array.Empty<IrExpr>(), null)
                        { Type = new StringType() };
                }

                // `new string(c, count)` (the char-repeat ctor) -> repeat `c` `count` times into a String.
                if (TypeOf(oc)?.SpecialType == SpecialType.System_String
                    && oc.ArgumentList?.Arguments.Count == 2)
                {
                    var repeatChar = new CallExpr("std::iter::repeat",
                        new List<IrExpr> { LowerExpr(oc.ArgumentList.Arguments[0].Expression) });
                    var taken = new MethodCallExpr(repeatChar, "take",
                        new List<IrExpr>
                            { new CastExpr(LowerExpr(oc.ArgumentList.Arguments[1].Expression), PrimType.USize) }, null);
                    return new MethodCallExpr(taken, "collect::<String>", Array.Empty<IrExpr>(), null)
                        { Type = new StringType() };
                }

                // `new Tuple<T1, T2, ..>(a, b, ..)` / `new KeyValuePair<K,V>(k, v)` -> a Rust tuple
                // literal `(a, b, ..)` (both lower to a tuple TYPE).
                if (TypeOf(oc) is INamedTypeSymbol { Name: "Tuple" or "ValueTuple" or "KeyValuePair" } &&
                    oc.ArgumentList is { } tupleCtorArgs)
                    return new TupleExpr(tupleCtorArgs.Arguments.Select(a => LowerExpr(a.Expression)).ToList())
                        { Type = t };

                // `new IntPtr(x)` / `new UIntPtr(x)` -> a cast to the pointer-sized integer.
                if (TypeOf(oc) is INamedTypeSymbol { Name: "IntPtr" or "UIntPtr" } ptrType
                    && oc.ArgumentList?.Arguments.Count == 1)
                {
                    var target = new PrimType(ptrType.Name == "IntPtr" ? "isize" : "usize");
                    return new CastExpr(LowerExpr(oc.ArgumentList.Arguments[0].Expression), target) { Type = target };
                }

                // These wrapper collections lower to the same `Vec<T>` as the list they wrap, so the
                // wrapper's constructor is the wrapped list itself.
                if (TypeOf(oc) is INamedTypeSymbol { Name: "ReadOnlyCollection" or "Collection" }
                    && oc.ArgumentList is { Arguments.Count: 1 } wrapped)
                    return LowerExpr(wrapped.Arguments[0].Expression);

                // `new Stack<T>()` / `new Queue<T>()` / `new HashSet<T>()` -> the Rust container ctor.
                if (CollectionCtor(createdType) is string collCtor)
                {
                    // A collection initializer (`new List<T>{a,b}`, `new Dictionary<K,V>{ {k,v} }`)
                    // populates the container; without this the elements are silently dropped.
                    if (oc.Initializer is { Expressions.Count: > 0 } cinit && CollectionKind(createdType) is string kind)
                        return LowerCollectionInit(kind, cinit) with { Type = createdRustType };

                    // A single-argument ctor: `new List<T>(capacity)` pre-sizes (capacity is a
                    // non-observable hint -> empty Vec); `new List<T>(collection)` COPY-constructs
                    // from another sequence. Without this the argument is silently dropped, yielding an
                    // empty Vec and wrong results.
                    if (collCtor == "Vec::new" && oc.ArgumentList is { Arguments.Count: 1 } ctorArgs)
                    {
                        var ctorArgType = TypeOf(ctorArgs.Arguments[0].Expression);
                        if (ctorArgType?.SpecialType is SpecialType.System_Int32 or SpecialType.System_Int64)
                            return new CallExpr("Vec::with_capacity", new List<IrExpr>
                            {
                                new CastExpr(LowerExpr(ctorArgs.Arguments[0].Expression), PrimType.USize)
                            }) { Type = t };
                        if (createdType?.Name == "List")
                            return new MethodCallExpr(LowerExpr(ctorArgs.Arguments[0].Expression), "to_vec",
                                Array.Empty<IrExpr>(), null) { Type = createdRustType };
                    }

                    return new CallExpr(collCtor, new List<IrExpr>()) { Type = createdRustType };
                }

                var args = oc.ArgumentList?.Arguments.Select(a => LowerExpr(a.Expression)).ToList() ??
                           new List<IrExpr>();
                var ctorSymbol = _model.GetSymbolInfo(oc).Symbol as IMethodSymbol;
                AppendOmittedDefaults(args, ctorSymbol, oc.ArgumentList);
                if (ctorSymbol is not null) CoerceArgsToParams(args, ctorSymbol, oc.ArgumentList);
                var nt = createdRustType as NamedType
                         ?? LowerType(TypeOf(oc.Type)) as NamedType
                         ?? new NamedType(SimpleTypeName(oc.Type));

                // Overloaded constructors are renamed (`new_2`, ...) -> call the associated fn directly.
                var ocCtor = MethodName(ctorSymbol, "new");
                return ocCtor == "new"
                    ? new NewExpr(nt, args, ctorSymbol) { Type = createdRustType }
                    : new CallExpr($"{nt.Name}::{ocCtor}", args)
                        { Type = createdRustType, Symbol = ctorSymbol };
            }

            case InvocationExpressionSyntax inv:
                return LowerInvocation(inv, t);

            case PostfixUnaryExpressionSyntax sfx when sfx.IsKind(SyntaxKind.SuppressNullableWarningExpression):
                return LowerExpr(sfx.Operand);

            case PostfixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } postInc:
            {
                var target = LowerExpr(postInc.Operand);
                var op = postInc.OperatorToken.Text == "++" ? "+" : "-";
                return LowerUpdateValue(target, op, new LiteralExpr("1") { Type = PrimType.I32 }, true, t)
                       ?? new CallExpr(op == "+" ? "post_inc!" : "post_dec!", new List<IrExpr> { target }) { Type = t };
            }

            case ElementAccessExpressionSyntax ea:
            {
                // Multi-index access `m[i, j]` -> nested `m[i][j]`.
                var indexed = LowerExpr(ea.Expression);

                // Indexing a nullable-modeled collection (`Option<Vec<T>>`) uses the inner value.
                indexed = UnwrapIfOption(indexed);

                // A range indexer `arr[a..b]` / `arr[..n]` / `arr[^n..]` -> an owned sub-Vec slice.
                if (ea.ArgumentList.Arguments.Count == 1
                    && ea.ArgumentList.Arguments[0].Expression is RangeExpressionSyntax sliceRange
                    && TryLowerRangeSlice(indexed, sliceRange, t, out var sliced))
                    return sliced!;

                // C# string indices count UTF-16 code units. Rust `char` can represent every non-surrogate
                // code unit; the intrinsic panics loudly for a surrogate-half result.
                if (ea.ArgumentList.Arguments.Count == 1
                    && indexed.Type is StringType
                    && ea.ArgumentList.Arguments[0].Expression is not RangeExpressionSyntax)
                {
                    var idxExpr = ea.ArgumentList.Arguments[0].Expression;
                    IrExpr strIdx;
                    if (idxExpr is PrefixUnaryExpressionSyntax { OperatorToken.Text: "^" } strFromEnd)
                    {
                        var lenI32 = new IntrinsicExpr("string_length_utf16", [indexed])
                            { Type = PrimType.I32 };
                        strIdx = new BinaryExpr("-", lenI32, LowerExpr(strFromEnd.Operand)) { Type = PrimType.I32 };
                    }
                    else
                    {
                        strIdx = LowerExpr(idxExpr);
                    }

                    return new IntrinsicExpr("string_index_utf16", [indexed, strIdx])
                        { Type = new PrimType("char") };
                }

                foreach (var idxArg in ea.ArgumentList.Arguments)
                {
                    // C# index-from-end `arr[^n]` -> `arr[(arr.len() as i32) - n]`.
                    IrExpr idx;
                    if (idxArg.Expression is PrefixUnaryExpressionSyntax { OperatorToken.Text: "^" } fromEnd)
                    {
                        var lenI32 =
                            new CastExpr(
                                new MethodCallExpr(indexed, "len", Array.Empty<IrExpr>(), null)
                                    { Type = PrimType.USize }, PrimType.I32) { Type = PrimType.I32 };
                        idx = new BinaryExpr("-", lenI32, LowerExpr(fromEnd.Operand)) { Type = PrimType.I32 };
                    }
                    else
                    {
                        idx = LowerExpr(idxArg.Expression);
                    }

                    indexed = new IndexAccess(indexed, idx) { Type = t };
                }

                return indexed;
            }

            case ArrayCreationExpressionSyntax ac:
                return LowerArrayCreation(ac.Type, ac.Initializer) with { Type = t };

            // `stackalloc T[n]` / `stackalloc T[] { .. }` -> a Rust `vec![..]` (the `Span<T>` it feeds
            // is modelled as `Vec<T>`); identical element semantics, just heap- instead of stack-backed.
            case StackAllocArrayCreationExpressionSyntax { Type: ArrayTypeSyntax sat } sa:
                return LowerArrayCreation(sat, sa.Initializer) with { Type = t };

            // `sizeof(int)` -> `(std::mem::size_of::<i32>() as i32)`. C# `sizeof` yields `int`, so the
            // `as i32` keeps it usable in the surrounding integer arithmetic. Only primitive operands
            // (the sole `unsafe`-free form) are mapped; a struct `sizeof` falls through to a gap note.
            case SizeOfExpressionSyntax so when LowerType(TypeOf(so.Type)) is PrimType sizeofPrim:
                return new RawExpr($"(std::mem::size_of::<{sizeofPrim.Name}>() as i32)") { Type = PrimType.I32 };

            case ImplicitArrayCreationExpressionSyntax iac:
                return new ArrayInitExpr(iac.Initializer.Expressions.Select(LowerExpr).ToList()) { Type = t };

            case InitializerExpressionSyntax init when init.IsKind(SyntaxKind.ArrayInitializerExpression):
                return new ArrayInitExpr(init.Expressions.Select(LowerExpr).ToList()) { Type = t };

            case CollectionExpressionSyntax ce:
                return new ArrayInitExpr(ce.Elements.OfType<ExpressionElementSyntax>()
                    .Select(el => LowerExpr(el.Expression)).ToList()) { Type = t };

            case ConditionalExpressionSyntax cnd:
            {
                var whenTrue = CoerceConditionalArm(cnd.WhenTrue, LowerExpr(cnd.WhenTrue), t);
                var whenFalse = CoerceConditionalArm(cnd.WhenFalse, LowerExpr(cnd.WhenFalse), t);
                return new CondExpr(LowerExpr(cnd.Condition), whenTrue, whenFalse) { Type = t };
            }

            case TupleExpressionSyntax tup:
                return new TupleExpr(tup.Arguments.Select(a => LowerExpr(a.Expression)).ToList()) { Type = t };

            // `new { A = x, B = y }` -> a positional Rust tuple `(x, y)`; member reads `v.A`/`v.B`
            // recover the field by ordinal (see the anonymous-type case in member access).
            case AnonymousObjectCreationExpressionSyntax anon:
                return new TupleExpr(anon.Initializers.Select(init => LowerExpr(init.Expression)).ToList())
                    { Type = t };

            case SimpleLambdaExpressionSyntax sl when sl.ExpressionBody is not null:
            {
                // Over `.iter()`, every LINQ adapter (`map`/`filter`/`any`/`all`/`position`/...) hands
                // the closure a `&T`. For a Copy primitive element that breaks `x == 1` / `x <= 0`
                // (can't compare `&i32` with `i32`), so deref-bind the param (`|&x|`) to surface an
                // owned `i32` in the body. The body still refers to the bare name, so it is unchanged.
                // Restricted to lambdas that are a direct argument of a LINQ method whose Rust lowering
                // iterates by reference -- a lambda passed to a user `Fn(i32)` param receives `i32` by
                // value, where `|&x|` would wrongly try to destructure a non-reference.
                var slName = Naming.ToSnake(sl.Parameter.Identifier.Text);
                var slType = LowerType(_model.GetDeclaredSymbol(sl.Parameter)?.Type);
                var slBind = slType is PrimType && IsLinqByRefLambdaArg(sl) ? "&" + slName : slName;
                return new ClosureExpr(new List<string> { slBind }, LowerExpr(sl.ExpressionBody)) { Type = t };
            }

            case ParenthesizedLambdaExpressionSyntax pl when pl.ExpressionBody is not null:
                return new ClosureExpr(
                    pl.ParameterList.Parameters.Select(p => Naming.ToSnake(p.Identifier.Text)).ToList(),
                    LowerExpr(pl.ExpressionBody)) { Type = t };

            // Block-bodied lambdas (`x => { .. }` / `(a, b) => { .. }`) -> a closure with a statement
            // block `|params| ({ .. })`. C# statement lambdas yield values via `return`, so the block
            // needs no trailing result expression (an empty `BlockExpr` result renders nothing).
            case SimpleLambdaExpressionSyntax { Body: BlockSyntax slBlock } slb:
                return new ClosureExpr(
                    new List<string> { Naming.ToSnake(slb.Parameter.Identifier.Text) },
                    new BlockExpr(LowerBlock(slBlock), new RawExpr("") { Type = UnitType.Instance })
                        { Type = UnitType.Instance }) { Type = t };

            case ParenthesizedLambdaExpressionSyntax { Body: BlockSyntax plBlock } plb:
                return new ClosureExpr(
                    plb.ParameterList.Parameters.Select(p => Naming.ToSnake(p.Identifier.Text)).ToList(),
                    new BlockExpr(LowerBlock(plBlock), new RawExpr("") { Type = UnitType.Instance })
                        { Type = UnitType.Instance }) { Type = t };

            case InterpolatedStringExpressionSyntax interp:
                return LowerInterpolatedString(interp, t);

            case ImplicitObjectCreationExpressionSyntax ioc:
            {
                // `new() { a, b }` / `new() { {k,v} }` target-typed collection initializer.
                if (ioc.Initializer is { Expressions.Count: > 0 } icinit && CollectionKind(TypeOf(ioc)) is string ikind)
                    return LowerCollectionInit(ikind, icinit) with { Type = t };

                // Target-typed `new()` for a BCL collection / StringBuilder -> the Rust container ctor
                // (matching the explicit `new List<T>()` path), so `StringBuilder sb = new();` becomes
                // `String::new()` rather than an un-inferable `Default::default()`.
                if (CollectionCtor(TypeOf(ioc)) is string icollCtor)
                    return new CallExpr(icollCtor, new List<IrExpr>()) { Type = t };

                // Target-typed `new(y,m,d[,h,min,s][,DateTimeKind])` -> the prelude DateTime ctor; a
                // trailing DateTimeKind argument is dropped (the prelude DateTime is kind-free), matching
                // the explicit `new DateTime(...)` path above.
                if (TypeOf(ioc)?.Name == "DateTime")
                {
                    var dtComps = ioc.ArgumentList.Arguments
                        .Where(a => TypeOf(a.Expression)?.Name != "DateTimeKind")
                        .Select(a => LowerExpr(a.Expression)).ToList();
                    if (dtComps.Count == 3) return new CallExpr("DateTime::new", dtComps) { Type = t };
                    if (dtComps.Count == 6) return new CallExpr("DateTime::with_time", dtComps) { Type = t };
                }

                var iargs = ioc.ArgumentList.Arguments.Select(a => LowerExpr(a.Expression)).ToList();
                var target = LowerType(TypeOf(ioc));
                if (target is NamedType nt)
                    return new NewExpr(nt, iargs, _model.GetSymbolInfo(ioc).Symbol as IMethodSymbol) { Type = t };

                if (target is VecType) return new ArrayInitExpr(iargs) { Type = t };

                return new RawExpr("Default::default()") { Type = t };
            }

            case DefaultExpressionSyntax de:
                return DefaultValueExpr(LowerType(TypeOf(de.Type))) with { Type = t };

            case ThrowExpressionSyntax te:
                return LowerThrowExpr(te.Expression, t);

            case SwitchExpressionSyntax swx when TryLowerSwitchExpr(swx, out var switchValue):
                return switchValue! with { Type = t };

            case IsPatternExpressionSyntax isExpr when TryLowerIsPattern(isExpr, out var isValue):
                return isValue! with { Type = t };

            // The pattern itself is unmodelled, but it BINDS a name the branch body uses; keep the
            // binding so the body resolves (see TryBindUnmappedIsPattern).
            case IsPatternExpressionSyntax isBind when TryBindUnmappedIsPattern(isBind, out var bound):
                Notes.Add($"is-pattern: `{Trunc(isBind.ToString())}`");
                return bound!;

            case ConditionalAccessExpressionSyntax ca when TryLowerConditionalAccess(ca, t, out var caValue):
                return caValue!;

            // `typeof(X)` -> `std::any::TypeId::of::<X>()`. Rust's `TypeId` is the faithful model of a
            // `System.Type` token for identity: `==`, hashing (`Dictionary<Type, V>` -> `HashMap<TypeId,
            // V>`) and pattern-key use all work. (Reflection *over* the type — members, attributes — is
            // not modelled; only the type-token identity is.)
            case TypeOfExpressionSyntax tof:
            {
                var ty = LowerType(_model.GetTypeInfo(tof.Type).Type);
                return new RawExpr($"std::any::TypeId::of::<{RustCodeGen.RenderTypeBare(ty)}>()")
                    { Type = new NamedType(TypeIdRustName) };
            }

            // A C# assignment used as a VALUE (`(gcd = Compute()) != 1`). Rust assignment yields `()`,
            // so wrap it in a block that runs the assignment then yields the target. Restricted to a
            // Copy (PrimType) target so reading it back after the move-free assignment is sound.
            case AssignmentExpressionSyntax asn when asn.OperatorToken.Text == "=" && t is PrimType:
            {
                var stmts = new List<IrStmt>();
                var target = OrderIndexBeforeValue(asn.Left, LowerExpr(asn.Left), asn.Right, stmts);
                var value = OptionCoerce(target.Type, LowerExpr(asn.Right));
                if (!TryStablePlace(target, stmts, out var place))
                    return UnsupportedPlace(t);

                stmts.Add(new AssignStmt(place, "=", value));
                return new BlockExpr(stmts, place) { Type = t };
            }

            case AssignmentExpressionSyntax asn when asn.OperatorToken.Text is "+=" or "-=" or "*=" or "/=" or "%="
                || (t is PrimType && asn.OperatorToken.Text is "<<=" or ">>=" or ">>>=" or "&=" or "|=" or "^="):
            {
                var stmts = new List<IrStmt>();
                var target = OrderIndexBeforeValue(asn.Left, LowerExpr(asn.Left), asn.Right, stmts);
                var value = LowerExpr(asn.Right);
                var op = asn.OperatorToken.Text[..^1];
                if (LowerUpdateValue(target, op, value, false, t) is { } updated)
                    return stmts.Count == 0 ? updated : new BlockExpr(stmts, updated) { Type = t };

                if (op is "&" or "|" or "^"
                    && target.Type is PrimType wide && value.Type is PrimType narrow
                    && IsIntName(wide.Name) && IsIntName(narrow.Name) && wide.Name != narrow.Name)
                    value = new CastExpr(value, wide) { Type = wide };
                if (!TryStablePlace(target, stmts, out var place))
                    return UnsupportedPlace(t);

                stmts.Add(new AssignStmt(place, asn.OperatorToken.Text, value));
                return new BlockExpr(stmts, place) { Type = t };
            }

            default:
                Notes.Add($"expr: {e.Kind()} `{Trunc(e.ToString())}`");
                return new RawExpr($"todo!(/* UNMAPPED expr: {e.Kind()} */)") { Type = t };
        }
    }

    // A method group used as a delegate value. The method's own signature rarely matches the delegate's
    // (its params may be borrowed where the delegate's are owned), so bind it through a closure whose
    // parameters take the DELEGATE's shape and adapt at the call. `staticPath` names a static callee;
    // null means an instance method on `self`.
    private RawExpr UnsupportedPlace(RustType type)
    {
        Notes.Add("expr: side-effecting lvalue receiver is not single-evaluable");
        return new RawExpr("todo!(\"unsupported: side-effecting lvalue receiver\")") { Type = type };
    }

    private bool ArithmeticChecked() =>
        _checkedContext > 0
        || (_checkedContext == 0 && _compilation?.Options.CheckOverflow == true);

    private static bool IsPurePlace(IrExpr expression) => expression switch
    {
        LocalRef or ParamRef or SelfRef or LiteralExpr => true,
        FieldAccess field => IsPurePlace(field.Receiver),
        IndexAccess index => IsPurePlace(index.Receiver) && IsPurePlace(index.Index),
        _ => false
    };

    private bool TryStablePlace(IrExpr target, List<IrStmt> prefix, out IrExpr place)
    {
        place = target;
        if (IsPurePlace(target))
            return true;

        if (target is not IndexAccess index || !IsPurePlace(index.Receiver))
            return false;

        var indexType = index.Index.Type ?? PrimType.USize;
        var temp = $"__idx{_placeTemp++}";
        prefix.Add(new LetStmt(temp, indexType, index.Index, false));
        place = index with { Index = new LocalRef(temp) { Type = indexType } };
        return true;
    }

    // C# evaluates an assignment target's index before the right-hand side; Rust evaluates it after. That
    // only shows when one of them changes what the other reads (`a[i++] = i`, `a[i] = i++`), so only then
    // are the target's indices bound to temporaries first.
    private IrExpr OrderIndexBeforeValue(ExpressionSyntax target, IrExpr place, ExpressionSyntax value,
        List<IrStmt> prefix)
    {
        while (target is ParenthesizedExpressionSyntax paren) target = paren.Expression;
        var indices = target.DescendantNodesAndSelf().OfType<ElementAccessExpressionSyntax>()
            .Select(access => access.ArgumentList).ToList();
        if (indices.Count == 0 || _model.GetConstantValue(value).HasValue) return place;

        var readsMembers = indices.SelectMany(list => list.DescendantNodes().OfType<IdentifierNameSyntax>())
            .Any(name => _model.GetSymbolInfo(name).Symbol is IFieldSymbol { IsConst: false, IsReadOnly: false }
                or IPropertySymbol { DeclaringSyntaxReferences.Length: > 0 });
        var conflict = indices.Any(ChangesVariables)
                       || ChangesVariables(value)
                       || (CallsSource(value) && (readsMembers || indices.Any(CallsSource)));
        return conflict ? BindIndices(place, prefix) : place;
    }

    private IrExpr BindIndices(IrExpr place, List<IrStmt> prefix)
    {
        switch (place)
        {
            case FieldAccess field:
                return field with { Receiver = BindIndices(field.Receiver, prefix) };
            case IndexAccess index:
            {
                var receiver = BindIndices(index.Receiver, prefix);
                if (index.Index is LiteralExpr || index.Index.Type is not PrimType { Name: var name } type
                                               || !IsIntName(name))
                    return index with { Receiver = receiver };

                var temp = $"__idx{_placeTemp++}";
                prefix.Add(new LetStmt(temp, type, index.Index, false));
                return index with { Receiver = receiver, Index = new LocalRef(temp) { Type = type } };
            }
            default:
                return place;
        }
    }

    private static bool ChangesVariables(SyntaxNode node) =>
        node.DescendantNodesAndSelf(n => n is not AnonymousFunctionExpressionSyntax).Any(n => n
            is AssignmentExpressionSyntax
            or PostfixUnaryExpressionSyntax { OperatorToken.RawKind: (int)SyntaxKind.PlusPlusToken
                or (int)SyntaxKind.MinusMinusToken }
            or PrefixUnaryExpressionSyntax { OperatorToken.RawKind: (int)SyntaxKind.PlusPlusToken
                or (int)SyntaxKind.MinusMinusToken }
            or ArgumentSyntax { RefKindKeyword.RawKind: (int)SyntaxKind.RefKeyword or (int)SyntaxKind.OutKeyword });

    private bool CallsSource(SyntaxNode node) =>
        node.DescendantNodesAndSelf(n => n is not AnonymousFunctionExpressionSyntax)
            .OfType<InvocationExpressionSyntax>()
            .Any(call => _model.GetSymbolInfo(call).Symbol is { DeclaringSyntaxReferences.Length: > 0 });

    // `x >>> n`: shift the bits as the unsigned type of the same width, so the sign bit is not copied in.
    private static IrExpr LogicalShiftRight(IrExpr left, PrimType type, IrExpr count)
    {
        var unsigned = new PrimType("u" + type.Name[1..]);
        var u32 = new PrimType("u32");
        var borrowed = new CallExpr($"std::borrow::Borrow::<{type.Name}>::borrow",
            [new UnaryExpr("&", left) { Type = left.Type }]) { Type = type };
        var value = new UnaryExpr("*", borrowed) { Type = type };
        var shifted = new CallExpr($"{unsigned.Name}::wrapping_shr",
            [
                unsigned == type ? value : new CastExpr(value, unsigned) { Type = unsigned },
                new CastExpr(count, u32) { Type = u32 }
            ]) { Type = unsigned };
        return unsigned == type ? shifted : new CastExpr(shifted, type) { Type = type };
    }

    private IrExpr? WrappedUpdateValue(IrExpr place, string op, IrExpr value)
    {
        if (place.Type is not PrimType type)
            return null;

        if (type.Name == "char")
        {
            if (op is not ("+" or "-"))
                return null;

            var u32 = new PrimType("u32");
            var widened = new CallExpr($"u32::wrapping_{(op == "+" ? "add" : "sub")}",
                [
                    new CastExpr(place, u32) { Type = u32 },
                    new CastExpr(value, u32) { Type = u32 }
                ])
                { Type = u32 };
            var masked = new BinaryExpr("&", Paren(widened), new LiteralExpr("0xFFFF") { Type = u32 }) { Type = u32 };
            var fromU32 = new CallExpr("char::from_u32", [masked]) { Type = type };
            return new MethodCallExpr(fromU32, "unwrap", Array.Empty<IrExpr>(), null) { Type = type };
        }

        if (!IsIntName(type.Name))
        {
            if (type.Name is not ("f32" or "f64") || op is not ("+" or "-" or "*"))
                return null;

            var borrowed = new CallExpr($"std::borrow::Borrow::<{type.Name}>::borrow",
                [new UnaryExpr("&", place) { Type = place.Type }]) { Type = type };
            return new BinaryExpr(op, new UnaryExpr("*", borrowed) { Type = type },
                new CastExpr(value, type) { Type = type }) { Type = type };
        }

        var operationType = type.Name is "i8" or "u8" or "i16" or "u16"
            ? PrimType.I32
            : type;

        if (op == ">>>")
        {
            var logical = LogicalShiftRight(
                new CastExpr(place, operationType) { Type = operationType }, operationType, value);
            return operationType == type ? logical : new CastExpr(logical, type) { Type = type };
        }

        if (op is "<<" or ">>")
        {
            var countType = new PrimType("u32");
            var count = new CastExpr(value, countType) { Type = countType };
            var shifted = new CastExpr(place, operationType) { Type = operationType };
            var borrowed = new CallExpr($"std::borrow::Borrow::<{operationType.Name}>::borrow",
                [new UnaryExpr("&", shifted) { Type = operationType }]) { Type = operationType };
            var shiftedResult = new MethodCallExpr(
                borrowed, op == "<<" ? "wrapping_shl" : "wrapping_shr", [count], null)
                { Type = operationType };
            return operationType == type
                ? shiftedResult
                : new CastExpr(shiftedResult, type) { Type = type };
        }

        var method = op switch
        {
            "+" => "wrapping_add",
            "-" => "wrapping_sub",
            "*" => "wrapping_mul",
            "%" => "wrapping_rem",
            _ => null
        };
        if (method is null)
            return null;

        var promotedPlace = new CastExpr(place, operationType) { Type = operationType };
        var receiver = new CallExpr($"std::borrow::Borrow::<{operationType.Name}>::borrow",
            [new UnaryExpr("&", promotedPlace) { Type = operationType }]) { Type = operationType };
        var promotedValue = new CastExpr(value, operationType) { Type = operationType };
        var useChecked = ArithmeticChecked() && op != "%";
        var checkedMethod = op switch
        {
            "+" => "checked_add",
            "-" => "checked_sub",
            "*" => "checked_mul",
            "%" => "checked_rem",
            _ => throw new InvalidOperationException(op)
        };
        IrExpr result = useChecked
            ? new MethodCallExpr(
                new MethodCallExpr(receiver, checkedMethod, [promotedValue], null)
                    { Type = new OptionType(operationType) },
                "expect", [new RawExpr("\"OverflowException\"") { Type = new StringType() }], null)
                { Type = operationType }
            : new MethodCallExpr(receiver, method, [promotedValue], null)
                { Type = operationType };
        return operationType == type
            ? result
            : new CastExpr(result, type) { Type = type };
    }

    private IrExpr? LowerUpdateValue(IrExpr target, string op, IrExpr value, bool returnOld, RustType resultType)
    {
        if (WrappedUpdateValue(target, op, value) is null)
            return null;

        var prefix = new List<IrStmt>();
        if (!TryStablePlace(target, prefix, out var place))
            return UnsupportedPlace(resultType);

        var oldTemp = $"__old{_placeTemp++}";
        var oldRef = new LocalRef(oldTemp) { Type = place.Type };
        prefix.Add(new LetStmt(oldTemp, place.Type, place, false));
        prefix.Add(new AssignStmt(place, "=", WrappedUpdateValue(oldRef, op, value)!));
        return new BlockExpr(prefix, returnOld ? oldRef : place) { Type = resultType };
    }

    private IrExpr LowerMethodGroup(IMethodSymbol method, RustType delegateType, string? staticPath)
    {
        // Without a known delegate shape there is nothing to adapt TO, so pass the function itself.
        if (delegateType is not DynFnType fnType)
            return staticPath is null
                ? LowerBoundMethodGroup(method, delegateType)
                : new RawExpr(staticPath) { Type = delegateType };

        var parameterNames = method.Parameters.Select((_, index) => $"arg{index}").ToList();
        var arguments = method.Parameters.Select((parameter, index) =>
            (IrExpr)new ParamRef(parameterNames[index])
            {
                Type = DeclaredParameterType(parameter, LowerType(parameter.Type))
            }).ToList();
        var returnType = method.ReturnsVoid ? UnitType.Instance : LowerType(method.ReturnType);
        IrExpr call = staticPath is null
            ? new MethodCallExpr(SelfExpr(), MethodName(method, Naming.ToSnake(method.Name)), arguments, method)
                { Type = returnType }
            : new CallExpr(staticPath, arguments) { Type = returnType, Symbol = method };
        return new ClosureExpr(parameterNames, call)
        {
            Type = delegateType,
            ExplicitParamTypes = fnType.Params
        };
    }

    private IrExpr LowerBoundMethodGroup(IMethodSymbol method, RustType delegateType)
    {
        var parameterNames = method.Parameters.Select((_, index) => $"arg{index}").ToList();
        var arguments = method.Parameters.Select((parameter, index) =>
            (IrExpr)new ParamRef(parameterNames[index])
            {
                Type = DeclaredParameterType(parameter, LowerType(parameter.Type))
            }).ToList();
        var returnType = method.ReturnsVoid ? UnitType.Instance : LowerType(method.ReturnType);
        var call = new MethodCallExpr(SelfExpr(), MethodName(method, Naming.ToSnake(method.Name)), arguments, method)
        {
            Type = returnType
        };
        return new ClosureExpr(parameterNames, call)
        {
            Type = delegateType,
            ExplicitParamTypes = delegateType is DynFnType function ? function.Params : null
        };
    }

    private IrExpr CoerceConditionalArm(ExpressionSyntax syntax, IrExpr arm, RustType targetType)
    {
        var sourceType = LowerType(_model.GetTypeInfo(syntax).Type);
        if (targetType is PrimType target && sourceType is PrimType source
            && IsIntName(target.Name) && IsIntName(source.Name)
            && target.Name != source.Name && IntWidthRank(target.Name) > IntWidthRank(source.Name))
            return new CastExpr(arm, targetType) { Type = targetType };
        return arm;
    }

    // Detects `T.TryParse(s, out var r) && REST...` and lowers it to
    // `s.parse::<T>().map(|r| REST).unwrap_or(false)`. Returns false (bail to the generic `&&`) for any
    // other shape. The `&&` chain is flattened so `r` is bound across EVERY following conjunct
    // (`TryParse(..) && r >= 0 && r < 100`), and `r` is the `map` closure parameter — naturally scoped to
    // REST, the only place a same-statement out-var of an expression-bodied member can be read. A bare
    // `TryParse(s, out r) && r` collapses to `s.parse::<T>().unwrap_or(false)` (no identity `map`).
    private bool TryLowerTryParseAndExpr(BinaryExpressionSyntax bin, RustType t, out IrExpr? result)
    {
        result = null;
        var conjuncts = FlattenLogicalAnd(bin);
        if (conjuncts[0] is not InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax ma } inv
            || inv.ArgumentList.Arguments.Count != 2
            || inv.ArgumentList.Arguments[1].Expression is not DeclarationExpressionSyntax
            {
                Designation: SingleVariableDesignationSyntax outVar
            }
            || _model.GetSymbolInfo(inv).Symbol is not IMethodSymbol { Name: "TryParse", IsStatic: true }
            || LowerType((_model.GetDeclaredSymbol(outVar) as ILocalSymbol)?.Type) is not PrimType prim
            || (ma.Expression is not PredefinedTypeSyntax
                && ma.Expression is not IdentifierNameSyntax
                {
                    Identifier.Text: "Int32" or "Int64" or "Double" or "Single" or "Boolean" or "Byte" or "Int16"
                }))
            return false;

        var src = LowerExpr(inv.ArgumentList.Arguments[0].Expression);
        var parse = new MethodCallExpr(src, $"parse::<{prim.Name}>", Array.Empty<IrExpr>(), null)
            { Type = new OptionType(prim) };

        // Bare `&& r`: the whole result IS the parsed value on success -> `parse().unwrap_or(false)`.
        var bareRef = conjuncts.Count == 2
                      && conjuncts[1] is IdentifierNameSyntax id
                      && SymbolEqualityComparer.Default.Equals(_model.GetSymbolInfo(id).Symbol,
                          _model.GetDeclaredSymbol(outVar));
        IrExpr onOk;
        if (bareRef)
        {
            onOk = parse;
        }
        else
        {
            var body = LowerExpr(conjuncts[1]);
            for (var i = 2; i < conjuncts.Count; i++)
                body = new BinaryExpr("&&", Paren(body), Paren(LowerExpr(conjuncts[i]))) { Type = PrimType.Bool };
            var rname = Naming.ToSnake(outVar.Identifier.Text);
            onOk = new MethodCallExpr(parse, "map",
                new List<IrExpr> { new ClosureExpr(new List<string> { rname }, body) }, null);
        }

        result = new MethodCallExpr(onOk, "unwrap_or",
            new List<IrExpr> { new LiteralExpr("false") { Type = PrimType.Bool } }, null) { Type = t };
        return true;
    }

    private IrExpr LowerBinary(BinaryExpressionSyntax bin, RustType t)
    {
        if (bin.OperatorToken.Text is "==" or "!="
            && !bin.Left.IsKind(SyntaxKind.NullLiteralExpression)
            && !bin.Right.IsKind(SyntaxKind.NullLiteralExpression)
            && _model.GetSymbolInfo(bin).Symbol is not IMethodSymbol
            {
                MethodKind: MethodKind.UserDefinedOperator,
                DeclaringSyntaxReferences.Length: > 0
            })
        {
            var leftType = _model.GetTypeInfo(bin.Left).Type;
            var rightType = _model.GetTypeInfo(bin.Right).Type;
            var referenceType = leftType?.IsReferenceType == true
                ? leftType
                : rightType?.IsReferenceType == true
                    ? rightType
                    : null;
            if (referenceType is not null
                && referenceType.SpecialType != SpecialType.System_String
                && referenceType is not INamedTypeSymbol
                {
                    Name: "Type",
                    ContainingNamespace: { Name: "" or "System" }
                })
            {
                Notes.Add($"reference equality: `{Trunc(bin.ToString())}`");
                return new RawExpr("todo!(\"reference equality\")") { Type = PrimType.Bool };
            }
        }

        // `x is T` / `x as T` that none of the downcast paths above could model. Rust has no such
        // operator, and the generic binary rendering below would emit the C# keyword verbatim
        // (`quote_block is alert_block`), which does not even PARSE. Gap-note it instead.
        if (bin.RawKind is (int)SyntaxKind.IsExpression or (int)SyntaxKind.AsExpression)
        {
            var isTest = bin.RawKind == (int)SyntaxKind.IsExpression;
            Notes.Add($"downcast: `{Trunc(bin.ToString())}`");
            return new RawExpr($"todo!(/* UNMAPPED {(isTest ? "is" : "as")} */)")
                { Type = isTest ? PrimType.Bool : t };
        }

        // `T.TryParse(s, out var r) && REST` in EXPRESSION position (no out-params in Rust): lower to
        // `s.parse::<T>().map(|r| REST).unwrap_or(false)`. `map` binds `r` to the parsed value for the
        // right operand, and a parse failure short-circuits to `false` — exactly the C# `&&` semantics
        // (if TryParse returns false the RHS is never evaluated and the whole expression is false).
        if (bin.OperatorToken.IsKind(SyntaxKind.AmpersandAmpersandToken)
            && TryLowerTryParseAndExpr(bin, t, out var tpAnd))
            return tpAnd!;

        // `obj is T name && rest...` — the canonical `Equals(object?)` override body. The `object`
        // param is retyped to the concrete enclosing type (see LowerMethod), so a downcast to that
        // same type is vacuously true in our object-free model and `name` simply aliases the
        // scrutinee. Flatten the `&&` chain so the binding is in scope for EVERY following conjunct
        // (`obj is X v && v.A == A && v.B == B`), then AND the remaining conjuncts. Restricted to a
        // self-downcast (target == enclosing type); any other target is a real downcast with no Rust
        // model and falls through to the gap note.
        if (bin.OperatorToken.IsKind(SyntaxKind.AmpersandAmpersandToken))
        {
            var conjuncts = FlattenLogicalAnd(bin);
            if (conjuncts[0] is IsPatternExpressionSyntax
                {
                    Pattern: DeclarationPatternSyntax { Designation: SingleVariableDesignationSyntax dn } dp
                } ip
                && IsSelfDowncast(dp, ip.Expression))
            {
                var scrut = LowerExpr(ip.Expression);
                _patternAliases[dn.Identifier.Text] = scrut;
                var acc = LowerExpr(conjuncts[1]);
                for (var i = 2; i < conjuncts.Count; i++)
                    acc = new BinaryExpr("&&", Paren(acc), Paren(LowerExpr(conjuncts[i]))) { Type = PrimType.Bool };
                _patternAliases.Remove(dn.Identifier.Text);
                return acc with { Type = t };
            }

            var boolPatternIndex = conjuncts.FindIndex(c => c is IsPatternExpressionSyntax
            {
                Pattern: DeclarationPatternSyntax
                {
                    Type: PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.BoolKeyword },
                    Designation: SingleVariableDesignationSyntax
                }
            } pattern && IsObjectExpression(pattern.Expression));
            if (boolPatternIndex >= 0
                && boolPatternIndex < conjuncts.Count - 1
                && conjuncts[boolPatternIndex] is IsPatternExpressionSyntax
                {
                    Pattern: DeclarationPatternSyntax
                    {
                        Designation: SingleVariableDesignationSyntax boolName
                    }
                } boolPattern)
            {
                var source = ObjectAccessor(LowerExpr(boolPattern.Expression), "as_bool", PrimType.Bool);
                var binding = Naming.ToSnake(boolName.Identifier.Text);
                _patternAliases[boolName.Identifier.Text] = new LocalRef(binding) { Type = PrimType.Bool };
                var body = LowerExpr(conjuncts[boolPatternIndex + 1]);
                for (var i = boolPatternIndex + 2; i < conjuncts.Count; i++)
                    body = new BinaryExpr("&&", Paren(body), Paren(LowerExpr(conjuncts[i]))) { Type = PrimType.Bool };
                _patternAliases.Remove(boolName.Identifier.Text);
                var mapped = new MethodCallExpr(source, "map",
                    new List<IrExpr> { new ClosureExpr(new List<string> { binding }, body) }, null);
                IrExpr result = new MethodCallExpr(mapped, "unwrap_or",
                    new List<IrExpr> { new LiteralExpr("false") { Type = PrimType.Bool } }, null) { Type = t };
                for (var i = boolPatternIndex - 1; i >= 0; i--)
                    result = new BinaryExpr("&&", Paren(LowerExpr(conjuncts[i])), Paren(result))
                        { Type = PrimType.Bool };
                return result;
            }
        }

        var left = LowerExpr(bin.Left);
        var right = LowerExpr(bin.Right);

        // Coerce an integral operand to f64 when the other side is floating
        // (C# implicit int->double; Rust requires an explicit cast).
        var op = bin.OperatorToken.Text;

        // C# `x == null` / `x != null` where `x` lowers to a NON-Option Rust type (an owned or borrowed
        // value that always exists, e.g. `&Vec<T>`, `&String`): the comparison is a compile-time constant
        // in Rust. Fold to `false`/`true` so it compiles — `array == None` would be E0277. An Option-typed
        // `x` keeps a real comparison (and the `is null` pattern paths emit `is_none()`/`is_some()`).
        if (op is "==" or "!=")
        {
            var leftNull = bin.Left.IsKind(SyntaxKind.NullLiteralExpression);
            var rightNull = bin.Right.IsKind(SyntaxKind.NullLiteralExpression);
            if (leftNull ^ rightNull)
            {
                var operand = leftNull ? right : left;
                // An Option-typed operand -> `is_some()`/`is_none()` (works even for `Option<&dyn T>`,
                // which has no `PartialEq`); a non-Option operand always exists -> a compile-time bool.
                if (operand.Type is OptionType)
                    return new MethodCallExpr(operand, op == "==" ? "is_none" : "is_some", Array.Empty<IrExpr>(), null)
                        { Type = PrimType.Bool };
                return new RawExpr(op == "==" ? "false" : "true") { Type = PrimType.Bool };
            }
        }

        if (IsArithmeticOrComparison(op))
        {
            var lf = IsFloating(TypeOf(bin.Left));
            var rf = IsFloating(TypeOf(bin.Right));
            var promotedFloat = lf || rf
                ? left.Type is PrimType { Name: "f64" } || right.Type is PrimType { Name: "f64" }
                    ? PrimType.F64
                    : new PrimType("f32")
                : null;
            if (promotedFloat is not null)
            {
                if (left.Type is not PrimType leftPrim || leftPrim.Name != promotedFloat.Name)
                    left = new CastExpr(left, promotedFloat) { Type = promotedFloat };
                if (right.Type is not PrimType rightPrim || rightPrim.Name != promotedFloat.Name)
                    right = new CastExpr(right, promotedFloat) { Type = promotedFloat };
            }
            else
            {
                // C# promotes byte/sbyte/short/ushort/char to `int` in binary operations; Rust keeps
                // the narrow type, so `c - '0'` (char has no `-`) or `hi * 256` (overflows u8) would fail.
                // Detect smallness from the UNCONVERTED operand type (C# already reports `int` here).
                if (IsSmallIntOrCharOperand(bin.Left)) left = new CastExpr(left, PrimType.I32) { Type = PrimType.I32 };
                if (IsSmallIntOrCharOperand(bin.Right))
                    right = new CastExpr(right, PrimType.I32) { Type = PrimType.I32 };
            }
        }

        // Shift operators apply C#'s unary numeric promotion to the LEFT operand too: a
        // byte/sbyte/short/ushort/char is promoted to int before shifting (`ushort >> 8` -> i32).
        if (op is "<<" or ">>" or ">>>" && IsSmallIntOrCharOperand(bin.Left))
            left = new CastExpr(left, PrimType.I32) { Type = PrimType.I32 };

        if (op == ">>>")
        {
            if (t is PrimType shifted && IsIntName(shifted.Name)) return LogicalShiftRight(left, shifted, right);
            Notes.Add($"unsigned shift: `{Trunc(bin.ToString())}`");
            return new RawExpr("todo!(\"unsigned shift\")") { Type = t };
        }

        // Reconcile differing integer WIDTHS: C# implicitly widens both operands to a common integer
        // type (`long ^ int` -> both i64, `ulong + uint` -> both u64), but Rust rejects a mixed-width
        // op (`i64 ^ i32` is E0277/E0308). The IR operand types already carry Roslyn's CONVERTED (wide)
        // type, so compare the UNCONVERTED operand types to see the real emitted width, then cast the
        // narrower value up to the wider type. Applies to arithmetic, comparison AND bitwise `^ & |`;
        // NOT shifts (Rust allows a differently-typed shift amount) or logical `&& ||` (bool operands,
        // excluded by `IsIntName`).
        if (op is not "<<" and not ">>"
            && LowerType(_model.GetTypeInfo(bin.Left).Type) is PrimType lpt && IsIntName(lpt.Name)
            && LowerType(_model.GetTypeInfo(bin.Right).Type) is PrimType rpt && IsIntName(rpt.Name)
            && lpt.Name != rpt.Name)
        {
            if (IntWidthRank(lpt.Name) >= IntWidthRank(rpt.Name))
                right = new CastExpr(right, lpt) { Type = lpt };
            else
                left = new CastExpr(left, rpt) { Type = rpt };
        }

        // C# `string + string` concatenation. Rust `String + String` is E0308 (the `Add` rhs must be
        // `&str`); borrow the rhs so it becomes `String + &str` via `&String` deref-coercion. String
        // literals already lower to owned `"...".to_string()`, so the lhs is always an owned `String`.
        if (op == "+" && t is StringType && right is not UnaryExpr { Op: "&" or "&mut " })
            right = new UnaryExpr("&", right) { Type = right.Type };

        // Preserve unchecked arithmetic for standalone executables built with rustc's debug defaults.
        if (op is "<<" or ">>" && t is PrimType { Name: "i32" or "i64" or "u32" or "u64" } shiftType)
        {
            var u32 = new PrimType("u32");
            var count = new CastExpr(right, u32) { Type = u32 };
            var borrowed = new CallExpr($"std::borrow::Borrow::<{shiftType.Name}>::borrow",
                [new UnaryExpr("&", left) { Type = left.Type }]) { Type = shiftType };
            return new MethodCallExpr(borrowed, $"wrapping_{(op == "<<" ? "shl" : "shr")}", [count], null)
                { Type = t };
        }

        if (t is PrimType integerType
            && IsIntName(integerType.Name)
            && _model.GetTypeInfo(bin).Type?.SpecialType is
                SpecialType.System_SByte or SpecialType.System_Byte
                or SpecialType.System_Int16 or SpecialType.System_UInt16
                or SpecialType.System_Int32 or SpecialType.System_UInt32
                or SpecialType.System_Int64 or SpecialType.System_UInt64)
        {
            if (op == "/")
            {
                var divideReceiver = new CallExpr(
                    $"std::borrow::Borrow::<{integerType.Name}>::borrow",
                    [new UnaryExpr("&", left) { Type = left.Type }]) { Type = integerType };
                var divided = new MethodCallExpr(
                    divideReceiver, "checked_div", [right], null)
                    { Type = new OptionType(integerType) };
                return new MethodCallExpr(
                    divided,
                    "expect",
                    [new RawExpr("\"integer division overflow or divide by zero\"")
                        { Type = new StringType() }],
                    null) { Type = t };
            }

            var wrapping = op switch
            {
                "+" => "wrapping_add",
                "-" => "wrapping_sub",
                "*" => "wrapping_mul",
                "%" => "wrapping_rem",
                _ => null
            };
            if (wrapping != null)
            {
                if (ArithmeticChecked() && op is "+" or "-" or "*")
                {
                    var checkedReceiver = new CallExpr(
                        $"std::borrow::Borrow::<{integerType.Name}>::borrow",
                        [new UnaryExpr("&", left) { Type = left.Type }]) { Type = integerType };
                    var checkedCall = new MethodCallExpr(
                        checkedReceiver,
                        $"checked_{wrapping["wrapping_".Length..]}",
                        [right], null) { Type = new OptionType(integerType) };
                    return new MethodCallExpr(
                        checkedCall,
                        "expect",
                        [new RawExpr("\"OverflowException\"") { Type = new StringType() }],
                        null) { Type = t };
                }

                var borrowed = new CallExpr($"std::borrow::Borrow::<{integerType.Name}>::borrow",
                    [new UnaryExpr("&", left) { Type = left.Type }]) { Type = integerType };
                return new MethodCallExpr(borrowed, wrapping, [right], null) { Type = t };
            }
        }
        return new BinaryExpr(op, left, right) { Type = t };
    }

    // Flattens a left-associative `&&` chain into its conjuncts, in source order:
    // `((a && b) && c)` -> `[a, b, c]`. A non-`&&` node is a single leaf conjunct.
    private static List<ExpressionSyntax> FlattenLogicalAnd(ExpressionSyntax e)
    {
        var list = new List<ExpressionSyntax>();

        void Walk(ExpressionSyntax node)
        {
            if (node is BinaryExpressionSyntax b && b.OperatorToken.IsKind(SyntaxKind.AmpersandAmpersandToken))
            {
                Walk(b.Left);
                Walk(b.Right);
            }
            else
            {
                list.Add(node);
            }
        }

        Walk(e);
        return list;
    }

    // True when `obj is T name` is a SELF-downcast: the scrutinee is the `object`-typed parameter of
    // an `Equals(object?)` override and the pattern target `T` is the override's own enclosing type.
    // In our object-free model that param is retyped to the enclosing type, so the downcast always
    // succeeds and `name` aliases the scrutinee. Any other shape (a real downcast to a different
    // type) returns false and is left to gap.
    private bool IsSelfDowncast(DeclarationPatternSyntax declPat, ExpressionSyntax scrutExpr)
    {
        if (_model.GetSymbolInfo(scrutExpr).Symbol is not IParameterSymbol
            {
                Type.SpecialType: SpecialType.System_Object,
                ContainingSymbol: IMethodSymbol { IsOverride: true, Name: "Equals" } owner
            })
            return false;

        var targetTy = _model.GetTypeInfo(declPat.Type).Type;
        return targetTy is not null
               && SymbolEqualityComparer.Default.Equals(targetTy, owner.ContainingType);
    }

    private bool TryLowerObjectAs(BinaryExpressionSyntax expr, out IrExpr? result)
    {
        result = null;
        if (!IsObjectExpression(expr.Left) || expr.Right is not TypeSyntax targetSyntax) return false;

        if (_model.GetSymbolInfo(expr.Left).Symbol is IParameterSymbol
            {
                ContainingSymbol: IMethodSymbol { IsOverride: true, Name: "Equals" } owner
            }
            && SymbolEqualityComparer.Default.Equals(_model.GetTypeInfo(targetSyntax).Type, owner.ContainingType))
        {
            var source = LowerExpr(expr.Left);
            var cloned = new MethodCallExpr(source, "clone", Array.Empty<IrExpr>(), null) { Type = source.Type };
            result = new CallExpr("Some", new List<IrExpr> { cloned })
                { Type = new OptionType(LowerType(owner.ContainingType)) };
            return true;
        }

        var target = LowerType(_model.GetTypeInfo(targetSyntax).Type);
        var method = target switch
        {
            NamedType { Name: "ObjectMap" } => "as_object_map",
            NamedType { Name: "StringListMap" } => "as_string_list_map",
            _ => null
        };
        if (method is null) return false;

        result = ObjectAccessor(LowerExpr(expr.Left), method, target);
        return true;
    }

    private bool IsObjectExpression(ExpressionSyntax expression) =>
        _model.GetTypeInfo(expression).Type?.SpecialType == SpecialType.System_Object;

    private static IrExpr ObjectAccessor(IrExpr source, string method, RustType inner)
    {
        if (source.Type is OptionType)
        {
            var rendered = RustCodeGen.RenderExpr(source);
            return new RawExpr($"{rendered}.as_ref().and_then(Object::{method})")
                { Type = new OptionType(inner) };
        }

        return new MethodCallExpr(source, method, Array.Empty<IrExpr>(), null)
            { Type = new OptionType(inner) };
    }


    // copies). Bounds are cast to `usize`; a from-end `^n` becomes `recv.len() - n`. Bails for a
    // non-Vec receiver (string/Span slicing has different semantics) and when a from-end bound would
    // re-evaluate a non-trivial receiver.
    private bool TryLowerRangeSlice(IrExpr recv, RangeExpressionSyntax range, RustType t, out IrExpr? result)
    {
        result = null;
        if (recv.Type is not (VecType or ArrayType or SliceType or StringType)) return false;
        if (recv.Type is StringType)
        {
            Notes.Add($"string range: `{Trunc(range.ToString())}`");
            result = new RawExpr("todo!(\"UTF-16 string range\")") { Type = t };
            return true;
        }

        var hasFromEnd = range.LeftOperand is PrefixUnaryExpressionSyntax { OperatorToken.Text: "^" }
                         || range.RightOperand is PrefixUnaryExpressionSyntax { OperatorToken.Text: "^" };
        var dupSafe = recv is LocalRef or ParamRef or SelfRef or FieldAccess or IndexAccess;
        if (hasFromEnd && !dupSafe) return false;

        result = new SliceExpr(recv, LowerRangeBound(recv, range.LeftOperand),
            LowerRangeBound(recv, range.RightOperand)) { Type = t };
        return true;
    }

    // One bound of a range indexer as a `usize` IR expr: null (open bound), `(expr) as usize`, or for
    // a from-end `^n` index, `recv.len() - (n as usize)`.
    private IrExpr? LowerRangeBound(IrExpr recv, ExpressionSyntax? operand)
    {
        switch (operand)
        {
            case null:
                return null;
            case PrefixUnaryExpressionSyntax { OperatorToken.Text: "^" } fromEnd:
            {
                var len = new MethodCallExpr(recv, "len", Array.Empty<IrExpr>(), null) { Type = PrimType.USize };
                var n = new CastExpr(LowerExpr(fromEnd.Operand), PrimType.USize) { Type = PrimType.USize };
                return new BinaryExpr("-", len, n) { Type = PrimType.USize };
            }

            default:
                return new CastExpr(LowerExpr(operand), PrimType.USize) { Type = PrimType.USize };
        }
    }

    // `new T[] { .. }` / `new[] { .. }` -> `vec![..]`; `new T[n]` -> `vec![default; n]`.
    private IrExpr LowerArrayCreation(ArrayTypeSyntax type, InitializerExpressionSyntax? init)
    {
        if (init is not null) return new ArrayInitExpr(init.Expressions.Select(LowerExpr).ToList());

        var elem = LowerType(_model.GetTypeInfo(type.ElementType).Type);
        var sizes = type.RankSpecifiers.Count > 0
            ? type.RankSpecifiers[0].Sizes
            : default;

        // Multi-dimensional `new double[r, c]` -> `vec![vec![0.0; c]; r]`.
        if (sizes.Count >= 2 && sizes.All(s => s is not OmittedArraySizeExpressionSyntax))
        {
            var nested = DefaultValueExpr(elem);
            for (var d = sizes.Count - 1; d >= 0; d--) nested = new ArrayRepeatExpr(nested, LowerExpr(sizes[d]));

            return nested;
        }

        var size = sizes.Count > 0 ? sizes[0] : null;
        var count = size is null or OmittedArraySizeExpressionSyntax ? new LiteralExpr("0") : LowerExpr(size);
        return new ArrayRepeatExpr(DefaultValueExpr(elem), count);
    }

    private static IrExpr DefaultValueExpr(RustType elem)
    {
        return elem switch
        {
            PrimType { Name: "f64" } => new LiteralExpr("0.0"),
            PrimType { Name: "bool" } => new LiteralExpr("false"),
            PrimType { Name: "char" } => new RawExpr("'\\0'"),
            PrimType => new LiteralExpr("0"),
            StringType => new RawExpr("String::new()"),
            // A delegate field is `Box<dyn Fn(..)>`, which has no `Default`. Emit a boxed no-op closure
            // placeholder (`Box::new(|_,_| Default::default())`) so the ctor's default-then-assign path
            // typechecks; the real closure overwrites it. Arg count matches so it satisfies the field type.
            DynFnType f => new RawExpr(
                $"Box::new(|{string.Join(", ", f.Params.Select((_, i) => $"_a{i}"))}| Default::default())"),
            _ => new RawExpr("Default::default()")
        };
    }

    // Expression-position `throw` -> `panic!` (its `!` type coerces to the expected type).
    private IrExpr LowerThrowExpr(ExpressionSyntax thrown, RustType t)
    {
        if (thrown is ObjectCreationExpressionSyntax oc)
        {
            var msg = oc.ArgumentList?.Arguments.FirstOrDefault()?.Expression;
            if (msg is LiteralExpressionSyntax mlit && mlit.IsKind(SyntaxKind.StringLiteralExpression))
                return new CallExpr("panic!", new IrExpr[] { new RawExpr(mlit.Token.Text) }) { Type = t };

            if (msg is null) return new CallExpr("panic!", new IrExpr[] { new RawExpr($"\"{oc.Type}\"") }) { Type = t };

            return new CallExpr("panic!", new[] { new RawExpr("\"{}\""), LowerExpr(msg) }) { Type = t };
        }

        return new CallExpr("panic!", new[] { new RawExpr("\"{}\""), LowerExpr(thrown) }) { Type = t };
    }

    // True for a `static X Prop { get; } = ...;` auto-property singleton — one that LowerPropertyMembers
    // routes to a module-level static named `{CLASS}_{PROP}`, so a read must use that qualified name.
    private static bool IsStaticSingletonProperty(IPropertySymbol p)
    {
        if (!p.IsStatic) return false;
        foreach (var r in p.DeclaringSyntaxReferences)
            if (r.GetSyntax() is PropertyDeclarationSyntax { Initializer: not null } pd
                && pd.AccessorList?.Accessors.All(a => a.Body is null && a.ExpressionBody is null) == true)
                return true;
        return false;
    }

    // True when `e` names a TYPE we don't generate, used as a static-member receiver. Resolved
    // BCL types (e.g. `DateTime`) bind to an `ITypeSymbol` with no source declaration; third-party
    // types we don't reference (SkiaSharp's `SKColors`/`SKRect`, `System.Numerics.Vector2`) don't
    // bind to anything, so a bare PascalCase identifier with no value symbol is treated as a type.
    // Enums are excluded (variant access is handled separately).
    private bool IsExternalStaticReceiver(ExpressionSyntax e, out string typeName)
    {
        typeName = "";
        var sym = _model.GetSymbolInfo(e).Symbol;        switch (sym)
        {
            case ITypeSymbol { TypeKind: not TypeKind.Enum } ts when ts.DeclaringSyntaxReferences.Length == 0:
                typeName = ts.Name;
                return true;
            case null when e is IdentifierNameSyntax { Identifier.Text: { Length: > 0 } id }
                           && char.IsUpper(id[0])
                           && _model.GetTypeInfo(e).Type is null or IErrorTypeSymbol:
                typeName = id;
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    ///     The bare Rust name of a type reference, dropping namespace/outer-type qualification and any
    ///     type-argument list. Nested types are emitted FLATTENED at the top level, so a C# reference
    ///     like <c>Outer&lt;T&gt;.Inner</c> must render as <c>Inner</c>; the whole text does not parse.
    /// </summary>
    private static string SimpleTypeName(TypeSyntax type) => type switch
    {
        QualifiedNameSyntax q => SimpleTypeName(q.Right),
        AliasQualifiedNameSyntax a => SimpleTypeName(a.Name),
        GenericNameSyntax g => g.Identifier.Text,
        SimpleNameSyntax s => s.Identifier.Text,
        _ => type.ToString()
    };

    // `int.MaxValue` etc. -> a Rust associated constant string, or null if unmapped.
    private static string? MapPredefinedConst(PredefinedTypeSyntax pt, string member)
    {
        // `string.Empty` -> an empty owned `String`.
        if (pt.Keyword.Text == "string" && member == "Empty") return "String::new()";
        var rust = PredefRust(pt);
        return member switch
        {
            "MaxValue" => $"{rust}::MAX",
            "MinValue" => $"{rust}::MIN",
            "Epsilon" => "f64::EPSILON",
            "PositiveInfinity" => "f64::INFINITY",
            "NegativeInfinity" => "f64::NEG_INFINITY",
            "NaN" => "f64::NAN",
            _ => null
        };
    }

    // The Rust primitive name for a C# predefined keyword (`int` -> `i32`).
    private static string PredefRust(PredefinedTypeSyntax pt)
    {
        return pt.Keyword.Text switch
        {
            "int" => "i32",
            "uint" => "u32",
            "long" => "i64",
            "ulong" => "u64",
            "short" => "i16",
            "ushort" => "u16",
            "byte" => "u8",
            "sbyte" => "i8",
            "float" => "f64",
            "double" => "f64",
            "decimal" => "f64",
            "char" => "char",
            "bool" => "bool",
            _ => "i32"
        };
    }

    // ---- assertions (NUnit / FluentAssertions) ----------------------------
}