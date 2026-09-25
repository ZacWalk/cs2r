using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace cs2r.Pipeline;

internal sealed partial class Translate
{
    // A constructor of pure field assignments (`this.x = expr;`) lowers to an idiomatic
    // `new` returning a struct literal. A constructor with other logic (validation, loops,
    // method calls) binds a mutable `__self`, runs the body against it, and returns it.
    private IrFunction LowerConstructor(ConstructorDeclarationSyntax ctor, IrStruct st)
    {
        var ps = ctor.ParameterList.Parameters
            .Select(p =>
            {
                var parameter = _model.GetDeclaredSymbol(p);
                return new IrParam(Naming.ToSnake(p.Identifier.Text),
                    DeclaredParameterType(parameter, LowerType(parameter?.Type ?? _model.GetTypeInfo(p.Type!).Type)));
            })
            .ToList();
        var ctorSymbol = _model.GetDeclaredSymbol(ctor);
        var ctorName = MethodName(ctorSymbol, "new");
        var ret = new NamedType(st.Name)
        {
            TypeArgs = st.TypeParams.Select(tp => (RustType)new NamedType(tp)).ToList()
        };

        if (ctor.Initializer is { ThisOrBaseKeyword.RawKind: (int)SyntaxKind.ThisKeyword } thisInit
            && _model.GetSymbolInfo(thisInit).Symbol is IMethodSymbol targetCtor)
        {
            var args = thisInit.ArgumentList.Arguments.Select(argument => LowerExpr(argument.Expression)).ToList();
            AppendOmittedDefaults(args, targetCtor, thisInit.ArgumentList);
            CoerceArgsToParams(args, targetCtor, thisInit.ArgumentList);
            var targetName = MethodName(targetCtor, "new");
            var call = new CallExpr($"{st.Name}::{targetName}", args) { Type = ret, Symbol = targetCtor };
            return new IrFunction(ctorName, ps, ret, new List<IrStmt> { new ReturnStmt(call) })
                { Self = SelfKind.None, IsPublic = true, Symbol = ctorSymbol };
        }

        var pureAssignments = ctor.Body is null || ctor.Body.Statements.All(IsSimpleFieldAssignment);
        if (pureAssignments)
        {
            var inits = new List<(string Field, IrExpr Value)>();
            var assigned = new HashSet<string>();

            // A `: base(args)` call into a flattened or abstract-class-as-trait base initialises the base's
            // fields carried by this struct. Seed them first so the derived body/defaults don't clobber them.
            if (ComputeBaseCtorInits(ctor) is { } baseInits)
                foreach (var (bf, bv) in baseInits)
                    if (assigned.Add(bf))
                        inits.Add((bf, bv));

            if (ctor.Body is not null)
                foreach (var stmt in ctor.Body.Statements)
                {
                    var asn = (AssignmentExpressionSyntax)((ExpressionStatementSyntax)stmt).Expression;
                    var snake = FieldRustName(
                        _model.GetSymbolInfo(asn.Left).Symbol,
                        Naming.ToSnake(FieldNameOf(asn.Left)!));
                    var fieldType = st.Fields.FirstOrDefault(fld => fld.Name == snake)?.Type ?? UnitType.Instance;

                    // C# read-before-write: a bare read of an own field that this ctor has not yet
                    // assigned observes that field's DEFAULT. A Rust `new` has no `self` to read, so
                    // emit the default directly instead of an (invalid) `self.field`.
                    IrExpr value;
                    if (IsBareOwnFieldRead(asn.Right, out var readField) && !assigned.Contains(readField))
                    {
                        var readType = st.Fields.FirstOrDefault(fld => fld.Name == readField)?.Type ?? fieldType;
                        value = OptionCoerce(fieldType, DefaultValueExpr(readType) with { Type = readType });
                    }
                    else
                    {
                        value = OptionCoerce(fieldType, LowerExpr(asn.Right));
                    }

                    inits.Add((snake, value));
                    assigned.Add(snake);
                }

            foreach (var f in st.Fields)
                if (!assigned.Contains(f.Name))
                    inits.Add((f.Name, new RawExpr("Default::default()")));

            var simpleBody = new List<IrStmt> { new ReturnStmt(new StructInitExpr(ret, inits) { Type = ret }) };
            return new IrFunction(ctorName, ps, ret, simpleBody)
                { Self = SelfKind.None, IsPublic = true, Symbol = ctorSymbol };
        }

        // General body: default every field, then run the constructor logic against `__self`.
        var defaults = st.Fields.Select(f => (f.Name, DefaultValueExpr(f.Type))).ToList();
        var body = new List<IrStmt>
        {
            new LetStmt(CtorSelf, ret, new StructInitExpr(ret, defaults) { Type = ret }, true)
        };

        var prevSelf = _ctorSelf;
        _ctorSelf = CtorSelf;
        foreach (var stmt in ctor.Body!.Statements) body.Add(LowerStmt(stmt));

        _ctorSelf = prevSelf;
        body.Add(new ReturnStmt(new LocalRef(CtorSelf) { Type = ret }));
        return new IrFunction(ctorName, ps, ret, body)
            { Self = SelfKind.None, IsPublic = true, Symbol = ctorSymbol };
    }

    // The base-field initialisers contributed by a derived constructor's `: base(args)` call into an
    // abstract-class-as-trait base. Matches a base ctor of simple `this.field = param` assignments and
    // substitutes the base-call args (lowered in the derived context) for the params. Returns null if
    // there is no such base call or the base ctor isn't a plain field-init shape (caller then defaults).
    private List<(string Field, IrExpr Value)>? ComputeBaseCtorInits(ConstructorDeclarationSyntax ctor)
    {
        if (ctor.Initializer is not { } init
            || !init.ThisOrBaseKeyword.IsKind(SyntaxKind.BaseKeyword)
            || _model.GetSymbolInfo(init).Symbol is not IMethodSymbol baseCtor)
            return null;

        var baseDecl = baseCtor.DeclaringSyntaxReferences
            .Select(r => r.GetSyntax()).OfType<ConstructorDeclarationSyntax>().FirstOrDefault();
        if (baseDecl?.Body is null) return null;

        // The base-call args, lowered in the DERIVED context (they reference derived params / literals).
        var argExprs = init.ArgumentList.Arguments.Select(a => LowerExpr(a.Expression)).ToList();
        var paramIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < baseDecl.ParameterList.Parameters.Count; i++)
            paramIndex[baseDecl.ParameterList.Parameters[i].Identifier.Text] = i;

        var inits = new List<(string, IrExpr)>();
        foreach (var s in baseDecl.Body.Statements)
        {
            // Expect `this.field = param;` / `field = param;` (matched syntactically — the base ctor is
            // in another file/model, so we do not resolve symbols here).
            if (s is not ExpressionStatementSyntax
                {
                    Expression: AssignmentExpressionSyntax { OperatorToken.Text: "=" } asn
                })
                return null;

            var fieldName = asn.Left switch
            {
                MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } ma => ma.Name.Identifier.Text,
                IdentifierNameSyntax lid => lid.Identifier.Text,
                _ => null
            };
            if (fieldName is null || asn.Right is not IdentifierNameSyntax rid
                                  || !paramIndex.TryGetValue(rid.Identifier.Text, out var idx)
                                  || idx >= argExprs.Count)
                return null;

            var fieldSymbol = baseCtor.ContainingType.GetMembers(fieldName)
                .FirstOrDefault(member => member is IFieldSymbol or IPropertySymbol);
            inits.Add((FieldRustName(fieldSymbol, Naming.ToSnake(fieldName)), argExprs[idx]));
        }

        return inits;
    }

    private bool IsSimpleFieldAssignment(StatementSyntax s)
    {
        return s is ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax { OperatorToken.Text: "=" } asn }
               && FieldNameOf(asn.Left) is not null
               // A struct-literal `new` has no `self`, so an RHS that reads `this` (`Parent = this`) or an
               // own auto-property (`Tail = Head`) can't take the pure path; fall back to the `__self`
               // form (E0424 otherwise). Bare own-FIELD reads stay pure (handled as read-before-write).
               && !asn.Right.DescendantNodesAndSelf().OfType<ThisExpressionSyntax>().Any()
               && !asn.Right.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
                   .Any(id => _model.GetSymbolInfo(id).Symbol is IPropertySymbol { IsStatic: false });
    }

    private string? FieldNameOf(ExpressionSyntax left)
    {
        return left switch
        {
            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } ma => ma.Name.Identifier.Text,
            IdentifierNameSyntax id when _model.GetSymbolInfo(id).Symbol is IFieldSymbol => id.Identifier.Text,
            // A get-only/init auto-property is a backing field, so `Prop = param` is a pure field init —
            // keeps the ctor on the struct-literal path (no defaulted placeholder needing `T: Default`).
            IdentifierNameSyntax id when _model.GetSymbolInfo(id).Symbol is IPropertySymbol prop
                                         && !IsComputedProperty(prop) => id.Identifier.Text,
            _ => null
        };
    }

    // True if `rhs` is a bare read of an instance field of the enclosing type (`field` or `this.field`),
    // yielding its snake-cased name. Used to detect a constructor's read-before-write field copies.
    private bool IsBareOwnFieldRead(ExpressionSyntax rhs, out string snakeField)
    {
        snakeField = string.Empty;
        var e = rhs is ParenthesizedExpressionSyntax p ? p.Expression : rhs;
        var sym = e switch
        {
            IdentifierNameSyntax id => _model.GetSymbolInfo(id).Symbol,
            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } ma => _model.GetSymbolInfo(ma).Symbol,
            _ => null
        };
        if (sym is IFieldSymbol { IsStatic: false, IsConst: false } f)
        {
            snakeField = FieldRustName(f, Naming.ToSnake(f.Name));
            return true;
        }

        return false;
    }

    // A C# 12 primary constructor on a class/struct -> `fn new(<params>)` whose body sets each field
    // from its initializer (the params are in scope) or to a default, and stores each CAPTURED param
    // (one referenced in a method body) into a synthesized hidden field. Split into a PLAN pass (adds
    // the hidden fields, before the type-param set is fixed) and a BUILD pass (emits the `fn new`).

    // PLAN: validate the shape and add a hidden field per captured param. Returns false (caller emits
    // a gap note) for a class that also declares an explicit ctor, a base-class ctor call
    // (`: Base(arg)`), or a captured param whose snake-name collides with an existing field/property.
    // True if `t` derives from (or is) `System.Exception` — detected by walking the base chain for a
    // type named `Exception`. Such classes lower to a plain struct (the BCL Exception base is modelled
    // only as a message-carrying prelude type).
    private static bool IsExceptionType(ITypeSymbol? t)
    {
        for (var b = t as INamedTypeSymbol; b is not null; b = b.BaseType)
            if (b.Name == "Exception")
                return true;

        return false;
    }

    private bool PlanPrimaryConstructor(TypeDeclarationSyntax cls, IrStruct st, List<string> captures)
    {
        // A base-type ctor call (`: Base(arg)`) is unmodelled EXCEPT for `: Exception(message)` — an
        // Exception-derived class lowers to its own struct (the base only contributes a message we
        // don't store), mirroring the explicit-ctor exception classes that already lower clean.
        var nonExceptionBaseCtor = cls.BaseList?.Types
            .OfType<PrimaryConstructorBaseTypeSyntax>()
            .Any(b => !IsExceptionType(_model.GetTypeInfo(b.Type).Type)) == true;
        if (cls.Members.OfType<ConstructorDeclarationSyntax>().Any() || nonExceptionBaseCtor) return false;

        // Snakes already claimed by declared fields or auto-properties (a captured param can't reuse
        // one — two distinct C# storages would alias to a single Rust field).
        var claimed = new HashSet<string>(st.Fields.Select(f => f.Name), StringComparer.Ordinal);
        foreach (var prop in cls.Members.OfType<PropertyDeclarationSyntax>())
            if (IsAutoProperty(prop))
                claimed.Add(Naming.ToSnake(prop.Identifier.Text));

        foreach (var p in cls.ParameterList!.Parameters)
        {
            if (_model.GetDeclaredSymbol(p) is not IParameterSymbol psym) return false;

            if (!IsPrimaryParamCaptured(cls, psym)) continue;

            var snake = Naming.ToSnake(p.Identifier.Text);
            if (!claimed.Add(snake))
            {
                // Snake already claimed by a field/property. This is fine ONLY when that member stores
                // THIS param (`public TKey Key { get; } = key;`): a method read of `key` then resolves
                // to the same `self.key`, which the member's initializer already fills. Otherwise two
                // distinct C# storages would alias to one Rust field -> bail.
                if (!MemberInitializedFromParam(cls, snake, psym)) return false;

                continue;
            }

            captures.Add(snake);
            st.Fields.Add(new IrField(snake, LowerType(psym.Type)));
        }

        return true;
    }

    // BUILD: emit `fn new(<params>)`. Returns false (gap note) for a self-referential initializer
    // (`= Compute()` / `= otherField`) that the self-less `new` can't evaluate.
    private bool TryBuildPrimaryNew(TypeDeclarationSyntax cls, IrStruct st,
        IReadOnlyDictionary<string, ExpressionSyntax> fieldInits, IReadOnlyList<string> captures)
    {
        if (fieldInits.Values.Any(InitializerReferencesSelf)) return false;

        // Inside `new` the params resolve to themselves, not `self.<field>`.
        var savedActive = _primaryCtorActive;
        _primaryCtorActive = false;

        var ps = cls.ParameterList!.Parameters
            .Select(p => new IrParam(Naming.ToSnake(p.Identifier.Text), PrimaryParamType(p)))
            .ToList();
        var ret = new NamedType(st.Name)
        {
            TypeArgs = st.TypeParams.Select(tp => (RustType)new NamedType(tp)).ToList()
        };
        var captureSet = new HashSet<string>(captures, StringComparer.Ordinal);
        var inits = st.Fields
            .Select(f => fieldInits.TryGetValue(f.Name, out var ie)
                ? (f.Name, OptionCoerce(f.Type, LowerExpr(ie)))
                : captureSet.Contains(f.Name)
                    ? (f.Name, new ParamRef(f.Name) { Type = f.Type })
                    : (f.Name, DefaultValueExpr(f.Type)))
            .ToList();

        _primaryCtorActive = savedActive;
        var body = new List<IrStmt> { new ReturnStmt(new StructInitExpr(ret, inits) { Type = ret }) };
        st.Methods.Add(new IrFunction("new", ps, ret, body) { Self = SelfKind.None, IsPublic = true });
        return true;
    }

    // A positional record (`record Foo<T>(T A, T B)`) -> `fn new(<params>) -> Self { Self { .. } }`
    // that binds each positional field from its parameter (other body fields come from their
    // initializer or default). Records carry their positional params as fields of the same snake name,
    // so each param maps directly to its field — unlike a class primary ctor's capture mechanism.
    private void BuildRecordNew(RecordDeclarationSyntax rec, IrStruct st,
        IReadOnlyDictionary<string, ExpressionSyntax> fieldInits)
    {
        var ret = new NamedType(st.Name)
        {
            TypeArgs = st.TypeParams.Select(tp => (RustType)new NamedType(tp)).ToList()
        };
        var ps = rec.ParameterList!.Parameters
            .Select(p => new IrParam(Naming.ToSnake(p.Identifier.Text),
                LowerType(_model.GetTypeInfo(p.Type!).Type)))
            .ToList();
        var paramSet = new HashSet<string>(ps.Select(p => p.Name), StringComparer.Ordinal);
        var inits = st.Fields
            .Select(f => paramSet.Contains(f.Name)
                ? (f.Name, (IrExpr)new ParamRef(f.Name) { Type = f.Type })
                : fieldInits.TryGetValue(f.Name, out var ie)
                    ? (f.Name, OptionCoerce(f.Type, LowerExpr(ie)))
                    : (f.Name, DefaultValueExpr(f.Type)))
            .ToList();
        var body = new List<IrStmt> { new ReturnStmt(new StructInitExpr(ret, inits) { Type = ret }) };
        st.Methods.Add(new IrFunction("new", ps, ret, body) { Self = SelfKind.None, IsPublic = true });
    }

    // True if a primary-constructor param is referenced anywhere OTHER than a field/auto-property
    // initializer — i.e. captured into the instance (needs a hidden field, which v1 doesn't emit).
    private bool IsPrimaryParamCaptured(TypeDeclarationSyntax cls, IParameterSymbol param)
    {
        foreach (var idn in cls.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (idn.Identifier.Text != param.Name
                || !SymbolEqualityComparer.Default.Equals(_model.GetSymbolInfo(idn).Symbol, param))
                continue;

            // A reference inside a field/property initializer is consumed by `new`, not a capture.
            var inInitializer = idn.Ancestors().OfType<EqualsValueClauseSyntax>()
                .Any(ev => ev.Parent is VariableDeclaratorSyntax or PropertyDeclarationSyntax);
            if (!inInitializer) return true;
        }

        return false;
    }

    // True if an initializer expression reads instance state (`this`, `base`, or a non-static
    // field/property/method) — which the self-less generated `new` can't evaluate.
    private bool InitializerReferencesSelf(ExpressionSyntax expr)
    {
        foreach (var node in expr.DescendantNodesAndSelf())
            switch (node)
            {
                case ThisExpressionSyntax:
                case BaseExpressionSyntax:
                    return true;
                case IdentifierNameSyntax idn when _model.GetSymbolInfo(idn).Symbol is
                    IFieldSymbol { IsStatic: false }
                    or IPropertySymbol { IsStatic: false }
                    or IMethodSymbol { IsStatic: false, MethodKind: MethodKind.Ordinary }:
                    return true;
            }

        return false;
    }

    // True for a C# 12 primary-constructor parameter (its containing symbol is the type's primary
    // constructor). Used to redirect captured-param reads to `self.<field>` in member bodies.
    private static bool IsPrimaryCtorParam(IParameterSymbol p)
    {
        return p.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.Constructor };
    }

    // The Rust type of a primary-constructor parameter, taken from the parameter SYMBOL (which keeps
    // the nullable annotation `T?` -> `Option<T>`) rather than the type syntax (which drops it). This
    // keeps the `new` signature in lockstep with the hidden field types (also symbol-derived).
    private RustType PrimaryParamType(ParameterSyntax p)
    {
        return LowerType(_model.GetDeclaredSymbol(p)?.Type ?? _model.GetTypeInfo(p.Type!).Type);
    }

    // True if the field/auto-property whose snake name is `snake` is initialized directly from `param`
    // (`public TKey Key { get; } = key;` / `readonly X x = x;`). Such a member already stores the
    // param, so a captured read of the param can safely resolve to that same `self.<snake>` field.
    private bool MemberInitializedFromParam(TypeDeclarationSyntax cls, string snake, IParameterSymbol param)
    {
        bool FromParam(EqualsValueClauseSyntax? init)
        {
            return init?.Value is IdentifierNameSyntax idn
                   && SymbolEqualityComparer.Default.Equals(_model.GetSymbolInfo(idn).Symbol, param);
        }

        foreach (var prop in cls.Members.OfType<PropertyDeclarationSyntax>())
            if (IsAutoProperty(prop) && Naming.ToSnake(prop.Identifier.Text) == snake && FromParam(prop.Initializer))
                return true;

        foreach (var fld in cls.Members.OfType<FieldDeclarationSyntax>())
        foreach (var v in fld.Declaration.Variables)
            if (Naming.ToSnake(v.Identifier.Text) == snake && FromParam(v.Initializer))
                return true;

        return false;
    }
}