using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace cs2r.Pipeline;

/// <summary>
///     Resolves the transpiler's &lt;input&gt; argument to the concrete set of C# source files to
///     convert. A single <c>.cs</c> file is converted on its own; a directory is scanned for a
///     project/solution file (<c>.slnx</c> → <c>.sln</c> → <c>.csproj</c>, in that order) whose
///     <c>Compile</c> items are then resolved by MSBuild (<c>dotnet msbuild -getItem:Compile</c>),
///     so exactly the files the project would compile are converted.
/// </summary>
internal sealed record ResolvedInput(
    IReadOnlyList<string> SourceFiles,
    bool IsSingleFile,
    string Label,
    string? Error,
    IReadOnlyDictionary<string, ProjectCompileOptions>? SourceOptions = null,
    IReadOnlyList<string>? ReferenceFiles = null,
    bool HasStandaloneInput = false,
    IReadOnlyList<string>? ProjectFiles = null,
    IReadOnlyList<ProjectLink>? ProjectReferences = null)
{
    public static ResolvedInput Fail(string error) =>
        new(Array.Empty<string>(), false, string.Empty, error);

    public ProjectCompileOptions OptionsFor(string sourceFile) =>
        SourceOptions is not null && SourceOptions.TryGetValue(sourceFile, out var options)
            ? options
            : ProjectCompileOptions.Default;

    /// <summary>References to projects that are not part of this conversion, so their types are unknown.</summary>
    public IReadOnlyList<ProjectLink> UnconvertedReferences()
    {
        var converted = (ProjectFiles ?? Array.Empty<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (ProjectReferences ?? Array.Empty<ProjectLink>())
            .Where(link => !converted.Contains(link.To))
            .Distinct()
            .ToList();
    }
}

/// <summary>A <c>ProjectReference</c>, as full paths.</summary>
internal sealed record ProjectLink(string From, string To);

internal sealed record ProjectCompileOptions(
    string[] PreprocessorSymbols,
    string LanguageVersion,
    string Nullable,
    string[] GlobalUsings,
    bool AllowUnsafeBlocks,
    bool CheckForOverflowUnderflow)
{
    public static ProjectCompileOptions Default { get; } = new(
        Array.Empty<string>(), string.Empty, string.Empty, Array.Empty<string>(), false, false);
}

internal static class InputResolver
{
    /// <summary>
    ///     Resolves several inputs into ONE source set, so interdependent projects convert into a
    ///     single crate. Converting them separately makes every cross-project reference unresolvable
    ///     (`Microsoft.OData.Core` alone cannot see `Microsoft.OData.Edm`'s types).
    /// </summary>
    public static ResolvedInput Resolve(
        IReadOnlyList<string> inputs,
        string configuration = "Debug")
    {
        if (inputs.Count == 1) return Resolve(inputs[0], configuration);

        var files = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var labels = new List<string>();
        var sourceOptions = new Dictionary<string, ProjectCompileOptions>(StringComparer.OrdinalIgnoreCase);
        var referenceFiles = new List<string>();
        var referenceSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasStandaloneInput = false;
        var projectFiles = new List<string>();
        var projectReferences = new List<ProjectLink>();
        foreach (var input in inputs)
        {
            var one = Resolve(input, configuration);
            if (one.Error is not null) return one;
            hasStandaloneInput |= one.HasStandaloneInput;
            projectFiles.AddRange(one.ProjectFiles ?? Array.Empty<string>());
            projectReferences.AddRange(one.ProjectReferences ?? Array.Empty<ProjectLink>());
            labels.Add(Path.GetFileNameWithoutExtension(one.Label));
            foreach (var f in one.SourceFiles)
            {
                if (seen.Add(f))
                    files.Add(f);
                if (one.SourceOptions is not null
                    && one.SourceOptions.TryGetValue(f, out var options))
                    sourceOptions.TryAdd(f, options);
            }
            foreach (var reference in one.ReferenceFiles ?? Array.Empty<string>())
                if (referenceSeen.Add(reference))
                    referenceFiles.Add(reference);
        }

        return new ResolvedInput(
            files, false, string.Join("+", labels), null, sourceOptions, referenceFiles, hasStandaloneInput,
            projectFiles, projectReferences);
    }

    public static ResolvedInput Resolve(string input, string configuration = "Debug")
    {
        if (File.Exists(input))
        {
            if (!input.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                return ResolvedInput.Fail($"Input file must be a .cs file: {input}");

            return new ResolvedInput(
                new[] { Path.GetFullPath(input) }, true, Path.GetFileName(input), null,
                HasStandaloneInput: true);
        }

        if (!Directory.Exists(input))
            return ResolvedInput.Fail($"Input not found: {input}");

        // Scan the directory for a project/solution file, in priority order.
        string? projectFile = null;
        foreach (var pattern in new[] { "*.slnx", "*.sln", "*.csproj" })
        {
            var matches = Directory.EnumerateFiles(input, pattern, SearchOption.TopDirectoryOnly)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (matches.Count > 1)
                return ResolvedInput.Fail(
                    $"Several {pattern} files were found in '{input}': {string.Join(", ", matches.Select(Path.GetFileName))}");
            if (matches.Count == 1)
            {
                projectFile = matches[0];
                break;
            }
        }

        if (projectFile is null)
            return ResolvedInput.Fail(
                $"No .slnx, .sln, or .csproj found in '{input}'. Point the transpiler at a folder " +
                "containing a project or solution file, or at a single .cs file.");

        var projects = projectFile.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
            ? new List<string> { projectFile }
            : SolutionProjects(projectFile);

        if (projects.Count == 0)
            return ResolvedInput.Fail($"No projects found in solution '{Path.GetFileName(projectFile)}'.");

        var files = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sourceOptions = new Dictionary<string, ProjectCompileOptions>(StringComparer.OrdinalIgnoreCase);
        var referenceFiles = new List<string>();
        var referenceSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var projectReferences = new List<ProjectLink>();
        foreach (var proj in projects)
        {
            var evaluation = CompileItems(proj, configuration);
            projectReferences.AddRange(evaluation.ProjectReferences
                .Select(reference => new ProjectLink(Path.GetFullPath(proj), reference)));
            foreach (var f in evaluation.SourceFiles)
            {
                if (seen.Add(f))
                    files.Add(f);
                sourceOptions.TryAdd(f, evaluation.Options);
            }

            foreach (var reference in evaluation.ReferenceFiles)
                if (referenceSeen.Add(reference))
                    referenceFiles.Add(reference);
        }

        if (files.Count == 0)
            return ResolvedInput.Fail(
                $"MSBuild returned no source files for '{Path.GetFileName(projectFile)}'. " +
                "Is the project restorable?");

        return new ResolvedInput(
            files, false, Path.GetFileName(projectFile), null, sourceOptions, referenceFiles,
            ProjectFiles: projects.Select(Path.GetFullPath).ToList(), ProjectReferences: projectReferences);
    }

    // The project paths referenced by a .sln / .slnx, resolved via `dotnet sln <sln> list`.
    private static List<string> SolutionProjects(string solutionFile)
    {
        var projects = new List<string>();
        solutionFile = Path.GetFullPath(solutionFile);
        var slnDir = Path.GetDirectoryName(solutionFile) ?? ".";
        var (output, error) = RunDotnet(slnDir, "sln", solutionFile, "list");
        if (output is null)
        {
            Console.Error.WriteLine($"error: dotnet sln failed for '{solutionFile}':\n{Detail(error)}");
            return projects;
        }

        foreach (var raw in output.Split('\n'))
        {
            var rel = raw.Trim()
                .Replace('\\', Path.DirectorySeparatorChar)
                .Replace('/', Path.DirectorySeparatorChar);
            if (rel.Length == 0) continue;
            if (!rel.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                if (rel.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase)
                    || rel.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase))
                    Console.Error.WriteLine($"warning: skipping non-C# project in solution: {rel}");
                continue;
            }

            var full = Path.GetFullPath(Path.Combine(slnDir, rel));
            if (File.Exists(full))
                projects.Add(full);
            else
                Console.Error.WriteLine($"warning: solution references a missing project: {full}");
        }

        return projects;
    }

    private sealed record ProjectEvaluation(
        List<string> SourceFiles,
        ProjectCompileOptions Options,
        List<string> ReferenceFiles,
        List<string> ProjectReferences);

    // The source, compiler options and resolved metadata references for one C# project.
    private static ProjectEvaluation CompileItems(string projectFile, string configuration)
    {
        projectFile = Path.GetFullPath(projectFile);
        var files = new List<string>();
        var projectDir = Path.GetDirectoryName(projectFile) ?? ".";

        // Ask for properties and Compile items in one evaluation. Single-target projects return their
        // items immediately, avoiding a second `dotnet msbuild` process. Multi-targeting projects have
        // no Compile items until a TFM is selected, so only that case needs a second evaluation.
        var (output, error) = RunDotnet(
            projectDir,
            "msbuild", projectFile,
            "-getProperty:TargetFramework", "-getProperty:TargetFrameworks",
            "-getProperty:DefineConstants", "-getProperty:LangVersion", "-getProperty:Nullable",
            "-getProperty:AllowUnsafeBlocks",
            "-getProperty:CheckForOverflowUnderflow",
            "-getItem:Compile", "-getItem:Using", "-getItem:ProjectReference", $"-p:Configuration={configuration}", "-nologo");
        if (output is null)
        {
            Console.Error.WriteLine($"error: dotnet msbuild failed for '{projectFile}':\n{Detail(error)}");
            return new ProjectEvaluation(files, ProjectCompileOptions.Default, new List<string>(), new List<string>());
        }

        var options = ParseProjectOptions(output);
        var tfm = ChooseTargetFramework(output);
        files = ParseCompileItems(output, projectDir);
        if (tfm is not null)
        {
            var targetedOutput = RunDotnet(
                projectDir,
                "msbuild", projectFile, "-target:AddImplicitDefineConstants",
                "-getProperty:TargetFramework", "-getProperty:TargetFrameworks",
                "-getProperty:DefineConstants", "-getProperty:LangVersion", "-getProperty:Nullable",
                "-getProperty:AllowUnsafeBlocks",
                "-getProperty:CheckForOverflowUnderflow",
                "-getItem:Compile", "-getItem:Using", "-getItem:ProjectReference", $"-p:TargetFramework={tfm}",
                $"-p:Configuration={configuration}", "-nologo");
            if (targetedOutput.Output is null)
            {
                Console.Error.WriteLine(
                    $"error: dotnet msbuild failed for '{projectFile}' ({tfm}):\n{Detail(targetedOutput.Error)}");
                return new ProjectEvaluation(files, options, new List<string>(), ParseProjectReferences(output));
            }

            output = targetedOutput.Output;
            options = ParseProjectOptions(output);
            files = ParseCompileItems(output, projectDir);
        }

        var resolveArgs = new List<string>
        {
            "msbuild", projectFile, "-restore", "-target:ResolveReferences", "-getItem:ReferencePath"
        };
        if (tfm is not null)
            resolveArgs.Add($"-p:TargetFramework={tfm}");
        resolveArgs.Add($"-p:Configuration={configuration}");
        resolveArgs.Add("-nologo");

        var (referenceOutput, referenceError) = RunDotnet(projectDir, resolveArgs.ToArray());
        List<string> references;
        if (referenceOutput is null)
        {
            Console.Error.WriteLine(
                $"warning: could not resolve references for '{projectFile}': {Detail(referenceError)}");
            references = new List<string>();
        }
        else
        {
            references = ParseReferencePaths(referenceOutput);
        }

        return new ProjectEvaluation(files, options, references, ParseProjectReferences(output));
    }

    private static ProjectCompileOptions ParseProjectOptions(string output)
    {
        var body = JsonBody(output);
        if (body is null) return ProjectCompileOptions.Default;

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("Properties", out var properties))
                return ProjectCompileOptions.Default;

            string Get(string name) =>
                properties.TryGetProperty(name, out var value) ? value.GetString() ?? string.Empty : string.Empty;

            var defines = Get("DefineConstants")
                .Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return new ProjectCompileOptions(
                defines,
                Get("LangVersion"),
                Get("Nullable"),
                ParseGlobalUsings(doc.RootElement),
                IsEnabled(Get("AllowUnsafeBlocks")),
                IsEnabled(Get("CheckForOverflowUnderflow")));
        }
        catch (JsonException)
        {
            return ProjectCompileOptions.Default;
        }
    }

    // `Using` items: the SDK's ImplicitUsings set (when enabled) plus any the project declares itself.
    private static string[] ParseGlobalUsings(JsonElement root)
    {
        return ItemsNamed(root, "Using")
            .Select(item =>
            {
                var alias = Metadata(item, "Alias");
                return "global using "
                       + (Metadata(item, "Static").Equals("true", StringComparison.OrdinalIgnoreCase) ? "static " : "")
                       + (alias.Length > 0 ? alias + " = " : "")
                       + Metadata(item, "Identity") + ";";
            })
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    // Projects whose types this one can use. Analyzers and build-order-only references carry no types.
    private static List<string> ParseProjectReferences(string output)
    {
        var body = JsonBody(output);
        if (body is null) return new List<string>();

        try
        {
            using var doc = JsonDocument.Parse(body);
            return ItemsNamed(doc.RootElement, "ProjectReference")
                .Where(item => !Metadata(item, "ReferenceOutputAssembly")
                                   .Equals("false", StringComparison.OrdinalIgnoreCase)
                               && !Metadata(item, "OutputItemType")
                                   .Equals("Analyzer", StringComparison.OrdinalIgnoreCase))
                .Select(item => Metadata(item, "FullPath"))
                .Where(path => path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                .Select(Path.GetFullPath)
                .ToList();
        }
        catch (JsonException)
        {
            return new List<string>();
        }
    }

    private static List<JsonElement> ItemsNamed(JsonElement root, string name) =>
        root.TryGetProperty("Items", out var items)
        && items.TryGetProperty(name, out var list)
        && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().ToList()
            : new List<JsonElement>();

    private static string Metadata(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) ? value.GetString() ?? string.Empty : string.Empty;

    private static bool IsEnabled(string value) =>
        value.Equals("true", StringComparison.OrdinalIgnoreCase)
        || value.Equals("enable", StringComparison.OrdinalIgnoreCase);

    private static List<string> ParseReferencePaths(string output)
    {
        var references = new List<string>();
        var body = JsonBody(output);
        if (body is null) return references;

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("Items", out var items)
                || !items.TryGetProperty("ReferencePath", out var paths)
                || paths.ValueKind != JsonValueKind.Array)
                return references;

            foreach (var item in paths.EnumerateArray())
            {
                if (item.TryGetProperty("ReferenceSourceTarget", out var sourceTarget)
                    && sourceTarget.GetString()?.Contains(
                        "ProjectReference", StringComparison.OrdinalIgnoreCase) == true)
                    continue;

                if (item.TryGetProperty("FullPath", out var fullPath)
                    && fullPath.GetString() is { } path
                    && path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                    && File.Exists(path))
                    references.Add(Path.GetFullPath(path));
            }
        }
        catch (JsonException)
        {
            // The caller can still use the platform reference fallback.
        }

        return references;
    }

    private static List<string> ParseCompileItems(string output, string projectDir)
    {
        var files = new List<string>();
        var body = JsonBody(output);
        if (body is null) return files;

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("Items", out var items)
                && items.TryGetProperty("Compile", out var compile)
                && compile.ValueKind == JsonValueKind.Array)
                foreach (var item in compile.EnumerateArray())
                    if (item.TryGetProperty("FullPath", out var fp) && fp.GetString() is { } path
                        && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                        && File.Exists(path))
                    {
                        var relative = Path.GetRelativePath(projectDir, path).Replace('\\', '/');
                        if (relative.StartsWith("obj/", StringComparison.OrdinalIgnoreCase)
                            || relative.StartsWith("bin/", StringComparison.OrdinalIgnoreCase))
                            continue;

                        files.Add(Path.GetFullPath(path));
                    }
        }
        catch (JsonException)
        {
            // Malformed MSBuild output — fall through to an empty list (caller reports it).
        }

        return files;
    }

    // The TargetFramework to evaluate the project under. Uses the project's single `TargetFramework`
    // if set; for a multi-targeting project, prefers a portable/modern TFM (netstandard, then net5+),
    // avoiding .NET Framework (net4x) which often won't evaluate on a bare SDK.
    private static string? ChooseTargetFramework(string output)
    {
        var body = JsonBody(output);
        if (body is null) return null;

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("Properties", out var props)) return null;

            var single = props.TryGetProperty("TargetFramework", out var singleElement)
                ? singleElement.GetString()
                : null;
            if (!string.IsNullOrWhiteSpace(single)) return single.Trim();

            var multi = props.TryGetProperty("TargetFrameworks", out var multiElement)
                ? multiElement.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(multi)) return null;

            var tfms = multi.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return tfms.FirstOrDefault(t => t.StartsWith("netstandard", StringComparison.OrdinalIgnoreCase))
                   ?? tfms.FirstOrDefault(t =>
                       Regex.IsMatch(t, @"^net\d") && !t.StartsWith("net4", StringComparison.OrdinalIgnoreCase))
                   ?? tfms.FirstOrDefault();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? JsonBody(string output)
    {
        var lines = output.Split('\n');
        var index = Array.FindIndex(lines, line => line.TrimStart().StartsWith('{'));
        return index < 0 ? null : string.Join('\n', lines, index, lines.Length - index);
    }

    private static string Detail(string? text)
    {
        var value = (text ?? string.Empty).Trim();
        return value.Length > 2000 ? value[..2000] : value;
    }

    private static (string? Output, string? Error) RunDotnet(
        string workingDirectory,
        params string[] arguments)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = workingDirectory
        };
        foreach (var argument in arguments)
            psi.ArgumentList.Add(argument);

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return (null, "could not start dotnet");

            var stderrTask = proc.StandardError.ReadToEndAsync();
            var stdout = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit();
            var stderr = stderrTask.GetAwaiter().GetResult();
            return proc.ExitCode == 0
                ? (stdout, null)
                : (null, stderr + stdout);
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }
}
