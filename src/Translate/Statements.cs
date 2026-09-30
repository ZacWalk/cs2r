using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace cs2r.Pipeline;

internal sealed partial class Translate
{
    private IrStmt LowerStmt(StatementSyntax s)
    {
        switch (s)
        {
            case LocalDeclarationStatementSyntax local:
            {
                // `int x, y;` / `int p = 1, q = 2;` declares MULTIPLE variables in one statement — emit a
                // `let` for EACH declarator (a transparent block keeps them in the enclosing scope), not
                // just the first (which would drop `y`/`q` and leave later uses unbound).
                var decls = new List<IrStmt>();
                foreach (var v in local.Declaration.Variables)
                {
                    var init = v.Initializer is null ? null : LowerExpr(v.Initializer.Value);
                    var variableSymbol = _model.GetDeclaredSymbol(v) as ILocalSymbol;
                    var t = init?.Type ?? LowerType(variableSymbol?.Type ?? _model.GetTypeInfo(local.Declaration.Type).Type);
                    var declaredType = LowerType(variableSymbol?.Type);
                    if (IsObjectType(declaredType))
                    {
                        t = declaredType;
                        if (init is not null) init = ObjectCoerce(t, init);
                    }
                    if (init is ParamRef && t is StringType or VecType)
                        init = new MethodCallExpr(init, "clone", Array.Empty<IrExpr>(), null) { Type = t };
                    if (init is null && variableSymbol is not null
                        && OutArgumentOptionType(variableSymbol, v) is { } outOptionType)
                        t = outOptionType;
                    if (init is null && IsPassedAsOutArgument(v))
                        init = DefaultValueExpr(t) with { Type = t };
                    var name = Naming.ToSnake(v.Identifier.Text);
                    // A local bound to a lazy iterator keeps that type so later reads pass through
                    // `LowerToIterator` un-`.iter()`'d (e.g. `var seq = new X().Sequence.Take(10);`).
                    if (t is ImplIteratorType) _iterLocals[name] = t;
                    // A local whose Rust type is `Option<T>` but whose C# type is a non-nullable `T`
                    // (a `T x = null;` default or a `T x = y as T;` cast) — record it so null tests and
                    // value uses (`.Length`, indexing, arg passing) treat/unwrap it as an Option.
                    if (t is OptionType && _model.GetDeclaredSymbol(v) is not null)
                        _optionLocals[name] = t;
                    decls.Add(new LetStmt(name, t, init, false));
                }

                return decls.Count == 1 ? decls[0] : new BlockStmt(decls) { Transparent = true };
            }

            case ThrowStatementSyntax th:
                return LowerThrow(th.Expression);

            case ExpressionStatementSyntax es:
                return LowerExprStatement(es.Expression);

            case ReturnStatementSyntax r:
                return new ReturnStmt(r.Expression is null ? null : LowerExpr(r.Expression));

            // Eager iterator lowering: `yield return x` -> `__yield.push(x)`; `yield break` -> `return __yield`.
            case YieldStatementSyntax ys when _yieldVar is not null:
                return ys.Expression is not null
                    ? new ExprStmt(new MethodCallExpr(new LocalRef(_yieldVar), "push",
                        new List<IrExpr> { LowerExpr(ys.Expression) }, null))
                    : new ReturnStmt(new LocalRef(_yieldVar));

            case IfStatementSyntax ifs when TryLowerTryGetValueIf(ifs, out var tgvIf):
                return tgvIf!;

            case IfStatementSyntax ifs when TryLowerTryOutVarCond(ifs.Condition, ifs.Statement, out var ifLet):
            {
                var then = LowerBlock(ifs.Statement);
                var els = ifs.Else is null ? null : LowerBlock(ifs.Else.Statement);
                return new IfStmt(ifLet!, then, els);
            }

            case IfStatementSyntax ifs:
            {
                var then = LowerBlock(ifs.Statement);
                var els = ifs.Else is null ? null : LowerBlock(ifs.Else.Statement);
                return new IfStmt(LowerExpr(ifs.Condition), then, els);
            }

            case WhileStatementSyntax w when TryLowerTryOutVarCond(w.Condition, w.Statement, out var whileLet):
                return new WhileStmt(whileLet!, LowerBlock(w.Statement));

            case WhileStatementSyntax w:
                return new WhileStmt(LowerExpr(w.Condition), LowerBlock(w.Statement));

            case ForStatementSyntax fr when TryLowerForRange(fr, out var range):
                return range!;

            case ForStatementSyntax fr:
                return LowerGeneralFor(fr);

            case ForEachStatementSyntax fe:
            {
                var feIter = LowerExpr(fe.Expression);
                // `foreach (char c in str)` iterates a C# `string` by CHARS; a Rust `String` is not
                // itself an iterator, so emit `for c in str.chars()` (owned `char`, no leading `&`).
                if (feIter.Type is StringType)
                    return new ForEachStmt(Naming.ToSnake(fe.Identifier.Text),
                        new MethodCallExpr(feIter, "chars", Array.Empty<IrExpr>(), null) { Type = feIter.Type },
                        LowerBlock(fe.Statement), false);

                // Iterating a concrete `Vec<prim>` / array of a `Copy` primitive by reference yields
                // `&i32`, but C# `foreach (var x in intArray)` binds `x` by VALUE. Emit `for &x in &vec`
                // (copy-binding) so `x` is the owned primitive — matching C# and avoiding `&i32`-vs-int
                // comparison/assignment failures (E0277/E0308) when `x` is compared or assigned to a scalar.
                // Use the foreach's resolved ELEMENT type plus the collection's DECLARED (non-converted)
                // type: `feIter.Type` is the converted `IEnumerable<T>`, which hides the `Vec`/array kind.
                var feElem = LowerType(_model.GetForEachStatementInfo(fe).ElementType);
                var feSrc = LowerType(_model.GetTypeInfo(fe.Expression).Type);
                var feDeref = feElem is PrimType && feSrc is VecType or ArrayType;
                // A by-ref PARAMETER collection (`byte[] bytes` -> `&Vec<u8>`) is already a reference, so
                // adding the usual `&` to borrow the iterable produces `&&Vec<u8>` (E0277, not an iterator).
                // Iterate it directly (`for &b in bytes`); the deref-bind still yields the owned element.
                var feByRef = !(feSrc is VecType or ArrayType
                                && _model.GetSymbolInfo(fe.Expression).Symbol is IParameterSymbol);
                var feName = Naming.ToSnake(fe.Identifier.Text);
                var addedForeachVariable = _activeForeachVariables.Add(feName);
                // A deref-bound var is the owned ELEMENT in Rust (`for &b in &vec` -> `b: u8`). Record its
                // element type so body reads carry it (not the widened use-site type) and integer-width
                // casts (e.g. `hash ^= b`) fire correctly. Restore any prior binding of the same name.
                if (feDeref && feElem is not null)
                {
                    var hadPrev = _foreachVarTypes.TryGetValue(feName, out var prevTy);
                    _foreachVarTypes[feName] = feElem;
                    var feBody = LowerBlock(fe.Statement);
                    if (hadPrev) _foreachVarTypes[feName] = prevTy!;
                    else _foreachVarTypes.Remove(feName);
                    if (addedForeachVariable) _activeForeachVariables.Remove(feName);
                    return new ForEachStmt(feName, feIter, feBody, DerefBind: feDeref, ByRef: feByRef);
                }

                var feBodyDefault = LowerBlock(fe.Statement);
                if (addedForeachVariable) _activeForeachVariables.Remove(feName);
                return new ForEachStmt(feName, feIter, feBodyDefault, DerefBind: feDeref, ByRef: feByRef);
            }

            case ForEachVariableStatementSyntax fev when TryLowerForEachVar(fev, out var lowered):
                return lowered!;

            // A local function is HOISTED to a static associated fn (see RegisterLocalFunctions); its
            // declaration site emits nothing. If it was not hoisted (bailed), fall through to the gap note.
            case LocalFunctionStatementSyntax lf
                when _model.GetDeclaredSymbol(lf) is IMethodSymbol lfSym
                     && (_localFns.ContainsKey(lfSym) || _inlineLocalFns.ContainsKey(lfSym)):
                return new BlockStmt(new List<IrStmt>()) { Transparent = true };

            case BreakStatementSyntax:
                return new RawStmt("break;");

            case ContinueStatementSyntax:
                return new RawStmt("continue;");

            // `do B while(C)` ≡ `B; while C { B }` (runs the body once, then repeats).
            case DoStatementSyntax dw:
            {
                var once = LowerBlock(dw.Statement);
                var loop = LowerBlock(dw.Statement);
                var stmts = new List<IrStmt>(once) { new WhileStmt(LowerExpr(dw.Condition), loop) };
                return new BlockStmt(stmts);
            }

            case SwitchStatementSyntax sw when TryLowerSwitch(sw, out var lowered):
                return lowered!;

            // `lock (x) { body }` -> the body as a plain block. cs2r's ownership model is
            // single-threaded by default (shared mutable state lowers to `Rc<RefCell>`); when the
            // OwnershipSolver DOES detect threading it promotes the data to `Arc<Mutex>` and
            // SmartPointer inserts `.lock().unwrap()` at each access site, which already provides the
            // mutual exclusion. Either way the explicit C# monitor lock is redundant, so we keep the
            // (correctly-lowered) body and drop the lock rather than gapping the whole method.
            case LockStatementSyntax ls:
                return new BlockStmt(LowerBlock(ls.Statement));

            case CheckedStatementSyntax cks:
            {
                var previous = _checkedContext;
                _checkedContext = cks.Keyword.IsKind(SyntaxKind.CheckedKeyword)
                    ? Math.Max(previous, 0) + 1
                    : -1;
                try
                {
                    return new BlockStmt(LowerBlock(cks.Block));
                }
                finally
                {
                    _checkedContext = previous;
                }
            }

            case EmptyStatementSyntax:
                return new BlockStmt(Array.Empty<IrStmt>());

            // Legacy code sometimes pins a string solely to replace individual ASCII characters in
            // place. Rust strings cannot be indexed mutably, but `String::replace` is the safe semantic
            // equivalent. The matcher accepts only that exact shape; arbitrary fixed/pointer code still
            // falls through to the unmapped marker below.
            case FixedStatementSyntax fixedStatement when TryLowerFixedStringReplacements(fixedStatement, out var fixedReplacement):
                return fixedReplacement!;

            // `using (var x = init) { body }` -> a scoped block `{ let x = init; body }`. Rust's
            // ownership drops `x` at the end of the block, running its `Drop` impl — the exact
            // semantics of C#'s `IDisposable.Dispose()` at the `using` scope's end. The resource-
            // acquisition expression and the body are both lowered normally. (The `using var x = ..;`
            // declaration form is a LocalDeclarationStatement and is already handled above.)
            case UsingStatementSyntax us:
            {
                var stmts = new List<IrStmt>();
                if (us.Declaration is not null)
                    foreach (var v in us.Declaration.Variables)
                    {
                        var uinit = v.Initializer is null ? null : LowerExpr(v.Initializer.Value);
                        var ut = uinit?.Type ?? LowerType(_model.GetTypeInfo(us.Declaration.Type).Type);
                        stmts.Add(new LetStmt(Naming.ToSnake(v.Identifier.Text), ut, uinit, false));
                    }
                else if (us.Expression is not null)
                    stmts.Add(LowerExprStatement(us.Expression));

                if (us.Statement is not null)
                    stmts.AddRange(LowerBlock(us.Statement));

                return new BlockStmt(stmts);
            }

            // `try { body } catch (E e) { handler } [finally { fin }]` -> a Rust `Result` boundary
            // (see LowerTryCatch): the body runs in a closure returning `Result`, a `match` selects the
            // matching catch handler by `Error` variant (or re-propagates), and `finally` runs after.
            case TryStatementSyntax ts:
                return LowerTryCatch(ts);

            case BlockSyntax b:
                return new RawStmt("/* nested block */"); // handled via LowerBlock elsewhere

            default:
                Notes.Add($"stmt: {s.Kind()} `{Trunc(s.ToString())}`");
                return new RawStmt($"todo!(/* UNMAPPED stmt: {s.Kind()} */);");
        }
    }

    private bool TryLowerFixedStringReplacements(FixedStatementSyntax statement, out IrStmt? result)
    {
        result = null;
        if (statement.Declaration.Variables is not [{ Initializer.Value: IdentifierNameSyntax source } variable]
            || _model.GetSymbolInfo(source).Symbol is not ILocalSymbol { Type.SpecialType: SpecialType.System_String })
            return false;

        var pointer = variable.Identifier.Text;
        var pointerUses = statement.Statement.DescendantNodes().OfType<IdentifierNameSyntax>()
            .Where(identifier => identifier.Identifier.Text == pointer)
            .ToList();
        if (pointerUses.Count == 0 || pointerUses.Any(identifier => identifier.Parent is not ElementAccessExpressionSyntax))
            return false;

        var replacements = new List<(char From, char To)>();
        foreach (var assignment in statement.Statement.DescendantNodes().OfType<AssignmentExpressionSyntax>())
        {
            if (assignment.OperatorToken.Text != "="
                || !IsPointerElement(assignment.Left, pointer)
                || assignment.Right is not LiteralExpressionSyntax replacement
                || replacement.Token.Value is not char to
                || !char.IsAscii(to))
                continue;

            var condition = assignment.Ancestors().OfType<IfStatementSyntax>().FirstOrDefault()?.Condition;
            if (condition is not BinaryExpressionSyntax binary || !binary.IsKind(SyntaxKind.EqualsExpression))
                return false;
            var literal = IsPointerElement(binary.Left, pointer) ? binary.Right
                : IsPointerElement(binary.Right, pointer) ? binary.Left
                : null;
            if (literal is not LiteralExpressionSyntax sourceLiteral
                || sourceLiteral.Token.Value is not char from || !char.IsAscii(from))
                return false;
            replacements.Add((from, to));
        }

        if (replacements.Count == 0) return false;
        var sourceName = Naming.ToSnake(source.Identifier.Text);
        var rust = replacements.Aggregate(sourceName,
            (current, pair) => $"{current}.replace({RustChar(pair.From)}, {EscapeRustString(pair.To.ToString())})");
        result = new AssignStmt(new LocalRef(sourceName) { Type = new StringType() }, "=",
            new RawExpr(rust) { Type = new StringType() });
        return true;
    }

    private static bool IsPointerElement(ExpressionSyntax expression, string pointer) =>
        expression is ElementAccessExpressionSyntax
        {
            Expression: IdentifierNameSyntax identifier,
            ArgumentList.Arguments.Count: 1
        } && identifier.Identifier.Text == pointer;

    private static string RustChar(char value) => value switch
    {
        '\\' => "'\\\\'",
        '\'' => "'\\\''",
        _ => $"'{value}'"
    };

    private bool IsPassedAsOutArgument(VariableDeclaratorSyntax variable)
    {
        var symbol = _model.GetDeclaredSymbol(variable);
        if (symbol is null) return false;
        var scope = variable.FirstAncestorOrSelf<BaseMethodDeclarationSyntax>();
        return scope?.DescendantNodes().OfType<ArgumentSyntax>().Any(argument =>
            argument.RefKindKeyword.IsKind(SyntaxKind.OutKeyword)
            && SymbolEqualityComparer.Default.Equals(_model.GetSymbolInfo(argument.Expression).Symbol, symbol)) == true;
    }

    private RustType? OutArgumentOptionType(ISymbol variable, VariableDeclaratorSyntax declaration)
    {
        var scope = declaration.FirstAncestorOrSelf<BaseMethodDeclarationSyntax>();
        if (scope is null) return null;
        foreach (var argument in scope.DescendantNodes().OfType<ArgumentSyntax>())
        {
            if (!argument.RefKindKeyword.IsKind(SyntaxKind.OutKeyword)
                || !SymbolEqualityComparer.Default.Equals(_model.GetSymbolInfo(argument.Expression).Symbol, variable)
                || argument.Parent?.Parent is not InvocationExpressionSyntax invocation
                || _model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method)
                continue;

            var index = invocation.ArgumentList.Arguments.IndexOf(argument);
            if (index >= 0 && index < method.Parameters.Length)
            {
                var parameter = method.Parameters[index];
                var lowered = LowerType(parameter.Type);
                if (IsNullableModeledParameter(parameter))
                    return lowered is OptionType ? lowered : new OptionType(lowered);
            }
        }

        return null;
    }

    private List<IrStmt> LowerBlock(StatementSyntax s)
    {
        if (s is BlockSyntax b) return b.Statements.Select(LowerStmt).ToList();

        return new List<IrStmt> { LowerStmt(s) };
    }

    // `for (int i = a; i < b; i++)` / `i <= b` -> ForRange. Anything fancier falls back.
    private bool TryLowerForRange(ForStatementSyntax fr, out IrStmt? result)
    {
        result = null;
        if (fr.Declaration is { Variables.Count: 1 } decl
            && decl.Variables[0].Initializer is { } init
            && fr.Condition is BinaryExpressionSyntax cond
            && fr.Incrementors.Count == 1
            && fr.Incrementors[0] is PostfixUnaryExpressionSyntax { OperatorToken.Text: "++" }
                or PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" })
        {
            var var = Naming.ToSnake(decl.Variables[0].Identifier.Text);
            var inclusive = cond.OperatorToken.Text == "<=";
            if (cond.OperatorToken.Text is "<" or "<=")
            {
                // A range loop's index is immutable and its step is fixed. If the BODY reassigns the
                // counter (`i += k`, `i--`, `i = ..`) — a hand-tuned skip/rewind — the range form is
                // both invalid (E0384) and wrong (the mutation is lost). Fall back to the general
                // `while` form, which keeps a `let mut` counter the body may freely modify.
                if (_model.GetDeclaredSymbol(decl.Variables[0]) is { } loopVar
                    && BodyMutatesVariable(fr.Statement, loopVar))
                    return false;

                result = new ForRangeStmt(var, LowerExpr(init.Value), LowerExpr(cond.Right), inclusive,
                    LowerBlock(fr.Statement));
                return true;
            }
        }

        return false;
    }

    // True if any assignment/increment/decrement in `body` targets `loopVar` (so a `for i in a..b`
    // range loop would silently drop a hand-written counter mutation).
    private bool BodyMutatesVariable(StatementSyntax body, ISymbol loopVar)
    {
        foreach (var node in body.DescendantNodes())
        {
            var target = node switch
            {
                AssignmentExpressionSyntax asn => asn.Left,
                PostfixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } post => post.Operand,
                PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } pre => pre.Operand,
                _ => null
            };
            if (target is not null
                && SymbolEqualityComparer.Default.Equals(_model.GetSymbolInfo(target).Symbol, loopVar))
                return true;
        }

        return false;
    }

    // A bare expression statement: postfix/prefix `++`/`--` become `+= 1` / `-= 1`,
    // assignments become AssignStmt, everything else an ExprStmt.
    private IrStmt LowerExprStatement(ExpressionSyntax expr)
    {
        switch (expr)
        {
            case AssignmentExpressionSyntax asn:
            {
                // `var (a, b) = expr;` deconstruction -> temp + per-element lets.
                if (TryLowerDeconstruction(asn, out var deco)) return deco!;

                // `(a[i], a[j]) = (a[j], a[i])` element swap -> `a.swap(i, j)` (moving two elements
                // out of a Vec via a tuple is E0507 in Rust; `Vec::swap` is the faithful idiom).
                if (TryLowerTupleSwap(asn, out var swap)) return swap!;

                // Chained `a = b = c` (Rust has no chained assignment): evaluate the final value
                // once, then assign it to each target in turn.
                if (asn.OperatorToken.Text == "=" && asn.Right is AssignmentExpressionSyntax)
                    return LowerChainedAssignment(asn);

                // `x.Prop = v` where Prop is a computed property with a setter -> `x.set_prop(v)` (the
                // setter method emitted by LowerPropertyMembers), not a field assignment to a field that
                // doesn't exist. Auto-properties (a real field) and getter-only computed props fall through.
                if (asn.OperatorToken.Text == "="
                    && asn.Left is MemberAccessExpressionSyntax setMa
                    && _model.GetSymbolInfo(setMa).Symbol is IPropertySymbol { SetMethod: { } setM } setProp
                    && IsComputedProperty(setProp))
                    return new ExprStmt(new MethodCallExpr(LowerExpr(setMa.Expression),
                        Naming.WithPrefix("set_", Naming.ToSnake(setProp.Name)), new List<IrExpr> { LowerExpr(asn.Right) }, setM));

                // `stream.Position = v` -> `stream.set_position(v)` (the prelude MemoryStream shim's
                // `Position`/`Length` are methods, not fields).
                if (asn.OperatorToken.Text == "="
                    && asn.Left is MemberAccessExpressionSyntax streamMa
                    && _model.GetSymbolInfo(streamMa).Symbol is IPropertySymbol streamProp
                    && IsStreamProperty(streamProp, out var streamMethod))
                    return new ExprStmt(new MethodCallExpr(LowerExpr(streamMa.Expression),
                        $"set_{streamMethod}", new List<IrExpr> { LowerExpr(asn.Right) }, null));

                var prefix = new List<IrStmt>();
                var target = OrderIndexBeforeValue(asn.Left, LowerExpr(asn.Left), asn.Right, prefix);
                var value = LowerExpr(asn.Right);
                if (asn.OperatorToken.Text == "=")
                {
                    if (target.Type is OptionType { Inner: NamedType }
                        && value.Type is NamedType
                        && asn.Right is IdentifierNameSyntax iterationVariable
                        && _activeForeachVariables.Contains(Naming.ToSnake(iterationVariable.Identifier.Text)))
                        value = new IntrinsicExpr("clone_deref", new List<IrExpr> { value }) { Type = value.Type };
                    value = OptionCoerce(target.Type, value);
                    value = ObjectCoerce(target.Type, value);
                    if (target.Type is StringType
                        && asn.Right is InvocationExpressionSyntax
                        {
                            Expression: MemberAccessExpressionSyntax
                            {
                                Name.Identifier.Text: "Trim" or "TrimStart" or "TrimEnd"
                            }
                        })
                        value = new MethodCallExpr(value, "to_string", Array.Empty<IrExpr>(), null)
                            { Type = target.Type };
                    if (target is IndexAccess { Receiver.Type: NamedType { Name: "ObjectMap" } }
                        && !IsObjectType(value.Type))
                        value = ObjectCoerce(new NamedType("Object"), value);
                }

                // Storing a delegate into a `Box<dyn Fn(..)>` field: box the closure/fn value
                // (`self.f = Box::new(arg)`) unless it's already a boxed default placeholder.
                if (asn.OperatorToken.Text == "=" && target.Type is DynFnType && value.Type is OptionType)
                    value = new MethodCallExpr(value, "unwrap", Array.Empty<IrExpr>(), null)
                        { Type = target.Type };
                if (asn.OperatorToken.Text == "=" && target.Type is DynFnType && value is not RawExpr)
                    value = new CallExpr("Box::new", new List<IrExpr> { value }) { Type = target.Type };

                // Compound assignment (`hash ^= b`, `acc += byteVal`): C# implicitly widens the RHS to the
                // LHS integer type, but Rust requires both sides identical. Cast a differing integer RHS to
                // the LHS type (`b as u64`), else `u64 ^= u8` is E0277/E0308.
                else if (target.Type is PrimType lp && IsIntName(lp.Name)
                         && value.Type is PrimType rp && IsIntName(rp.Name) && lp.Name != rp.Name)
                    value = new CastExpr(value, target.Type) { Type = target.Type };

                IrStmt? update = null;
                if (asn.OperatorToken.Text is "+=" or "-=" or "*=" or "/=" or "%=" or "<<=" or ">>=" or ">>>=")
                    update = TryLowerWrappingUpdate(target, asn.OperatorToken.Text[..^1], value);
                if (update is null && asn.OperatorToken.Text == ">>>=")
                {
                    Notes.Add($"unsigned shift: `{Trunc(asn.ToString())}`");
                    return new RawStmt("todo!(\"unsigned shift\");");
                }

                update ??= new AssignStmt(target, asn.OperatorToken.Text, value);
                if (prefix.Count == 0) return update;
                prefix.Add(update);
                return new BlockStmt(prefix);
            }

            // `dict.TryGetValue(k, out var v);` (bool discarded) -> `let v = dict.get(&k).copied().unwrap_or_default();`.
            case InvocationExpressionSyntax tgvInv when TryLowerTryGetValueStatement(tgvInv, out var tgv):
                return tgv!;

            // `BigInteger.DivRem(a, b, out var r);` / `Math.DivRem(..)` (quotient discarded) -> `let r = a % b;`.
            case InvocationExpressionSyntax drInv when TryLowerDivRemStatement(drInv, out var dr):
                return dr!;

            case PostfixUnaryExpressionSyntax pfx when pfx.OperatorToken.Text is "++" or "--":
                return LowerIncDec(LowerExpr(pfx.Operand), pfx.OperatorToken.Text);

            case PrefixUnaryExpressionSyntax prx when prx.OperatorToken.Text is "++" or "--":
                return LowerIncDec(LowerExpr(prx.Operand), prx.OperatorToken.Text);

            default:
                return new ExprStmt(LowerExpr(expr));
        }
    }

    // `var (a, b) = expr;` (deconstruction declaration) -> a transparent block:
    //   `let __dec = expr; let a = __dec.0; let b = __dec.1;`
    // The block is transparent (no braces) so the new bindings stay visible afterwards.
    // Discards (`_`) are skipped. Both the `var (...)` form and the explicitly-typed tuple form
    // `(T a, U b) = expr` (a TupleExpression of declarations) are handled; plain `(x, y) = expr`
    // reassignment of existing locals (no declarations) is left to the generic path.
    private bool TryLowerDeconstruction(AssignmentExpressionSyntax asn, out IrStmt? result)
    {
        result = null;
        if (asn.OperatorToken.Text != "=" || !IsDeconstructionDeclaration(asn.Left))
            return false;

        var names = new List<string>();
        if (!CollectTupleNames(asn.Left, names) || names.Count == 0) return false;

        var rhs = LowerExpr(asn.Right);
        var rhsType = rhs.Type ?? UnitType.Instance;
        var elemTypes = (rhsType as TupleType)?.Elems;
        var tmp = $"__dec{_decompTemp++}";

        var stmts = new List<IrStmt> { new LetStmt(tmp, rhsType, rhs, false) };
        for (var i = 0; i < names.Count; i++)
        {
            if (names[i] == "_") continue;

            var elemType = elemTypes is not null && i < elemTypes.Count ? elemTypes[i] : rhsType;
            var field = new FieldAccess(new LocalRef(tmp) { Type = rhsType }, i.ToString()) { Type = elemType };
            stmts.Add(new LetStmt(names[i], elemType, field, false));
        }

        result = new BlockStmt(stmts) { Transparent = true };
        return true;
    }

    // `(a[i], a[j]) = (a[j], a[i])` -> `a.swap(i, j)`. Tuple-swapping two Vec elements moves
    // non-Copy `T` out of the Vec (E0507); `Vec::swap` is the faithful, ownership-correct idiom.
    // Only the exact same-receiver, index-reversed shape is rewritten; anything else falls through.
    private bool TryLowerTupleSwap(AssignmentExpressionSyntax asn, out IrStmt? result)
    {
        result = null;
        if (asn.OperatorToken.Text != "="
            || asn.Left is not TupleExpressionSyntax { Arguments.Count: 2 } left
            || asn.Right is not TupleExpressionSyntax { Arguments.Count: 2 } right)
            return false;

        if (LowerExpr(left.Arguments[0].Expression) is not IndexAccess t0
            || LowerExpr(left.Arguments[1].Expression) is not IndexAccess t1
            || LowerExpr(right.Arguments[0].Expression) is not IndexAccess v0
            || LowerExpr(right.Arguments[1].Expression) is not IndexAccess v1)
            return false;

        // Same collection on all four sites, and the right-hand indices are the reverse of the left.
        if (!ExprEquiv(t0.Receiver, t1.Receiver) || !ExprEquiv(t0.Receiver, v0.Receiver)
                                                 || !ExprEquiv(t0.Receiver, v1.Receiver)
                                                 || !ExprEquiv(t0.Index, v1.Index) || !ExprEquiv(t1.Index, v0.Index))
            return false;

        var i = new CastExpr(t0.Index, PrimType.USize) { Type = PrimType.USize };
        var j = new CastExpr(t1.Index, PrimType.USize) { Type = PrimType.USize };
        result = new ExprStmt(new MethodCallExpr(t0.Receiver, "swap", new IrExpr[] { i, j }, null));
        return true;
    }

    private IrStmt? TryLowerWrappingUpdate(IrExpr target, string op, IrExpr value)
    {
        var prefix = new List<IrStmt>();
        if (!TryStablePlace(target, prefix, out var place))
            return null;

        var update = WrappedUpdateValue(place, op, value);
        if (update is null)
            return null;

        prefix.Add(new AssignStmt(place, "=", update));
        return prefix.Count == 1 ? prefix[0] : new BlockStmt(prefix);
    }

    private IrStmt LowerIncDec(IrExpr target, string token)
    {
        var op = token == "++" ? "+" : "-";
        var one = new LiteralExpr("1") { Type = PrimType.I32 };
        return TryLowerWrappingUpdate(target, op, one)
               ?? new AssignStmt(target, token == "++" ? "+=" : "-=", new LiteralExpr("1"));
    }

    // True for Rust fixed-width / pointer-width integer type names (used to gate width casts).
    private static bool IsIntName(string n) =>
        n is "i8" or "i16" or "i32" or "i64" or "i128" or "isize"
          or "u8" or "u16" or "u32" or "u64" or "u128" or "usize";

    // Bit-width rank of a Rust integer type name, so a mixed-width binary op can cast the narrower
    // operand up to the wider one's type (C# already promoted both to a common integer type; Rust
    // requires them identical). `isize`/`usize` are treated as 64 (the common 64-bit target).
    private static int IntWidthRank(string n) => n switch
    {
        "i8" or "u8" => 8,
        "i16" or "u16" => 16,
        "i32" or "u32" => 32,
        "i64" or "u64" or "isize" or "usize" => 64,
        "i128" or "u128" => 128,
        _ => 0
    };

    // Structural equality for the small expression shapes that appear as collection receivers and
    // indices (locals, params, fields, casts, arithmetic). Used to recognize swap idioms safely;
    // anything outside these shapes falls back to record equality.
    private static bool ExprEquiv(IrExpr a, IrExpr b)
    {
        return (a, b) switch
        {
            (LiteralExpr x, LiteralExpr y) => x.Text == y.Text,
            (LocalRef x, LocalRef y) => x.Name == y.Name,
            (ParamRef x, ParamRef y) => x.Name == y.Name,
            (SelfRef, SelfRef) => true,
            (FieldAccess x, FieldAccess y) => x.Field == y.Field && ExprEquiv(x.Receiver, y.Receiver),
            (IndexAccess x, IndexAccess y) => ExprEquiv(x.Receiver, y.Receiver) && ExprEquiv(x.Index, y.Index),
            (CastExpr x, CastExpr y) => ExprEquiv(x.Operand, y.Operand),
            (UnaryExpr x, UnaryExpr y) => x.Op == y.Op && ExprEquiv(x.Operand, y.Operand),
            (BinaryExpr x, BinaryExpr y) => x.Op == y.Op && ExprEquiv(x.Left, y.Left) && ExprEquiv(x.Right, y.Right),
            _ => a.Equals(b)
        };
    }

    // Recursively rewrites the temp-variable swap idiom into `recv.swap(i, j)` in every statement list:
    //   let t = a[i];  a[i] = a[j];  a[j] = t;   ->   a.swap(i, j)
    // Only fires when all three sites share the same collection and the temp is dead afterwards, so it
    // never changes observable behavior; the element-by-element form otherwise moves `T` out (E0507).
    private static List<IrStmt> RewriteTempSwaps(IReadOnlyList<IrStmt> stmts)
    {
        // First recurse so swaps inside nested blocks/loops are collapsed too.
        var list = new List<IrStmt>(stmts.Count);
        foreach (var s in stmts)
            list.Add(s switch
            {
                IfStmt i => i with
                {
                    Then = RewriteTempSwaps(i.Then), Else = i.Else is null ? null : RewriteTempSwaps(i.Else)
                },
                WhileStmt w => w with { Body = RewriteTempSwaps(w.Body) },
                ForRangeStmt f => f with { Body = RewriteTempSwaps(f.Body) },
                ForEachStmt fe => fe with { Body = RewriteTempSwaps(fe.Body) },
                BlockStmt blk => blk with { Stmts = RewriteTempSwaps(blk.Stmts) },
                _ => s
            });

        for (var k = 0; k + 2 < list.Count; k++)
        {
            if (list[k] is not LetStmt { Init: IndexAccess src } let
                || list[k + 1] is not AssignStmt { Op: "=", Target: IndexAccess t1, Value: IndexAccess t1v }
                || list[k + 2] is not AssignStmt { Op: "=", Target: IndexAccess t2, Value: LocalRef tmpUse })
                continue;

            // Shape: t = a[i]; a[i] = a[j]; a[j] = t  (same collection, indices i then j).
            if (tmpUse.Name != let.Name
                || !ExprEquiv(src.Receiver, t1.Receiver) || !ExprEquiv(src.Receiver, t1v.Receiver)
                || !ExprEquiv(src.Receiver, t2.Receiver)
                || !ExprEquiv(src.Index, t1.Index) || !ExprEquiv(t1v.Index, t2.Index))
                continue;

            // The temp must not be read after the swap, or dropping its binding would change behavior.
            if (list.Skip(k + 3).Any(rest => StmtUsesLocal(rest, let.Name)))
                continue;

            var i = new CastExpr(src.Index, PrimType.USize) { Type = PrimType.USize };
            var j = new CastExpr(t1v.Index, PrimType.USize) { Type = PrimType.USize };
            var swap = new ExprStmt(new MethodCallExpr(src.Receiver, "swap", new IrExpr[] { i, j }, null));
            list[k] = swap;
            list.RemoveRange(k + 1, 2);
        }

        return list;
    }

    // Conservative "does this statement/expression read the local `name`?" used to keep the temp-swap
    // rewrite safe. Unknown expression shapes return true (assume a use) so we never drop a live temp.
    private static bool StmtUsesLocal(IrStmt s, string name)
    {
        return s switch
        {
            LetStmt l => l.Init is not null && ExprUsesLocal(l.Init, name),
            AssignStmt a => ExprUsesLocal(a.Target, name) || ExprUsesLocal(a.Value, name),
            ExprStmt e => ExprUsesLocal(e.Expr, name),
            ReturnStmt r => r.Value is not null && ExprUsesLocal(r.Value, name),
            IfStmt i => ExprUsesLocal(i.Cond, name) || i.Then.Any(t => StmtUsesLocal(t, name))
                                                    || (i.Else?.Any(el => StmtUsesLocal(el, name)) ?? false),
            WhileStmt w => ExprUsesLocal(w.Cond, name) || w.Body.Any(b => StmtUsesLocal(b, name)),
            ForRangeStmt f => ExprUsesLocal(f.Start, name) || ExprUsesLocal(f.End, name)
                                                           || f.Body.Any(b => StmtUsesLocal(b, name)),
            ForEachStmt fe => ExprUsesLocal(fe.Iter, name) || fe.Body.Any(b => StmtUsesLocal(b, name)),
            BlockStmt blk => blk.Stmts.Any(b => StmtUsesLocal(b, name)),
            PanicStmt p => p.DynMessage is not null && ExprUsesLocal(p.DynMessage, name),
            ThrowStmt th => th.DynMessage is not null && ExprUsesLocal(th.DynMessage, name),
            RawStmt => false,
            _ => true
        };
    }

    private static bool ExprUsesLocal(IrExpr e, string name)
    {
        return e switch
        {
            LocalRef l => l.Name == name,
            LiteralExpr or ParamRef or SelfRef => false,
            FieldAccess f => ExprUsesLocal(f.Receiver, name),
            IndexAccess ix => ExprUsesLocal(ix.Receiver, name) || ExprUsesLocal(ix.Index, name),
            BinaryExpr b => ExprUsesLocal(b.Left, name) || ExprUsesLocal(b.Right, name),
            UnaryExpr u => ExprUsesLocal(u.Operand, name),
            CastExpr c => ExprUsesLocal(c.Operand, name),
            CondExpr c => ExprUsesLocal(c.Cond, name) || ExprUsesLocal(c.Then, name) || ExprUsesLocal(c.Else, name),
            TupleExpr t => t.Items.Any(it => ExprUsesLocal(it, name)),
            RangeExpr r => ExprUsesLocal(r.Start, name) || ExprUsesLocal(r.End, name),
            ArrayInitExpr a => a.Elems.Any(it => ExprUsesLocal(it, name)),
            ArrayRepeatExpr a => ExprUsesLocal(a.Value, name) || ExprUsesLocal(a.Count, name),
            IntrinsicExpr i => i.Args.Any(it => ExprUsesLocal(it, name)),
            NewExpr n => n.Args.Any(it => ExprUsesLocal(it, name)),
            StructInitExpr si => si.Inits.Any(it => ExprUsesLocal(it.Value, name)),
            MethodCallExpr m => ExprUsesLocal(m.Receiver, name) || m.Args.Any(it => ExprUsesLocal(it, name)),
            CallExpr c => (c.Receiver is not null && ExprUsesLocal(c.Receiver, name)) ||
                          c.Args.Any(it => ExprUsesLocal(it, name)),
            ClosureExpr cl => ExprUsesLocal(cl.Body, name),
            BlockExpr be => be.Stmts.Any(st => StmtUsesLocal(st, name)) || ExprUsesLocal(be.Result, name),
            _ => true
        };
    }

    // Lowers a chained assignment `a = b = c` into a transparent block: the final value is
    // bound to a temp once (so a side-effecting RHS like `id++` runs exactly once), then
    // assigned to each target. Rust has no chained `=`, and `b = c` is a `()`-valued expr.
    private IrStmt LowerChainedAssignment(AssignmentExpressionSyntax asn)
    {
        var targets = new List<ExpressionSyntax>();
        ExpressionSyntax cur = asn;
        while (cur is AssignmentExpressionSyntax { OperatorToken.Text: "=" } chain)
        {
            targets.Add(chain.Left);
            cur = chain.Right;
        }

        // Trailing compound assignment, e.g. `tmp = buf[k] ^= s;`: run the compound assignment
        // as its own statement, then the chain's value is the (re-read) new value of its target.
        if (cur is AssignmentExpressionSyntax { OperatorToken.Text: not "=" } compound)
        {
            var compStmts = new List<IrStmt>();
            var lhsPlaces = targets
                .Select(t => OrderIndexBeforeValue(t, LowerExpr(t), asn, compStmts)).ToList();
            var readBack = ChangesVariables(compound.Left)
                ? BindIndices(LowerExpr(compound.Left), compStmts)
                : OrderIndexBeforeValue(compound.Left, LowerExpr(compound.Left), compound.Right, compStmts);
            var operand = LowerExpr(compound.Right);
            compStmts.Add(TryLowerWrappingUpdate(readBack, compound.OperatorToken.Text[..^1], operand)
                          ?? new AssignStmt(readBack, compound.OperatorToken.Text, operand));
            foreach (var lhs2 in lhsPlaces)
                compStmts.Add(new AssignStmt(lhs2, "=", OptionCoerce(lhs2.Type, readBack)));

            return new BlockStmt(compStmts) { Transparent = true };
        }

        var stmts = new List<IrStmt>();
        var ordered = targets.Any(ChangesVariables) || ChangesVariables(cur);
        var places = targets
            .Select(target => ordered ? BindIndices(LowerExpr(target), stmts) : LowerExpr(target)).ToList();
        var value = LowerExpr(cur);
        var valueRef = value;

        // Bind a non-trivial final value to a temp so a side-effecting RHS runs exactly once.
        if (value is not (LocalRef or ParamRef or SelfRef or LiteralExpr))
        {
            var tmp = $"__chain{_chainTemp++}";
            stmts.Add(new LetStmt(tmp, value.Type, value, false));
            valueRef = new LocalRef(tmp) { Type = value.Type };
        }

        foreach (var lhs in places)
            stmts.Add(new AssignStmt(lhs, "=", OptionCoerce(lhs.Type, valueRef)));

        return new BlockStmt(stmts) { Transparent = true };
    }

    // `dict.TryGetValue(k, out var v);` used as a statement (bool result discarded) -> a `let`
    // binding: `let v = dict.get(&k).copied().unwrap_or_default();`. C# sets `v` to the value or
    // `default(V)`, which `.copied().unwrap_or_default()` reproduces. Only Copy value types are
    // mapped (Option::copied + Default); other value types bail to a gap.
    // `if (dict.TryGetValue(k, out var v)) { body }` (the bool drives control flow and `v` is
    // used inside the body) -> an idiomatic `Option` probe:
    //   { let __tgvN = dict.get(&k).copied();
    //     if __tgvN.is_some() { let v = __tgvN.unwrap(); body } else { ... } }
    // A scoping block keeps the temp local. Reuses BlockStmt/LetStmt/IfStmt so no analysis pass
    // needs to learn a new node. Only fires for `Dictionary` with a Copy (PrimType) value.
    // A positive `if`/`while` condition that is a BCL `Try*(out var v)` call lowers to a Rust
    // pattern-binding condition (`if let Some(v) = source` / `while let Some(v) = source`),
    // represented by a LetCondExpr reused inside the existing If/While statement. Only owned/Copy
    // Option sources are mapped (no borrow escapes); the out-var must be confined to the branch/body.
    // Negated (`!Try`), ternary, and Queue forms are left to gap.
    private bool TryLowerTryOutVarCond(ExpressionSyntax cond, StatementSyntax scope, out LetCondExpr? result)
    {
        result = null;
        if (cond is not InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax ma } inv
            || inv.ArgumentList.Arguments.Count < 1
            || inv.ArgumentList.Arguments[^1].Expression is not DeclarationExpressionSyntax
            {
                Designation: SingleVariableDesignationSyntax outVar
            }
            || _model.GetSymbolInfo(inv).Symbol is not IMethodSymbol sym
            || !OutVarConfined(outVar, scope))
            return false;

        var bindType = LowerType((_model.GetDeclaredSymbol(outVar) as ILocalSymbol)?.Type);
        var binding = Naming.ToSnake(outVar.Identifier.Text);

        // `stack.TryPop(out var v)` -> `stack.pop()` (owned `Option<T>`); Stack is modeled as Vec.
        if (sym is { Name: "TryPop", ContainingType.ConstructedFrom.Name: "Stack" or "List" }
            && inv.ArgumentList.Arguments.Count == 1)
        {
            var recv = LowerExpr(ma.Expression);
            var pop = new MethodCallExpr(recv, "pop", Array.Empty<IrExpr>(), null) { Type = new OptionType(bindType) };
            result = new LetCondExpr(binding, bindType, pop) { Type = PrimType.Bool };
            return true;
        }

        // `dict.TryGetValue(k, out var v)` (Copy value) -> `dict.get(&k).copied()` (owned `Option<T>`).
        if (sym is { Name: "TryGetValue", ContainingType.ConstructedFrom.Name: "Dictionary" }
            && inv.ArgumentList.Arguments.Count == 2 && bindType is PrimType)
        {
            var dict = LowerExpr(ma.Expression);
            var key = LowerExpr(inv.ArgumentList.Arguments[0].Expression);
            var get = new MethodCallExpr(dict, "get",
                new List<IrExpr> { DictGetKeyArg(inv.ArgumentList.Arguments[0].Expression, key) }, null);
            var copied = new MethodCallExpr(get, "copied", Array.Empty<IrExpr>(), null)
            {
                Type = new OptionType(bindType)
            };
            result = new LetCondExpr(binding, bindType, copied) { Type = PrimType.Bool };
            return true;
        }

        // `int.TryParse(s, out var x)` / `long`/`double`/`bool` -> `if let Ok(x) = s.parse::<T>()`
        // (the parse failure becomes the `Err` arm, matching the `false` return the out-var would see).
        if (sym is { Name: "TryParse", IsStatic: true }
            && bindType is PrimType prim
            && inv.ArgumentList.Arguments.Count == 2
            && (ma.Expression is PredefinedTypeSyntax
                || ma.Expression is IdentifierNameSyntax
                {
                    Identifier.Text: "Int32" or "Int64" or "Double" or "Single" or "Boolean" or "Byte" or "Int16"
                }))
        {
            var s = LowerExpr(inv.ArgumentList.Arguments[0].Expression);
            var parse = new MethodCallExpr(s, $"parse::<{prim.Name}>", Array.Empty<IrExpr>(), null)
                { Type = new OptionType(bindType) };
            result = new LetCondExpr(binding, bindType, parse) { Type = PrimType.Bool, Pattern = "Ok" };
            return true;
        }

        return false;
    }

    // True when every reference to the out-var is inside `scope`, so binding it in a Rust
    // `if let`/`while let` (which scopes the binding to the branch/body) preserves semantics.
    private bool OutVarConfined(SingleVariableDesignationSyntax outVar, StatementSyntax scope)
    {
        if (_model.GetDeclaredSymbol(outVar) is not ILocalSymbol sym) return false;
        SyntaxNode? root = outVar.FirstAncestorOrSelf<BaseMethodDeclarationSyntax>();
        root ??= outVar.FirstAncestorOrSelf<AccessorDeclarationSyntax>();
        if (root is null) return true;

        foreach (var id in root.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (id.Identifier.Text != outVar.Identifier.Text || scope.Span.Contains(id.Span)) continue;
            if (SymbolEqualityComparer.Default.Equals(_model.GetSymbolInfo(id).Symbol, sym))
                return false;
        }

        return true;
    }

    private bool TryLowerTryGetValueIf(IfStatementSyntax ifs, out IrStmt? result)
    {
        result = null;
        if (ifs.Condition is not InvocationExpressionSyntax inv
            || inv.Expression is not MemberAccessExpressionSyntax { Name.Identifier.Text: "TryGetValue" } ma
            || inv.ArgumentList.Arguments.Count != 2
            || inv.ArgumentList.Arguments[1].Expression is not DeclarationExpressionSyntax
            {
                Designation: SingleVariableDesignationSyntax outVar
            })
            return false;

        var symbolInfo = _model.GetSymbolInfo(inv);
        var method = symbolInfo.Symbol as IMethodSymbol
                     ?? symbolInfo.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
        if (method?.ContainingType is not INamedTypeSymbol containingType
            || containingType.ConstructedFrom.Name is not ("Dictionary" or "IDictionary"))
            return false;

        var outType = (_model.GetDeclaredSymbol(outVar) as ILocalSymbol)?.Type
                      ?? method.Parameters[1].Type;
        var vt = LowerType(outType);
        if (vt is not (PrimType or VecType or NamedType { Name: "Object" })
            && outType?.TypeKind != TypeKind.Enum)
            return false;

        var dict = LowerExpr(ma.Expression);
        var key = LowerExpr(inv.ArgumentList.Arguments[0].Expression);
        var get = new MethodCallExpr(dict, "get",
            new List<IrExpr> { DictGetKeyArg(inv.ArgumentList.Arguments[0].Expression, key) }, null);
        var copied = new MethodCallExpr(get, vt is PrimType ? "copied" : "cloned", Array.Empty<IrExpr>(), null)
            { Type = new OptionType(vt) };

        var tmp = $"__tgv{_switchTemp++}";
        var tmpRef = new LocalRef(tmp) { Type = new OptionType(vt) };
        var bind = new LetStmt(Naming.ToSnake(outVar.Identifier.Text), vt,
            new MethodCallExpr(tmpRef, "unwrap", Array.Empty<IrExpr>(), null) { Type = vt }, false);

        var then = new List<IrStmt> { bind };
        then.AddRange(LowerBlock(ifs.Statement));
        var els = ifs.Else is null ? null : LowerBlock(ifs.Else.Statement);
        var inner = new IfStmt(new MethodCallExpr(tmpRef, "is_some", Array.Empty<IrExpr>(), null), then, els);

        result = new BlockStmt(new List<IrStmt>
        {
            new LetStmt(tmp, new OptionType(vt), copied, false),
            inner
        });
        return true;
    }

    // The argument to `HashMap::get` for a lookup/`TryGetValue` key. `get` wants `&Q where K: Borrow<Q>`.
    // For a String key, pass `key.as_str()` (a `&str`; works for an owned `String`, a `&String` param via
    // auto-deref, and literals) so it is never `&&String` (which fails `String: Borrow<&String>`, E0277).
    // Any other key type is borrowed (`&key`).
    private IrExpr DictGetKeyArg(ExpressionSyntax keyExpr, IrExpr key) =>
        _model.GetTypeInfo(keyExpr).Type?.SpecialType == SpecialType.System_String
            ? new MethodCallExpr(key, "as_str", Array.Empty<IrExpr>(), null) { Type = new StringType() }
            : new UnaryExpr("&", key);

    private bool TryLowerTryGetValueStatement(InvocationExpressionSyntax inv, out IrStmt? result)
    {
        result = null;
        if (inv.Expression is not MemberAccessExpressionSyntax { Name.Identifier.Text: "TryGetValue" } ma
            || inv.ArgumentList.Arguments.Count != 2
            || inv.ArgumentList.Arguments[1].Expression is not DeclarationExpressionSyntax
            {
                Designation: SingleVariableDesignationSyntax outVar
            }
            || _model.GetSymbolInfo(inv).Symbol is not IMethodSymbol
            {
                ContainingType: INamedTypeSymbol { ConstructedFrom.Name: "Dictionary" }
            })
            return false;

        var vt = LowerType((_model.GetDeclaredSymbol(outVar) as ILocalSymbol)?.Type);
        if (vt is not PrimType) return false;

        var dict = LowerExpr(ma.Expression);
        var key = LowerExpr(inv.ArgumentList.Arguments[0].Expression);
        var get = new MethodCallExpr(dict, "get",
            new List<IrExpr> { DictGetKeyArg(inv.ArgumentList.Arguments[0].Expression, key) }, null);
        var copied = new MethodCallExpr(get, "copied", Array.Empty<IrExpr>(), null);
        var val = new MethodCallExpr(copied, "unwrap_or_default", Array.Empty<IrExpr>(), null) { Type = vt };
        result = new LetStmt(Naming.ToSnake(outVar.Identifier.Text), vt, val, false);
        return true;
    }

    // `BigInteger.DivRem(a, b, out var r)` / `Math.DivRem(a, b, out var r)` used as a statement with the
    // quotient return discarded: only the remainder out-param matters -> `let r = a % b;`. The assignment
    // form (`q = BigInteger.DivRem(..)`, quotient kept) is a separate, unsupported shape.
    private bool TryLowerDivRemStatement(InvocationExpressionSyntax inv, out IrStmt? result)
    {
        result = null;
        if (inv.Expression is not MemberAccessExpressionSyntax { Name.Identifier.Text: "DivRem" }
            || inv.ArgumentList.Arguments.Count != 3
            || inv.ArgumentList.Arguments[2].Expression is not DeclarationExpressionSyntax
            {
                Designation: SingleVariableDesignationSyntax outVar
            }
            || _model.GetSymbolInfo(inv).Symbol is not IMethodSymbol
            {
                ContainingType.Name: "BigInteger" or "Math"
            })
            return false;

        var rt = LowerType((_model.GetDeclaredSymbol(outVar) as ILocalSymbol)?.Type);
        var a = LowerExpr(inv.ArgumentList.Arguments[0].Expression);
        var b = LowerExpr(inv.ArgumentList.Arguments[1].Expression);
        result = new LetStmt(Naming.ToSnake(outVar.Identifier.Text), rt, new BinaryExpr("%", a, b), false);
        return true;
    }

    // A C# `switch` statement over constant labels lowers to a hoisted scrutinee temp
    // plus an `if / else if / else` chain. Bails (returns false) on type/relational/
    // `when`/`goto` labels that have no clean mechanical mapping.
    private bool TryLowerSwitch(SwitchStatementSyntax sw, out IrStmt? result)
    {
        result = null;

        // A type-pattern switch over a closed class hierarchy lowers to a Rust `match` over its
        // sum-type enum (the if/else chain below can't express a downcast).
        if (_model.GetTypeInfo(sw.Expression).Type is INamedTypeSymbol swTy
            && IsClosedHierarchyBase(swTy)
            && TryLowerHierarchyMatchStmt(sw, swTy, out result))
            return true;

        if (sw.Sections.Any(sec => sec.DescendantNodes().OfType<GotoStatementSyntax>().Any())) return false;

        var scrut = LowerExpr(sw.Expression);
        var tmp = $"__sw{_switchTemp++}";
        var scrutRef = new LocalRef(tmp) { Type = scrut.Type };

        var arms = new List<(IrExpr Cond, List<IrStmt> Body)>();
        List<IrStmt>? defaultBody = null;

        foreach (var sec in sw.Sections)
        {
            IrExpr? cond = null;
            var isDefault = false;
            foreach (var label in sec.Labels)
                switch (label)
                {
                    case DefaultSwitchLabelSyntax:
                        isDefault = true;
                        break;
                    case CaseSwitchLabelSyntax cl:
                    {
                        var eq = new BinaryExpr("==", scrutRef, LowerExpr(cl.Value));
                        cond = cond is null ? eq : new BinaryExpr("||", cond, eq);
                        break;
                    }

                    case CasePatternSwitchLabelSyntax { WhenClause: null, Pattern: ConstantPatternSyntax cpat }:
                    {
                        var eq = new BinaryExpr("==", scrutRef, LowerExpr(cpat.Expression));
                        cond = cond is null ? eq : new BinaryExpr("||", cond, eq);
                        break;
                    }

                    // Relational / `and` / `or` / `not` patterns (e.g. `case < 0:`), optionally with
                    // a `when` guard (`case > 0 when x != null:`) -> `(pattern) && (guard)`. The arms
                    // become an ordered if/else chain, so C#'s first-match-wins fall-through is kept.
                    case CasePatternSwitchLabelSyntax cpsl:
                    {
                        var pcond = LowerPatternCondition(scrutRef, cpsl.Pattern, true);
                        if (pcond is null) return false;

                        if (cpsl.WhenClause is not null)
                            pcond = new BinaryExpr("&&", Paren(pcond), Paren(LowerExpr(cpsl.WhenClause.Condition)));

                        cond = cond is null ? pcond : new BinaryExpr("||", cond, pcond);
                        break;
                    }

                    default:
                        return false;
                }

            var body = LowerSwitchBody(sec);
            if (isDefault)
                defaultBody = body;
            else if (cond is not null)
                arms.Add((cond, body));
            else
                return false;
        }

        IReadOnlyList<IrStmt>? elseChain = defaultBody;
        for (var i = arms.Count - 1; i >= 0; i--)
            elseChain = new List<IrStmt> { new IfStmt(arms[i].Cond, arms[i].Body, elseChain) };

        var outStmts = new List<IrStmt> { new LetStmt(tmp, scrut.Type, scrut, false) };
        if (elseChain is not null) outStmts.AddRange(elseChain);

        result = new BlockStmt(outStmts);
        return true;
    }

    // Lower a type-pattern switch STATEMENT over a closed hierarchy to a Rust `match` over its
    // sum-type enum. Each section holds a single leaf-type `case` (`case AndRestriction a:`) or the
    // `default`; the body has its trailing `break` dropped. A missing `default` gets an empty `_ => {}`
    // so the match is exhaustive. Bails on constant/guarded/multi-label sections or `goto case`.
    private bool TryLowerHierarchyMatchStmt(SwitchStatementSyntax sw, INamedTypeSymbol baseTy, out IrStmt? result)
    {
        result = null;
        if (sw.Sections.Any(sec => sec.DescendantNodes().OfType<GotoStatementSyntax>().Any())) return false;

        var scrut = LowerExpr(sw.Expression);
        var arms = new List<MatchStmtArm>();
        var haveDefault = false;

        foreach (var sec in sw.Sections)
        {
            // A shared body across multiple labels (`case A: case B:`) with variant bindings can't be a
            // single `|` arm (alternatives must bind identically), so allow only one label per section.
            if (sec.Labels.Count != 1) return false;

            switch (sec.Labels[0])
            {
                case DefaultSwitchLabelSyntax:
                    arms.Add(new MatchStmtArm("_", LowerSwitchBody(sec)));
                    haveDefault = true;
                    break;
                case CasePatternSwitchLabelSyntax { WhenClause: null } cpsl
                    when TryHierarchyArmPattern(cpsl.Pattern, baseTy, out var pat):
                    arms.Add(new MatchStmtArm(pat, LowerSwitchBody(sec)));
                    break;
                default:
                    return false;
            }
        }

        if (!haveDefault) arms.Add(new MatchStmtArm("_", new List<IrStmt>()));
        result = new MatchStmt(scrut, arms);
        return true;
    }

    // Lowers one switch section's body, dropping the trailing switch-`break` and
    // unwrapping a single brace block (`case X: { ... }`).
    private List<IrStmt> LowerSwitchBody(SwitchSectionSyntax sec)
    {
        var body = new List<IrStmt>();
        IEnumerable<StatementSyntax> stmts = sec.Statements;
        if (sec.Statements.Count == 1 && sec.Statements[0] is BlockSyntax only) stmts = only.Statements;

        foreach (var st in stmts)
        {
            if (st is BreakStatementSyntax) continue;

            body.Add(LowerStmt(st));
        }

        return body;
    }

    // `foreach (var (a, b) in items)` lowers to a tuple-pattern `for (a, b) in &items`.
    // Bails on non-tuple deconstruction shapes (handled elsewhere or unsupported).
    private bool TryLowerForEachVar(ForEachVariableStatementSyntax fev, out IrStmt? result)
    {
        result = null;
        var names = new List<string>();
        if (!CollectTupleNames(fev.Variable, names) || names.Count == 0) return false;

        var pattern = "(" + string.Join(", ", names) + ")";
        result = new ForEachStmt(pattern, LowerExpr(fev.Expression), LowerBlock(fev.Statement));
        return true;
    }

    // True for a deconstruction-DECLARATION target: `var (a, b)` (ParenthesizedVariableDesignation)
    // or an explicitly-typed tuple of declarations `(T a, U b)`. A bare `(x, y)` of existing locals
    // (reassignment) or a swap `(a[i], a[j])` has no declarations -> not a declaration target.
    private static bool IsDeconstructionDeclaration(ExpressionSyntax left) =>
        left is DeclarationExpressionSyntax { Designation: ParenthesizedVariableDesignationSyntax }
        || (left is TupleExpressionSyntax { Arguments.Count: > 0 } tup
            && tup.Arguments.All(a => a.Expression is DeclarationExpressionSyntax
            {
                Designation: SingleVariableDesignationSyntax or DiscardDesignationSyntax
            }));

    private static bool CollectTupleNames(ExpressionSyntax variable, List<string> names)
    {
        switch (variable)
        {
            case DeclarationExpressionSyntax { Designation: ParenthesizedVariableDesignationSyntax pvd }:
                foreach (var d in pvd.Variables)
                    switch (d)
                    {
                        case SingleVariableDesignationSyntax sv: names.Add(Naming.ToSnake(sv.Identifier.Text)); break;
                        case DiscardDesignationSyntax: names.Add("_"); break;
                        default: return false;
                    }

                return true;

            case TupleExpressionSyntax tup:
                foreach (var arg in tup.Arguments)
                    switch (arg.Expression)
                    {
                        case DeclarationExpressionSyntax { Designation: SingleVariableDesignationSyntax sv }:
                            names.Add(Naming.ToSnake(sv.Identifier.Text));
                            break;
                        case DeclarationExpressionSyntax { Designation: DiscardDesignationSyntax }:
                            names.Add("_");
                            break;
                        default:
                            return false;
                    }

                return true;

            default:
                return false;
        }
    }

    // Lowers a C# `try`/`catch`/`finally` to a `TryCatchStmt` (a Rust `Result`-boundary `match`). If the
    // try body has control flow that can't cross a closure boundary (an escaping `break`/`continue`, a
    // `yield`, or a `return` on only SOME paths), fall back to running the body + finally inline — the
    // body's errors still propagate as `Result`, but the catch handler isn't run.
    private IrStmt LowerTryCatch(TryStatementSyntax ts)
    {
        var tryStmts = LowerBlock(ts.Block);
        var finallyStmts = ts.Finally is { } fin ? LowerBlock(fin.Block) : new List<IrStmt>();

        var hasReturn = HasReturn(ts.Block);
        var alwaysReturns = BlockAlwaysReturns(ts.Block);
        if (HasEscapingLoopJump(ts.Block) || ContainsYield(ts.Block) || (hasReturn && !alwaysReturns))
        {
            if (ts.Catches.Count > 0)
                Notes.Add($"try{At(ts)}: catch blocks are never run, because the try block can leave early " +
                          "(`return` on some paths, `break`, `continue` or `yield`)");
            else if (ts.Finally is not null && (hasReturn || HasEscapingLoopJump(ts.Block)))
                Notes.Add($"try{At(ts)}: the finally block is skipped when the try block leaves early");
            return new BlockStmt(tryStmts.Concat(finallyStmts).ToList());
        }

        WarnAboutCatches(ts);

        var catches = new List<CatchClause>();
        foreach (var cc in ts.Catches)
        {
            var general = cc.Declaration is null || IsGeneralCatchType(cc.Declaration.Type);
            var variant = general
                ? null
                : ExceptionVariantName(_model.GetTypeInfo(cc.Declaration!.Type).Type?.Name
                                       ?? cc.Declaration.Type.ToString());
            var binding = cc.Declaration?.Identifier.Text is { Length: > 0 } id ? Naming.ToSnake(id) : null;
            catches.Add(new CatchClause(variant, binding, LowerBlock(cc.Block)));
        }

        // The closure's `Result<T>` uses the enclosing method's return type when the body returns a value.
        var methodRet = ts.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault() is { } md
                        && _model.GetDeclaredSymbol(md) is { ReturnsVoid: false } msym
            ? LowerType(msym.ReturnType)
            : UnitType.Instance;
        var valueType = alwaysReturns ? methodRet : UnitType.Instance;

        return new TryCatchStmt(tryStmts, catches, finallyStmts, alwaysReturns, valueType);
    }

    private static string At(SyntaxNode node) =>
        $" at line {node.GetLocation().GetLineSpan().StartLinePosition.Line + 1}";

    // Only exceptions raised by `throw` become a catchable `Result`. Faults raised by the runtime itself
    // are Rust panics, and a typed catch matches its exact type rather than derived types.
    private void WarnAboutCatches(TryStatementSyntax ts)
    {
        foreach (var filter in ts.Catches.Select(c => c.Filter).OfType<CatchFilterClauseSyntax>())
            Notes.Add($"catch filter{At(filter)}: `{Trunc(filter.ToString())}` is ignored");

        var fault = ts.Block.DescendantNodes(n => n is not AnonymousFunctionExpressionSyntax)
            .FirstOrDefault(CanFault);
        foreach (var clause in ts.Catches)
        {
            var type = clause.Declaration is null ? null : _model.GetTypeInfo(clause.Declaration.Type).Type;
            if (type is not null && !IsGeneralCatchType(clause.Declaration!.Type)
                && ThrownTypes().FirstOrDefault(thrown => DerivesFrom(thrown, type)) is { } derived)
                Warnings.Add($"catch{At(clause)}: `{type.Name}` does not catch the derived `{derived.Name}`");

            if (type is null || IsGeneralCatchType(clause.Declaration!.Type)
                    ? fault is not null
                    : type.Name is "ArithmeticException" or "DivideByZeroException" or "OverflowException"
                          or "IndexOutOfRangeException" or "NullReferenceException" or "InvalidCastException"
                          or "KeyNotFoundException"
                      && !ThrownTypes().Any(thrown => SymbolEqualityComparer.Default.Equals(thrown, type)))
                Warnings.Add($"catch{At(clause)}: errors raised by the runtime" +
                             (fault is null ? "" : $" (such as from `{Trunc(fault.ToString())}`)") +
                             " are Rust panics, so this catch does not handle them");
        }
    }

    private bool CanFault(SyntaxNode node) => node switch
    {
        BinaryExpressionSyntax { RawKind: (int)SyntaxKind.DivideExpression or (int)SyntaxKind.ModuloExpression } b =>
            _model.GetTypeInfo(b).Type?.SpecialType is >= SpecialType.System_SByte and <= SpecialType.System_UInt64
            && !_model.GetConstantValue(b.Right).HasValue,
        ElementAccessExpressionSyntax => true,
        InvocationExpressionSyntax call => _model.GetSymbolInfo(call).Symbol is IMethodSymbol
            { Name: "Parse", DeclaringSyntaxReferences.Length: 0 },
        _ => false
    };

    private List<ITypeSymbol>? _thrownTypes;

    private List<ITypeSymbol> ThrownTypes() =>
        _thrownTypes ??= (_compilation?.SyntaxTrees ?? [])
            .SelectMany(tree => tree.GetRoot().DescendantNodes()
                .Select(node => node switch
                {
                    ThrowStatementSyntax { Expression: { } thrown } => thrown,
                    ThrowExpressionSyntax { Expression: var thrown } => thrown,
                    _ => null
                })
                .OfType<ExpressionSyntax>()
                .Select(thrown => _compilation!.GetSemanticModel(tree).GetTypeInfo(thrown).Type))
            .OfType<ITypeSymbol>()
            .Distinct<ITypeSymbol>(SymbolEqualityComparer.Default)
            .ToList();

    private static bool DerivesFrom(ITypeSymbol type, ITypeSymbol ancestor)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
            if (SymbolEqualityComparer.Default.Equals(current, ancestor)) return true;
        return false;
    }

    // `catch` with no type / `catch (Exception)` / `catch (SystemException)` matches any error.
    private bool IsGeneralCatchType(TypeSyntax type)
    {
        var name = _model.GetTypeInfo(type).Type?.Name ?? type.ToString();
        return name is "Exception" or "SystemException" or "Object";
    }

    // Every control-flow path through the block ends in a `return`/`throw`.
    private static bool BlockAlwaysReturns(BlockSyntax block) =>
        block.Statements.Count > 0 && StmtAlwaysReturns(block.Statements[^1]);

    private static bool StmtAlwaysReturns(StatementSyntax s) => s switch
    {
        ReturnStatementSyntax or ThrowStatementSyntax => true,
        BlockSyntax b => BlockAlwaysReturns(b),
        IfStatementSyntax { Else: { } els } i => StmtAlwaysReturns(i.Statement) && StmtAlwaysReturns(els.Statement),
        _ => false
    };

    // A `return` directly inside this block (not inside a nested lambda / local function, which have
    // their own return target).
    private static bool HasReturn(SyntaxNode node) =>
        node.DescendantNodes(n => n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
            .OfType<ReturnStatementSyntax>().Any();

    private static bool ContainsYield(SyntaxNode node) =>
        node.DescendantNodes(n => n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
            .OfType<YieldStatementSyntax>().Any();

    // A `break`/`continue` whose target loop/switch is OUTSIDE the try block can't cross the closure.
    private static bool HasEscapingLoopJump(BlockSyntax block)
    {
        foreach (var j in block.DescendantNodes(n => n is not (AnonymousFunctionExpressionSyntax
                     or LocalFunctionStatementSyntax)))
        {
            if (j is not (BreakStatementSyntax or ContinueStatementSyntax)) continue;
            var target = j.Ancestors()
                .FirstOrDefault(a => a is ForStatementSyntax or ForEachStatementSyntax or WhileStatementSyntax
                    or DoStatementSyntax or SwitchStatementSyntax);
            if (target is null || !block.Contains(target)) return true;
        }

        return false;
    }

    // `throw new XException("msg")` -> `panic!("msg")`. A string-literal message uses the
    // raw token (no `.to_string()`); any other message becomes `panic!("{}", expr)`.
    private IrStmt LowerThrow(ExpressionSyntax? thrown)
    {
        if (thrown is null) return new ThrowStmt(string.Empty, "\"rethrow\"", null);

        if (thrown is ObjectCreationExpressionSyntax oc)
        {
            var exType = TypeOf(oc.Type)?.Name ?? oc.Type.ToString();
            var msg = oc.ArgumentList?.Arguments.FirstOrDefault()?.Expression;
            if (msg is LiteralExpressionSyntax mlit && mlit.IsKind(SyntaxKind.StringLiteralExpression))
                return new ThrowStmt(exType, mlit.Token.Text, null);

            return msg is null
                ? new ThrowStmt(exType, $"\"{oc.Type}\"", null)
                : new ThrowStmt(exType, null, LowerExpr(msg));
        }

        return new ThrowStmt(string.Empty, null, LowerExpr(thrown));
    }

    // A C-style `for` with no clean range form: `{ init; while cond { body; incr; } }`.
    private IrStmt LowerGeneralFor(ForStatementSyntax fr)
    {
        var stmts = new List<IrStmt>();
        if (fr.Declaration is not null)
        {
            var dty = LowerType(_model.GetTypeInfo(fr.Declaration.Type).Type);
            foreach (var v in fr.Declaration.Variables)
            {
                var vinit = v.Initializer is null ? null : LowerExpr(v.Initializer.Value);
                stmts.Add(new LetStmt(Naming.ToSnake(v.Identifier.Text), vinit?.Type ?? dty, vinit, true));
            }
        }

        foreach (var ie in fr.Initializers) stmts.Add(LowerExprStatement(ie));

        var body = LowerBlock(fr.Statement).ToList();
        foreach (var inc in fr.Incrementors) body.Add(LowerExprStatement(inc));

        var cond = fr.Condition is null ? new LiteralExpr("true") { Type = PrimType.Bool } : LowerExpr(fr.Condition);
        stmts.Add(new WhileStmt(cond, body));
        return new BlockStmt(stmts);
    }

    // ---- Expressions ------------------------------------------------------
}