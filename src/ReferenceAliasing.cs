using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace cs2r.Pipeline;

// Finds places where C# shares one mutable object between two names and then changes it through one
// of them. The generated Rust holds a clone in each place, so the change is lost without any compile
// error. Passing an object to a method is safe (it becomes `&mut`), as is an alias that is replaced
// before the change or written back after it.
internal sealed class ReferenceAliasing(CSharpCompilation compilation)
{
    private static readonly HashSet<string> MutatingMethods = new(StringComparer.Ordinal)
    {
        "Add", "AddRange", "AddFirst", "AddLast", "AddBefore", "AddAfter", "Append", "AppendLine",
        "AppendFormat", "AppendJoin", "Clear", "Dequeue", "Enqueue", "EnqueueRange", "EnqueueDequeue",
        "ExceptWith", "Fill", "Insert", "InsertRange", "IntersectWith", "Pop", "Push", "Remove", "RemoveAll",
        "RemoveAt", "RemoveFirst", "RemoveLast", "RemoveRange", "RemoveWhere", "Replace", "Reverse",
        "SetValue", "Sort", "SymmetricExceptWith", "TryAdd", "TryDequeue", "TryPop", "UnionWith"
    };

    private static readonly HashSet<string> StoringMethods = new(StringComparer.Ordinal)
    {
        "Add", "AddFirst", "AddLast", "Enqueue", "Insert", "Push", "TryAdd"
    };

    private static readonly HashSet<string> ElementMethods = new(StringComparer.Ordinal)
    {
        "ElementAt", "ElementAtOrDefault", "Find", "FindLast", "First", "FirstOrDefault", "Last",
        "LastOrDefault", "Peek", "Single", "SingleOrDefault"
    };

    private readonly Dictionary<ISymbol, bool> _changesSelf = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<ISymbol, bool> _changesParameter = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<ISymbol, bool> _storesParameter = new(SymbolEqualityComparer.Default);

    public IEnumerable<string> Analyze(SyntaxTree tree)
    {
        var model = compilation.GetSemanticModel(tree);
        var root = tree.GetRoot();
        var warnings = new SortedDictionary<int, string>();
        foreach (var body in Bodies(root))
        {
            var uses = Uses(body, model);
            foreach (var node in body.DescendantNodes())
                Inspect(node, body, uses, model, warnings);
        }

        return warnings.Values.Distinct();
    }

    private static IEnumerable<SyntaxNode> Bodies(SyntaxNode root) =>
        root.DescendantNodes().Where(node => node is BaseMethodDeclarationSyntax
                or AccessorDeclarationSyntax
                or PropertyDeclarationSyntax { ExpressionBody: not null }
                or IndexerDeclarationSyntax { ExpressionBody: not null })
            .Concat(root.ChildNodes().OfType<GlobalStatementSyntax>().Any() ? [root] : []);

    private void Inspect(SyntaxNode node, SyntaxNode body, List<Use> uses, SemanticModel model,
        SortedDictionary<int, string> warnings)
    {
        switch (node)
        {
            case VariableDeclaratorSyntax { Initializer.Value: var value } declarator
                when model.GetDeclaredSymbol(declarator) is ILocalSymbol local:
                Alias(local, value, declarator);
                break;
            case AssignmentExpressionSyntax assignment
                when assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                     || assignment.IsKind(SyntaxKind.CoalesceAssignmentExpression):
                if (Variable(assignment.Left, model) is { } target) Alias(target, assignment.Right, assignment);
                else if (assignment.Left is not (TupleExpressionSyntax or DeclarationExpressionSyntax))
                    Stored(assignment.Right, assignment);
                break;
            case IsPatternExpressionSyntax { Pattern: DeclarationPatternSyntax
                { Designation: SingleVariableDesignationSyntax designation } } test
                when model.GetDeclaredSymbol(designation) is ILocalSymbol local:
                Alias(local, test.Expression, test);
                break;
            case InvocationExpressionSyntax invocation:
                InspectCall(invocation);
                break;
            case BaseObjectCreationExpressionSyntax { ArgumentList: { } arguments } creation
                when model.GetSymbolInfo(creation).Symbol is IMethodSymbol constructor:
                StoredArguments(arguments, constructor, creation);
                break;
            case InitializerExpressionSyntax initializer
                when initializer.IsKind(SyntaxKind.CollectionInitializerExpression)
                     || initializer.IsKind(SyntaxKind.ArrayInitializerExpression)
                     || initializer.IsKind(SyntaxKind.ComplexElementInitializerExpression):
                foreach (var element in initializer.Expressions) Stored(element, initializer);
                break;
            case ExpressionElementSyntax element:
                Stored(element.Expression, element);
                break;
        }

        void InspectCall(InvocationExpressionSyntax invocation)
        {
            if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method) return;
            if (IsSource(method))
            {
                StoredArguments(invocation.ArgumentList, method, invocation);
            }
            else if (StoringMethods.Contains(method.Name) && IsCollection(method.ContainingType))
            {
                foreach (var argument in invocation.ArgumentList.Arguments)
                    Stored(argument.Expression, invocation);
            }
            else if (method.Name == "TryGetValue" && IsCollection(method.ContainingType)
                     && invocation.Expression is MemberAccessExpressionSyntax { Expression: var owner }
                     && invocation.ArgumentList.Arguments is [_, { Expression: var output }]
                     && OutVariable(output) is { } result)
            {
                Shared(result, owner, invocation, true, $"an element of `{Text(owner)}`");
            }

            // `GetItems().Add(x)` changes the clone that the getter returned.
            if (invocation.Expression is MemberAccessExpressionSyntax { Expression: var receiver }
                && Unwrap(receiver) is InvocationExpressionSyntax getter
                && IsMutable(model.GetTypeInfo(getter).Type)
                && ReturnsState(getter, model)
                && ChangesReceiver(method))
                Warn(invocation, $"`{Text(getter)}` returns an object that its owner keeps");
        }

        ISymbol? OutVariable(ExpressionSyntax output) =>
            output is DeclarationExpressionSyntax { Designation: SingleVariableDesignationSyntax designation }
                ? model.GetDeclaredSymbol(designation)
                : Variable(output, model);

        void StoredArguments(BaseArgumentListSyntax arguments, IMethodSymbol method, SyntaxNode site)
        {
            if (!IsSource(method)) return;
            foreach (var argument in arguments.Arguments)
                if (Parameter(argument, method) is { } parameter && StoresParameter(parameter))
                    Stored(argument.Expression, site);
        }

        // `target = value`, where both now name the same C# object.
        void Alias(ISymbol target, ExpressionSyntax value, SyntaxNode site)
        {
            foreach (var source in Sources(value))
                Shared(target, source, site, Variable(source, model) is not (ILocalSymbol or IParameterSymbol));
        }

        void Shared(ISymbol target, ExpressionSyntax source, SyntaxNode site, bool sourceOutlives,
            string? description = null)
        {
            if (!IsMutable(TypeOf(target))) return;
            var reason = $"`{target.Name}` and {description ?? $"`{Text(source)}`"} are the same object in C#";
            var origin = Variable(source, model);
            if (SymbolEqualityComparer.Default.Equals(origin, target)) return;
            var later = After(site, target, body, uses);
            if (later.FirstOrDefault(use => use.Kind == UseKind.Change) is { } change)
            {
                if (sourceOutlives || origin is IParameterSymbol)
                {
                    if (!WrittenBack(target, source, change, body, model))
                        Warn(change.Node, reason);
                }
                else if (origin is not null && Live(origin, change))
                {
                    Warn(change.Node, reason);
                }
            }
            else if (origin is not null
                     && After(site, origin, body, uses).FirstOrDefault(use => use.Kind == UseKind.Change)
                         is { } originChange
                     && (target is not ILocalSymbol || Live(target, originChange)))
            {
                Warn(originChange.Node, reason);
            }

            bool Live(ISymbol symbol, Use change) =>
                After(site, symbol, body, uses).Any(use => use.Order > change.Order);
        }

        // `value` is now also held by a field, an element or another object.
        void Stored(ExpressionSyntax value, SyntaxNode site)
        {
            foreach (var source in Sources(value))
            {
                if (Variable(source, model) is not { } origin) continue;
                if (After(site, origin, body, uses).FirstOrDefault(use => use.Kind == UseKind.Change) is { } change)
                    Warn(change.Node, $"`{Text(source)}` was also stored elsewhere on line {Line(site)}");
            }
        }

        // The expressions whose object `value` may be, ignoring newly created ones.
        IEnumerable<ExpressionSyntax> Sources(ExpressionSyntax value)
        {
            value = Unwrap(value);
            switch (value)
            {
                case ConditionalExpressionSyntax conditional:
                    return Sources(conditional.WhenTrue).Concat(Sources(conditional.WhenFalse));
                case BinaryExpressionSyntax cast when cast.IsKind(SyntaxKind.AsExpression):
                    return Sources(cast.Left);
                case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.CoalesceExpression):
                    return Sources(binary.Left).Concat(Sources(binary.Right));
                case AssignmentExpressionSyntax assignment:
                    return Sources(assignment.Left);
            }

            if (!IsMutable(model.GetTypeInfo(value).Type)) return [];
            return value switch
            {
                IdentifierNameSyntax or MemberAccessExpressionSyntax =>
                    model.GetSymbolInfo(value).Symbol is ILocalSymbol or IParameterSymbol or IFieldSymbol
                        or IPropertySymbol { DeclaringSyntaxReferences.Length: > 0 }
                        ? [value]
                        : [],
                ElementAccessExpressionSyntax => [value],
                InvocationExpressionSyntax invocation when ReturnsState(invocation, model) => [value],
                InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Expression: var owner } } call
                    when ElementMethods.Contains(((MemberAccessExpressionSyntax)call.Expression).Name.Identifier.Text)
                         && IsCollection(model.GetTypeInfo(owner).Type)
                         && model.GetSymbolInfo(call).Symbol is { } method && !IsSource(method) => [value],
                _ => []
            };
        }

        void Warn(SyntaxNode site, string reason) =>
            warnings.TryAdd(site.SpanStart,
                $"Line {Line(site)}: {reason}; the generated Rust may hold separate copies, so this change " +
                "may not be seen by both.");
    }

    private enum UseKind { Read, Change, Replace }

    private sealed record Use(ISymbol Symbol, SyntaxNode Node, UseKind Kind, long Order);

    private List<Use> Uses(SyntaxNode body, SemanticModel model)
    {
        var uses = new List<Use>();
        foreach (var name in body.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            var symbol = model.GetSymbolInfo(name).Symbol;
            if (symbol is not (ILocalSymbol or IParameterSymbol or IFieldSymbol or IPropertySymbol)
                || !IsMutable(TypeOf(symbol))) continue;
            ExpressionSyntax path = name;
            // Only this object's own members: `other.Items` is a different object from `Items`.
            if (name.Parent is MemberAccessExpressionSyntax access && access.Name == name)
            {
                if (access.Expression is not ThisExpressionSyntax && !symbol.IsStatic) continue;
                path = access;
            }

            var kind = KindOf(path, model);
            // A replacement takes effect after its right-hand side has been read.
            var order = kind == UseKind.Replace
                ? path.FirstAncestorOrSelf<AssignmentExpressionSyntax>()?.Span.End ?? path.SpanStart
                : path.SpanStart;
            uses.Add(new Use(symbol, path, kind, order));
        }

        return uses;
    }

    private UseKind KindOf(ExpressionSyntax path, SemanticModel model)
    {
        var current = path;
        while (true)
        {
            var parent = current.Parent;
            switch (parent)
            {
                case ParenthesizedExpressionSyntax or PostfixUnaryExpressionSyntax
                    { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression }:
                    current = (ExpressionSyntax)parent;
                    continue;
                case AssignmentExpressionSyntax assignment when assignment.Left == current:
                    return current == path ? UseKind.Replace : UseKind.Change;
                case PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax
                    when current != path && parent.Kind() is SyntaxKind.PreIncrementExpression
                        or SyntaxKind.PreDecrementExpression or SyntaxKind.PostIncrementExpression
                        or SyntaxKind.PostDecrementExpression:
                    return UseKind.Change;
                case ArgumentSyntax argument:
                    if (argument.Parent is TupleExpressionSyntax
                        {
                            Parent: AssignmentExpressionSyntax tuple
                        } && tuple.Left == argument.Parent)
                        return current == path ? UseKind.Replace : UseKind.Change;
                    if (!argument.RefKindKeyword.IsKind(SyntaxKind.None)
                        && !argument.RefKindKeyword.IsKind(SyntaxKind.InKeyword))
                        return current == path ? UseKind.Replace : UseKind.Change;
                    return ChangesArgument(argument, current, model) ? UseKind.Change : UseKind.Read;
                case ElementAccessExpressionSyntax element when element.Expression == current:
                    current = element;
                    continue;
                case ConditionalAccessExpressionSyntax conditional when conditional.Expression == current:
                    return conditional.WhenNotNull is InvocationExpressionSyntax call
                           && model.GetSymbolInfo(call).Symbol is IMethodSymbol target
                           && ChangesReceiver(target)
                        ? UseKind.Change
                        : UseKind.Read;
                case MemberAccessExpressionSyntax member when member.Expression == current:
                    if (member.Parent is InvocationExpressionSyntax invocation && invocation.Expression == member)
                        return model.GetSymbolInfo(invocation).Symbol is IMethodSymbol method && ChangesReceiver(method)
                            ? UseKind.Change
                            : UseKind.Read;
                    current = member;
                    continue;
                default:
                    return UseKind.Read;
            }
        }
    }

    private bool ChangesArgument(ArgumentSyntax argument, ExpressionSyntax value, SemanticModel model)
    {
        if (!IsMutable(model.GetTypeInfo(value).Type)
            || argument.Parent?.Parent is not { } call
            || model.GetSymbolInfo(call).Symbol is not IMethodSymbol method) return false;
        if (IsSource(method)) return Parameter(argument, method) is { } parameter && ChangesParameter(parameter);
        if (method.ContainingType.SpecialType != SpecialType.System_Array) return false;
        var position = ((BaseArgumentListSyntax)argument.Parent).Arguments.IndexOf(argument);
        return method.Name switch
        {
            "Copy" => position is 1 or 2,
            "Resize" => false,
            _ => position == 0 && MutatingMethods.Contains(method.Name)
        };
    }

    // The uses of `symbol` that run after `site` and still see the object it named there: in textual
    // order, then around the enclosing loop when the variable outlives an iteration. Stops when the
    // variable is given another object.
    private static List<Use> After(SyntaxNode site, ISymbol symbol, SyntaxNode body, List<Use> uses)
    {
        var declaration = symbol is ILocalSymbol
            ? symbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax()
            : null;
        var loop = site.Ancestors().TakeWhile(node => node != body).LastOrDefault(node =>
            node is WhileStatementSyntax or DoStatementSyntax or ForStatementSyntax or CommonForEachStatementSyntax
            && (declaration is null || !node.Span.Contains(declaration.Span)));
        var found = new List<Use>();
        foreach (var use in uses)
        {
            if (!SymbolEqualityComparer.Default.Equals(use.Symbol, symbol)) continue;
            if (use.Order >= site.Span.End && !InOtherBranch(site, use.Node))
                // `x = y` replaces x at its own end; that is the alias, not a later replacement.
            {
                if (use.Kind != UseKind.Replace || use.Node.Parent != site) found.Add(use);
            }
            else if (loop is not null && loop.Span.Contains(use.Node.Span))
                found.Add(use with { Order = use.Order + int.MaxValue });
        }

        found.Sort((left, right) => left.Order.CompareTo(right.Order));
        var replaced = found.FindIndex(use => use.Kind == UseKind.Replace);
        return replaced < 0 ? found : found[..replaced];
    }

    private static bool InOtherBranch(SyntaxNode site, SyntaxNode use)
    {
        foreach (var ancestor in site.Ancestors())
        {
            if (!ancestor.Span.Contains(use.Span)) continue;
            return ancestor switch
            {
                IfStatementSyntax { Else: { } other } branch =>
                    branch.Statement.Span.Contains(site.Span) && other.Span.Contains(use.Span),
                SwitchStatementSyntax or SwitchExpressionSyntax =>
                    !ancestor.ChildNodes().Any(part => part.Span.Contains(site.Span) && part.Span.Contains(use.Span))
                    && ancestor.ChildNodes().First() is var governing && !governing.Span.Contains(site.Span),
                ConditionalExpressionSyntax choice =>
                    choice.WhenTrue.Span.Contains(site.Span) && choice.WhenFalse.Span.Contains(use.Span),
                _ => false
            };
        }

        return false;
    }

    // `var row = rows[i]; row.Add(x); rows[i] = row;` puts the changed copy back.
    private static bool WrittenBack(ISymbol target, ExpressionSyntax source, Use change, SyntaxNode body,
        SemanticModel model)
    {
        var root = Root(source, model);
        return root is not null && body.DescendantNodes().OfType<AssignmentExpressionSyntax>().Any(assignment =>
            assignment.SpanStart > change.Node.SpanStart
            && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(Unwrap(assignment.Right)).Symbol, target)
            && SymbolEqualityComparer.Default.Equals(Root(assignment.Left, model), root));
    }

    private bool ChangesReceiver(IMethodSymbol method) =>
        IsSource(method)
            ? method is { IsExtensionMethod: true, ReducedFrom: { } extension }
                ? ChangesParameter(extension.Parameters[0])
                : !method.IsStatic && ChangesSelf(method)
            : !method.IsExtensionMethod && !method.IsStatic && MutatingMethods.Contains(method.Name)
              && IsMutable(method.ContainingType);

    private bool ChangesSelf(IMethodSymbol method) => Remember(_changesSelf, method.OriginalDefinition, () =>
        BodiesOf(method).Any(part => part.Model is var model && part.Body.DescendantNodes().Any(node => node switch
        {
            SimpleNameSyntax name when model.GetSymbolInfo(name).Symbol is IFieldSymbol or IPropertySymbol
                                       && OwnPath(name) is { } path => ChangesPath(path, model),
            InvocationExpressionSyntax { Expression: SimpleNameSyntax
                    or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } } call =>
                model.GetSymbolInfo(call).Symbol is IMethodSymbol { IsStatic: false } own
                && IsSource(own) && ChangesSelf(own),
            _ => false
        })));

    private static ExpressionSyntax? OwnPath(SimpleNameSyntax name) =>
        name.Parent is MemberAccessExpressionSyntax access && access.Name == name
            ? access.Expression is ThisExpressionSyntax ? access : null
            : name;

    private bool ChangesPath(ExpressionSyntax path, SemanticModel model)
    {
        if (path.Parent is PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax
            && path.Parent.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression
                or SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression) return true;
        return KindOf(path, model) != UseKind.Read;
    }

    private bool ChangesParameter(IParameterSymbol parameter) =>
        Remember(_changesParameter, parameter.OriginalDefinition, () => IsMutable(parameter.Type)
            && ParameterNames(parameter).Any(use => KindOf(use.Name, use.Model) == UseKind.Change));

    private bool StoresParameter(IParameterSymbol parameter) =>
        Remember(_storesParameter, parameter.OriginalDefinition, () => IsMutable(parameter.Type)
            && (parameter.ContainingSymbol is IMethodSymbol { ContainingType.IsRecord: true } primary
                    && primary.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is TypeDeclarationSyntax
                || ParameterNames(parameter).Any(use => IsStored(use.Name, use.Model))));

    private bool IsStored(ExpressionSyntax value, SemanticModel model)
    {
        while (value.Parent is ParenthesizedExpressionSyntax
               || value.Parent is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression })
            value = (ExpressionSyntax)value.Parent;
        return value.Parent switch
        {
            AssignmentExpressionSyntax assignment => assignment.Right == value
                                                     && assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                                                     && Variable(assignment.Left, model) is not (ILocalSymbol
                                                         or IParameterSymbol),
            EqualsValueClauseSyntax { Parent: PropertyDeclarationSyntax
                or VariableDeclaratorSyntax { Parent.Parent: FieldDeclarationSyntax } } => true,
            ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax call } =>
                model.GetSymbolInfo(call).Symbol is IMethodSymbol method && !IsSource(method)
                && StoringMethods.Contains(method.Name) && IsCollection(method.ContainingType)
                && call.Expression is MemberAccessExpressionSyntax { Expression: var owner }
                && Root(owner, model) is IFieldSymbol or IPropertySymbol,
            _ => false
        };
    }

    private IEnumerable<(IdentifierNameSyntax Name, SemanticModel Model)> ParameterNames(IParameterSymbol parameter)
    {
        if (parameter.ContainingSymbol is not IMethodSymbol method) yield break;
        foreach (var (body, model) in BodiesOf(method))
        foreach (var name in body.DescendantNodes().OfType<IdentifierNameSyntax>())
            if (name.Identifier.ValueText == parameter.Name
                && SymbolEqualityComparer.Default.Equals(
                    model.GetSymbolInfo(name).Symbol?.OriginalDefinition, parameter.OriginalDefinition))
                yield return (name, model);
    }

    private IEnumerable<(SyntaxNode Body, SemanticModel Model)> BodiesOf(IMethodSymbol method)
    {
        foreach (var reference in method.OriginalDefinition.DeclaringSyntaxReferences)
            if (compilation.ContainsSyntaxTree(reference.SyntaxTree))
                yield return (reference.GetSyntax(), compilation.GetSemanticModel(reference.SyntaxTree));
    }

    // A method that hands out one of its own fields, or an element of one.
    private bool ReturnsState(InvocationExpressionSyntax invocation, SemanticModel model) =>
        model.GetSymbolInfo(invocation).Symbol is IMethodSymbol method && IsSource(method)
        && BodiesOf(method).Any(part => part.Body.DescendantNodes().Any(node =>
            (node switch
            {
                ReturnStatementSyntax { Expression: { } value } => value,
                ArrowExpressionClauseSyntax { Parent: MethodDeclarationSyntax } arrow => arrow.Expression,
                _ => null
            }) is { } returned && Unwrap(returned) is IdentifierNameSyntax or MemberAccessExpressionSyntax
                or ElementAccessExpressionSyntax
            && Root(Unwrap(returned), part.Model) is IFieldSymbol or IPropertySymbol));

    private static ISymbol? Root(ExpressionSyntax value, SemanticModel model)
    {
        while (true)
        {
            value = Unwrap(value);
            switch (value)
            {
                case ElementAccessExpressionSyntax element:
                    value = element.Expression;
                    continue;
                case MemberAccessExpressionSyntax { Expression: not ThisExpressionSyntax } member
                    when model.GetSymbolInfo(member).Symbol is { IsStatic: false }:
                    value = member.Expression;
                    continue;
                default:
                    return model.GetSymbolInfo(value).Symbol;
            }
        }
    }

    // The local, parameter or own field that `value` names directly.
    private static ISymbol? Variable(ExpressionSyntax value, SemanticModel model)
    {
        value = Unwrap(value);
        if (value is not IdentifierNameSyntax
            && value is not MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax }) return null;
        return model.GetSymbolInfo(value).Symbol is ILocalSymbol or IParameterSymbol or IFieldSymbol or IPropertySymbol
            ? model.GetSymbolInfo(value).Symbol
            : null;
    }

    private static ExpressionSyntax Unwrap(ExpressionSyntax value)
    {
        while (true)
            switch (value)
            {
                case ParenthesizedExpressionSyntax parenthesized:
                    value = parenthesized.Expression;
                    continue;
                case PostfixUnaryExpressionSyntax postfix
                    when postfix.IsKind(SyntaxKind.SuppressNullableWarningExpression):
                    value = postfix.Operand;
                    continue;
                case CastExpressionSyntax cast:
                    value = cast.Expression;
                    continue;
                default:
                    return value;
            }
    }

    private static IParameterSymbol? Parameter(ArgumentSyntax argument, IMethodSymbol method)
    {
        if (argument.NameColon is { } named)
            return method.Parameters.FirstOrDefault(p => p.Name == named.Name.Identifier.ValueText);
        var position = argument.Parent is BaseArgumentListSyntax list ? list.Arguments.IndexOf(argument) : -1;
        return position >= 0 && position < method.Parameters.Length ? method.Parameters[position] : null;
    }

    private static ITypeSymbol? TypeOf(ISymbol symbol) => symbol switch
    {
        ILocalSymbol local => local.Type,
        IParameterSymbol parameter => parameter.Type,
        IFieldSymbol field => field.Type,
        IPropertySymbol property => property.Type,
        _ => null
    };

    private bool IsSource(ISymbol symbol) =>
        SymbolEqualityComparer.Default.Equals(symbol.OriginalDefinition.ContainingAssembly, compilation.Assembly);

    private bool IsMutable(ITypeSymbol? type) => type switch
    {
        IArrayTypeSymbol => true,
        INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Interface, IsStatic: false } named =>
            IsCollection(named)
            || named is { Name: "StringBuilder", ContainingNamespace.Name: "Text" }
            || (named.TypeKind == TypeKind.Class && IsSource(named)),
        _ => false
    };

    private static bool IsCollection(ITypeSymbol? type) =>
        type is IArrayTypeSymbol
        || (type is INamedTypeSymbol { IsReferenceType: true } named
            && named.OriginalDefinition.ContainingNamespace?.ToDisplayString() == "System.Collections.Generic"
            && !named.Name.StartsWith("IReadOnly", StringComparison.Ordinal)
            && named.Name is not ("IEnumerable" or "IEnumerator" or "IComparer" or "IEqualityComparer"
                or "Comparer" or "EqualityComparer"));

    private static bool Remember(Dictionary<ISymbol, bool> known, ISymbol symbol, Func<bool> find)
    {
        if (known.TryGetValue(symbol, out var answer)) return answer;
        known[symbol] = false; // Recursive calls add nothing new.
        return known[symbol] = find();
    }

    private static int Line(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

    private static string Text(ExpressionSyntax expression)
    {
        var text = string.Join(' ', expression.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length <= 40 ? text : text[..37] + "...";
    }
}
