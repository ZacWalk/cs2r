using Microsoft.CodeAnalysis;

namespace cs2r.Pipeline;

// ---------------------------------------------------------------------------
// Typed intermediate representation (IR).
//
// The IR sits between Roslyn's bound tree (IOperation) and Rust source. Unlike
// the syntax-directed emitter, every value-bearing node carries a resolved C#
// type and a *computed* OwnershipStrategy, so later passes can decide borrows
// and smart-pointer wrapping instead of guessing from syntax shape.
// ---------------------------------------------------------------------------

/// <summary>
///     How a value is owned/passed in Rust. The solver picks the LOWEST strategy on
///     this lattice that satisfies the value's observed usage (see OwnershipSolver).
/// </summary>
internal enum OwnershipStrategy
{
    /// <summary>Primitive/value type: freely copied (`i32`, `f64`, `bool`).</summary>
    Copy,

    /// <summary>Owned by move (`T`). Single owner, tree-shaped, no aliasing.</summary>
    Move,

    /// <summary>Shared immutable borrow (`&T`). Does not escape; not mutated.</summary>
    Ref,

    /// <summary>Exclusive mutable borrow (`&mut T`). Does not escape; mutated.</summary>
    RefMut,

    /// <summary>Heap, single owner (`Box&lt;T&gt;`). Recursive type / trait object.</summary>
    Box,

    /// <summary>Shared ownership, immutable, single-threaded (`Rc&lt;T&gt;`).</summary>
    Rc,

    /// <summary>Shared + mutated, single-threaded (`Rc&lt;RefCell&lt;T&gt;&gt;`).</summary>
    RcRefCell,

    /// <summary>Shared ownership, immutable, cross-thread (`Arc&lt;T&gt;`).</summary>
    Arc,

    /// <summary>Shared + mutated, cross-thread (`Arc&lt;Mutex&lt;T&gt;&gt;`).</summary>
    ArcMutex
}

// ---- Types ----------------------------------------------------------------

/// <summary>A Rust type. Carries the originating C# symbol where known.</summary>
internal abstract record RustType
{
    public ITypeSymbol? CSharp { get; init; }
}

internal sealed record PrimType(string Name) : RustType
{
    public static readonly PrimType I32 = new("i32");
    public static readonly PrimType I64 = new("i64");
    public static readonly PrimType U64 = new("u64");
    public static readonly PrimType USize = new("usize");
    public static readonly PrimType F64 = new("f64");
    public static readonly PrimType Bool = new("bool");
}

internal sealed record StringType : RustType;

internal sealed record UnitType : RustType
{
    public static readonly UnitType Instance = new();
}

/// <summary>A named, user-defined type (struct/enum). Wrapping is decided later.</summary>
internal sealed record NamedType(string Name, OwnershipStrategy Strategy = OwnershipStrategy.Move) : RustType
{
    /// <summary>Generic type arguments, e.g. the `i32` in `Stack&lt;i32&gt;` (empty for non-generic).</summary>
    public IReadOnlyList<RustType> TypeArgs { get; init; } = Array.Empty<RustType>();
}

internal sealed record VecType(RustType Elem) : RustType;

internal sealed record SliceType(RustType Elem, bool Mutable) : RustType;

internal sealed record ArrayType(RustType Elem, int Size) : RustType;

internal sealed record OptionType(RustType Inner) : RustType;

/// <summary>An owning heap allocation (`Box&lt;T&gt;`), used to give a recursive type a finite size.</summary>
internal sealed record BoxType(RustType Inner) : RustType;

/// <summary>A fallible return type, rendered via the crate's `Result&lt;T&gt;` alias (`Result<T, Error>`).</summary>
internal sealed record ResultType(RustType Ok) : RustType;

/// <summary>An explicit borrow of another type (`&T` / `&mut T`).</summary>
internal sealed record RefType(RustType Inner, bool Mutable) : RustType;

/// <summary>A raw pointer (`*const T` / `*mut T`) — only from an unportable `unsafe`/P/Invoke context,
/// where the containing method body is a `todo!()` stub, so the pointer is never actually dereferenced.</summary>
internal sealed record PtrType(RustType Inner, bool Mutable) : RustType;

/// <summary>
///     A C# interface used as a VALUE type (field/param/return) -> a boxed trait object
///     (`Box&lt;dyn Trait&gt;`). Bare `Trait` is not a type in Rust 2021 (E0782).
/// </summary>
internal sealed record DynTraitType(string Name, IReadOnlyList<RustType> TypeArgs) : RustType;

/// <summary>A C# delegate (`Func`/`Action`/`Predicate`) -> a Rust closure trait (`impl Fn(A) -> R`).</summary>
internal sealed record DynFnType(IReadOnlyList<RustType> Params, RustType Ret) : RustType;

/// <summary>A C# tuple type `(int, string)` -> a Rust tuple type `(i32, String)`.</summary>
internal sealed record TupleType(IReadOnlyList<RustType> Elems) : RustType;

/// <summary>
///     A lazily-evaluated sequence (`impl Iterator&lt;Item = T&gt;`), used for `IEnumerable&lt;T&gt;`
///     getters lowered to `std::iter::from_fn`. Distinguishes a lazy iterator value from the eager
///     `Vec` that `IEnumerable` otherwise maps to.
/// </summary>
internal sealed record ImplIteratorType(RustType Item) : RustType;
// ---- Expressions ----------------------------------------------------------

internal abstract record IrExpr
{
    /// <summary>Resolved type of this expression's value.</summary>
    public RustType Type { get; init; } = UnitType.Instance;
}

internal sealed record LiteralExpr(string Text) : IrExpr;

internal sealed record LocalRef(string Name) : IrExpr;

internal sealed record ParamRef(string Name) : IrExpr;

internal sealed record SelfRef : IrExpr;

internal sealed record FieldAccess(IrExpr Receiver, string Field) : IrExpr;

internal sealed record IndexAccess(IrExpr Receiver, IrExpr Index) : IrExpr;

internal sealed record BinaryExpr(string Op, IrExpr Left, IrExpr Right) : IrExpr;

internal sealed record UnaryExpr(string Op, IrExpr Operand) : IrExpr;

internal sealed record CastExpr(IrExpr Operand, RustType Target) : IrExpr;

/// <summary>
/// A pattern-binding condition (`let Some(binding) = source`) used as the condition of an
/// <see cref="IfStmt"/> or <see cref="WhileStmt"/>, rendering as Rust `if let` / `while let`.
/// Lowered from BCL `Try*(out var binding)` calls used in an if/while condition.
/// </summary>
internal sealed record LetCondExpr(string Binding, RustType BindType, IrExpr Source) : IrExpr
{
    // The enum-variant pattern head bound by the `let` condition — `Some` for an `Option` source,
    // `Ok` for a `Result` source (`if let Ok(x) = s.parse()` reads better than matching `.ok()`).
    public string Pattern { get; init; } = "Some";
}

/// <summary>A call to a free function or an in-IR method.</summary>
internal sealed record CallExpr(string Callee, IReadOnlyList<IrExpr> Args, IrExpr? Receiver = null) : IrExpr
{
    /// <summary>Resolved target for static in-source calls (drives the fallibility call graph).</summary>
    public IMethodSymbol? Symbol { get; init; }
}

/// <summary>A method call resolved to a symbol (used for borrow inference of args).</summary>
internal sealed record MethodCallExpr(IrExpr Receiver, string Method, IReadOnlyList<IrExpr> Args, IMethodSymbol? Symbol)
    : IrExpr;

internal sealed record NewExpr(NamedType Target, IReadOnlyList<IrExpr> Args, IMethodSymbol? Symbol = null) : IrExpr;

/// <summary>A struct literal (`T { field: value, ... }`), e.g. lowered from a constructor.</summary>
internal sealed record StructInitExpr(NamedType Target, IReadOnlyList<(string Field, IrExpr Value)> Inits) : IrExpr;

/// <summary>A mapped intrinsic (e.g. `Math.Sqrt` -&gt; `(x as f64).sqrt()`).</summary>
internal sealed record IntrinsicExpr(string Name, IReadOnlyList<IrExpr> Args) : IrExpr;

/// <summary>An array/collection literal (`vec![a, b, c]`).</summary>
internal sealed record ArrayInitExpr(IReadOnlyList<IrExpr> Elems) : IrExpr;

/// <summary>A sized array allocation (`vec![value; count as usize]`).</summary>
internal sealed record ArrayRepeatExpr(IrExpr Value, IrExpr Count) : IrExpr;

/// <summary>A C# conditional `a ? b : c`, lowered to a Rust `if` expression.</summary>
internal sealed record CondExpr(IrExpr Cond, IrExpr Then, IrExpr Else) : IrExpr;

/// <summary>An expression-bodied lambda, lowered to a Rust closure (`|x| body`).</summary>
internal sealed record ClosureExpr(IReadOnlyList<string> Params, IrExpr Body) : IrExpr
{
    public IReadOnlyList<RustType>? ExplicitParamTypes { get; init; }
}

/// <summary>A tuple literal (`(a, b)`).</summary>
internal sealed record TupleExpr(IReadOnlyList<IrExpr> Items) : IrExpr;

/// <summary>A half-open range (`(start..end)`), e.g. from `Enumerable.Range`.</summary>
internal sealed record RangeExpr(IrExpr Start, IrExpr End) : IrExpr;

/// <summary>A prefix slice `recv[..(end) as usize]`, e.g. from `Array.Copy`.</summary>
internal sealed record SliceRangeExpr(IrExpr Recv, IrExpr End) : IrExpr;

/// <summary>
///     A borrowed bounded slice `recv[(start) as usize..(end) as usize]` (no copy), e.g. from
///     the offset+length overloads of `Array.Copy`/`Array.Fill`/`Array.Clear`/`Array.IndexOf`.
/// </summary>
internal sealed record SliceFromToExpr(IrExpr Recv, IrExpr Start, IrExpr End) : IrExpr;

/// <summary>
///     A C# range-indexer slice `recv[start..end].to_vec()` (an owned sub-Vec, matching C#
///     array slicing which copies). A null <c>Start</c>/<c>End</c> is an open bound.
/// </summary>
internal sealed record SliceExpr(IrExpr Recv, IrExpr? Start, IrExpr? End) : IrExpr;

/// <summary>
///     A block expression that binds one temp then yields a value (`({ let n = init; body })`).
///     Used to evaluate a non-trivial scrutinee once before a switch-expression's `if/else` chain.
/// </summary>
internal sealed record LetExpr(string Name, IrExpr Init, IrExpr Body) : IrExpr;

/// <summary>A fallible call propagated with Rust's `?` operator (`expr?`).</summary>
internal sealed record TryExpr(IrExpr Inner) : IrExpr;

/// <summary>Raw, pre-rendered Rust (escape hatch for mapped intrinsics like Math.*).</summary>
internal sealed record RawExpr(string Rust) : IrExpr;

/// <summary>One arm of a <see cref="MatchExpr" />: a pre-rendered Rust pattern, an optional `when`
///     guard, and the arm's value expression.</summary>
internal sealed record MatchArm(string Pattern, IrExpr? Guard, IrExpr Body);

/// <summary>
///     A Rust `match` used in expression position, lowered from a C# type-pattern `switch` expression
///     over a closed class hierarchy (`restriction switch { AndRestriction a => .., _ => .. }` ->
///     `match restriction { Restriction::AndRestriction(a) => .., _ => .. }`). The arm patterns are
///     pre-rendered strings since they encode enum-variant downcasts that have no other IR shape.
/// </summary>
internal sealed record MatchExpr(IrExpr Scrutinee, IReadOnlyList<MatchArm> Arms) : IrExpr;

/// <summary>
///     A read of a module-level `static NAME: LazyLock&lt;T&gt;` (a C# `static` field). Renders as the
///     bare name — deref coercion serves method-call receivers — but in a MOVE position (return/assign/
///     let-init) the clone pass appends `.clone()` to materialize an owned `T` out of the `LazyLock`.
/// </summary>
internal sealed record StaticReadExpr(string Name) : IrExpr;

/// <summary>
///     A braced block expression `({ stmts; result })` that runs side-effecting statements then
///     yields a value. Used to lower a C# assignment-in-expression-position (`(x = e) != 1`) to
///     `({ x = e; x })` — Rust has no assignment-as-value, so the assignment becomes a statement
///     and the (Copy) target is yielded.
/// </summary>
internal sealed record BlockExpr(IReadOnlyList<IrStmt> Stmts, IrExpr Result) : IrExpr;

// ---- Statements -----------------------------------------------------------

internal abstract record IrStmt;

internal sealed record LetStmt(string Name, RustType DeclaredType, IrExpr? Init, bool Mutable) : IrStmt
{
    public bool Mutable { get; set; } = Mutable;
}

internal sealed record AssignStmt(IrExpr Target, string Op, IrExpr Value) : IrStmt;

internal sealed record ExprStmt(IrExpr Expr) : IrStmt;

internal sealed record ReturnStmt(IrExpr? Value) : IrStmt;

internal sealed record IfStmt(IrExpr Cond, IReadOnlyList<IrStmt> Then, IReadOnlyList<IrStmt>? Else) : IrStmt;

internal sealed record WhileStmt(IrExpr Cond, IReadOnlyList<IrStmt> Body) : IrStmt;

/// <summary>A `for i in start..end` range loop (lowered from C-style int for).</summary>
internal sealed record ForRangeStmt(string Var, IrExpr Start, IrExpr End, bool Inclusive, IReadOnlyList<IrStmt> Body)
    : IrStmt;

/// <summary>
///     A `foreach (var x in coll)` loop, lowered to `for x in &coll` (or `for x in coll`
///     when <paramref name="ByRef" /> is false — e.g. the iterator is already owned, like
///     `expression.chars()` for a C# `string`).
/// </summary>
internal sealed record ForEachStmt(
    string Var,
    IrExpr Iter,
    IReadOnlyList<IrStmt> Body,
    bool ByRef = true,
    bool DerefBind = false) : IrStmt;

/// <summary>
///     A statement block (`{ ... }`), used to scope a desugared C-style `for`.
///     When <see cref="Transparent" /> is set the braces are omitted and the inner statements
///     render inline, so new bindings stay visible in the enclosing scope (e.g. deconstruction).
/// </summary>
internal sealed record BlockStmt(IReadOnlyList<IrStmt> Stmts) : IrStmt
{
    public bool Transparent { get; init; }
}

/// <summary>A `throw` lowered to a `panic!` (string-literal or `"{}"`-formatted).</summary>
internal sealed record PanicStmt(string? LiteralMessage, IrExpr? DynMessage) : IrStmt;

/// <summary>
///     A C# <c>throw</c>, carrying the exception type and message. Renders as <c>panic!</c>
///     by default; <see cref="ResultLowering" /> rewrites it to <c>return Err(Error::Variant(msg))</c>
///     in any method the fallibility analysis proved can fail.
/// </summary>
internal sealed record ThrowStmt(string ExceptionType, string? LiteralMessage, IrExpr? DynMessage) : IrStmt;

internal sealed record RawStmt(string Rust) : IrStmt;

/// <summary>
///     A C# <c>try</c>/<c>catch</c>/<c>finally</c> lowered to a Rust <c>Result</c> boundary: the try
///     body runs inside an immediately-invoked closure returning <c>Result</c>, and a <c>match</c> on
///     its result runs the matching <c>catch</c> handler (selected by <see cref="Error" /> variant) or
///     re-propagates an uncaught error; <c>finally</c> runs afterwards. When <see cref="ReturnsValue" />
///     the try body always returns, so the closure yields <c>Result&lt;T&gt;</c> and the <c>Ok</c> arm
///     returns that value; otherwise it is a side-effecting body yielding <c>Result&lt;()&gt;</c>.
/// </summary>
internal sealed record TryCatchStmt(
    IReadOnlyList<IrStmt> Try,
    IReadOnlyList<CatchClause> Catches,
    IReadOnlyList<IrStmt> Finally,
    bool ReturnsValue,
    RustType ValueType) : IrStmt
{
    /// <summary>Set by <see cref="ResultLowering" />: whether the enclosing fn returns <c>Result</c>.</summary>
    public bool MethodFallible { get; init; }
}

/// <summary>
///     One <c>catch</c> clause: the caught <see cref="Error" /> variant (null = a general
///     <c>catch</c>/<c>catch (Exception)</c> that matches any error), an optional bound name, and the
///     handler body.
/// </summary>
internal sealed record CatchClause(string? Variant, string? Binding, IReadOnlyList<IrStmt> Handler);

/// <summary>One arm of a <see cref="MatchStmt" />: a pre-rendered Rust pattern and the arm body.</summary>
internal sealed record MatchStmtArm(string Pattern, IReadOnlyList<IrStmt> Body);

/// <summary>
///     A Rust `match` used in statement position, lowered from a C# type-pattern `switch` statement
///     over a closed class hierarchy (`switch (r) { case AndRestriction a: ..; break; }` ->
///     `match r { Restriction::AndRestriction(a) => { .. }, _ => {} }`).
/// </summary>
internal sealed record MatchStmt(IrExpr Scrutinee, IReadOnlyList<MatchStmtArm> Arms) : IrStmt;

// ---- Declarations ---------------------------------------------------------

internal enum SelfKind
{
    None, // free / static function
    Value, // self
    Ref, // &self
    RefMut // &mut self
}

internal sealed record IrParam(string Name, RustType Type)
{
    public OwnershipStrategy Strategy { get; set; } = OwnershipStrategy.Move;
    public bool ByRef { get; set; }
    public bool Mutated { get; set; }
    public bool Escapes { get; set; }
}

internal sealed record IrField(string Name, RustType Type)
{
    public OwnershipStrategy Strategy { get; set; } = OwnershipStrategy.Move;
}

/// <summary>A C# `const` field lowered to a Rust associated const (`const NAME: T = value;`).</summary>
internal sealed record IrConst(string Name, RustType Type, IrExpr Value);

/// <summary>
///     A C# `static` (non-const) field -> a module-level `static NAME: LazyLock&lt;T&gt; = ..`.
///     Lazily initialised so non-const collection initialisers (e.g. a `HashSet`) are legal, and
///     referenced by a bare path (no `self`) from the class's static methods.
/// </summary>
internal sealed record IrStaticField(string Name, RustType Type, IrExpr Init)
{
    public bool IsPublic { get; init; } = true;
}

internal sealed record IrFunction(
    string Name,
    IReadOnlyList<IrParam> Params,
    RustType ReturnType,
    IReadOnlyList<IrStmt> Body)
{
    public SelfKind Self { get; set; } = SelfKind.None;
    public bool IsPublic { get; init; } = true;
    public IMethodSymbol? Symbol { get; init; }

    /// <summary>Set by <see cref="FallibilityAnalysis" />: this method can fail (returns `Result`).</summary>
    public bool IsFallible { get; set; }
    public List<string> Gaps { get; init; } = new();

    /// <summary>Generic type parameters declared on this method (e.g. `U` in `fn foo&lt;U&gt;`).</summary>
    public IReadOnlyList<string> TypeParams { get; init; } = Array.Empty<string>();

    /// <summary>Rust outer attributes to emit before the signature (e.g. `#[test]`, `#[should_panic]`).</summary>
    public IReadOnlyList<string> Attributes { get; init; } = Array.Empty<string>();
}

internal sealed record IrStruct(string Name, List<IrField> Fields)
{
    public List<IrFunction> Methods { get; } = new();
    public List<IrConst> Consts { get; } = new();
    public List<IrInterfaceImpl> InterfaceImpls { get; } = new();
    public INamedTypeSymbol? Symbol { get; init; }

    /// <summary>
    ///     Struct-level generic params (only those used in a FIELD; field-unused params move
    ///     onto the methods that use them, to avoid Rust's E0392 "type parameter never used").
    /// </summary>
    public IReadOnlyList<string> TypeParams { get; set; } = Array.Empty<string>();
}

/// <summary>A C# interface lowered to a Rust trait (method signatures only).</summary>
internal sealed record IrTrait(string Name, IReadOnlyList<IrTraitMethod> Methods)
{
    public INamedTypeSymbol? Symbol { get; init; }
    public IReadOnlyList<string> TypeParams { get; init; } = Array.Empty<string>();

    /// <summary>Emit `fn as_any(&self) -> &dyn Any;` so trait objects can be downcast (`is`/`as`).</summary>
    public bool ProvidesAsAny { get; init; }

    /// <summary>Interface names this trait can be cross-cast TO (`x is IOther`): each gets a default
    ///     `fn as_iother(&self) -> Option&lt;&amp;dyn IOther&gt; { None }` that implementers override.</summary>
    public IReadOnlyList<string> CrossCastTargets { get; init; } = Array.Empty<string>();
}

internal sealed record IrTraitMethod(string Name, IReadOnlyList<IrParam> Params, RustType ReturnType, SelfKind Self)
{
    /// <summary>A default method body (from a C# `virtual`/non-abstract base method); null = required.</summary>
    public IReadOnlyList<IrStmt>? Body { get; init; }

    /// <summary>The declaring interface method, so call sites through a trait object can look up this
    ///     method's parameter strategies (a call through `Box&lt;dyn Trait&gt;` resolves to THIS symbol).</summary>
    public ISymbol? Symbol { get; init; }
}

/// <summary>
///     A C# class's implementation of an interface -> a Rust `impl Trait for Type` block. The
///     methods stay inherent on the struct (analyzed/rendered normally); the impl renders forwarding
///     stubs that delegate to them (inherent items win method resolution, so there's no recursion).
/// </summary>
internal sealed record IrInterfaceImpl(
    string TraitName,
    IReadOnlyList<RustType> TraitArgs,
    IReadOnlyList<IrInterfaceMethod> Methods)
{
    /// <summary>Emit `fn as_any(&self) -> &dyn Any { self }` so this type can be downcast to.</summary>
    public bool NeedsAsAny { get; init; }

    /// <summary>Interface names this type implements that are cross-cast targets: each gets an override
    ///     `fn as_iother(&self) -> Option&lt;&amp;dyn IOther&gt; { Some(self) }` in this impl block.</summary>
    public IReadOnlyList<string> CrossCastImpls { get; init; } = Array.Empty<string>();
}

/// <summary>
///     The TRAIT-side signature of one implemented interface method (substituted param/return
///     types, `&self` for an instance method) -- the impl must match this exactly, so it is captured
///     from the interface symbol rather than reusing the inherent method's analyzed (strategy) signature.
/// </summary>
internal sealed record IrInterfaceMethod(
    string Name,
    SelfKind Self,
    IReadOnlyList<IrParam> Params,
    RustType ReturnType)
{
    public string? InherentName { get; init; }
}

/// <summary>A C# enum lowered to a Rust enum (optionally with explicit discriminants).</summary>
internal sealed record IrEnum(string Name, IReadOnlyList<(string Name, string? Discriminant)> Variants)
{
    public INamedTypeSymbol? Symbol { get; init; }

    /// <summary>
    ///     For a closed C# class hierarchy lowered to a Rust sum type, the per-variant payload type
    ///     (aligned with <see cref="Variants" />; a null entry = a fieldless variant). Non-null marks
    ///     this as an ADT enum (`enum E { Variant(Payload), .. }`) rather than a C-like enum.
    /// </summary>
    public IReadOnlyList<RustType?>? Payloads { get; init; }

    public bool IsAdt => Payloads is not null;
}

internal sealed record IrModule(List<string> Path)
{
    public List<IrStruct> Structs { get; } = new();
    public List<IrTrait> Traits { get; } = new();
    public List<IrEnum> Enums { get; } = new();
    public List<IrFunction> Functions { get; } = new();

    /// <summary>
    ///     Module-level statics for classes' `static` fields (rendered at top level so a class's
    ///     methods reference them by bare path, no `self`).
    /// </summary>
    public List<IrStaticField> Statics { get; } = new();

    /// <summary>Type names observed crossing a thread/Task boundary (Phase 4 fact).</summary>
    public HashSet<string> ThreadEscapingTypeNames { get; } = new();
}