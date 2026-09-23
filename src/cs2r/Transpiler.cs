using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cs2r;

internal sealed class TranslationException(string message) : Exception(message);

internal sealed class Transpiler(SemanticModel model, INamedTypeSymbol consoleType)
{
    private readonly StringBuilder output = new();
    private int indent;

    public static string Translate(string source, string path)
    {
        var tree = CSharpSyntaxTree.ParseText(source,
            CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.CSharp13), path);
        var consoleReference = MetadataReference.CreateFromFile(typeof(Console).Assembly.Location);
        var compilation = CSharpCompilation.Create("Cs2rInput", [tree],
            [
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                consoleReference,
                MetadataReference.CreateFromFile(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "System.Runtime.dll")),
            ],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        if (errors.Length != 0)
            throw new TranslationException(string.Join(Environment.NewLine, errors.Select(d => d.ToString())));

        var console = (compilation.GetAssemblyOrModuleSymbol(consoleReference) as IAssemblySymbol)?
            .GetTypeByMetadataName("System.Console") ??
            throw new InvalidOperationException("Could not resolve the .NET Console type.");
        return new Transpiler(compilation.GetSemanticModel(tree), console).Emit(tree.GetCompilationUnitRoot());
    }

    private string Emit(CompilationUnitSyntax root)
    {
        if (root.DescendantTrivia().FirstOrDefault(trivia => trivia.IsDirective).GetStructure() is { } directive)
            throw Unsupported(directive, "preprocessor directives");
        if (root.AttributeLists.Count != 0)
            throw Unsupported(root.AttributeLists[0], "assembly or module attributes");
        var members = root.Members;
        if (members is [BaseNamespaceDeclarationSyntax ns])
            members = ns.Members;
        if (members is not [ClassDeclarationSyntax cls] ||
            !cls.Modifiers.Any(SyntaxKind.StaticKeyword) ||
            cls.Modifiers.Any(t => !t.IsKind(SyntaxKind.StaticKeyword) &&
                !t.IsKind(SyntaxKind.PublicKeyword) && !t.IsKind(SyntaxKind.InternalKeyword)) ||
            cls.TypeParameterList is not null || cls.AttributeLists.Count != 0)
            throw Unsupported(members.FirstOrDefault() ?? (SyntaxNode)root, "expected one non-generic static class");

        IMethodSymbol? entryPoint = null;
        var names = new HashSet<string>(StringComparer.Ordinal);
        Line("#![allow(non_snake_case, dead_code, unused_mut, unused_variables, unused_parens, unreachable_code)]");
        foreach (var member in cls.Members)
        {
            if (member is not MethodDeclarationSyntax method ||
                model.GetDeclaredSymbol(method) is not IMethodSymbol symbol ||
                !symbol.IsStatic || symbol.IsGenericMethod ||
                method.AttributeLists.Count != 0 ||
                method.Modifiers.Any(t => !t.IsKind(SyntaxKind.StaticKeyword) &&
                    !t.IsKind(SyntaxKind.PublicKeyword) && !t.IsKind(SyntaxKind.PrivateKeyword) &&
                    !t.IsKind(SyntaxKind.InternalKeyword)) ||
                symbol.RefKind != RefKind.None ||
                (method.Body is null && method.ExpressionBody is null))
                throw Unsupported(member, "expected an ordinary static method");
            if (!names.Add(symbol.Name))
                throw Unsupported(method, "method overloads");

            if (symbol.Name == "Main")
            {
                if (symbol.Parameters.Length != 0 || (!symbol.ReturnsVoid &&
                    symbol.ReturnType.SpecialType != SpecialType.System_Int32))
                    throw Unsupported(method, "expected void Main() or int Main()");
                entryPoint = symbol;
            }

            Line();
            EmitMethod(method, symbol);
        }

        if (entryPoint is not null)
        {
            Line();
            Line("fn main() {");
            indent++;
            var call = $"{Name(entryPoint, cls)}()";
            Line(entryPoint.ReturnsVoid ? $"{call};" : $"std::process::exit({call});");
            indent--;
            Line("}");
        }

        return output.ToString();
    }

    private void EmitMethod(MethodDeclarationSyntax method, IMethodSymbol symbol)
    {
        var parameters = method.ParameterList.Parameters.Select(parameter =>
        {
            if (model.GetDeclaredSymbol(parameter) is not IParameterSymbol p ||
                parameter.Modifiers.Count != 0 || parameter.AttributeLists.Count != 0 ||
                parameter.Default is not null)
                throw Unsupported(parameter, "expected a required by-value parameter");
            return $"mut {Name(p, parameter)}: {RustType(p.Type, parameter)}";
        });
        var visibility = symbol.DeclaredAccessibility == Accessibility.Public ? "pub " : "";
        var returnType = symbol.ReturnsVoid ? "" : $" -> {RustType(symbol.ReturnType, method.ReturnType)}";
        Line($"{visibility}fn {Name(symbol, method)}({string.Join(", ", parameters)}){returnType} {{");
        indent++;
        if (method.Body is { } body)
        {
            foreach (var statement in body.Statements)
                EmitStatement(statement);
            // Roslyn checks return paths; Rust may not recognize all the same cases.
            if (!symbol.ReturnsVoid)
                Line("unreachable!(\"C# method ended without returning a value\")");
        }
        else if (method.ExpressionBody is { Expression: var expression })
        {
            Line(symbol.ReturnsVoid ? StatementExpression(expression) + ";" : Expression(expression));
        }
        indent--;
        Line("}");
    }

    private void EmitStatement(StatementSyntax statement)
    {
        switch (statement)
        {
            case BlockSyntax block:
                Line("{");
                EmitBody(block);
                Line("}");
                break;
            case LocalDeclarationStatementSyntax local when local.Modifiers.Count == 0 &&
                local.UsingKeyword.RawKind == 0 && local.AwaitKeyword.RawKind == 0:
                foreach (var variable in local.Declaration.Variables)
                {
                    if (model.GetDeclaredSymbol(variable) is not ILocalSymbol { RefKind: RefKind.None } symbol ||
                        variable.Initializer is not { Value: var value })
                        throw Unsupported(variable, "expected an initialized, by-value local");
                    Line($"let mut {Name(symbol, variable)}: {RustType(symbol.Type, variable)} = {Expression(value)};");
                }
                break;
            case ExpressionStatementSyntax expression:
                Line(StatementExpression(expression.Expression) + ";");
                break;
            case ReturnStatementSyntax ret:
                Line(ret.Expression is { } valueToReturn ? $"return {Expression(valueToReturn)};" : "return;");
                break;
            case IfStatementSyntax conditional:
                Line($"if {Expression(conditional.Condition)} {{");
                EmitBody(conditional.Statement);
                if (conditional.Else is { } otherwise)
                {
                    Line("} else {");
                    EmitBody(otherwise.Statement);
                }
                Line("}");
                break;
            case WhileStatementSyntax loop:
                var condition = Expression(loop.Condition);
                Line(condition == "true" ? "loop {" : $"while {condition} {{");
                EmitBody(loop.Statement);
                Line("}");
                break;
            case BreakStatementSyntax:
                Line("break;");
                break;
            case ContinueStatementSyntax:
                Line("continue;");
                break;
            case EmptyStatementSyntax:
                break;
            default:
                throw Unsupported(statement);
        }
    }

    private void EmitBody(StatementSyntax statement)
    {
        indent++;
        if (statement is BlockSyntax block)
        {
            foreach (var child in block.Statements)
                EmitStatement(child);
        }
        else
        {
            EmitStatement(statement);
        }
        indent--;
    }

    private string StatementExpression(ExpressionSyntax expression) => expression switch
    {
        AssignmentExpressionSyntax assignment when assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) =>
            $"{Variable(assignment.Left)} = {Expression(assignment.Right)}",
        InvocationExpressionSyntax invocation => Call(invocation),
        _ => throw Unsupported(expression, "expected a simple assignment or supported method call"),
    };

    private string Expression(ExpressionSyntax expression)
    {
        RustType(model.GetTypeInfo(expression).Type, expression);
        return expression switch
        {
            LiteralExpressionSyntax literal => Constant(literal),
            ParenthesizedExpressionSyntax parens => Expression(parens.Expression),
            IdentifierNameSyntax identifier => Variable(identifier),
            MemberAccessExpressionSyntax member when model.GetSymbolInfo(member).Symbol is IFieldSymbol
                { ContainingType.SpecialType: SpecialType.System_Int32, Name: "MinValue" or "MaxValue" } =>
                Constant(member),
            BinaryExpressionSyntax binary => Binary(binary),
            PrefixUnaryExpressionSyntax unary => Unary(unary),
            InvocationExpressionSyntax invocation => Call(invocation),
            _ => throw Unsupported(expression),
        };
    }

    private string Variable(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parens)
            expression = parens.Expression;
        if (expression is IdentifierNameSyntax &&
            model.GetSymbolInfo(expression).Symbol is (ILocalSymbol or IParameterSymbol) and { } symbol)
            return Name(symbol, expression);
        throw Unsupported(expression, "expected a local or parameter");
    }

    private string Constant(ExpressionSyntax expression) => FormatConstant(model.GetConstantValue(expression).Value, expression);

    private static string FormatConstant(object? value, ExpressionSyntax expression) => value switch
    {
        int number => $"({number.ToString(CultureInfo.InvariantCulture)}i32)",
        bool flag => flag ? "true" : "false",
        _ => throw Unsupported(expression),
    };

    private string Unary(PrefixUnaryExpressionSyntax unary) => unary.Kind() switch
    {
        SyntaxKind.UnaryMinusExpression when unary.Operand is LiteralExpressionSyntax &&
            model.GetTypeInfo(unary.Operand).Type?.SpecialType == SpecialType.System_UInt32 =>
            Constant(unary),
        SyntaxKind.UnaryMinusExpression => $"({Expression(unary.Operand)}).wrapping_neg()",
        SyntaxKind.UnaryPlusExpression => Expression(unary.Operand),
        SyntaxKind.LogicalNotExpression => $"(!{Expression(unary.Operand)})",
        _ => throw Unsupported(unary),
    };

    private string Binary(BinaryExpressionSyntax binary)
    {
        var left = Expression(binary.Left);
        var right = Expression(binary.Right);
        var runtime = binary.Kind() switch
        {
            SyntaxKind.AddExpression => $"({left}).wrapping_add({right})",
            SyntaxKind.SubtractExpression => $"({left}).wrapping_sub({right})",
            SyntaxKind.MultiplyExpression => $"({left}).wrapping_mul({right})",
            SyntaxKind.DivideExpression => $"({left}).checked_div({right}).expect(\"invalid integer division\")",
            SyntaxKind.ModuloExpression => $"({left}).checked_rem({right}).expect(\"invalid integer remainder\")",
            SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression or SyntaxKind.LessThanExpression or
                SyntaxKind.LessThanOrEqualExpression or SyntaxKind.GreaterThanExpression or
                SyntaxKind.GreaterThanOrEqualExpression or SyntaxKind.LogicalAndExpression or
                SyntaxKind.LogicalOrExpression => $"({left} {binary.OperatorToken.Text} {right})",
            _ => throw Unsupported(binary),
        };
        var constant = model.GetConstantValue(binary);
        return constant.HasValue ? FormatConstant(constant.Value, binary) : runtime;
    }

    private string Call(InvocationExpressionSyntax call)
    {
        if (model.GetSymbolInfo(call).Symbol is not IMethodSymbol method ||
            call.ArgumentList.Arguments.Any(a => a.NameColon is not null || a.RefKindKeyword.RawKind != 0))
            throw Unsupported(call, "expected a statically resolved call with positional by-value arguments");

        if (method.IsStatic && method.Name == "WriteLine" &&
            SymbolEqualityComparer.Default.Equals(method.ContainingType, consoleType))
        {
            if (call.ArgumentList.Arguments is [] && method.Parameters is [])
                return "println!()";
            if (call.ArgumentList.Arguments is not [var argument] || method.Parameters is not [var parameter])
                throw Unsupported(call, "expected Console.WriteLine with zero arguments or one supported value");

            var value = argument.Expression;
            while (value is ParenthesizedExpressionSyntax parens)
                value = parens.Expression;
            return parameter.Type.SpecialType switch
            {
                SpecialType.System_Int32 => $"println!(\"{{}}\", {Expression(value)})",
                SpecialType.System_Boolean => $"println!(\"{{}}\", if {Expression(value)} {{ \"True\" }} else {{ \"False\" }})",
                SpecialType.System_String when value is LiteralExpressionSyntax literal &&
                    literal.IsKind(SyntaxKind.StringLiteralExpression) => $"println!(\"{{}}\", {RustString(literal)})",
                _ => throw Unsupported(argument, "Console.WriteLine accepts int, bool or a string literal"),
            };
        }

        if (!method.IsStatic || model.GetEnclosingSymbol(call.SpanStart) is not IMethodSymbol enclosing ||
            !SymbolEqualityComparer.Default.Equals(method.ContainingType, enclosing.ContainingType))
            throw Unsupported(call, "only same-class calls and supported Console.WriteLine calls can be translated");

        return $"{Name(method, call)}({string.Join(", ", call.ArgumentList.Arguments.Select(a => Expression(a.Expression)))})";
    }

    private static string RustString(LiteralExpressionSyntax literal)
    {
        var escaped = new StringBuilder("\"");
        var text = literal.Token.ValueText.AsSpan();
        while (!text.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(text, out var rune, out var consumed) != System.Buffers.OperationStatus.Done)
                throw Unsupported(literal, "string contains an unpaired UTF-16 surrogate");
            text = text[consumed..];
            escaped.Append(rune.Value switch
            {
                '\\' => "\\\\",
                '"' => "\\\"",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                >= ' ' and <= '~' => rune.ToString(),
                _ => $"\\u{{{rune.Value:x}}}",
            });
        }
        return escaped.Append('"').ToString();
    }

    private static string RustType(ITypeSymbol? type, SyntaxNode source) => type?.SpecialType switch
    {
        SpecialType.System_Int32 => "i32",
        SpecialType.System_Boolean => "bool",
        _ => throw Unsupported(source, "only int and bool values are supported"),
    };

    private static string Name(ISymbol symbol, SyntaxNode source)
    {
        if (symbol.Name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
            throw Unsupported(source, "identifiers must use ASCII letters, digits or underscores");
        return (symbol is IMethodSymbol ? "cs2r_fn_" : "cs2r_var_") + symbol.Name;
    }

    private void Line(string text = "")
    {
        if (text.Length != 0)
            output.Append(' ', indent * 4).Append(text);
        output.Append('\n');
    }

    private static TranslationException Unsupported(SyntaxNode node, string? detail = null)
    {
        var location = node.GetLocation().GetLineSpan();
        var pos = location.StartLinePosition;
        return new TranslationException(
            $"{location.Path}({pos.Line + 1},{pos.Character + 1}): unsupported C#: {detail ?? node.Kind().ToString()}");
    }
}
