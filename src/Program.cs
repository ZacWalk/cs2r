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

if (args.Length < 1 || args.Any(arg => arg is "-h" or "--help" or "/?"))
{
    var help = args.Length == 0 ? Console.Error : Console.Out;
    help.WriteLine("Usage: cs2r <input> [output]");
    help.WriteLine("       cs2r <input>... -o <output>");
    help.WriteLine("       cs2r <input> -c <configuration>");
    help.WriteLine();
    help.WriteLine("  <input>   a .cs file, or a folder with a .slnx / .sln / .csproj");
    help.WriteLine("            (several inputs convert into one crate)");
    help.WriteLine("  [output]  output folder (default: generated/<name>)");
    help.WriteLine();
    help.WriteLine("  -o, --out <folder>            output folder; required with several inputs");
    help.WriteLine("  -c, --configuration <name>    MSBuild configuration for projects (default: Debug)");
    help.WriteLine("  -h, --help                    show this help");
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

    if (args[i].StartsWith('-'))
    {
        Console.Error.WriteLine($"error: unknown option '{args[i]}'. Run cs2r --help for usage.");
        return 1;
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
// A compilation accepts only one language version, so every file is parsed with the newest version any
// project asks for. This Roslyn has C# 14 only as `preview`, which is also what `latest` means to the SDK.
static LanguageVersion ParseLanguageVersion(string value)
{
    if (!LanguageVersionFacts.TryParse(value.Trim(), out var version)
        || version is LanguageVersion.Default or LanguageVersion.Latest or LanguageVersion.LatestMajor)
        return LanguageVersion.Preview;

    return version;
}

var languageVersion = resolved.SourceFiles
    .Select(file => ParseLanguageVersion(resolved.OptionsFor(file).LanguageVersion))
    .Max();

CSharpParseOptions ParseOptions(IEnumerable<string> symbols) =>
    new(languageVersion, DocumentationMode.Parse, SourceCodeKind.Regular, symbols);

var trees = resolved.SourceFiles
    .Select(f => CSharpSyntaxTree.ParseText(
        File.ReadAllText(f), ParseOptions(resolved.OptionsFor(f).PreprocessorSymbols), path: f))
    .ToList();

// Global usings come from each project's `Using` items. A lone .cs file has no project to declare them,
// so it gets the SDK's usual set.
var globalUsings = (resolved.SourceOptions?.Values.Distinct() ?? [])
    .SelectMany(options => options.GlobalUsings)
    .ToList();
if (resolved.HasStandaloneInput)
    globalUsings.AddRange(new[]
    {
        "System", "System.Collections.Generic", "System.IO", "System.Linq", "System.Net.Http",
        "System.Numerics", "System.Threading", "System.Threading.Tasks"
    }.Select(name => $"global using {name};"));
if (globalUsings.Count > 0)
    trees.Insert(0, CSharpSyntaxTree.ParseText(
        string.Join('\n', globalUsings.Distinct(StringComparer.Ordinal)),
        ParseOptions([]),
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

// Conditions that affect the whole conversion; repeated in the report.
var inputWarnings = new List<string>();
foreach (var group in resolved.UnconvertedReferences().GroupBy(link => link.From))
{
    var missing = group.Select(link => Path.GetDirectoryName(link.To)!).ToList();
    inputWarnings.Add(
        $"{Path.GetFileName(group.Key)} references projects that are not being converted: "
        + $"{string.Join(", ", group.Select(link => Path.GetFileName(link.To)))}. Their types are unknown. "
        + "Convert them together: cs2r "
        + string.Join(" ", missing.Prepend(Path.GetDirectoryName(group.Key)!).Select(path => $"\"{path}\""))
        + " -o <output>");
}
if (languageVersion == LanguageVersion.Preview && trees.Any(tree =>
        tree.GetDiagnostics().Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)))
    inputWarnings.Add("Some source could not be parsed. cs2r reads C# up to version 13 and part of C# 14; "
                      + "newer syntax must be rewritten before converting.");
foreach (var warning in inputWarnings)
    Console.Error.WriteLine($"warning: {warning}");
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
                compilation, trees, output, resolved.IsSingleFile, compileErrors.Count, inputWarnings);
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
