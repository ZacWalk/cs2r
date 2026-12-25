using System.Text.Json;

namespace cs2r.Pipeline;

internal static class OutputManifest
{
    public const string FileName = "cs2r-manifest.json";

    public static string BeginRun(string outputDir)
    {
        var root = Path.GetFullPath(outputDir);
        var parent = Path.GetDirectoryName(root);
        if (string.IsNullOrEmpty(parent))
            throw new InvalidOperationException($"Output folder '{root}' has no parent directory.");

        Directory.CreateDirectory(parent);
        var staging = Path.Combine(parent, $".cs2r-stage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        return staging;
    }

    public static void Commit(string stagingDir, string outputDir)
    {
        var stagingRoot = Path.GetFullPath(stagingDir);
        var outputRoot = Path.GetFullPath(outputDir);
        var generated = SnapshotRelative(stagingRoot);
        var previous = ReadManifest(outputRoot);
        var previousPaths = previous
            .Select(relative => ResolveInside(outputRoot, relative))
            .Where(path => path is not null)
            .Select(path => path!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var legacyPaths = Directory.Exists(outputRoot)
            ? Directory.EnumerateFiles(outputRoot, "*", SearchOption.AllDirectories)
                .Where(LooksLikeLegacyGenerated)
                .Select(Path.GetFullPath)
            : Enumerable.Empty<string>();
        foreach (var legacy in legacyPaths)
            previousPaths.Add(legacy);

        var collisions = generated
            .Select(relative => (Relative: relative, Path: Path.Combine(outputRoot, relative)))
            .Where(item => File.Exists(item.Path)
                           && !previousPaths.Contains(Path.GetFullPath(item.Path)))
            .Select(item => item.Relative)
            .OrderBy(relative => relative, StringComparer.Ordinal)
            .ToList();
        if (collisions.Count > 0)
        {
            throw new InvalidOperationException(
                $"Refusing to overwrite untracked output file(s) in '{outputRoot}': " +
                string.Join(", ", collisions));
        }

        File.WriteAllText(
            Path.Combine(stagingRoot, FileName),
            JsonSerializer.Serialize(generated, new JsonSerializerOptions { WriteIndented = true }));

        var backupRoot = Path.Combine(stagingRoot, ".cs2r-backup");
        var manifestPath = Path.Combine(outputRoot, FileName);
        var toBackup = previousPaths
            .Where(File.Exists)
            .ToList();
        if (File.Exists(manifestPath)) toBackup.Add(manifestPath);
        foreach (var oldPath in toBackup)
        {
            var relative = Path.GetRelativePath(outputRoot, oldPath);
            var backup = Path.Combine(backupRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            File.Copy(oldPath, backup, overwrite: true);
        }

        var installed = generated.Concat([FileName]).ToList();
        try
        {
            Directory.CreateDirectory(outputRoot);
            foreach (var oldPath in previousPaths.Where(File.Exists).ToList())
                File.Delete(oldPath);

            foreach (var relative in generated)
            {
                var source = Path.Combine(stagingRoot, relative);
                var target = Path.Combine(outputRoot, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(source, target, overwrite: true);
            }

            File.Copy(
                Path.Combine(stagingRoot, FileName),
                manifestPath,
                overwrite: true);
        }
        catch
        {
            foreach (var relative in installed)
            {
                var target = Path.Combine(outputRoot, relative);
                if (!File.Exists(target)) continue;
                File.SetAttributes(target, FileAttributes.Normal);
                File.Delete(target);
            }

            foreach (var backup in Directory.Exists(backupRoot)
                         ? Directory.EnumerateFiles(backupRoot, "*", SearchOption.AllDirectories)
                         : Array.Empty<string>())
            {
                var relative = Path.GetRelativePath(backupRoot, backup);
                var target = Path.Combine(outputRoot, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(backup, target, overwrite: true);
            }

            throw;
        }
    }

    public static void Discard(string stagingDir)
    {
        if (Directory.Exists(stagingDir))
            Directory.Delete(stagingDir, recursive: true);
    }

    private static List<string> ReadManifest(string outputRoot)
    {
        var path = Path.Combine(outputRoot, FileName);
        if (!File.Exists(path))
            return new List<string>();

        try
        {
            return JsonSerializer.Deserialize<List<string>>(File.ReadAllText(path))
                   ?? new List<string>();
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(
                $"Output manifest '{path}' is invalid; the output folder was not modified.");
        }
    }

    private static List<string> SnapshotRelative(string root) =>
        Directory.Exists(root)
            ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
                .Where(relative => !string.Equals(
                    relative, FileName, StringComparison.OrdinalIgnoreCase))
                .OrderBy(relative => relative, StringComparer.Ordinal)
                .ToList()
            : new List<string>();

    private static string? ResolveInside(string root, string relative)
    {
        var fullRoot = Path.GetFullPath(root);
        var path = Path.GetFullPath(Path.Combine(fullRoot, relative));
        var prefix = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? path : null;
    }

    private static bool LooksLikeLegacyGenerated(string path)
    {
        if (path.EndsWith(".rs", StringComparison.OrdinalIgnoreCase))
        {
            using var reader = File.OpenText(path);
            var first = reader.ReadLine() ?? string.Empty;
            return first.StartsWith("// AUTO-GENERATED", StringComparison.Ordinal)
                   || first.StartsWith("// Generated from C# by the transpiler.", StringComparison.Ordinal);
        }

        var name = Path.GetFileName(path);
        var text = File.ReadAllText(path);
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        return name.Equals("Cargo.toml", StringComparison.OrdinalIgnoreCase)
               && text.StartsWith("[package]\nname = \"converted\"", StringComparison.Ordinal)
               || name.Equals("report.md", StringComparison.OrdinalIgnoreCase)
               && text.StartsWith("# Conversion report", StringComparison.Ordinal)
               || name.Equals("report.json", StringComparison.OrdinalIgnoreCase)
               && text.Contains("\"schemaVersion\": 1", StringComparison.Ordinal)
               && text.Contains("\"outputKind\":", StringComparison.Ordinal);
    }
}
