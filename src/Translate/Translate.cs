using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace cs2r.Pipeline;

/// <summary>
///     Lowers C# declarations to the typed <see cref="IrModule" />. Types come from the
///     <see cref="SemanticModel" /> (including <c>ConvertedType</c>, which makes C#'s
///     implicit conversions explicit — the same benefit IOperation gives over raw syntax).
///     Unsupported constructs are recorded and emitted as <see cref="RawExpr" /> markers.
/// </summary>
internal sealed partial class Translate
{
    private const string CtorSelf = "__self";

    // ---- test porting (NUnit [Test]/[TestCase] -> Rust #[test]) ------------

    private static readonly string[] TestAttrNames = { "Test", "TestCase", "TestCaseSource", "Theory", "Fact" };

    private static readonly IReadOnlyDictionary<string, string> EmptyConstraints = new Dictionary<string, string>();

    // Capture names that are in scope AS `&`/`&mut` parameters of the hoisted fn currently being
    // lowered, so a (recursive) call passing them reborrows (`&mut *x`) instead of double-borrowing.
    private readonly HashSet<string> _activeCaptureRefs = new(StringComparer.Ordinal);

    // The whole-program compilation, used to fetch a base class's SemanticModel when flattening
    // inheritance across files. Null in contexts that never flatten (then flattening is a no-op).
    private readonly CSharpCompilation? _compilation;

    // Locals whose value is a lazy `impl Iterator` (from a `Sequence` getter / `.Take(..)`): an identifier
    // read of such a local must keep the iterator type so `LowerToIterator` passes it through unchanged
    // instead of wrapping it in `.iter()` (it is already an iterator, and `IEnumerable` otherwise -> Vec).
    private readonly Dictionary<string, RustType> _iterLocals = new(StringComparer.Ordinal);

    // Locals whose Rust type is `Option<T>` even though their C# type is a non-nullable reference
    // (a `T x = y as T;` cast result): null tests fold to `is_some`/`is_none` and member access unwraps.
    // Keyed by name because Roslyn may expose different flow symbols for the same local; cleared at each
    // method boundary so same-named locals in different methods cannot collide.
    private readonly Dictionary<string, RustType> _optionLocals = new(StringComparer.Ordinal);

    // Local-function hoisting: each C# local function is lifted to a STATIC associated fn of the
    // enclosing struct, with the enclosing locals/params it captures threaded as explicit parameters
    // (`&mut` for mutated, `&` for read-only reference types, by-value for read-only `Copy`). Keyed by
    // the local fn's symbol so both call sites (in the enclosing body) and recursive self-calls agree.
    private readonly Dictionary<IMethodSymbol, LocalFnInfo> _localFns =
        new(SymbolEqualityComparer.Default);

    // Expression-bodied, zero-parameter local fns that touch instance state (so they CAN'T be hoisted to a
    // static fn) are INLINED instead: each call site re-lowers the body expression in place, where the
    // enclosing locals/params it captures (and `self`) are naturally in scope. Keyed by the lf's symbol.
    private readonly Dictionary<IMethodSymbol, ExpressionSyntax> _inlineLocalFns =
        new(SymbolEqualityComparer.Default);

    // C# allows method/constructor OVERLOADING (same name, different signatures); Rust does not.
    // Overloaded members are renamed `name`, `name_2`, `name_3`, ... keyed by symbol so both the
    // definition and every (symbol-resolved) call site agree. Populated per type before its bodies lower.
    private readonly Dictionary<ISymbol, string> _overloadNames = new(SymbolEqualityComparer.Default);

    // Active switch-expression `var <id> when ..` bindings: `<id>` -> the (dup-safe) scrutinee IR,
    // so the arm's guard/value can reference the bound name (which aliases the scrutinee).
    private readonly Dictionary<string, IrExpr> _patternAliases = new(StringComparer.Ordinal);

    // Deref-bound `foreach` iteration variables (`for &b in &vec` over `Vec<u8>`): `<snake>` -> the
    // element type. A body read of such a var resolves to its converted (often widened) type via
    // `TypeOf`, but in Rust the binding is the owned ELEMENT (`u8`), so reads must carry the element
    // type — otherwise a compound assignment like `hash ^= b` (u64 ^= u8) misses the widening cast.
    private readonly Dictionary<string, RustType> _foreachVarTypes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _activeForeachVariables = new(StringComparer.Ordinal);

    // Snake-cased params of the current method that were de-nullabled to match a prelude comparer
    // trait (`IComparer<T>`/`IEqualityComparer<T>` take non-null `&T`/`T`, not `Option<T>`). A
    // `param is null` guard over one of these is dead code in Rust (the ref always exists), so the
    // pattern lowering folds it to `false` rather than emitting `is_none()` on a non-Option value.
    private readonly HashSet<string> _nonNullableParams = new(StringComparer.Ordinal);

    // While lowering an abstract-class-as-trait's default method bodies, the snake names of the base's
    // readonly fields. A read of one (`this.field`) is rewritten to the trait accessor call
    // `self.__field()` (a Rust trait can't touch struct fields directly). Empty otherwise.
    private readonly HashSet<string> _baseFieldAccessors = new(StringComparer.Ordinal);
    private readonly Dictionary<ISymbol, string> _fieldNames =
        new(SymbolEqualityComparer.Default);

    // Hoisted associated fns produced while lowering the current method, drained by the caller.
    private readonly List<IrFunction> _pendingHoisted = new();

    // While lowering a generic class, accumulates trait bounds required on its STRUCT type params by
    // slice ops on `T[]` fields (e.g. `Array.Copy` -> `T: Copy`, `Array.Clear` -> `T: Default + Clone`,
    // `Array.IndexOf` -> `T: PartialEq`). Applied to `st.TypeParams` after the class's methods lower.
    private readonly Dictionary<string, HashSet<string>> _pendingStructBounds = new(StringComparer.Ordinal);

    private int _chainTemp;
    private int _checkedContext;
    private int _placeTemp;

    // While lowering a non-trivial constructor body, `this`/fields resolve to this local
    // (`__self`) instead of `self`, since a Rust `new` is an associated function with no self.
    private string? _ctorSelf;

    // The name of the type currently being lowered. A nullable field of this same type is
    // self-recursive (`Node? next` inside `Node`) and must be boxed to have a finite size.
    private string? _currentOwnerName;

    private int _decompTemp;

    // NUnit test-fixture state for the test class currently being ported: field names that resolve
    // to fixture LOCALS (not `self.field`), the field initializers, and the [SetUp] body statements.
    private HashSet<string> _fixtureFields = new(StringComparer.Ordinal);
    private List<(string Snake, ExpressionSyntax Init)> _fixtureInits = new();
    private List<StatementSyntax> _fixtureSetup = new();

    // The semantic model for the syntax tree currently being lowered. Normally fixed for a Translate's
    // lifetime, but TEMPORARILY swapped to a base class's tree model during inheritance flattening
    // (base members live in another file → another tree → another model), then restored.
    private SemanticModel _model;

    // While lowering instance member bodies of a class with a primary constructor, a reference to a
    // CAPTURED primary-ctor param resolves to `self.<field>` (the synthesized hidden field) rather
    // than a bare param. Off while lowering the generated `new` (the params are in scope there).
    private bool _primaryCtorActive;

    private int _switchTemp;

    // Inside a `yield`-based method, the local Vec that accumulates yielded items (eager lowering:
    // `yield return x` -> `__yield.push(x)`, `yield break` -> `return __yield`). Null outside such a method.
    private string? _yieldVar;

    public Translate(SemanticModel model, CSharpCompilation? compilation = null)
    {
        _model = model;
        _compilation = compilation;
    }

    public bool Standalone { get; init; }
    public List<string> Notes { get; } = new();

    /// <summary>Constructs that convert but may behave differently at run time.</summary>
    public List<string> Warnings { get; } = new();

    /// <summary>Type names captured into a thread/Task boundary (Phase 4 fact).</summary>
    public HashSet<string> ThreadEscapingTypeNames { get; } = new();

    /// <summary>
    ///     BCL enums (no source declaration) referenced by the converted code, synthesized as Rust
    ///     enums (name -> IrEnum). Their member values are compile-time constants, so a faithful
    ///     translation is a plain C-like enum; emitted once into the crate prelude.
    /// </summary>
    public Dictionary<string, IrEnum> SynthesizedBclEnums { get; } = new(StringComparer.Ordinal);

    /// <summary>
    ///     Whole-program map: interface symbol -> the interface types values of it are downcast TO
    ///     (`x is IOther`). Its Rust trait then declares `as_iother` cross-cast methods that
    ///     implementers override. Set once by the Converter's pre-pass before lowering.
    /// </summary>
    public static Dictionary<INamedTypeSymbol, HashSet<INamedTypeSymbol>> DowncastPairs { get; set; }
        = new(SymbolEqualityComparer.Default);

    // Records a referenced BCL enum for synthesis and returns its (unchanged) type name. A BCL enum
    // has no `DeclaringSyntaxReferences`, so there is no generated Rust enum unless we synthesize one
    // from its members; the values are constants, so `EnumType::Member` is a faithful translation.
    private string SynthesizeBclEnum(INamedTypeSymbol enumType)
    {
        enumType = enumType.OriginalDefinition;
        var name = enumType.Name;
        if (!SynthesizedBclEnums.ContainsKey(name))
        {
            var variants = enumType.GetMembers()
                .OfType<IFieldSymbol>()
                .Where(f => f is { IsStatic: true, HasConstantValue: true })
                // Discriminants are omitted (a C-like enum): BCL enums may alias values, which Rust
                // rejects as duplicate discriminants, and every use here is equality/switch (value-agnostic).
                .Select(f => (f.Name, (string?)null))
                .ToList();
            if (variants.Count == 0) return name;
            SynthesizedBclEnums[name] = new IrEnum(name, variants) { Symbol = enumType };
        }

        return name;
    }

    // Assigns suffixed names to overloaded methods/constructors of a type (only when >1 share a name).
    private void AssignOverloadNames(TypeDeclarationSyntax type)
    {
        var groups = new Dictionary<string, List<IMethodSymbol>>();
        foreach (var member in type.Members)
        {
            var sym = member switch
            {
                MethodDeclarationSyntax md => _model.GetDeclaredSymbol(md),
                ConstructorDeclarationSyntax cd => _model.GetDeclaredSymbol(cd),
                _ => null
            };
            if (sym is null) continue;

            var baseName = sym.MethodKind == MethodKind.Constructor
                ? "new"
                : Naming.ToSnake(Naming.UnqualifiedMemberName(sym.Name));
            if (!groups.TryGetValue(baseName, out var list)) groups[baseName] = list = new List<IMethodSymbol>();

            list.Add(sym);
        }

        foreach (var (baseName, list) in groups)
        {
            if (list.Count <= 1) continue;

            // Assign suffixes in a DECLARATION-ORDER-INDEPENDENT order (by arity, then parameter type
            // names): an interface and its implementing class may declare the same overloads in different
            // orders, and both the trait method and the impl must pick the same `name`/`name_2` suffix.
            var ordered = list
                .OrderBy(m => m.Parameters.Length)
                .ThenBy(m => string.Join(",", m.Parameters.Select(p => p.Type.ToDisplayString())),
                    StringComparer.Ordinal)
                .ThenBy(m => m.Name, StringComparer.Ordinal)
                .ToList();
            for (var i = 0; i < ordered.Count; i++)
                _overloadNames[ordered[i]] = i == 0 ? baseName : $"{baseName}_{i + 1}";
        }
    }

    // The (possibly overload-suffixed) Rust name for a resolved method/constructor symbol.
    private string MethodName(ISymbol? sym, string fallback)
    {
        // Methods of a C# `static class` lower to FREE functions. Many unrelated classes share a
        // method name (`Calculate`, `Sort`, ...), so a bare Rust name collides across modules and a
        // cross-module caller would silently bind to the WRONG function through the prelude glob
        // (a same-named free function that won the prelude dedup race). Qualify every such free
        // function with its class name (`Factorial.Calculate` -> `factorial_calculate`) so the name
        // is unique crate-wide and the definition and every (possibly cross-file) call site agree
        // WITHOUT depending on which same-named function the prelude happened to re-export.
        if (sym is IMethodSymbol { MethodKind: MethodKind.Ordinary, ContainingType.IsStatic: true } ms
            && ms.ContainingType.TypeKind == TypeKind.Class)
            return StaticFreeFnName(ms);

        if (sym is null) return fallback;

        // Constructors are named deterministically from the symbol (like static free functions) rather
        // than via the per-FILE `_overloadNames` map: a `new MailboxId(..)` call in one file must pick
        // the same `new`/`new_2`/.. suffix that `MailboxId.cs`'s definition did, but that file's overload
        // map isn't visible here. Both definition and call site route through this, so they always agree.
        if (sym is IMethodSymbol { MethodKind: MethodKind.Constructor } ctor)
            return CtorOverloadName(ctor);

        if (_overloadNames.TryGetValue(sym, out var n)) return n;
        // A call site on a CONSTRUCTED generic type (`new ArrayBasedStack<int>(item)`) resolves to the
        // constructed ctor symbol, but the overload name was registered under the ORIGINAL definition
        // (`ArrayBasedStack<T>..ctor(T)`); `SymbolEqualityComparer.Default` treats them as distinct, so
        // the direct lookup misses and the call would wrongly bind to the 0-arg `new`. Retry on the
        // original definition (a no-op for non-generic symbols, where it equals `sym`).
        if (!SymbolEqualityComparer.Default.Equals(sym, sym.OriginalDefinition)
            && _overloadNames.TryGetValue(sym.OriginalDefinition, out var nDef))
            return nDef;
        if (sym is IMethodSymbol { MethodKind: MethodKind.Ordinary } method
            && method.ContainingType.DeclaringSyntaxReferences.Length > 0)
            return SourceMethodOverloadName(method);
        return fallback;
    }

    private static string SourceMethodOverloadName(IMethodSymbol method)
    {
        var definition = method.OriginalDefinition;
        var baseName = Naming.ToSnake(Naming.UnqualifiedMemberName(definition.Name));
        var overloads = definition.ContainingType.GetMembers()
            .OfType<IMethodSymbol>()
            .Where(candidate => candidate.MethodKind == MethodKind.Ordinary
                && Naming.ToSnake(Naming.UnqualifiedMemberName(candidate.Name)) == baseName)
            .OrderBy(candidate => candidate.Parameters.Length)
            .ThenBy(candidate => string.Join(",", candidate.Parameters.Select(
                parameter => parameter.Type.ToDisplayString())), StringComparer.Ordinal)
            .ThenBy(candidate => candidate.Name, StringComparer.Ordinal)
            .ToList();
        if (overloads.Count <= 1) return baseName;
        var index = overloads.FindIndex(candidate => SymbolEqualityComparer.Default.Equals(
            candidate.OriginalDefinition, definition));
        return index <= 0 ? baseName : $"{baseName}_{index + 1}";
    }

    // The (possibly overload-suffixed) Rust name for a constructor, computed from the symbol alone so
    // the definition and every (possibly cross-file) `new T(..)` call site agree. Instance constructors
    // are ordered by declaration (matching AssignOverloadNames): `new`, `new_2`, `new_3`, ...
    private static string CtorOverloadName(IMethodSymbol ctor)
    {
        var def = ctor.OriginalDefinition;
        // External BCL types (no source) map to a single-`new` prelude shim (or a specific mapping), so
        // never apply an overload suffix computed from their BCL constructor set.
        if (def.ContainingType.DeclaringSyntaxReferences.Length == 0) return "new";
        var ctors = def.ContainingType.InstanceConstructors
            .Where(c => c.MethodKind == MethodKind.Constructor)
            .ToList();
        if (ctors.Count <= 1) return "new";
        var idx = ctors.FindIndex(c => SymbolEqualityComparer.Default.Equals(c.OriginalDefinition, def));
        return idx <= 0 ? "new" : $"new_{idx + 1}";
    }

    // Deterministic Rust name for a `static class` method (a free function), computed from the
    // symbol alone so it is identical at the definition and at every call site, in any file. Mirrors
    // the overload-suffix scheme of <see cref="AssignOverloadNames"/> (`name`, `name_2`, ...) and
    // prefixes the class name. Must stay in lockstep with <see cref="StructuredCrate.TopLevelExports"/>.
    internal static string StaticFreeFnName(IMethodSymbol ms)
    {
        // Compare via the ORIGINAL definition: a call site on a generic method binds to a CONSTRUCTED
        // symbol (`ToJson<EmailAddress>`) that `SymbolEqualityComparer.Default` treats as distinct from
        // the declared `ToJson<T>` in `GetMembers`, so a direct match would miss and drop the overload
        // suffix (binding every overload to the base name -> arity errors at cross-file call sites).
        var def = ms.OriginalDefinition;
        var baseName = Naming.ToSnake(def.Name);
        var sameName = def.ContainingType.GetMembers()
            .OfType<IMethodSymbol>()
            .Where(m => m.MethodKind == MethodKind.Ordinary
                && Naming.ToSnake(m.Name) == baseName)
            .OrderBy(m => m.Parameters.Length)
            .ThenBy(m => string.Join(",", m.Parameters.Select(
                parameter => parameter.Type.ToDisplayString())), StringComparer.Ordinal)
            .ThenBy(m => m.Name, StringComparer.Ordinal)
            .ToList();
        var suffix = string.Empty;
        if (sameName.Count > 1)
        {
            var idx = sameName.FindIndex(m => SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, def));
            if (idx > 0) suffix = $"_{idx + 1}";
        }

        // Strip any `r#` raw-identifier escape from each part before joining: a method whose snake
        // name is a Rust keyword (`Match` -> `r#match`) must not produce `class_r#match`. The joined
        // name contains an underscore, so it can never itself be a keyword needing an escape.
        static string Bare(string s)
        {
            return s.StartsWith("r#", StringComparison.Ordinal) ? s[2..] : s;
        }

        return $"{Bare(Naming.ToSnake(ms.ContainingType.Name))}_{Bare(baseName)}{suffix}";
    }

    /// <summary>
    ///     The Rust name of a STATIC computed property's getter. On a `static class` it becomes a free
    ///     function, so — exactly like <see cref="StaticFreeFnName"/> — it carries the class name: many
    ///     classes in one file declare the same property (`Seconds`, `Minutes`, ..) and bare names
    ///     would collide (E0428). On a non-static type it is an associated fn, already scoped by it.
    /// </summary>
    internal static string StaticPropertyFnName(IPropertySymbol prop)
    {
        static string Bare(string s) => s.StartsWith("r#", StringComparison.Ordinal) ? s[2..] : s;
        var name = Bare(Naming.ToSnake(prop.Name));
        return prop.ContainingType.IsStatic
            ? $"{Bare(Naming.ToSnake(prop.ContainingType.Name))}_{name}"
            : name;
    }

    /// <summary>The declared type's Rust name (see <see cref="TypeRustName"/> for the arity rule).</summary>
    private string DeclaredTypeName(BaseTypeDeclarationSyntax decl) =>
        _model.GetDeclaredSymbol(decl) is { } sym ? TypeRustName(sym) : decl.Identifier.Text;

    private IrExpr SelfExpr()
    {
        return _ctorSelf is null ? new SelfRef() : new LocalRef(_ctorSelf);
    }

    public void LowerInto(IrModule module, TypeDeclarationSyntax cls)
    {
        _currentOwnerName = cls.Identifier.Text;
        _primaryCtorActive = false;

        // A closed C# class hierarchy (abstract base + sealed leaves, dispatched by type-pattern
        // matching) lowers to a Rust sum-type `enum`. The BASE class becomes the enum; its leaf
        // subclasses still lower to their own structs (each is a boxed variant payload).
        if (_model.GetDeclaredSymbol(cls) is { } clsSym && IsClosedHierarchyBase(clsSym))
        {
            LowerClosedHierarchyEnum(module, clsSym);
            return;
        }

        // A field-less abstract class (pure abstract/virtual methods) lowers to a Rust trait; its
        // subclasses become structs that `impl` it. This is the polymorphic (open-hierarchy) analogue
        // of the closed-hierarchy enum above.
        if (_model.GetDeclaredSymbol(cls) is INamedTypeSymbol absSym && IsTraitAbstractBase(absSym))
        {
            LowerAbstractClassAsTrait(module, cls, absSym);
            return;
        }

        AssignOverloadNames(cls);

        // A C# `static class` has no instances; its methods lower to FREE functions. This matches
        // the call sites (LowerInvocation already emits bare calls for static methods) and the
        // prelude (TopLevelExports re-exports each public method name, not the type name).
        if (cls.Modifiers.Any(SyntaxKind.StaticKeyword))
        {
            // A generic static class (`static class Kosaraju<T>`) becomes free functions; each
            // function that USES the class type param must carry it (`fn visit<T>(..)`).
            var staticClassParams = TypeParamNames(cls.TypeParameterList);
            var staticConstraints = ExtractConstraints(cls.ConstraintClauses);
            foreach (var sm in cls.Members.OfType<MethodDeclarationSyntax>().Where(m => !IsTestMethod(m)))
                module.Functions.Add(LowerMethod(sm, staticClassParams, staticConstraints));

            // A static class's computed properties are free functions too. They used to be skipped
            // entirely, so every `StaticClass.Prop` read had no target and the call site snake-cased
            // the class into a phantom value (E0425) — the shape of generated resource classes.
            foreach (var sp in cls.Members.OfType<PropertyDeclarationSyntax>())
                if (LowerStaticGetter(sp) is { } spFn)
                    module.Functions.Add(spFn);

            CollectStaticFields(cls, module);
            return;
        }

        var st = new IrStruct(DeclaredTypeName(cls), new List<IrField>())
        {
            Symbol = _model.GetDeclaredSymbol(cls),
            TypeParams = TypeParamNames(cls.TypeParameterList)
        };

        // Instance field / auto-property initializers (`= expr`), keyed by snake field name. A primary
        // constructor folds these into its generated `fn new(...)` (the params are in scope there).
        var fieldInits = new Dictionary<string, ExpressionSyntax>(StringComparer.Ordinal);

        // INHERITANCE FLATTENING (gated, copy-down): if `cls` derives from a resolvable corpus base
        // class whose members it does NOT override, splice the base's fields/properties/methods/ctor
        // into this struct so the derived type is self-contained Rust. Base members live in another
        // file (a different syntax tree), so `_model` is swapped to the base tree's model while they
        // lower, then restored. Strictly gated → zero effect on non-inheriting types.
        var flattenBase = ResolveFlattenBase(cls, out var baseModel);
        var baseProvidesNew = false;
        if (flattenBase is not null && baseModel is not null)
        {
            var savedModel = _model;
            _model = baseModel;
            AssignOverloadNames(flattenBase);
            AssignFieldNames(flattenBase, st);
            LowerInstanceFields(flattenBase, st, fieldInits, module);
            LowerPropertyMembers(flattenBase, st, fieldInits, module);
            if (!cls.Members.OfType<ConstructorDeclarationSyntax>().Any())
                foreach (var bctor in flattenBase.Members.OfType<ConstructorDeclarationSyntax>())
                {
                    st.Methods.Add(LowerConstructor(bctor, st));
                    baseProvidesNew = true;
                }

            _model = savedModel;
        }

        AssignFieldNames(cls, st);
        LowerInstanceFields(cls, st, fieldInits, module);

        // A class deriving from an abstract-class-as-trait carries the base's readonly fields (a Rust
        // trait can't hold state): its accessor impls read them and its constructor initialises them.
        if (_model.GetDeclaredSymbol(cls) is INamedTypeSymbol dsym && dsym.BaseType is { } dbase
                                                                   && IsTraitAbstractBase(dbase))
            foreach (var bf in BaseTraitFields(dbase))
            {
                var bfSnake = Naming.ToSnake(bf.Name);
                if (st.Fields.All(x => x.Name != bfSnake))
                    st.Fields.Add(new IrField(bfSnake, LowerType(bf.Type)));
            }

        if (cls is RecordDeclarationSyntax { ParameterList: { } recordParams })
            foreach (var p in recordParams.Parameters)
                st.Fields.Add(new IrField(Naming.ToSnake(p.Identifier.Text),
                    LowerType(_model.GetTypeInfo(p.Type!).Type)));

        // A C# 12 primary constructor on a regular class/struct (`class Node<T>(T key, int level)`).
        // PLAN phase (before member bodies lower): add a hidden field for every CAPTURED param (one
        // used in a method body, not just a field/property initializer) and turn on `self.<field>`
        // resolution for those params. The matching `fn new(<params>)` is built after the type-param
        // set is known. Bails (gap note, below) on shapes v1 can't model.
        var hasPrimaryCtor = cls is not RecordDeclarationSyntax && cls.ParameterList is { Parameters.Count: > 0 };
        var primaryCaptures = new List<string>();
        // When a flattened base ctor already provides `new` (the derived primary ctor only forwards
        // its params to the base — verified by ResolveFlattenBase), skip the derived primary ctor.
        var primaryPlanned = !baseProvidesNew && hasPrimaryCtor && PlanPrimaryConstructor(cls, st, primaryCaptures);
        _primaryCtorActive = primaryPlanned;

        // Auto-properties (`{ get; set; }`) become struct fields; computed (expression-bodied)
        // properties become getter methods. C# allows bare in-type access (`Name` without `this.`),
        // so the reference sites resolve an IPropertySymbol to the field / getter accordingly.
        LowerPropertyMembers(cls, st, fieldInits, module);

        // Generic-parameter redistribution: a class type param used in NO field would be an
        // unused struct param (Rust E0392). Such params move onto each METHOD that uses them,
        // carrying the trait bound mapped from the C# `where` clause. Field-used params stay on
        // the struct. (Done after fields+properties so auto-properties count as field usage.)
        var classParams = TypeParamNames(cls.TypeParameterList);
        var constraints = ExtractConstraints(cls.ConstraintClauses);
        var fieldUsedParams = classParams.Where(p => st.Fields.Any(f => RustTypeUsesParam(f.Type, p))).ToList();
        st.TypeParams = fieldUsedParams;
        var movableParams = classParams.Where(p => !fieldUsedParams.Contains(p)).ToList();
        _pendingStructBounds.Clear();

        // Constructors lower to an associated `fn new(...) -> Self { Self { .. } }`.
        foreach (var ctor in cls.Members.OfType<ConstructorDeclarationSyntax>())
            st.Methods.Add(LowerConstructor(ctor, st));

        // A C# 12 primary constructor -> BUILD phase: emit `fn new(<params>)` that folds the
        // field/property initializers (which read the params) and stores each captured param into its
        // hidden field. Without this the params would be silently dropped and a 0-arg `new()` emitted
        // that no call site matches. A bail (gap note) keeps the file honest instead of mistranslating.
        if (!baseProvidesNew && hasPrimaryCtor &&
            (!primaryPlanned || !TryBuildPrimaryNew(cls, st, fieldInits, primaryCaptures)))
        {
            Notes.Add($"primary-ctor: `{Trunc(cls.ParameterList!.ToString())}`");
            _primaryCtorActive = false;
        }

        // A positional record (`record Foo<T>(T A, T B)`) synthesizes a constructor that binds each
        // field from the matching positional parameter. Emit `fn new(<params>)` (not the 0-arg default
        // below) so the 3-arg call sites resolve and no `T: Default` bound is needed.
        if (!baseProvidesNew && !cls.Members.OfType<ConstructorDeclarationSyntax>().Any()
            && cls is RecordDeclarationSyntax { ParameterList.Parameters.Count: > 0 } rec)
        {
            BuildRecordNew(rec, st, fieldInits);
        }
        // C#'s implicit default constructor: a class with NO explicit and NO primary ctor still
        // supports `new X()`. Synthesize `fn new() -> Self { Self { <field defaults> } }`. Skipped
        // when a flattened base ctor already supplies `new`, or for a positional record (handled above).
        else if (!baseProvidesNew && !hasPrimaryCtor && !cls.Members.OfType<ConstructorDeclarationSyntax>().Any())
        {
            var defRet = new NamedType(st.Name)
            {
                TypeArgs = st.TypeParams.Select(tp => (RustType)new NamedType(tp)).ToList()
            };
            var defInits = st.Fields.Select(f =>
            {
                if (!fieldInits.TryGetValue(f.Name, out var initializer))
                    return (f.Name, DefaultValueExpr(f.Type));
                return (f.Name, OptionCoerce(f.Type, LowerExpr(initializer)));
            }).ToList();
            var defBody = new List<IrStmt> { new ReturnStmt(new StructInitExpr(defRet, defInits) { Type = defRet }) };
            st.Methods.Add(new IrFunction("new", new List<IrParam>(), defRet, defBody)
                { Self = SelfKind.None, IsPublic = true });
        }

        // Flattened base METHODS (lowered here, with the struct's movable type params known): a generic
        // base method on a no-field base gets `T` redistributed onto it like a derived method would. The
        // model is swapped to the base tree while they lower. Abstract base methods and any base method
        // the derived overrides are skipped so each name has exactly one inherent definition.
        if (flattenBase is not null && baseModel is not null)
        {
            var savedModel2 = _model;
            _model = baseModel;
            var baseConstraints = MergeConstraints(constraints, ExtractConstraints(flattenBase.ConstraintClauses));
            foreach (var bm in flattenBase.Members.OfType<MethodDeclarationSyntax>().Where(m => !IsTestMethod(m)))
            {
                if (bm.Modifiers.Any(SyntaxKind.AbstractKeyword)
                    || cls.Members.OfType<MethodDeclarationSyntax>().Where(m => !IsTestMethod(m))
                        .Any(dm => dm.Identifier.Text == bm.Identifier.Text
                                   && dm.ParameterList.Parameters.Count == bm.ParameterList.Parameters.Count))
                    continue;

                _pendingHoisted.Clear();
                st.Methods.Add(LowerMethod(bm, movableParams, baseConstraints));
                foreach (var h in _pendingHoisted) st.Methods.Add(h);
            }

            _pendingHoisted.Clear();
            _model = savedModel2;
        }

        foreach (var m in cls.Members.OfType<MethodDeclarationSyntax>().Where(x => !IsTestMethod(x)))
        {
            _pendingHoisted.Clear();
            st.Methods.Add(LowerMethod(m, movableParams, constraints));
            foreach (var h in _pendingHoisted) st.Methods.Add(h);
        }

        // Apply trait bounds inferred from slice ops on `T[]` fields onto the matching struct type
        // params (e.g. `T` -> `T: Copy`). Merged with any existing where-clause bound on the param.
        if (_pendingStructBounds.Count > 0) st.TypeParams = st.TypeParams.Select(tp => ApplyPendingBound(tp)).ToList();

        _primaryCtorActive = false;
        AddInterfaceImpls(st);
        AddAbstractBaseImpl(st, cls);
        module.Structs.Add(st);
    }

    private void AssignFieldNames(TypeDeclarationSyntax declaration, IrStruct structure)
    {
        var used = structure.Fields.Select(field => field.Name)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var member in declaration.Members)
        {
            var symbols = member switch
            {
                FieldDeclarationSyntax field =>
                    field.Declaration.Variables
                        .Select(variable => _model.GetDeclaredSymbol(variable) as ISymbol)
                        .Where(symbol => symbol is not null)
                        .Select(symbol => symbol!),
                PropertyDeclarationSyntax property when IsAutoProperty(property) =>
                    _model.GetDeclaredSymbol(property) is { } symbol
                        ? new[] { symbol }
                        : Array.Empty<ISymbol>(),
                _ => Array.Empty<ISymbol>()
            };

            foreach (var symbol in symbols)
            {
                var key = symbol.OriginalDefinition;
                if (_fieldNames.ContainsKey(key)) continue;

                var baseName = Naming.ToSnake(symbol.Name);
                var name = baseName;
                var suffix = 2;
                while (!used.Add(name))
                    name = $"{baseName}_{suffix++}";
                if (name != baseName)
                    Notes.Add(
                        $"field name collision: `{symbol.Name}` is emitted as `{name}`");
                _fieldNames[key] = name;
            }
        }
    }

    private string FieldRustName(ISymbol? symbol, string fallback)
    {
        return symbol is not null
               && _fieldNames.TryGetValue(symbol.OriginalDefinition, out var mapped)
            ? mapped
            : fallback;
    }

    // Instance/const/static field loop, extracted so inheritance flattening can run it for a base
    // class (with `_model` swapped to the base tree) as well as the derived class.
    private void LowerInstanceFields(TypeDeclarationSyntax cls, IrStruct st,
        Dictionary<string, ExpressionSyntax> fieldInits, IrModule module)
    {
        foreach (var f in cls.Members.OfType<FieldDeclarationSyntax>())
        {
            var isConst = f.Modifiers.Any(m => m.IsKind(SyntaxKind.ConstKeyword));
            foreach (var v in f.Declaration.Variables)
            {
                // Prefer the field symbol's type: a type-syntax `GetTypeInfo` drops the
                // nullable annotation, whereas `IFieldSymbol.Type` preserves `T?`.
                var fieldType = (_model.GetDeclaredSymbol(v) as IFieldSymbol)?.Type
                                ?? _model.GetTypeInfo(f.Declaration.Type).Type;
                var frt = LowerType(fieldType);

                // A C# `const` of a primitive type -> a Rust associated const (`Type::NAME`),
                // not an instance field, so static methods can reference it without `self`.
                if (isConst && frt is PrimType && v.Initializer is { } cinit)
                {
                    st.Consts.Add(new IrConst(Naming.ToScreaming(v.Identifier.Text), frt, LowerExpr(cinit.Value)));
                    continue;
                }

                // A `static` (non-const) field -> a module-level static (lazy for non-primitive
                // initialisers like a `HashSet`), referenced by a bare path (no `self`) from the
                // class's static methods. Without this it became a phantom instance field whose
                // reads emitted `self.<field>` in free functions (E0424).
                if (!isConst && f.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword)) && v.Initializer is { } sinit)
                {
                    module.Statics.Add(new IrStaticField(Naming.ToScreaming(v.Identifier.Text), frt,
                        LowerExpr(sinit.Value))
                    {
                        IsPublic = (_model.GetDeclaredSymbol(v) as IFieldSymbol)?.DeclaredAccessibility
                            != Accessibility.Private
                    });
                    continue;
                }

                var fsnake = FieldRustName(
                    _model.GetDeclaredSymbol(v), Naming.ToSnake(v.Identifier.Text));
                if (v.Initializer is { } finit) fieldInits[fsnake] = finit.Value;

                // A nullable-oblivious reference field assigned `null` is modeled `Option<T>`.
                if (frt is not OptionType && IsNullableModeledMember(_model.GetDeclaredSymbol(v)))
                    frt = new OptionType(frt);

                AddStructField(st, fsnake, frt);
            }
        }
    }

    private static void AddStructField(IrStruct structure, string name, RustType type)
    {
        if (structure.Fields.Any(field => field.Name == name))
            throw new InvalidOperationException(
                $"Rust field name collision in '{structure.Name}': '{name}'");
        structure.Fields.Add(new IrField(name, type));
    }

    /// <summary>
    ///     A STATIC computed property lowered to a receiver-less function, named exactly as a static
    ///     METHOD would be, so the definition and every read site agree. Null for anything else.
    /// </summary>
    private IrFunction? LowerStaticGetter(PropertyDeclarationSyntax prop)
    {
        if (_model.GetDeclaredSymbol(prop) is not { IsStatic: true, GetMethod: { } getter } psym) return null;
        if (IsAutoProperty(prop)) return null;

        var pt = DeclaredReturnType(psym, LowerType(psym.Type));
        var body = prop.ExpressionBody is { } exprBody
            ? CoerceReturns(new List<IrStmt> { new ReturnStmt(LowerExpr(exprBody.Expression)) }, pt)
            : prop.AccessorList?.Accessors
                .FirstOrDefault(a => a.Keyword.IsKind(SyntaxKind.GetKeyword))?.Body is { } blockBody
                ? CoerceReturns(LowerBlock(blockBody), pt)
                : null;
        if (body is null) return null;

        return new IrFunction(StaticPropertyFnName(psym),
            new List<IrParam>(), pt, body) { Self = SelfKind.None, IsPublic = true, Symbol = getter };
    }

    // Property loop (auto-property -> field, expression-bodied -> getter method), extracted so
    // inheritance flattening can run it for a base class as well as the derived class.
    private void LowerPropertyMembers(TypeDeclarationSyntax cls, IrStruct st,
        Dictionary<string, ExpressionSyntax> fieldInits, IrModule module)
    {
        foreach (var prop in cls.Members.OfType<PropertyDeclarationSyntax>())
        {
            var psym = _model.GetDeclaredSymbol(prop);
            var pt = DeclaredReturnType(psym, LowerType(psym?.Type));
            var snake = Naming.ToSnake(prop.Identifier.Text);

            if (prop.DescendantNodes().OfType<FieldExpressionSyntax>().Any())
            {
                Notes.Add($"property: `{Trunc(prop.ToString())}` uses the C# 14 `field` keyword");
                continue;
            }

            // A STATIC computed property (`static string Msg => ..`, common in generated resource
            // classes) has no receiver. Emitting it as a `&self` getter left every `Type.Msg` read with
            // no reachable target, so the call site snake-cased the type into a phantom value (E0425).
            if (LowerStaticGetter(prop) is { } staticGetter)
            {
                st.Methods.Add(staticGetter);
                continue;
            }

            if (prop.ExpressionBody is { } exprBody)
            {
                // `T Name => expr;` -> `fn name(&self) -> T { return expr; }`.
                var getterBody = CoerceReturns(
                    new List<IrStmt> { new ReturnStmt(LowerExpr(exprBody.Expression)) }, pt);
                st.Methods.Add(new IrFunction(snake, new List<IrParam>(), pt, getterBody)
                    { Self = SelfKind.Ref, IsPublic = true, Symbol = psym?.GetMethod });
            }
            else if (TryMatchYieldSequenceProperty(prop, out var prefix, out var hoisted, out var pre,
                         out var yieldExpr, out var post, out var cond, out var innerPre, out var innerPost,
                         out var foreachVar, out var foreachSrc, out var forNode, out var flatBody))
            {
                // `IEnumerable<T> Name { get { [yield return P;]* decls; while(true) { pre; yield return E; post } } }`
                // -> `fn name(&self) -> impl Iterator<Item = T> { decls; [vec![P..].into_iter().chain(]
                //     std::iter::from_fn(move || { pre; let __ret = E; post; Some(__ret) })[)] }`.
                // If lowering the body hits an unmapped construct (a new gap note), roll back and
                // silently drop the property (its prior behavior) rather than emit a gapped method
                // that would drop the whole file out of the clean set.
                var item = LowerType((psym?.Type as INamedTypeSymbol)?.TypeArguments.FirstOrDefault());
                var noteMark = Notes.Count;
                var getter = BuildYieldSequenceGetter(snake, psym, item, prefix, hoisted, pre, yieldExpr, post, cond,
                    innerPre, innerPost, foreachVar, foreachSrc, forNode, flatBody);
                if (Notes.Count > noteMark)
                    Notes.RemoveRange(noteMark, Notes.Count - noteMark);
                else
                    st.Methods.Add(getter);
            }
            else if (IsAutoProperty(prop))
            {
                // A `static` auto-property (`static X Instance { get; } = new X();`) is semantically a
                // static singleton, identical to a `static readonly X Instance = new X()` field — route it
                // to a module-level (lazy) static, NOT an instance field. Emitting it as a field produced a
                // bogus `instance: Box<Self>` whose `Default::default()` demanded `Self: Default` (a
                // self-referential, unsatisfiable bound that also poisoned the struct's own Default derive).
                if (psym is { IsStatic: true })
                {
                    if (prop.Initializer is { } sinit)
                        // Qualify the singleton with its class (`Differ.Instance` -> `DIFFER_INSTANCE`):
                        // many classes declare a `static X Instance { get; }`, so a bare `INSTANCE` would
                        // collide across modules in the prelude glob (E0659). The read site computes the
                        // same `{CLASS}_{PROP}` name.
                        module.Statics.Add(new IrStaticField(
                            $"{Naming.ToScreaming(cls.Identifier.Text)}_{Naming.ToScreaming(prop.Identifier.Text)}",
                            pt, LowerExpr(sinit.Value))
                        {
                            IsPublic = psym.DeclaredAccessibility != Accessibility.Private
                        });
                    continue;
                }

                var fieldName = FieldRustName(psym, snake);
                if (prop.Initializer is { } pinit) fieldInits[fieldName] = pinit.Value;

                // A nullable-oblivious auto-property assigned `null` is modeled `Option<T>` (see fields).
                if (pt is not OptionType && IsNullableModeledMember(psym))
                    pt = new OptionType(pt);

                AddStructField(st, fieldName, pt);
            }
            else if (prop.AccessorList is { } accessors)
            {
                // A statement-body computed property `T Name { get { .. } [set { .. }] }` over a separate
                // backing field -> a `name(&self) -> T` getter method and (if a set block is present) a
                // `set_name(&mut self, value: T)` setter method. (Expression-bodied properties,
                // yield getters, and auto-properties are all handled above; without this branch a
                // block-bodied property was silently dropped and every `x.Name` read/write dangled.)
                var setAcc = accessors.Accessors.FirstOrDefault(a => a.Keyword.IsKind(SyntaxKind.SetKeyword));

                if (LowerPropertyGetterBody(prop) is { } getBody)
                    st.Methods.Add(new IrFunction(snake, new List<IrParam>(), pt,
                            CoerceReturns(getBody, pt))
                        { Self = SelfKind.Ref, IsPublic = true, Symbol = psym?.GetMethod });

                var setBody = setAcc switch
                {
                    { Body: { } block } => LowerBlock(block),
                    { ExpressionBody: { } arrow } => [LowerExprStatement(arrow.Expression)],
                    _ => null
                };
                if (setBody is not null)
                    st.Methods.Add(new IrFunction(Naming.WithPrefix("set_", snake),
                            new List<IrParam> { new("value", pt) }, UnitType.Instance, setBody)
                        { Self = SelfKind.RefMut, IsPublic = true, Symbol = psym?.SetMethod });
            }
        }
    }

    // Resolves the base class to flatten (copy-down) into `cls`, or null if `cls` shouldn't be
    // flattened. Strictly gated so it fires only on the faithful, baseline-safe shape:
    //   - `cls` is a class whose direct base is a corpus class with source (not object/Exception),
    //   - the base is non-generic and itself has no base class (single level only),
    //   - `cls` overrides NO base member (copy-down would otherwise duplicate / be unfaithful),
    //   - explicit ctors, if any, only forward to a source base ctor and have an empty body, and
    //   - if `cls` has a primary ctor it only FORWARDS its params to the base ctor.
    // On success `baseModel` is the base tree's SemanticModel (a different file → different tree).
    private ClassDeclarationSyntax? ResolveFlattenBase(TypeDeclarationSyntax cls, out SemanticModel? baseModel)
    {
        baseModel = null;
        if (_compilation is null || cls is not ClassDeclarationSyntax) return null;
        if (_model.GetDeclaredSymbol(cls) is not INamedTypeSymbol sym || sym.IsGenericType) return null;

        var baseSym = sym.BaseType;
        if (baseSym is null || baseSym.SpecialType == SpecialType.System_Object || IsExceptionType(baseSym))
            return null;
        if (baseSym.IsGenericType) return null;
        if (baseSym.BaseType is { SpecialType: not SpecialType.System_Object }) return null; // single level only

        var baseDecl = baseSym.DeclaringSyntaxReferences
            .Select(r => r.GetSyntax())
            .OfType<ClassDeclarationSyntax>()
            .FirstOrDefault();
        if (baseDecl is null) return null;

        if (cls.Members.Any(m => m.Modifiers.Any(SyntaxKind.OverrideKeyword))) return null;
        if (cls.Members.OfType<ConstructorDeclarationSyntax>().Any(ctor =>
                ctor.Initializer is not { ThisOrBaseKeyword.RawKind: (int)SyntaxKind.BaseKeyword }
                || ctor.Body is not { Statements.Count: 0 }))
            return null;
        if (cls is ClassDeclarationSyntax { ParameterList.Parameters.Count: > 0 } pc && !PrimaryForwardsToBase(pc))
            return null;

        baseModel = _compilation.GetSemanticModel(baseDecl.SyntaxTree);
        return baseDecl;
    }

    // True if `cls`'s primary constructor merely forwards its params to the base ctor (`: Base(p, ..)`
    // where each arg is a primary param) and captures none of them into the derived instance. Then the
    // flattened base ctor can serve directly as the derived `new` with no information lost.
    private bool PrimaryForwardsToBase(ClassDeclarationSyntax cls)
    {
        var baseArgs = cls.BaseList?.Types.OfType<PrimaryConstructorBaseTypeSyntax>().FirstOrDefault();
        if (baseArgs is null) return false;

        var paramNames = cls.ParameterList!.Parameters.Select(p => p.Identifier.Text).ToHashSet(StringComparer.Ordinal);
        foreach (var a in baseArgs.ArgumentList.Arguments)
            if (a.Expression is not IdentifierNameSyntax id || !paramNames.Contains(id.Identifier.Text))
                return false;

        foreach (var p in cls.ParameterList!.Parameters)
            if (_model.GetDeclaredSymbol(p) is IParameterSymbol psym
                && IsPrimaryParamCapturedBeyondBase(cls, psym, baseArgs))
                return false;

        return true;
    }

    // Like IsPrimaryParamCaptured, but a reference INSIDE the base-ctor arg list is a forward to the
    // base (consumed by the flattened base `new`), not a capture into the derived instance.
    private bool IsPrimaryParamCapturedBeyondBase(TypeDeclarationSyntax cls, IParameterSymbol param,
        PrimaryConstructorBaseTypeSyntax baseArgs)
    {
        foreach (var idn in cls.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (idn.Identifier.Text != param.Name
                || !SymbolEqualityComparer.Default.Equals(_model.GetSymbolInfo(idn).Symbol, param))
                continue;

            var inInitializer = idn.Ancestors().OfType<EqualsValueClauseSyntax>()
                .Any(ev => ev.Parent is VariableDeclaratorSyntax or PropertyDeclarationSyntax);
            if (inInitializer) continue;

            if (baseArgs.Span.Contains(idn.Span)) continue; // forwarded to base, not a derived capture

            return true;
        }

        return false;
    }

    // Lowers a class's `static` (non-const) fields to module-level statics. Used by the static-class
    // path (which never reaches the regular field loop) so their initialised collections/values are
    // emitted and referenceable by bare path from the class's free functions.
    private void CollectStaticFields(TypeDeclarationSyntax cls, IrModule module)
    {
        foreach (var f in cls.Members.OfType<FieldDeclarationSyntax>())
        {
            var isConst = f.Modifiers.Any(m => m.IsKind(SyntaxKind.ConstKeyword));
            var isStatic = f.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword));
            if (!isConst && !isStatic) continue;

            foreach (var v in f.Declaration.Variables)
            {
                if (v.Initializer is not { } sinit) continue;

                var fieldType = (_model.GetDeclaredSymbol(v) as IFieldSymbol)?.Type
                                ?? _model.GetTypeInfo(f.Declaration.Type).Type;
                var frt = LowerType(fieldType);

                // A static class's `const` of a primitive or string type -> a module-level static
                // (referenced by a bare path from the free functions). Other consts stay unmodelled.
                if (isConst && frt is not (PrimType or StringType)) continue;

                module.Statics.Add(new IrStaticField(
                    Naming.ToScreaming(v.Identifier.Text), frt, LowerExpr(sinit.Value))
                {
                    IsPublic = (_model.GetDeclaredSymbol(v) as IFieldSymbol)?.DeclaredAccessibility
                        != Accessibility.Private
                });
            }
        }
    }

    // Records each interface a class implements as an `impl Trait for Type` (rendered as forwarding
    // stubs). Scoped to interfaces whose Rust trait exists: in-source ones (LowerInterface emits the
    // trait) and the BCL comparers (a prelude builtin). The methods stay inherent on the struct.
    // A class that derives from a field-less abstract base (lowered to a trait) gets an `impl Trait for
    // Struct` block: forwarding stubs for the methods it OVERRIDES (abstract implementations + virtual
    // overrides). Inherited, non-overridden methods use the trait's default bodies. The real bodies stay
    // inherent on the struct (inherent items win method resolution, so the stubs don't recurse).
    private void AddAbstractBaseImpl(IrStruct st, TypeDeclarationSyntax cls)
    {
        if (st.Symbol?.BaseType is not INamedTypeSymbol baseSym || !IsTraitAbstractBase(baseSym)) return;

        var implMethods = new List<IrInterfaceMethod>();
        foreach (var m in cls.Members.OfType<MethodDeclarationSyntax>().Where(x => !IsTestMethod(x)))
        {
            if (!m.Modifiers.Any(SyntaxKind.OverrideKeyword)) continue;

            var msym = _model.GetDeclaredSymbol(m);
            var fn = st.Methods.FirstOrDefault(f => SymbolEqualityComparer.Default.Equals(f.Symbol, msym));
            if (fn is null) continue;

            // Match the TRAIT signature (the base method's substituted params/return, &self).
            var sigSource = msym?.OverriddenMethod ?? msym;
            if (sigSource is null) continue;
            var ps = sigSource.Parameters
                .Select(p => new IrParam(Naming.ToSnake(p.Name), LowerType(p.Type)))
                .ToList();
            var ret = sigSource.ReturnsVoid ? UnitType.Instance : LowerType(sigSource.ReturnType);
            implMethods.Add(new IrInterfaceMethod(fn.Name, SelfKind.Ref, ps, ret));
        }

        // An overridden get-only property (its inherent getter is emitted by LowerPropertyMembers) needs
        // a forwarding stub in the trait impl. This also supplies the base's ABSTRACT (required) getter,
        // which a derived class always provides via `override`.
        foreach (var prop in cls.Members.OfType<PropertyDeclarationSyntax>())
        {
            if (!prop.Modifiers.Any(SyntaxKind.OverrideKeyword)) continue;

            var psym = _model.GetDeclaredSymbol(prop);
            var fn = st.Methods.FirstOrDefault(f => SymbolEqualityComparer.Default.Equals(f.Symbol, psym?.GetMethod));
            if (fn is null) continue;

            var ret = LowerType((psym?.OverriddenProperty ?? psym)?.Type);
            implMethods.Add(new IrInterfaceMethod(fn.Name, SelfKind.Ref, new List<IrParam>(), ret));
        }

        // Field accessors required by the base trait: an inherent `fn __field(&self) -> T` that reads the
        // struct's field, plus its forwarding stub in the trait impl (Copy fields by value; others cloned).
        foreach (var f in BaseTraitFields(baseSym))
        {
            var fname = Naming.ToSnake(f.Name);
            var ft = LowerType(f.Type);
            var read = new FieldAccess(new SelfRef(), fname) { Type = ft };
            IrExpr body = ft is PrimType
                ? read
                : new MethodCallExpr(read, "clone", Array.Empty<IrExpr>(), null) { Type = ft };
            st.Methods.Add(new IrFunction(Naming.WithPrefix("__", fname), new List<IrParam>(), ft,
                new List<IrStmt> { new ReturnStmt(body) }) { Self = SelfKind.Ref, IsPublic = true });
            implMethods.Add(new IrInterfaceMethod(Naming.WithPrefix("__", fname), SelfKind.Ref, new List<IrParam>(), ft));
        }

        st.InterfaceImpls.Add(new IrInterfaceImpl(baseSym.Name, new List<RustType>(), implMethods));
    }

    private void AddInterfaceImpls(IrStruct st)
    {
        if (st.Symbol is not INamedTypeSymbol classSym) return;

        foreach (var iface in classSym.AllInterfaces)
        {
            if (!IsBoxableInterface(iface)) continue;

            // v1: method-only interfaces (a property/event member would need a generated accessor).
            if (iface.GetMembers().Any(mm => mm is IPropertySymbol or IEventSymbol)) continue;

            var implMethods = new List<IrInterfaceMethod>();
            var complete = true;
            foreach (var ifaceMethod in iface.GetMembers().OfType<IMethodSymbol>()
                         .Where(mm => mm.MethodKind == MethodKind.Ordinary))
            {
                if (ifaceMethod.TypeParameters.Length > 0)
                {
                    complete = false; // a generic interface method needs `<U>` on the impl method (not emitted yet)
                    break;
                }

                var fn = classSym.FindImplementationForInterfaceMember(ifaceMethod) is IMethodSymbol impl
                    ? st.Methods.FirstOrDefault(f => SymbolEqualityComparer.Default.Equals(f.Symbol, impl))
                    : null;
                if (fn is null)
                {
                    complete = false; // can't resolve a member -> don't emit a partial (E0046) impl
                    break;
                }

                // Capture the TRAIT signature (substituted param/return types, &self for instance) so
                // the rendered impl matches the trait exactly; the body adapts args to `fn`'s strategies.
                // Prelude comparer traits take non-null element params, so drop the BCL's nullable wrapper.
                var preludeComparer = iface.Name is "IComparer" or "IEqualityComparer"
                                      && iface.DeclaringSyntaxReferences.Length == 0;
                var ps = ifaceMethod.Parameters
                    .Select(p =>
                    {
                        var pt = InterfaceParameterType(p);
                        if (preludeComparer) pt = StripTopOption(pt);
                        var byRef = p.RefKind is RefKind.Ref or RefKind.Out;
                        return new IrParam(Naming.ToSnake(p.Name), pt)
                        {
                            ByRef = byRef,
                            Strategy = TraitParamStrategy(pt, byRef)
                        };
                    })
                    .ToList();
                var ret = ifaceMethod.ReturnsVoid ? UnitType.Instance : LowerType(ifaceMethod.ReturnType);
                    implMethods.Add(new IrInterfaceMethod(
                        MethodName(ifaceMethod, Naming.ToSnake(ifaceMethod.Name)),
                        ifaceMethod.IsStatic ? SelfKind.None : SelfKind.Ref, ps, ret)
                    {
                        InherentName = fn.Name
                    });
            }

            if (!complete || implMethods.Count == 0) continue;

            // An `impl .. for Struct<G>` can only name the struct's OWN generic params. A class type
            // param redistributed OFF the struct (field-unused -> moved onto methods) can't appear in
            // the trait args or method sigs of the impl, so skip such an interface (else E0412 `T`).
            var traitArgTypes = iface.TypeArguments.Select(LowerType).ToList();
            var structParams = new HashSet<string>(st.TypeParams, StringComparer.Ordinal);
            var implTypes = traitArgTypes
                .Concat(implMethods.SelectMany(m => m.Params.Select(p => p.Type).Append(m.ReturnType)))
                .ToList();
            var needsDroppedParam = classSym.TypeParameters
                .Select(tp => tp.Name)
                .Where(n => !structParams.Contains(n))
                .Any(n => implTypes.Any(ty => RustTypeUsesParam(ty, n)));
            if (needsDroppedParam) continue;

            st.InterfaceImpls.Add(new IrInterfaceImpl(iface.Name, traitArgTypes, implMethods)
            {
                // Non-generic corpus interfaces carry `as_any` (see ProvidesAsAny), so this impl must
                // supply `fn as_any(&self) -> &dyn Any { self }` to let its trait objects be downcast.
                NeedsAsAny = !iface.IsGenericType && iface.DeclaringSyntaxReferences.Length > 0,
                // Override the cross-cast method for each of THIS interface's downcast targets that the
                // class also implements (`self` then coerces to `&dyn Target`).
                CrossCastImpls = DowncastPairs.TryGetValue(iface, out var tgts)
                    ? tgts.Where(t => classSym.AllInterfaces.Contains(t, SymbolEqualityComparer.Default))
                        .Select(t => t.Name).Distinct(StringComparer.Ordinal).ToList()
                    : new List<string>()
            });
        }
    }

    // True if a C# interface has a Rust trait we can implement: an in-source interface (its trait is
    // emitted by LowerInterface) or a supported BCL comparer (a prelude builtin trait).
    private static bool IsBoxableInterface(ITypeSymbol iface)
    {
        return iface is INamedTypeSymbol n
               && (n.DeclaringSyntaxReferences.Length > 0 || n.Name is "IComparer" or "IEqualityComparer");
    }

    // The prelude comparer traits (`IComparer<T>`, `IEqualityComparer<T>`) are declared with non-null
    // element params (`&T` / `T`), but the BCL's interface members are nullable (`Compare(T? x, T? y)`,
    // `Equals(T? x, T? y)`). True when `method` implements one of those members, so its nullable element
    // params must be de-nullabled to match the trait (else the rendered impl is `&Option<T>` vs `&T`,
    // an E0053 signature mismatch).
    private bool ImplementsPreludeComparer(IMethodSymbol? method)
    {
        if (method is null) return false;
        foreach (var iface in method.ContainingType.AllInterfaces)
        {
            if (iface.Name is not ("IComparer" or "IEqualityComparer")
                || iface.DeclaringSyntaxReferences.Length != 0) continue;
            foreach (var member in iface.GetMembers().OfType<IMethodSymbol>())
                if (SymbolEqualityComparer.Default.Equals(
                        method.ContainingType.FindImplementationForInterfaceMember(member), method))
                    return true;
        }
        return false;
    }

    // Drops a top-level `Option<T>` wrapper (a nullable BCL param) to its inner `T`.
    private static RustType StripTopOption(RustType t) => t is OptionType o ? o.Inner : t;

    /// <summary>
    ///     How an interface method parameter is passed. Interfaces have no body to analyze, so the
    ///     strategy is fixed by the type: a trait object or closure lowers to `Box&lt;dyn ..&gt;`, which
    ///     is NOT clonable, so taking one by value would force every caller to surrender ownership of a
    ///     value C# only ever shared - borrow it instead. Everything else passes by value.
    ///     Both the trait declaration and the `impl` forwarding stubs go through here so their
    ///     signatures agree (a disagreement is an E0053).
    /// </summary>
    private static OwnershipStrategy TraitParamStrategy(RustType pt, bool byRef) =>
        byRef ? OwnershipStrategy.RefMut
        : pt is DynTraitType or DynFnType or OptionType { Inner: DynTraitType or DynFnType }
            ? OwnershipStrategy.Ref
        : OwnershipStrategy.Move;

    // A C# interface lowers to a Rust trait of method signatures (`fn m(&self, ..) -> R;`).
    public void LowerInterface(IrModule module, InterfaceDeclarationSyntax iface)
    {
        _currentOwnerName = null;
        AssignOverloadNames(iface);
        var methods = new List<IrTraitMethod>();
        foreach (var m in iface.Members.OfType<MethodDeclarationSyntax>().Where(x => !IsTestMethod(x)))
        {
            var sym = _model.GetDeclaredSymbol(m);
            var ps = m.ParameterList.Parameters
                .Select(p =>
                {
                    var parameter = _model.GetDeclaredSymbol(p);
                    var byRef = parameter?.RefKind is RefKind.Ref or RefKind.Out;
                    var pty = parameter is null
                        ? LowerType(_model.GetTypeInfo(p.Type!).Type)
                        : InterfaceParameterType(parameter);
                    return new IrParam(Naming.ToSnake(p.Identifier.Text), pty)
                    {
                        ByRef = byRef,
                        Strategy = TraitParamStrategy(pty, byRef)
                    };
                })
                .ToList();
            var ret = sym is null || sym.ReturnsVoid ? UnitType.Instance : LowerType(sym.ReturnType);
            var isStatic = sym?.IsStatic ?? m.Modifiers.Any(SyntaxKind.StaticKeyword);
            methods.Add(new IrTraitMethod(MethodName(sym, Naming.ToSnake(m.Identifier.Text)), ps, ret,
                isStatic ? SelfKind.None : SelfKind.Ref) { Symbol = sym });
        }

        // Read-only interface properties become getter methods (`fn name(&self) -> T;`).
        foreach (var prop in iface.Members.OfType<PropertyDeclarationSyntax>())
        {
            var pt = LowerType(_model.GetTypeInfo(prop.Type).Type);
            methods.Add(new IrTraitMethod(Naming.ToSnake(prop.Identifier.Text), new List<IrParam>(), pt, SelfKind.Ref));
        }

        module.Traits.Add(new IrTrait(DeclaredTypeName(iface), methods)
        {
            Symbol = _model.GetDeclaredSymbol(iface),
            TypeParams = TypeParamNames(iface.TypeParameterList),
            // A non-generic interface gets `as_any` so its trait objects can be downcast (`x is T`).
            ProvidesAsAny = iface.TypeParameterList is null or { Parameters.Count: 0 },
            // Cross-cast methods for the interfaces values of THIS interface are downcast to.
            CrossCastTargets = _model.GetDeclaredSymbol(iface) is { } isym && DowncastPairs.TryGetValue(isym, out var tg)
                ? tg.Select(t => t.Name).Distinct(StringComparer.Ordinal).ToList()
                : new List<string>()
        });
    }

    /// <summary>
    ///     Lowers a field-less abstract class (see <see cref="IsTraitAbstractBase" />) to a Rust trait:
    ///     abstract methods become required trait methods; non-abstract methods become default methods.
    ///     A <c>virtual</c> method is split into <c>m</c> (default: delegates to <c>m_super</c>) and
    ///     <c>m_super</c> (default: the base body) so a derived override can reach the base via
    ///     <c>base.M()</c> -> <c>self.m_super()</c>.
    /// </summary>
    private void LowerAbstractClassAsTrait(IrModule module, TypeDeclarationSyntax cls, INamedTypeSymbol sym)
    {
        _currentOwnerName = cls.Identifier.Text;
        _primaryCtorActive = false;
        AssignOverloadNames(cls);

        var methods = new List<IrTraitMethod>();

        // Readonly base fields become required accessor methods `fn __field(&self) -> T;` (each derived
        // struct carries the field and implements the accessor). Base-method reads of `this.field` are
        // rewritten to `self.__field()` via `_baseFieldAccessors` while the method bodies lower.
        _baseFieldAccessors.Clear();
        foreach (var f in BaseTraitFields(sym))
        {
            var fname = Naming.ToSnake(f.Name);
            _baseFieldAccessors.Add(fname);
            methods.Add(new IrTraitMethod(Naming.WithPrefix("__", fname), new List<IrParam>(), LowerType(f.Type), SelfKind.Ref));
        }

        foreach (var m in cls.Members.OfType<MethodDeclarationSyntax>().Where(x => !IsTestMethod(x)))
        {
            var msym = _model.GetDeclaredSymbol(m);
            var name = MethodName(msym, Naming.ToSnake(m.Identifier.Text));
            var ps = m.ParameterList.Parameters
                .Select(p =>
                {
                    var parameter = _model.GetDeclaredSymbol(p);
                    var byRef = parameter?.RefKind is RefKind.Ref or RefKind.Out;
                    return new IrParam(Naming.ToSnake(p.Identifier.Text),
                        parameter is null
                            ? LowerType(_model.GetTypeInfo(p.Type!).Type)
                            : DeclaredParameterType(parameter, LowerType(parameter.Type)))
                    {
                        ByRef = byRef,
                        Strategy = byRef ? OwnershipStrategy.RefMut : OwnershipStrategy.Move
                    };
                })
                .ToList();
            var ret = msym is null || msym.ReturnsVoid ? UnitType.Instance : LowerType(msym.ReturnType);
            var self = (msym?.IsStatic ?? m.Modifiers.Any(SyntaxKind.StaticKeyword)) ? SelfKind.None : SelfKind.Ref;

            // Abstract (or body-less) method -> a required trait method (each derived class provides it).
            if (m.Modifiers.Any(SyntaxKind.AbstractKeyword) || (m.Body is null && m.ExpressionBody is null))
            {
                methods.Add(new IrTraitMethod(name, ps, ret, self));
                continue;
            }

            _pendingHoisted.Clear();
            var fn = LowerMethod(m);
            _pendingHoisted.Clear();

            if (m.Modifiers.Any(SyntaxKind.VirtualKeyword))
            {
                var superName = name + "_super";
                methods.Add(new IrTraitMethod(superName, ps, ret, self) { Body = fn.Body });
                var call = new MethodCallExpr(new SelfRef(), superName,
                    ps.Select(p => (IrExpr)new ParamRef(p.Name) { Type = p.Type }).ToList(), null) { Type = ret };
                var deleg = ret is UnitType
                    ? new List<IrStmt> { new ExprStmt(call) }
                    : new List<IrStmt> { new ReturnStmt(call) };
                methods.Add(new IrTraitMethod(name, ps, ret, self) { Body = deleg });
            }
            else
            {
                methods.Add(new IrTraitMethod(name, ps, ret, self) { Body = fn.Body });
            }
        }

        // Get-only properties become getter methods: an abstract property -> a required `fn prop(&self)
        // -> T;`; a computed property (expression-bodied or getter-block) -> a default getter with the
        // lowered body; a virtual computed property splits into `prop` (default: self.prop_super()) +
        // `prop_super` (default: the body) so a derived `base.Prop` works, mirroring virtual methods.
        foreach (var prop in cls.Members.OfType<PropertyDeclarationSyntax>())
        {
            var psym = _model.GetDeclaredSymbol(prop);
            if (psym is null || psym.IsStatic) continue;
            var name = Naming.ToSnake(prop.Identifier.Text);
            var ret = DeclaredReturnType(psym, LowerType(psym.Type));

            if (prop.Modifiers.Any(SyntaxKind.AbstractKeyword))
            {
                methods.Add(new IrTraitMethod(name, new List<IrParam>(), ret, SelfKind.Ref));
                continue;
            }

            _pendingHoisted.Clear();
            var getterBody = LowerPropertyGetterBody(prop);
            _pendingHoisted.Clear();
            if (getterBody is null) continue;
            getterBody = CoerceReturns(getterBody, ret);

            if (prop.Modifiers.Any(SyntaxKind.VirtualKeyword))
            {
                var superName = name + "_super";
                methods.Add(new IrTraitMethod(superName, new List<IrParam>(), ret, SelfKind.Ref) { Body = getterBody });
                var call = new MethodCallExpr(new SelfRef(), superName, new List<IrExpr>(), null) { Type = ret };
                methods.Add(new IrTraitMethod(name, new List<IrParam>(), ret, SelfKind.Ref)
                    { Body = new List<IrStmt> { new ReturnStmt(call) } });
            }
            else
            {
                methods.Add(new IrTraitMethod(name, new List<IrParam>(), ret, SelfKind.Ref) { Body = getterBody });
            }
        }

        _baseFieldAccessors.Clear();
        module.Traits.Add(new IrTrait(DeclaredTypeName(cls), methods) { Symbol = sym });
    }

    // Lowers a get-only property's getter to a Rust method body, or null if the shape is unsupported.
    // Handles the expression-bodied form (`T P => expr;`) and the getter-block form (`{ get { .. } }`
    // / `{ get => expr; }`); a stored auto-property (`{ get; }`) returns null (no backing in a trait).
    private List<IrStmt>? LowerPropertyGetterBody(PropertyDeclarationSyntax prop)
    {
        if (prop.ExpressionBody is { } eb)
            return new List<IrStmt> { new ReturnStmt(LowerExpr(eb.Expression)) };

        var getter = prop.AccessorList?.Accessors
            .FirstOrDefault(a => a.Keyword.IsKind(SyntaxKind.GetKeyword));
        if (getter?.ExpressionBody is { } geb)
            return new List<IrStmt> { new ReturnStmt(LowerExpr(geb.Expression)) };
        if (getter?.Body is { } gb)
            return LowerBlock(gb);

        return null;
    }

    // A C# enum lowers to a Rust enum; explicit `= value` discriminants are preserved.
    public void LowerEnum(IrModule module, EnumDeclarationSyntax decl)
    {
        _currentOwnerName = null;
        var variants = new List<(string Name, string? Discriminant)>();
        foreach (var m in decl.Members)
        {
            string? disc = null;
            if (m.EqualsValue is { Value: { } valueExpr })
            {
                var constant = _model.GetConstantValue(valueExpr);
                disc = constant.HasValue ? constant.Value?.ToString() : valueExpr.ToString();
            }

            variants.Add((m.Identifier.Text, disc));
        }

        module.Enums.Add(new IrEnum(decl.Identifier.Text, variants) { Symbol = _model.GetDeclaredSymbol(decl) });
    }

    private sealed record LfCapture(string Name, ISymbol Symbol, RustType Type, bool ByRef, bool Mut);

    private sealed record LocalFnInfo(string Name, IReadOnlyList<LfCapture> Captures);
}