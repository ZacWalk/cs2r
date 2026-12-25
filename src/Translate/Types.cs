using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace cs2r.Pipeline;

internal sealed partial class Translate
{
    // ---- Whole-program nullability facts ----
    // These predicates depend only on the compilation, not on which file is being lowered, but they are
    // reached from nearly every parameter/member reference and each one scans the whole compilation.
    // Uncached, that made lowering quadratic in project size. Shared across files and reset per run by
    // <see cref="ResetNullabilityFacts"/>.
    private static Dictionary<ISymbol, HashSet<int>>? NullArgumentOrdinals;

    private static readonly Dictionary<ISymbol, bool> NullableParameterCache = new(SymbolEqualityComparer.Default);
    private static readonly HashSet<ISymbol> NullableParameterInProgress = new(SymbolEqualityComparer.Default);
    private static readonly Dictionary<ISymbol, bool> ParameterObservedNullCache = new(SymbolEqualityComparer.Default);
    private static readonly Dictionary<ISymbol, RustType> InterfaceParameterTypeCache =
        new(SymbolEqualityComparer.Default);
    private static readonly Dictionary<ISymbol, bool> NullableMemberCache = new(SymbolEqualityComparer.Default);
    private static ObservedNullFacts? ObservedNullIndex;
    private static Dictionary<ISymbol, List<INamedTypeSymbol>>? SourceTypesImplementing;
    private static HashSet<string>? ArityOverloadedTypeNames;

    /// <summary>Drops the cached whole-program nullability facts; symbols are compilation-scoped.</summary>
    public static void ResetNullabilityFacts()
    {
        NullArgumentOrdinals = null;
        ObservedNullIndex = null;
        SourceTypesImplementing = null;
        ArityOverloadedTypeNames = null;
        NullableParameterCache.Clear();
        NullableParameterInProgress.Clear();
        ParameterObservedNullCache.Clear();
        InterfaceParameterTypeCache.Clear();
        NullableMemberCache.Clear();
    }

    /// <summary>
    ///     The Rust name of a source-declared type. C# overloads type names by GENERIC ARITY
    ///     (<c>ValidationRule</c> and <c>ValidationRule&lt;TItem&gt;</c> are distinct types); Rust has no
    ///     such thing, so both landed on one name and redefined it (E0428, fatal to name resolution for
    ///     the whole crate). Only the names that actually clash are disambiguated, by appending the
    ///     arity, so ordinary generics keep their readable name.
    /// </summary>
    internal string TypeRustName(INamedTypeSymbol type)
    {
        if (type.Arity == 0) return type.Name;
        ArityOverloadedTypeNames ??= BuildArityOverloadedTypeNames();
        return ArityOverloadedTypeNames.Contains(type.Name) ? $"{type.Name}{type.Arity}" : type.Name;
    }

    private HashSet<string> BuildArityOverloadedTypeNames()
    {
        var arities = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        if (_compilation is not null)
            foreach (var ty in _compilation.GetSymbolsWithName(_ => true, SymbolFilter.Type)
                         .OfType<INamedTypeSymbol>())
            {
                if (ty.DeclaringSyntaxReferences.Length == 0) continue;
                if (!arities.TryGetValue(ty.Name, out var seen)) arities[ty.Name] = seen = new HashSet<int>();
                seen.Add(ty.Arity);
            }

        return arities.Where(kv => kv.Value.Count > 1).Select(kv => kv.Key)
            .ToHashSet(StringComparer.Ordinal);
    }

    private ITypeSymbol? TypeOf(ExpressionSyntax e)
    {
        var ti = _model.GetTypeInfo(e);
        return ti.ConvertedType ?? ti.Type;
    }

    private ITypeSymbol? TypeOf(TypeSyntax t)
    {
        return _model.GetTypeInfo(t).Type;
    }

    // Rust's `std::any::TypeId` models a `System.Type` identity token (see the `typeof` lowering).
    private const string TypeIdRustName = "std::any::TypeId";

    private RustType LowerType(ITypeSymbol? t)
    {
        if (t is null) return UnitType.Instance;

        // A raw pointer `T*` (unsafe / P/Invoke) -> Rust `*const T`. Only reached inside an unportable
        // method whose body is a `todo!()` stub, so the pointer is never dereferenced; it just has to be
        // a valid type in the (stubbed) signature.
        if (t is IPointerTypeSymbol ptr) return new PtrType(LowerType(ptr.PointedAtType), false) { CSharp = t };

        // Nullable value type `T?` (System.Nullable<T>) -> Option<T>.
        if (t is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullableValue)
            return new OptionType(LowerType(nullableValue.TypeArguments[0])) { CSharp = t };

        // Nullable reference type `T?` -> Option<T> (strings stay `String`).
        if (t.NullableAnnotation == NullableAnnotation.Annotated
            && t.IsReferenceType
            && t.SpecialType != SpecialType.System_String)
        {
            var inner = LowerType(t.WithNullableAnnotation(NullableAnnotation.NotAnnotated));

            // A self-recursive nullable field (`Node? next` inside `Node`) is infinitely sized
            // unless boxed: `Option<Box<Node>>`.
            if (inner is NamedType recursive && recursive.Name == _currentOwnerName) inner = new BoxType(recursive);

            return new OptionType(inner) { CSharp = t };
        }

        switch (t.SpecialType)
        {
            case SpecialType.System_Object: return new NamedType("Object") { CSharp = t };
            case SpecialType.System_Int32: return PrimType.I32 with { CSharp = t };
            case SpecialType.System_Int64: return PrimType.I64 with { CSharp = t };
            case SpecialType.System_UInt64: return PrimType.U64 with { CSharp = t };
            case SpecialType.System_Byte: return new PrimType("u8") { CSharp = t };
            case SpecialType.System_SByte: return new PrimType("i8") { CSharp = t };
            case SpecialType.System_Int16: return new PrimType("i16") { CSharp = t };
            case SpecialType.System_UInt16: return new PrimType("u16") { CSharp = t };
            case SpecialType.System_UInt32: return new PrimType("u32") { CSharp = t };
            case SpecialType.System_Double: return PrimType.F64 with { CSharp = t };
            case SpecialType.System_Single: return new PrimType("f32") { CSharp = t };
            case SpecialType.System_Decimal:
                const string decimalGap =
                    "numeric: System.Decimal is represented as f64 and is not exact";
                if (!Notes.Contains(decimalGap, StringComparer.Ordinal)) Notes.Add(decimalGap);
                return PrimType.F64 with { CSharp = t };
            case SpecialType.System_Boolean: return PrimType.Bool with { CSharp = t };
            case SpecialType.System_Char: return new PrimType("char") { CSharp = t };
            case SpecialType.System_String: return new StringType { CSharp = t };
            case SpecialType.System_Void: return UnitType.Instance;
        }

        // System.Text.StringBuilder is modelled as a growable Rust `String`.
        if (t is INamedTypeSymbol { Name: "StringBuilder", ContainingNamespace.Name: "Text" })
            return new StringType { CSharp = t };

        // System.Numerics.BigInteger -> Rust i128 (lossy: the corpus tests use small values;
        // true arbitrary precision would need a num-bigint dependency).
        if (t is INamedTypeSymbol { Name: "BigInteger" }) return new PrimType("i128") { CSharp = t };

        // Pointer-sized integers. `nint`/`nuint` are exactly Rust's `isize`/`usize`.
        if (t is INamedTypeSymbol { Name: "IntPtr" }) return new PrimType("isize") { CSharp = t };
        if (t is INamedTypeSymbol { Name: "UIntPtr" }) return new PrimType("usize") { CSharp = t };

        // The NON-generic sequence interfaces (`IEnumerable`, `ICollection`, `IList`) are the untyped
        // legacy forms; their generic counterparts already lower to `Vec<T>`, so element type `Object`.
        if (t is INamedTypeSymbol { IsGenericType: false, Name: "IEnumerable" or "ICollection" or "IList" }
            && t.ContainingNamespace?.ToDisplayString().StartsWith("System.Collections", StringComparison.Ordinal)
            == true)
            return new VecType(new NamedType("Object")) { CSharp = t };

        // Async is lowered to blocking/sync code, so the awaitable wrappers are erased: a non-generic
        // `Task`/`ValueTask` is unit (a `void` async method); `Task<T>`/`ValueTask<T>` unwraps to `T`.
        if (t is INamedTypeSymbol { Name: "Task" or "ValueTask", IsGenericType: false }) return UnitType.Instance;
        if (t is INamedTypeSymbol { Name: "Task" or "ValueTask", IsGenericType: true } awaitable)
            return LowerType(awaitable.TypeArguments[0]);

        // NUnit's `Randomizer` (test helper from `Randomizer.CreateRandomizer()`) is modelled as the
        // prelude `Random` PRNG; its `Next`/`NextDouble` API maps 1:1 (see TryMapRandom).
        if (t is INamedTypeSymbol { Name: "Randomizer" }) return new NamedType("Random") { CSharp = t };

        if (t is IArrayTypeSymbol arr)
        {
            // Multi-dimensional arrays (`double[,]`) become nested Vecs (`Vec<Vec<f64>>`); the inner
            // dimensions wrap the element type, the outermost carries the C# type.
            var inner = LowerType(arr.ElementType);
            for (var r = 1; r < arr.Rank; r++) inner = new VecType(inner);

            return new VecType(inner) { CSharp = t };
        }

        // A C# tuple type `(int, string)` -> a Rust tuple type `(i32, String)`.
        if (t is INamedTypeSymbol { IsTupleType: true } tuple)
            return new TupleType(tuple.TupleElements.Select(e => LowerType(e.Type)).ToList()) { CSharp = t };

        // A C# anonymous type `new { A = x, B = y }` -> a Rust tuple `(Tx, Ty)`, fields positional in
        // declaration order. Member access `v.A`/`v.B` lowers to `.0`/`.1` by the same ordinal.
        if (t is INamedTypeSymbol { IsAnonymousType: true } anon)
            return new TupleType(anon.GetMembers().OfType<IPropertySymbol>()
                .Select(p => LowerType(p.Type)).ToList()) { CSharp = t };

        if (t is INamedTypeSymbol { TypeKind: TypeKind.Delegate, DelegateInvokeMethod: { } } delegateType)
            return new DynFnType(
                delegateType.DelegateInvokeMethod.Parameters.Select(parameter => LowerType(parameter.Type)).ToList(),
                LowerType(delegateType.DelegateInvokeMethod.ReturnType)) { CSharp = t };

        if (t is INamedTypeSymbol named && named.IsGenericType)
        {
            var defName = named.ConstructedFrom.Name;

            // The BCL `Tuple<...>` / `ValueTuple<...>` generics -> a Rust tuple type `(T1, T2, ..)`.
            // `KeyValuePair<K,V>` is the same shape, and is what iterating a `HashMap` already yields.
            if (defName is "Tuple" or "ValueTuple" or "KeyValuePair")
                return new TupleType(named.TypeArguments.Select(LowerType).ToList()) { CSharp = t };

            // BCL collections map to idiomatic Rust containers. A `Stack<T>` is a `Vec<T>` (LIFO via
            // push/pop at the end); a `Queue<T>` is a `VecDeque<T>`; a `HashSet<T>` is a `HashSet<T>`.
            if (defName is "List" or "IList" or "IEnumerable" or "ICollection" or "IReadOnlyList"
                or "Stack" or "IReadOnlyCollection" or "ReadOnlyCollection" or "Collection"
                or "IOrderedEnumerable" or "IGrouping")
                return new VecType(LowerType(named.TypeArguments[^1])) { CSharp = t };

            if (defName is "Queue")
                return new NamedType("VecDeque")
                    { CSharp = t, TypeArgs = new List<RustType> { LowerType(named.TypeArguments[0]) } };

            if (defName is "HashSet" or "ISet")
                return new NamedType("HashSet")
                    { CSharp = t, TypeArgs = new List<RustType> { LowerType(named.TypeArguments[0]) } };

            if (defName is "Dictionary" or "IDictionary" or "IReadOnlyDictionary")
            {
                if (named.TypeArguments[0].SpecialType == SpecialType.System_String
                    && named.TypeArguments[1].SpecialType == SpecialType.System_Object)
                    return new NamedType("ObjectMap") { CSharp = t };

                if (named.TypeArguments[0].SpecialType == SpecialType.System_String
                    && named.TypeArguments[1] is INamedTypeSymbol { ConstructedFrom.Name: "List" } list
                    && list.TypeArguments[0].SpecialType == SpecialType.System_String)
                    return new NamedType("StringListMap") { CSharp = t };

                return new NamedType("HashMap")
                {
                    CSharp = t,
                    TypeArgs = new List<RustType>
                        { LowerType(named.TypeArguments[0]), LowerType(named.TypeArguments[1]) }
                };
            }

            if (defName is "LinkedList")
                return new NamedType("VecDeque")
                    { CSharp = t, TypeArgs = new List<RustType> { LowerType(named.TypeArguments[0]) } };

            // C# delegates -> Rust closure traits. `Func<A.., R>`: last type arg is the return, the
            // rest are params. `Action<A..>`: all are params, returns unit. `Predicate<A>`: `Fn(A) -> bool`.
            if (defName is "Func")
            {
                var fnArgs = named.TypeArguments.Select(LowerType).ToList();
                return new DynFnType(fnArgs.Take(fnArgs.Count - 1).ToList(), fnArgs[fnArgs.Count - 1]) { CSharp = t };
            }

            if (defName is "Action")
                return new DynFnType(named.TypeArguments.Select(LowerType).ToList(), UnitType.Instance) { CSharp = t };

            if (defName is "Predicate")
                return new DynFnType(new List<RustType> { LowerType(named.TypeArguments[0]) }, PrimType.Bool)
                    { CSharp = t };

            // The BCL abstract classes `Comparer<T>` / `EqualityComparer<T>` (used as stored-comparer
            // field/param types) lower to the SAME boxed trait object as their interface, matching the
            // `Comparer<T>.Default` -> `Box::new(DefaultComparer)` value mapping (the prelude defines the
            // `IComparer`/`IEqualityComparer` traits + a `DefaultComparer`).
            if (defName is "Comparer")
                return new DynTraitType("IComparer", named.TypeArguments.Select(LowerType).ToList()) { CSharp = t };
            if (defName is "EqualityComparer")
                return new DynTraitType("IEqualityComparer", named.TypeArguments.Select(LowerType).ToList())
                    { CSharp = t };

            // A generic interface used as a value type -> a boxed trait object (`Box<dyn IComparer<T>>`).
            if (named.TypeKind == TypeKind.Interface)
                return new DynTraitType(TypeRustName(named), named.TypeArguments.Select(LowerType).ToList())
                    { CSharp = t };

            // A user generic type (`Node<T>`) keeps its type arguments.
            return new NamedType(TypeRustName(named))
            {
                CSharp = t,
                TypeArgs = named.TypeArguments.Select(LowerType).ToList()
            };
        }

        // A non-generic interface used as a value type -> a boxed trait object (`Box<dyn IGraph>`).
        if (t.TypeKind == TypeKind.Interface)
        {
            NoteIfUnmappedExternalType(t);
            return new DynTraitType(t.Name, Array.Empty<RustType>()) { CSharp = t };
        }

        // An abstract class that LOWERS TO A TRAIT is a trait in type position too, so it needs the same
        // boxed-trait-object treatment as an interface. Emitting the bare name is rustc E0782 ("expected
        // a type, found a trait").
        if (t is INamedTypeSymbol abstractBase && IsTraitAbstractBase(abstractBase))
            return new DynTraitType(abstractBase.Name, Array.Empty<RustType>()) { CSharp = t };
        // A BCL enum used in type position (e.g. a `DayOfWeek` param): synthesize a Rust enum for it
        // (its members are constants) so the type name resolves. User enums have source declarations and
        // are emitted normally; this only fires for enums with no `DeclaringSyntaxReferences`.
        if (t is INamedTypeSymbol { TypeKind: TypeKind.Enum, DeclaringSyntaxReferences.Length: 0 } bclEnumType)
            return new NamedType(SynthesizeBclEnum(bclEnumType)) { CSharp = t };

        // `System.Type` -> Rust's `std::any::TypeId` (the identity token; see the `typeof` lowering).
        if (t is INamedTypeSymbol { Name: "Type", ContainingNamespace.Name: "System" })
            return new NamedType(TypeIdRustName) { CSharp = t };

        // A source-less BCL exception used as a VALUE (`NotImplementedException Foo()`) becomes the
        // prelude `Exception`, which carries the message. Throwing still goes through the `Error` enum.
        if (t is INamedTypeSymbol { DeclaringSyntaxReferences.Length: 0 } bclException
            && bclException.Name.EndsWith("Exception", StringComparison.Ordinal))
            return new NamedType("Exception") { CSharp = t };

        NoteIfUnmappedExternalType(t);
        return new NamedType(t.Name) { CSharp = t };
    }

    /// <summary>
    /// A type we neither generate nor shim still has to render as SOMETHING in a signature or field, so
    /// its name is emitted verbatim — but it is recorded as a candidate gap. Without this a file could
    /// report zero gaps while referencing a type that does not exist in the crate (rustc E0412/E0405).
    /// <para>
    /// It is only a CANDIDATE because <c>LowerType</c> also runs on receiver positions that never reach
    /// the output (<c>Array</c> in a mapped <c>Array.Copy</c> call, say). <see cref="Converter"/>
    /// promotes a candidate to a real note only once the name appears in the rendered Rust.
    /// </para>
    /// </summary>
    private void NoteIfUnmappedExternalType(ITypeSymbol t)
    {
        if (t.TypeKind is TypeKind.TypeParameter or TypeKind.Error) return;
        if (t.DeclaringSyntaxReferences.Length > 0) return; // declared in the converted sources
        if (PreludeShimTypes.Contains(t.Name)) return;
        UnmappedTypeCandidates.Add(t.Name);
    }

    // C# implicitly lifts a non-null value into a nullable slot; Rust needs an explicit `Some(..)`.
    private static IrExpr OptionCoerce(RustType targetType, IrExpr value)
    {
        if (targetType is OptionType && value is CondExpr conditional)
            return conditional with
            {
                Then = OptionCoerce(targetType, conditional.Then),
                Else = OptionCoerce(targetType, conditional.Else),
                Type = targetType
            };

        if (targetType is OptionType opt && value.Type is not OptionType && value is not LiteralExpr { Text: "None" })
        {
            // A self-recursive nullable field is `Option<Box<T>>`; the payload must be boxed too.
            var payload = opt.Inner is BoxType
                ? new CallExpr("Box::new", new List<IrExpr> { value }) { Type = opt.Inner }
                : value;
            return new CallExpr("Some", new List<IrExpr> { payload }) { Type = targetType };
        }

        return value;
    }

    private static bool IsObjectType(RustType type) => type is NamedType { Name: "Object" };

    private static IrExpr ObjectCoerce(RustType targetType, IrExpr value)
    {
        if (!IsObjectType(targetType) || IsObjectType(value.Type)) return value;
        return new CallExpr("Object::from", new List<IrExpr> { value }) { Type = targetType };
    }

    private static List<IrStmt> CoerceReturns(IReadOnlyList<IrStmt> body, RustType returnType) =>
        body.Select(stmt => CoerceReturn(stmt, returnType)).ToList();

    private static IrStmt CoerceReturn(IrStmt stmt, RustType returnType) => stmt switch
    {
        ReturnStmt { Value: { } value } ret => ret with
        {
            Value = ObjectCoerce(returnType, OptionCoerce(returnType, value))
        },
        IfStmt conditional => conditional with
        {
            Then = CoerceReturns(conditional.Then, returnType),
            Else = conditional.Else is null ? null : CoerceReturns(conditional.Else, returnType)
        },
        WhileStmt loop => loop with { Body = CoerceReturns(loop.Body, returnType) },
        ForRangeStmt loop => loop with { Body = CoerceReturns(loop.Body, returnType) },
        ForEachStmt loop => loop with { Body = CoerceReturns(loop.Body, returnType) },
        BlockStmt block => block with { Stmts = CoerceReturns(block.Stmts, returnType) },
        _ => stmt
    };

    // Reading a member or calling a method *through* a nullable field needs the Option unwrapped
    // first: `opt.as_ref().unwrap().<member>`. A recursive `Box<T>` payload derefs transparently.
    private static IrExpr UnwrapIfOption(IrExpr receiver)
    {
        if (receiver.Type is OptionType opt)
        {
            var asRef = new MethodCallExpr(receiver, "as_ref", Array.Empty<IrExpr>(), null) { Type = opt.Inner };
            return new MethodCallExpr(asRef, "unwrap", Array.Empty<IrExpr>(), null) { Type = opt.Inner };
        }

        return receiver;
    }

    private static IrExpr UnwrapMutableIfOption(IrExpr receiver)
    {
        if (receiver.Type is OptionType opt)
        {
            var asMut = new MethodCallExpr(receiver, "as_mut", Array.Empty<IrExpr>(), null) { Type = opt.Inner };
            return new MethodCallExpr(asMut, "unwrap", Array.Empty<IrExpr>(), null) { Type = opt.Inner };
        }

        return receiver;
    }

    // The DECLARED type of a field/property, reconciling it with the flow-narrowed type C# reports at
    // the use site. The DECLARED nullability is authoritative for whether the Rust type is `Option<..>`:
    //  - declared nullable -> keep `Option<..>` even when flow-analysis narrowed it away (e.g. `this.next`
    //    reads as `Node` after an `is null` guard, but the Rust field is still `Option<Box<Node>>`);
    //  - declared non-nullable but flow-analysis ADDED a spurious `Option` (e.g. a not-yet-assigned
    //    reference field read inside its own constructor is "maybe-null" by flow state) -> drop it, so
    //    the use-site type matches the non-`Option` field declaration (avoids a `Some(..)` mismatch).
    private RustType DeclaredOptionType(ISymbol? sym, RustType narrowed)
    {
        var declared = sym switch
        {
            IFieldSymbol f => f.Type,
            IPropertySymbol p => p.Type,
            _ => null
        };
        if (declared is null) return narrowed;
        var declaredType = LowerType(declared);
        if (declaredType is OptionType opt) return opt;
        // A nullable-oblivious reference member assigned `null` (#nullable disable) is modeled `Option<T>`.
        if (declaredType is not OptionType && IsNullableModeledMember(sym!)) return new OptionType(declaredType);
        return narrowed is OptionType ? declaredType : narrowed;
    }

    // The declared return type of a method/computed property, including nullable-oblivious source
    // that explicitly returns `null`. Roslyn reports those legacy signatures as plain `string`/`T`,
    // so declarations and every call/read must agree on an `Option<T>` Rust type.
    private RustType DeclaredReturnType(ISymbol? sym, RustType lowered)
    {
        var declared = sym switch
        {
            IMethodSymbol m => m.ReturnType,
            IPropertySymbol p => p.Type,
            _ => null
        };
        if (declared is null || !declared.IsReferenceType || lowered is OptionType) return lowered;

        if (declared.NullableAnnotation == NullableAnnotation.Annotated || ReturnsNullLiteral(sym!))
            return new OptionType(lowered);

        return lowered;
    }

    private static bool ReturnsNullLiteral(ISymbol sym)
    {
        foreach (var syntaxRef in sym.DeclaringSyntaxReferences)
        {
            var syntax = syntaxRef.GetSyntax();
            if (syntax is MethodDeclarationSyntax method)
            {
                if (method.ExpressionBody?.Expression.IsKind(SyntaxKind.NullLiteralExpression) == true
                    || method.Body?.DescendantNodes().OfType<ReturnStatementSyntax>()
                        .Any(r => r.Expression?.IsKind(SyntaxKind.NullLiteralExpression) == true) == true)
                    return true;
            }
            else if (syntax is PropertyDeclarationSyntax property)
            {
                if (property.ExpressionBody?.Expression.IsKind(SyntaxKind.NullLiteralExpression) == true)
                    return true;
                var getter = property.AccessorList?.Accessors
                    .FirstOrDefault(a => a.Keyword.IsKind(SyntaxKind.GetKeyword));
                if (getter?.ExpressionBody?.Expression.IsKind(SyntaxKind.NullLiteralExpression) == true
                    || getter?.Body?.DescendantNodes().OfType<ReturnStatementSyntax>()
                        .Any(r => r.Expression?.IsKind(SyntaxKind.NullLiteralExpression) == true) == true)
                    return true;
            }
        }

        return false;
    }

    private bool IsNullableModeledParameter(IParameterSymbol parameter)
    {
        // Whole-program and independent of which file is being lowered, but reached from essentially
        // every parameter reference — and it fans out into full-compilation scans. Memoize, and treat a
        // cycle (out-param forwarding that loops) as "not yet proven nullable" rather than recursing
        // forever.
        if (NullableParameterCache.TryGetValue(parameter, out var cached)) return cached;
        if (!NullableParameterInProgress.Add(parameter)) return false;
        try
        {
            var computed = ComputeNullableModeledParameter(parameter);
            NullableParameterCache[parameter] = computed;
            return computed;
        }
        finally
        {
            NullableParameterInProgress.Remove(parameter);
        }
    }

    private bool ComputeNullableModeledParameter(IParameterSymbol parameter)
    {
        if (!parameter.Type.IsReferenceType) return false;
        if (parameter.NullableAnnotation == NullableAnnotation.Annotated) return true;
        if (parameter.HasExplicitDefaultValue && parameter.ExplicitDefaultValue is null) return true;
        if (ParameterPassedNull(parameter)) return true;

        foreach (var syntaxRef in parameter.ContainingSymbol.DeclaringSyntaxReferences)
            if (syntaxRef.GetSyntax() is BaseMethodDeclarationSyntax method
                && (method.DescendantNodes().OfType<AssignmentExpressionSyntax>().Any(assignment =>
                        assignment.Right.DescendantNodesAndSelf()
                            .Any(node => node.IsKind(SyntaxKind.NullLiteralExpression))
                        && assignment.Left is IdentifierNameSyntax id
                        && id.Identifier.Text == parameter.Name)
                    || method.DescendantNodes().OfType<BinaryExpressionSyntax>().Any(binary =>
                                                binary.IsKind(SyntaxKind.CoalesceExpression)
                                                        ? binary.Left is IdentifierNameSyntax coalesced
                                                            && coalesced.Identifier.Text == parameter.Name
                                                        : binary.IsKind(SyntaxKind.EqualsExpression) || binary.IsKind(SyntaxKind.NotEqualsExpression)
                                                                ? IsNullComparisonOperand(binary.Left, binary.Right, parameter.Name)
                                                                    || IsNullComparisonOperand(binary.Right, binary.Left, parameter.Name)
                                                                : false)))
                return true;

        foreach (var syntaxRef in parameter.ContainingSymbol.DeclaringSyntaxReferences)
        {
            if (syntaxRef.GetSyntax() is not BaseMethodDeclarationSyntax method) continue;
            var model = method.SyntaxTree == _model.SyntaxTree
                ? _model
                : _compilation?.GetSemanticModel(method.SyntaxTree);
            if (model is null) continue;
            foreach (var invocation in method.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol target) continue;
                for (var index = 0; index < invocation.ArgumentList.Arguments.Count
                                    && index < target.Parameters.Length; index++)
                {
                    var argument = invocation.ArgumentList.Arguments[index];
                    if (argument.RefKindKeyword.Kind() is not (SyntaxKind.OutKeyword or SyntaxKind.RefKeyword)
                        || model.GetSymbolInfo(argument.Expression).Symbol is not IParameterSymbol source
                        || !SymbolEqualityComparer.Default.Equals(source, parameter))
                        continue;
                    var destination = target.Parameters[index];
                    if (!SymbolEqualityComparer.Default.Equals(destination, parameter)
                        && (IsNullableModeledParameter(destination)
                            || destination.ContainingSymbol.ContainingType.TypeKind == TypeKind.Interface
                            && InterfaceParameterType(destination) is OptionType))
                        return true;
                }
            }
        }

        return false;
    }

    private bool ParameterPassedNull(IParameterSymbol parameter)
    {
        if (_compilation is null) return false;
        NullArgumentOrdinals ??= BuildNullArgumentOrdinals(_compilation);
        return NullArgumentOrdinals.TryGetValue(parameter.ContainingSymbol.OriginalDefinition, out var ordinals)
               && ordinals.Contains(parameter.Ordinal);
    }

    // One pass over the whole compilation recording, per callee, which argument positions are ever
    // given a `null` literal. Previously this scan ran ONCE PER PARAMETER, which made lowering
    // quadratic in project size (111 files spent ~340 s here; now the scan happens once).
    private static Dictionary<ISymbol, HashSet<int>> BuildNullArgumentOrdinals(CSharpCompilation compilation)
    {
        var map = new Dictionary<ISymbol, HashSet<int>>(SymbolEqualityComparer.Default);
        foreach (var tree in compilation.SyntaxTrees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var node in tree.GetRoot().DescendantNodes())
            {
                IMethodSymbol? target;
                SeparatedSyntaxList<ArgumentSyntax> arguments;
                switch (node)
                {
                    case InvocationExpressionSyntax invocation:
                        arguments = invocation.ArgumentList.Arguments;
                        if (!arguments.Any(a => a.Expression.IsKind(SyntaxKind.NullLiteralExpression))) continue;
                        target = model.GetSymbolInfo(invocation).Symbol as IMethodSymbol;
                        break;
                    case ObjectCreationExpressionSyntax creation when creation.ArgumentList is not null:
                        arguments = creation.ArgumentList.Arguments;
                        if (!arguments.Any(a => a.Expression.IsKind(SyntaxKind.NullLiteralExpression))) continue;
                        target = model.GetSymbolInfo(creation).Symbol as IMethodSymbol;
                        break;
                    case ConstructorInitializerSyntax initializer:
                        arguments = initializer.ArgumentList.Arguments;
                        if (!arguments.Any(a => a.Expression.IsKind(SyntaxKind.NullLiteralExpression))) continue;
                        target = model.GetSymbolInfo(initializer).Symbol as IMethodSymbol;
                        break;
                    default:
                        continue;
                }

                if (target is null) continue;
                for (var i = 0; i < arguments.Count; i++)
                {
                    if (!arguments[i].Expression.IsKind(SyntaxKind.NullLiteralExpression)) continue;
                    if (!map.TryGetValue(target.OriginalDefinition, out var ordinals))
                        map[target.OriginalDefinition] = ordinals = new HashSet<int>();
                    ordinals.Add(i);
                }
            }
        }

        return map;
    }

    private static bool IsNullComparisonOperand(ExpressionSyntax candidate, ExpressionSyntax other, string name) =>
        candidate is IdentifierNameSyntax id && id.Identifier.Text == name
        && other.IsKind(SyntaxKind.NullLiteralExpression);

    private RustType DeclaredParameterType(IParameterSymbol? parameter, RustType lowered)
    {
        if (parameter is not null && lowered is not OptionType && IsNullableModeledParameter(parameter))
            return new OptionType(lowered);
        return lowered;
    }

    private RustType InterfaceParameterType(IParameterSymbol parameter)
    {
        if (InterfaceParameterTypeCache.TryGetValue(parameter, out var cached)) return cached;
        var computed = ComputeInterfaceParameterType(parameter);
        InterfaceParameterTypeCache[parameter] = computed;
        return computed;
    }

    private RustType ComputeInterfaceParameterType(IParameterSymbol parameter)
    {
        var lowered = DeclaredParameterType(parameter, LowerType(parameter.Type));
        if (lowered is OptionType || _compilation is null) return lowered;

        // Only types that actually implement the declaring interface can supply an implementation, so
        // walk those rather than every type in the compilation (which is O(types) per parameter).
        var iface = parameter.ContainingSymbol.ContainingType;
        SourceTypesImplementing ??= BuildSourceTypesImplementing();
        if (!SourceTypesImplementing.TryGetValue(iface.OriginalDefinition, out var implementers)) return lowered;

        foreach (var type in implementers)
        {
            if (type.FindImplementationForInterfaceMember(parameter.ContainingSymbol) is not IMethodSymbol method)
                continue;
            if (parameter.Ordinal < method.Parameters.Length
                && IsNullableModeledParameter(method.Parameters[parameter.Ordinal]))
                return new OptionType(lowered);
        }

        return lowered;
    }

    // interface -> the source-declared types implementing it, built once from the declared types.
    private Dictionary<ISymbol, List<INamedTypeSymbol>> BuildSourceTypesImplementing()
    {
        var map = new Dictionary<ISymbol, List<INamedTypeSymbol>>(SymbolEqualityComparer.Default);
        if (_compilation is null) return map;

        foreach (var type in _compilation.GetSymbolsWithName(_ => true, SymbolFilter.Type)
                     .OfType<INamedTypeSymbol>())
        {
            if (type.DeclaringSyntaxReferences.Length == 0) continue;
            foreach (var iface in type.AllInterfaces)
            {
                if (!map.TryGetValue(iface.OriginalDefinition, out var list))
                    map[iface.OriginalDefinition] = list = new List<INamedTypeSymbol>();
                list.Add(type);
            }
        }

        return map;
    }

    // True for a reference-type field/property whose nullable-oblivious source either explicitly assigns
    // `null`, or leaves it implicitly default-null and observes that state in a null comparison. Such a
    // member is modeled `Option<T>` uniformly at its declaration and every access. Cached.
    private bool IsNullableModeledMember(ISymbol? sym)
    {
        var declared = sym switch
        {
            IFieldSymbol f => f.Type,
            IPropertySymbol p => p.Type,
            _ => null
        };
        if (declared is null || declared.IsValueType) return false;
        if (LowerType(declared) is OptionType) return false; // already nullable-annotated

        if (NullableMemberCache.TryGetValue(sym!, out var cached)) return cached;

        var result = false;
        var refs = sym!.ContainingType?.DeclaringSyntaxReferences;
        if (refs is not null)
            foreach (var r in refs)
                if (r.GetSyntax() is TypeDeclarationSyntax td)
                {
                    var assigned = MemberAssignedNull(td, sym.Name);
                    var implicitNull = MemberImplicitlyNull(td, sym.Name);
                    var observed = MemberObservedNull(sym);
                    if (assigned || MemberAssignedNullableParameter(td, sym) || implicitNull && observed)
                    {
                        result = true;
                        break;
                    }
                }

        NullableMemberCache[sym] = result;
        return result;
    }

    // True if `member` is assigned the `null` literal anywhere in the class.
    private static bool MemberAssignedNull(TypeDeclarationSyntax cls, string member)
    {
        foreach (var asn in cls.DescendantNodes().OfType<AssignmentExpressionSyntax>())
        {
            if (asn.OperatorToken.Text != "=" || !asn.Right.IsKind(SyntaxKind.NullLiteralExpression)) continue;
            var lhs = asn.Left switch
            {
                MemberAccessExpressionSyntax ma => ma.Name.Identifier.Text,
                IdentifierNameSyntax id => id.Identifier.Text,
                _ => null
            };
            if (lhs == member) return true;
        }

        return false;
    }

    private bool MemberAssignedNullableParameter(TypeDeclarationSyntax cls, ISymbol member)
    {
        var model = cls.SyntaxTree == _model.SyntaxTree
            ? _model
            : _compilation?.GetSemanticModel(cls.SyntaxTree);
        if (model is null) return false;
        foreach (var assignment in cls.DescendantNodes().OfType<AssignmentExpressionSyntax>())
        {
            var lhs = model.GetSymbolInfo(assignment.Left).Symbol;
            var rhs = model.GetSymbolInfo(assignment.Right).Symbol;
            if (SymbolEqualityComparer.Default.Equals(lhs?.OriginalDefinition, member.OriginalDefinition)
                && rhs is IParameterSymbol parameter && IsNullableModeledParameter(parameter)
                && !HasPrecedingThrowingNullGuard(assignment, parameter, model))
                return true;
        }

        return false;
    }

    private static bool HasPrecedingThrowingNullGuard(AssignmentExpressionSyntax assignment,
        IParameterSymbol parameter, SemanticModel model)
    {
        var statement = assignment.FirstAncestorOrSelf<StatementSyntax>();
        var block = statement?.Parent as BlockSyntax;
        if (statement is null || block is null) return false;
        var assignmentIndex = block.Statements.IndexOf(statement);
        for (var index = 0; index < assignmentIndex; index++)
        {
            if (block.Statements[index] is not IfStatementSyntax guard
                || !guard.Statement.DescendantNodesAndSelf().OfType<ThrowStatementSyntax>().Any())
                continue;
            foreach (var binary in guard.Condition.DescendantNodesAndSelf().OfType<BinaryExpressionSyntax>())
            {
                var candidate = binary.Left.IsKind(SyntaxKind.NullLiteralExpression) ? binary.Right
                    : binary.Right.IsKind(SyntaxKind.NullLiteralExpression) ? binary.Left
                    : null;
                if (candidate is not null && SymbolEqualityComparer.Default.Equals(
                        model.GetSymbolInfo(candidate).Symbol?.OriginalDefinition, parameter.OriginalDefinition))
                    return true;
            }
        }

        return false;
    }

    private static bool MemberImplicitlyNull(TypeDeclarationSyntax cls, string member)
    {
        var field = cls.Members.OfType<FieldDeclarationSyntax>()
            .SelectMany(f => f.Declaration.Variables)
            .FirstOrDefault(v => v.Identifier.Text == member);
        if (field is not null) return field.Initializer is null;

        var property = cls.Members.OfType<PropertyDeclarationSyntax>()
            .FirstOrDefault(p => p.Identifier.Text == member);
        return property is not null && IsAutoProperty(property) && property.Initializer is null;
    }

    private bool MemberObservedNull(ISymbol member)
    {
        ObservedNullIndex ??= BuildObservedNullIndex();
        if (ObservedNullIndex.Symbols.Contains(member.OriginalDefinition)) return true;
        return member.ContainingType is { } owner
               && ObservedNullIndex.MembersByType.TryGetValue(owner.OriginalDefinition, out var names)
               && names.Contains(member.Name);
    }

    /// <summary>
    /// Every member (or same-named member of the same type) that source anywhere compares against
    /// <c>null</c>, or passes to a parameter that is itself null-checked. Built in ONE pass; the
    /// per-member equivalent used to re-scan the whole compilation, which was quadratic on real
    /// projects.
    /// </summary>
    private sealed record ObservedNullFacts(
        HashSet<ISymbol> Symbols,
        Dictionary<ISymbol, HashSet<string>> MembersByType);

    private ObservedNullFacts BuildObservedNullIndex()
    {
        var facts = new ObservedNullFacts(
            new HashSet<ISymbol>(SymbolEqualityComparer.Default),
            new Dictionary<ISymbol, HashSet<string>>(SymbolEqualityComparer.Default));

        IEnumerable<SyntaxTree> trees = _compilation is null
            ? new[] { _model.SyntaxTree }
            : _compilation.SyntaxTrees;

        foreach (var tree in trees)
        {
            var model = tree == _model.SyntaxTree ? _model : _compilation!.GetSemanticModel(tree);
            foreach (var node in tree.GetRoot().DescendantNodes())
                switch (node)
                {
                    case BinaryExpressionSyntax bin
                        when bin.IsKind(SyntaxKind.EqualsExpression) || bin.IsKind(SyntaxKind.NotEqualsExpression):
                    {
                        var candidate = bin.Left.IsKind(SyntaxKind.NullLiteralExpression) ? bin.Right
                            : bin.Right.IsKind(SyntaxKind.NullLiteralExpression) ? bin.Left
                            : null;
                        if (candidate is not null) RecordObservedMember(candidate, model, facts);
                        break;
                    }

                    case InvocationExpressionSyntax invocation:
                    {
                        if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method) break;
                        var arguments = invocation.ArgumentList.Arguments;
                        for (var i = 0; i < arguments.Count && i < method.Parameters.Length; i++)
                            if (ParameterObservedNull(method.Parameters[i]))
                                RecordObservedMember(arguments[i].Expression, model, facts);
                        break;
                    }
                }
        }

        return facts;
    }

    // The recording half of the old ExpressionReferencesMember match: index the expression under both
    // the resolved symbol and the (containing type, member name) pair its fuzzy cases keyed on.
    private static void RecordObservedMember(ExpressionSyntax expression, SemanticModel model,
        ObservedNullFacts facts)
    {
        void AddByType(ISymbol? owner, string name)
        {
            if (owner is null) return;
            if (!facts.MembersByType.TryGetValue(owner.OriginalDefinition, out var names))
                facts.MembersByType[owner.OriginalDefinition] = names = new HashSet<string>(StringComparer.Ordinal);
            names.Add(name);
        }

        var observed = model.GetSymbolInfo(expression).Symbol;
        if (observed is null && expression is MemberAccessExpressionSyntax access)
            observed = model.GetSymbolInfo(access.Name).Symbol;
        if (observed is IMethodSymbol { AssociatedSymbol: { } associated }) observed = associated;

        if (observed is not null)
        {
            facts.Symbols.Add(observed.OriginalDefinition);
            if (observed is IFieldSymbol or IPropertySymbol) AddByType(observed.ContainingType, observed.Name);
        }

        if (expression is MemberAccessExpressionSyntax ma)
            AddByType(model.GetTypeInfo(ma.Expression).Type, ma.Name.Identifier.Text);
    }

    private bool ParameterObservedNull(IParameterSymbol parameter)
    {
        if (ParameterObservedNullCache.TryGetValue(parameter, out var cached)) return cached;
        var computed = ComputeParameterObservedNull(parameter);
        ParameterObservedNullCache[parameter] = computed;
        return computed;
    }

    private bool ComputeParameterObservedNull(IParameterSymbol parameter)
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

            foreach (var bin in method.DescendantNodes().OfType<BinaryExpressionSyntax>())
            {
                var candidate = bin.Left.IsKind(SyntaxKind.NullLiteralExpression) ? bin.Right
                    : bin.Right.IsKind(SyntaxKind.NullLiteralExpression) ? bin.Left
                    : null;
                if (candidate is not null && SymbolEqualityComparer.Default.Equals(
                        model.GetSymbolInfo(candidate).Symbol?.OriginalDefinition,
                        parameter.OriginalDefinition))
                    return true;
            }
        }

        return false;
    }

    // An auto-property (`{ get; set; }` / `{ get; }` / `{ get; init; }`) has accessors with no
    // bodies — it becomes a struct field. Anything else (expression- or block-bodied) is computed.
    private static bool IsAutoProperty(PropertyDeclarationSyntax prop)
    {
        return prop.ExpressionBody is null
               && prop.AccessorList is { } al
               && al.Accessors.All(a => a.Body is null && a.ExpressionBody is null);
    }

    private static bool IsComputedProperty(IPropertySymbol p)
    {
        // An interface property has no backing field (interfaces hold no state), so a read is always a
        // getter call (`recv.name()`), never a field access.
        if (p.ContainingType?.TypeKind == TypeKind.Interface) return true;

        // An abstract property has no backing field either — each derived class supplies the getter, so
        // a read is always a getter call (this is what makes `Area` inside a trait body -> `self.area()`).
        if (p.IsAbstract) return true;

        foreach (var r in p.DeclaringSyntaxReferences)
            if (r.GetSyntax() is PropertyDeclarationSyntax pd)
                return !IsAutoProperty(pd);

        return false;
    }

    // A property used as a value: an auto-property reads as a field, a computed property as a
    // zero-arg getter call (`self.name()` / `recv.name()`).
    private IrExpr LowerPropertyRef(IrExpr receiver, IPropertySymbol prop, string snake, RustType t)
    {
        // The prelude `MemoryStream` shim exposes `Length`/`Position` as METHODS (its buffer + cursor
        // live behind `Rc<RefCell>`), so a property READ maps to a call, not a field access.
        if (IsStreamProperty(prop, out var streamMethod))
            return new MethodCallExpr(receiver, streamMethod, Array.Empty<IrExpr>(), null) { Type = t };

        if (IsComputedProperty(prop))
        {
            // A lazy-iterator getter (`IEnumerable<T> Sequence { get { ..yield.. } }`) returns an
            // `impl Iterator<Item = T>`, not the `Vec` that `IEnumerable` otherwise maps to — keep the
            // iterator type so a chained `.Take(..)`/`.SequenceEqual(..)` passes through un-`.iter()`'d.
            var retTy = IsLazyIteratorGetter(prop, out var item)
                ? new ImplIteratorType(item)
                : DeclaredReturnType(prop, t);
            return new MethodCallExpr(receiver, snake, Array.Empty<IrExpr>(), prop.GetMethod) { Type = retTy };
        }

        return new FieldAccess(receiver, FieldRustName(prop, snake))
            { Type = DeclaredOptionType(prop, t) };
    }

    // The prelude `MemoryStream`/`Stream` shim's `Length`/`Position` are inherent METHODS. Returns the
    // Rust method name for a stream property (`length`/`position`), or false for anything else.
    private static bool IsStreamProperty(IPropertySymbol prop, out string method)
    {
        method = string.Empty;
        var owner = prop.ContainingType;
        if (owner is null || owner.DeclaringSyntaxReferences.Length > 0) return false; // external BCL only
        if (owner.Name is not ("MemoryStream" or "Stream")) return false;
        method = prop.Name switch { "Length" => "length", "Position" => "position", _ => string.Empty };
        return method.Length > 0;
    }

    // True if a property's getter is a Pattern-A infinite lazy sequence (`{ get { decls;
    // while(true) { pre; yield return E; post } } }`); `item` is its element type. Used both to emit
    // the `from_fn` getter and to type reference sites as `impl Iterator`.
    private bool IsLazyIteratorGetter(IPropertySymbol prop, out RustType item)
    {
        item = UnitType.Instance;
        foreach (var r in prop.DeclaringSyntaxReferences)
            if (r.GetSyntax() is PropertyDeclarationSyntax pd
                && TryMatchYieldSequenceProperty(pd, out _, out _, out _, out _, out _, out _, out _, out _, out _,
                    out _, out _, out _))
            {
                item = LowerType((prop.Type as INamedTypeSymbol)?.TypeArguments.FirstOrDefault());
                return true;
            }

        return false;
    }
}