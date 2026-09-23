using Microsoft.CodeAnalysis;

namespace cs2r.Pipeline;

internal sealed partial class Translate
{
    // Cache of closed-hierarchy detection, keyed by the BASE type symbol. A non-null value is the
    // ordered list of leaf subclasses (the enum variants); a null value means "not a closed hierarchy".
    private readonly Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>?> _hierarchyCache =
        new(SymbolEqualityComparer.Default);

    // Lazily-built map from every corpus class to its DIRECT subclasses, used to enumerate a base's
    // leaves. Built once per Translate from the whole compilation; null until first use.
    private Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>>? _directSubclasses;

    /// <summary>
    ///     A C# abstract class with ≥2 sealed leaf subclasses, dispatched by type-pattern matching, is
    ///     a discriminated union and lowers to a Rust sum-type `enum`. The gate is deliberately tight so
    ///     it never converts a corpus POLYMORPHISM hierarchy (virtual/template-method dispatch through a
    ///     base reference), which would break: the base must be abstract, non-generic, corpus-defined,
    ///     derive directly from `object`, and ALL its direct subclasses must be sealed, non-generic,
    ///     corpus-defined leaves. Returns the variant subclasses (declaration order) or null.
    /// </summary>
    private List<INamedTypeSymbol>? GetClosedHierarchy(INamedTypeSymbol? baseSym)
    {
        if (baseSym is null) return null;
        baseSym = baseSym.OriginalDefinition;
        if (_hierarchyCache.TryGetValue(baseSym, out var cached)) return cached;

        // Re-entrancy / default: record "not a hierarchy" first so a self-referential walk terminates.
        _hierarchyCache[baseSym] = null;

        if (baseSym.TypeKind != TypeKind.Class
            || !baseSym.IsAbstract
            || baseSym.IsGenericType
            || baseSym.DeclaringSyntaxReferences.Length == 0
            || baseSym.BaseType is not { SpecialType: SpecialType.System_Object })
            return null;

        var subs = DirectSubclassesOf(baseSym);
        if (subs.Count < 2) return null;

        foreach (var s in subs)
            if (!s.IsSealed || s.IsGenericType || s.DeclaringSyntaxReferences.Length == 0
                || s.TypeKind != TypeKind.Class)
                return null;

        var ordered = subs
            .OrderBy(s => s.DeclaringSyntaxReferences[0].Span.Start)
            .ToList();
        _hierarchyCache[baseSym] = ordered;
        return ordered;
    }

    /// <summary>True if <paramref name="sym" /> is the BASE of a closed hierarchy (lowered to an enum).</summary>
    private bool IsClosedHierarchyBase(INamedTypeSymbol? sym) => GetClosedHierarchy(sym) is not null;

    /// <summary>
    ///     A field-less OR readonly-field abstract class (no mutable state) that is NOT a closed
    ///     hierarchy lowers to a Rust TRAIT: abstract methods become required methods, non-abstract
    ///     methods become default methods, readonly fields become required accessor methods, and
    ///     abstract/computed get-only properties become required/default getter methods (each derived
    ///     struct carries the fields and implements the required members). Gate (v3): abstract,
    ///     non-generic, corpus-defined, derives directly from <c>object</c>, has NO mutable instance
    ///     fields, every instance property is a get-only abstract-or-computed getter (no setter, no
    ///     stored auto-property), and is not a closed hierarchy.
    /// </summary>
    private bool IsTraitAbstractBase(INamedTypeSymbol? sym)
    {
        if (sym is null) return false;
        sym = sym.OriginalDefinition;
        if (sym.TypeKind != TypeKind.Class
            || !sym.IsAbstract
            || sym.IsGenericType
            || sym.DeclaringSyntaxReferences.Length == 0
            || sym.BaseType is not { SpecialType: SpecialType.System_Object })
            return false;
        if (IsClosedHierarchyBase(sym)) return false;

        foreach (var mem in sym.GetMembers())
        {
            // A Rust trait can't hold state: readonly fields are OK (accessor methods + derived-struct
            // fields), but a mutable field bails (to the current struct behaviour).
            if (mem is IFieldSymbol { IsStatic: false, IsConst: false, IsReadOnly: false })
                return false;

            // Instance properties are OK only as get-only abstract-or-computed getters: a settable
            // property or a stored get-only auto-property needs backing state a trait can't model.
            if (mem is IPropertySymbol { IsStatic: false } p
                && (p.SetMethod is not null || !IsComputedProperty(p)))
                return false;
        }

        return true;
    }

    // The readonly instance fields of a trait-abstract-base, in declaration order (they become trait
    // accessor methods and are carried by each derived struct). Includes fields inherited nowhere (v2
    // is single-level: the base derives directly from object).
    private static IReadOnlyList<IFieldSymbol> BaseTraitFields(INamedTypeSymbol baseSym) =>
        baseSym.GetMembers().OfType<IFieldSymbol>()
            .Where(f => f is { IsStatic: false, IsConst: false })
            .ToList();


    /// <summary>True if <paramref name="sym" />'s direct base class lowers to a trait (see IsTraitAbstractBase).</summary>
    private bool DerivesFromTraitAbstractBase(INamedTypeSymbol? sym) =>
        sym?.BaseType is { } b && IsTraitAbstractBase(b);


    /// <summary>
    ///     If <paramref name="sym" /> is a leaf of a closed hierarchy, yields the enum name (the base)
    ///     and this leaf's variant name (the subclass's own name).
    /// </summary>
    private bool TryGetHierarchyVariant(INamedTypeSymbol? sym, out string enumName, out string variantName)
    {
        enumName = variantName = string.Empty;
        if (sym is null) return false;
        sym = sym.OriginalDefinition;
        var baseSym = sym.BaseType;
        if (baseSym is null || GetClosedHierarchy(baseSym) is not { } leaves) return false;
        if (!leaves.Contains(sym, SymbolEqualityComparer.Default)) return false;
        enumName = baseSym.Name;
        variantName = sym.Name;
        return true;
    }

    private List<INamedTypeSymbol> DirectSubclassesOf(INamedTypeSymbol baseSym)
    {
        if (_directSubclasses is null)
        {
            _directSubclasses = new Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>>(SymbolEqualityComparer.Default);
            if (_compilation is not null)
                foreach (var t in AllNamedTypes(_compilation.GlobalNamespace))
                {
                    var b = t.BaseType?.OriginalDefinition;
                    if (b is null) continue;
                    if (!_directSubclasses.TryGetValue(b, out var list))
                        _directSubclasses[b] = list = new List<INamedTypeSymbol>();
                    list.Add(t);
                }
        }

        return _directSubclasses.TryGetValue(baseSym, out var subs) ? subs : new List<INamedTypeSymbol>();
    }

    private static IEnumerable<INamedTypeSymbol> AllNamedTypes(INamespaceSymbol ns)
    {
        foreach (var t in ns.GetTypeMembers())
        {
            yield return t;
            foreach (var nested in t.GetTypeMembers())
                yield return nested;
        }

        foreach (var child in ns.GetNamespaceMembers())
        foreach (var t in AllNamedTypes(child))
            yield return t;
    }

    /// <summary>
    ///     Build the Rust sum-type enum for a closed-hierarchy base: one variant per leaf subclass,
    ///     each carrying the subclass struct BOXED (`enum E { Leaf(Box&lt;Leaf&gt;), .. }`). Boxing every
    ///     payload gives the enum a finite size regardless of recursion (a C# class is a heap reference
    ///     anyway, so `Box` is the faithful model). The leaf structs themselves lower separately.
    /// </summary>
    private void LowerClosedHierarchyEnum(IrModule module, INamedTypeSymbol baseSym)
    {
        var leaves = GetClosedHierarchy(baseSym)!;
        var variants = new List<(string Name, string? Discriminant)>(leaves.Count);
        var payloads = new List<RustType?>(leaves.Count);
        foreach (var leaf in leaves)
        {
            variants.Add((leaf.Name, null));
            payloads.Add(new BoxType(new NamedType(leaf.Name)));
        }

        module.Enums.Add(new IrEnum(baseSym.Name, variants) { Symbol = baseSym, Payloads = payloads });
    }
}
