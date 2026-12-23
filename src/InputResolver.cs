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
    string? Error)
{
    public static ResolvedInput Fail(string error) =>
        new(Array.Empty<string>(), false, string.Empty, error);
}

internal static class InputResolver
{
    /// <summary>
    ///     Resolves several inputs into ONE source set, so interdependent projects convert into a
    ///     single crate. Converting them separately makes every cross-project reference unresolvable
    ///     (`Microsoft.OData.Core` alone cannot see `Microsoft.OData.Edm`'s types).
    /// </summary>
    public static ResolvedInput Resolve(IReadOnlyList<string> inputs)
    {
        if (inputs.Count == 1) return Resolve(inputs[0]);

        var files = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var labels = new List<string>();
        foreach (var input in inputs)
        {
            var one = Resolve(input);
            if (one.Error is not null) return one;
            labels.Add(Path.GetFileNameWithoutExtension(one.Label));
            foreach (var f in one.SourceFiles)
                if (seen.Add(f))
                    files.Add(f);
        }

        return new ResolvedInput(files, false, string.Join("+", labels), null);
    }

    public static ResolvedInput Resolve(string input)
    {
        if (File.Exists(input))
        {
            if (!input.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                return ResolvedInput.Fail($"Input file must be a .cs file: {input}");

            return new ResolvedInput(new[] { Path.GetFullPath(input) }, true, Path.GetFileName(input), null);
        }

        if (!Directory.Exists(input))
            return ResolvedInput.Fail($"Input not found: {input}");

        // Scan the directory for a project/solution file, in priority order.
        var projectFile = FindFirst(input, "*.slnx") ?? FindFirst(input, "*.sln") ?? FindFirst(input, "*.csproj");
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
        foreach (var proj in projects)
        foreach (var f in CompileItems(proj))
            if (seen.Add(f))
                files.Add(f);

        if (files.Count == 0)
            return ResolvedInput.Fail(
                $"MSBuild returned no source files for '{Path.GetFileName(projectFile)}'. " +
                "Is the project restorable?");

        return new ResolvedInput(files, false, Path.GetFileName(projectFile), null);
    }

    private static string? FindFirst(string dir, string pattern) =>
        Directory.EnumerateFiles(dir, pattern, SearchOption.TopDirectoryOnly)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

    // The project paths referenced by a .sln / .slnx, resolved via `dotnet sln <sln> list`.
    private static List<string> SolutionProjects(string solutionFile)
    {
        var projects = new List<string>();
        var (output, _) = RunDotnet($"sln \"{solutionFile}\" list");
        if (output is null) return projects;

        var slnDir = Path.GetDirectoryName(Path.GetFullPath(solutionFile)) ?? ".";
        foreach (var line in output.Split('\n'))
        {
            var rel = line.Trim();
            if (rel.Length == 0 || !rel.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) continue;

            var full = Path.GetFullPath(Path.Combine(slnDir, rel));
            if (File.Exists(full)) projects.Add(full);
        }

        return projects;
    }

    // The full paths of a project's `Compile` items, via `dotnet msbuild <proj> -getItem:Compile`.
    private static List<string> CompileItems(string projectFile)
    {
        var files = new List<string>();

        // Ask for properties and Compile items in one evaluation. Single-target projects return their
        // items immediately, avoiding a second `dotnet msbuild` process. Multi-targeting projects have
        // no Compile items until a TFM is selected, so only that case needs a second evaluation.
        var (output, _) = RunDotnet(
            $"msbuild \"{projectFile}\" -getProperty:TargetFramework -getProperty:TargetFrameworks -getItem:Compile -nologo");
        if (output is null) return files;

        files = ParseCompileItems(output);
        if (files.Count > 0) return files;

        var tfm = ChooseTargetFramework(output);
        if (tfm is null) return files;

        (output, _) = RunDotnet(
            $"msbuild \"{projectFile}\" -getItem:Compile -p:TargetFramework={tfm} -nologo");
        return output is null ? files : ParseCompileItems(output);
    }

    private static List<string> ParseCompileItems(string output)
    {
        var files = new List<string>();

        var start = output.IndexOf('{');
        if (start < 0) return files;

        try
        {
            using var doc = JsonDocument.Parse(output[start..]);
            if (doc.RootElement.TryGetProperty("Items", out var items)
                && items.TryGetProperty("Compile", out var compile)
                && compile.ValueKind == JsonValueKind.Array)
                foreach (var item in compile.EnumerateArray())
                    if (item.TryGetProperty("FullPath", out var fp) && fp.GetString() is { } path
                        && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                        && File.Exists(path))
                    {
                        var norm = path.Replace('\\', '/');
                        // Skip machine-generated SDK attribute files (AssemblyInfo/AssemblyAttributes).
                        if (norm.Contains("/obj/") || norm.Contains("/bin/")) continue;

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
        var start = output.IndexOf('{');
        if (start < 0) return null;

        try
        {
            using var doc = JsonDocument.Parse(output[start..]);
            var props = doc.RootElement.GetProperty("Properties");
            var single = props.GetProperty("TargetFramework").GetString();
            if (!string.IsNullOrWhiteSpace(single)) return single.Trim();

            var multi = props.GetProperty("TargetFrameworks").GetString();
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

    private static (string? Output, string? Error) RunDotnet(string arguments)
    {
        var psi = new ProcessStartInfo("dotnet", arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return (null, "could not start dotnet");

            var stdout = proc.StandardOutput.ReadToEnd();
            var stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            return (stdout, stderr);
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }
}
