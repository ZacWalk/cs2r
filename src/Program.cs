using cs2r.Pipeline;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.Diagnostics;

// ---------------------------------------------------------------------------
// C# -> Rust transpiler.
//
//   dotnet run -c Release -- <input> [output]
//   dotnet run -c Release -- <input>... -o <output>
//
//   <input>   a single .cs file, OR a folder containing a .slnx / .sln / .csproj
//             (searched in that order). A folder with no project file is an error.
//             Several inputs convert into ONE crate, which is how interdependent
//             projects keep their cross-project references resolvable.
//   [output]  optional output folder. If omitted, defaults to `generated/<name>`.
//
// Always converts and writes output: the generated Rust plus a `report.md`
// describing what converted and which constructs were left unmapped. If the
// input contains NUnit tests they are converted to Rust `#[test]`s, so the
// generated crate is runnable with `cargo test`.
// ---------------------------------------------------------------------------

if (args.Length < 1 || args[0] is "-h" or "--help" or "/?")
{
    var help = args.Length == 0 ? Console.Error : Console.Out;
    help.WriteLine("Usage: cs2r <input> [output]");
    help.WriteLine("       cs2r <input>... -o <output>");
    help.WriteLine("       cs2r <input> -c <configuration>");
    help.WriteLine();
    help.WriteLine("  <input>   a .cs file, or a folder with a .slnx / .sln / .csproj");
    help.WriteLine("            (several inputs convert into one crate)");
    help.WriteLine("  [output]  output folder (default: generated/<name>)");
    help.WriteLine("  -c        MSBuild configuration for project inputs (default: Debug)");
    return args.Length == 0 ? 2 : 0;
}

var inputs = new List<string>();
string? output = null;
var configuration = "Debug";
for (var i = 0; i < args.Length; i++)
{
    if (args[i] is "-o" or "--out")
    {
        if (++i >= args.Length)
        {
            Console.Error.WriteLine("error: -o requires an output folder");
            return 1;
        }

        output = args[i];
        continue;
    }

    if (args[i] is "-c" or "--configuration")
    {
        if (++i >= args.Length)
        {
            Console.Error.WriteLine("error: -c requires a configuration name");
            return 1;
        }

        configuration = args[i];
        continue;
    }

    inputs.Add(args[i]);
}

// Legacy positional form `<input> <output>`, kept so existing scripts and docs still work. With `-o`
// present every positional argument is an input, so any number of projects can be combined.
if (output is null && inputs.Count == 2)
{
    static bool LooksLikeInput(string path) =>
        (File.Exists(path) && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        || (Directory.Exists(path)
            && (Directory.EnumerateFiles(path, "*.slnx").Any()
                || Directory.EnumerateFiles(path, "*.sln").Any()
                || Directory.EnumerateFiles(path, "*.csproj").Any()));

    if (LooksLikeInput(inputs[1]))
    {
        Console.Error.WriteLine("error: several inputs need `-o <output>` to name the output folder");
        return 1;
    }

    output = inputs[1];
    inputs.RemoveAt(1);
}

if (inputs.Count == 0)
{
    Console.Error.WriteLine("error: no input specified");
    return 1;
}

var totalTimer = Stopwatch.StartNew();
var phaseTimer = Stopwatch.StartNew();
var resolved = InputResolver.Resolve(inputs, configuration);
if (resolved.Error is not null)
{
    Console.Error.WriteLine($"error: {resolved.Error}");
    return 1;
}
Console.WriteLine($"[timing] resolve: {phaseTimer.ElapsedMilliseconds} ms");

// Default output folder: `generated/<name>` (relative to the current directory).
output ??= Path.Combine("generated",
    resolved.IsSingleFile
        ? Path.GetFileNameWithoutExtension(resolved.SourceFiles[0])
        : Path.GetFileNameWithoutExtension(resolved.Label));

Console.WriteLine($"[transpiler] {resolved.Label} -> {output}");
Console.WriteLine($"[transpiler] {resolved.SourceFiles.Count} source file(s)");

// Parse every source file into ONE compilation so the SemanticModel resolves types across files.
phaseTimer.Restart();
static LanguageVersion ParseLanguageVersion(string value)
{
    if (value.Equals("preview", StringComparison.OrdinalIgnoreCase)) return LanguageVersion.Preview;
    if (value.Equals("latest", StringComparison.OrdinalIgnoreCase)) return LanguageVersion.Latest;

    var number = value.Trim();
    if (number.EndsWith(".0", StringComparison.Ordinal))
        number = number[..^2];
    if (Enum.TryParse<LanguageVersion>($"CSharp{number}", out var version))
        return version;

    return LanguageVersion.Default;
}

CSharpParseOptions ParseOptions(string path)
{
    var options = resolved.OptionsFor(path);
    return new CSharpParseOptions(
        ParseLanguageVersion(options.LanguageVersion),
        DocumentationMode.Parse,
        SourceCodeKind.Regular,
        options.PreprocessorSymbols);
}

var trees = resolved.SourceFiles
    .Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), ParseOptions(f), path: f))
    .ToList();

// The source may rely on `ImplicitUsings` (global usings normally supplied by the .csproj); inject the
// common set so the SemanticModel can resolve BCL types (System.Math, List<T>, LINQ, ...).
var globalUsings =
    "global using System;\n" +
    "global using System.Collections.Generic;\n" +
    "global using System.IO;\n" +
    "global using System.Linq;\n" +
    "global using System.Net.Http;\n" +
    "global using System.Threading;\n" +
    "global using System.Threading.Tasks;\n";
if (resolved.HasStandaloneInput)
    globalUsings += "global using System.Numerics;\n";
var useImplicitUsings = resolved.HasStandaloneInput
                        || resolved.SourceOptions?.Values.Any(options => options.ImplicitUsings) == true;
if (useImplicitUsings)
    trees.Insert(0, CSharpSyntaxTree.ParseText(
        globalUsings,
        new CSharpParseOptions(LanguageVersion.Latest),
        path: "_GlobalUsings.cs"));

// Reference the shared framework assemblies so BCL types resolve during semantic analysis.
var referencePaths = resolved.ReferenceFiles is { Count: > 0 }
    ? resolved.ReferenceFiles
    : ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty)
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
var references = referencePaths
    .Where(path => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
    .Distinct(StringComparer.OrdinalIgnoreCase)
    .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
    .ToList();

var compilation = CSharpCompilation.Create(
    "Input",
    trees,
    references,
    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        .WithNullableContextOptions(
            resolved.SourceOptions?.Values.Any(options =>
                options.Nullable.Equals("enable", StringComparison.OrdinalIgnoreCase)) == true
                ? NullableContextOptions.Enable
                : NullableContextOptions.Disable)
        .WithAllowUnsafe(resolved.SourceOptions?.Values.Any(options => options.AllowUnsafeBlocks) == true)
        .WithOverflowChecks(
            resolved.SourceOptions?.Values.Any(options => options.CheckForOverflowUnderflow) == true));
var compileErrors = compilation.GetDiagnostics()
    .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
    .ToList();
foreach (var error in compileErrors.Take(50))
    Console.Error.WriteLine(error);
if (resolved.IsSingleFile && compileErrors.Count > 0)
    return 1;
if (compileErrors.Count > 0)
    Console.Error.WriteLine($"warning: project compilation reported {compileErrors.Count} error(s); output is best effort.");
Console.WriteLine($"[timing] parse/setup: {phaseTimer.ElapsedMilliseconds} ms");

// Lowering is a recursive descent over the C# AST; a deeply-nested expression (e.g. a ~200-deep
// generated lookup table) can exceed the default 1 MB stack, and a StackOverflowException is
// uncatchable. Run the work on a large-stack thread so such inputs are handled, not crashed.
var exitCode = 0;
phaseTimer.Restart();
var worker = new Thread(
    () =>
    {
        try
        {
            exitCode = Converter.Run(
                compilation, trees, output, resolved.IsSingleFile, compileErrors.Count);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            exitCode = 1;
        }
    },
    256 * 1024 * 1024);
worker.Start();
worker.Join();
Console.WriteLine($"[timing] convert/emit: {phaseTimer.ElapsedMilliseconds} ms");
Console.WriteLine($"[timing] total: {totalTimer.ElapsedMilliseconds} ms");
return exitCode;
