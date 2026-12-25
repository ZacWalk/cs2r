using System.Text;
using System.Text.Json;

namespace cs2r.Pipeline;

/// <summary>Builds the Markdown <c>report.md</c> that accompanies every conversion.</summary>
internal static class ReportWriter
{
    public static string Build(List<ConvUnit> sources, List<ConvUnit> tests, int portedTests, int skippedTests,
        bool singleFile, string outputDir, int compileErrors = 0)
    {
        var sb = new StringBuilder();
        var converted = sources.Count(s => s.Notes.Count == 0 && !s.Threw);
        var withGaps = sources.Count - converted;

        sb.AppendLine("# Conversion report");
        sb.AppendLine();
        sb.AppendLine($"_Generated {DateTime.Now:yyyy-MM-dd HH:mm}_");
        sb.AppendLine();
        sb.AppendLine("| | |");
        sb.AppendLine("|---|---|");
        sb.AppendLine($"| Source files | {sources.Count} |");
        sb.AppendLine($"| Fully converted | {converted} |");
        sb.AppendLine($"| Converted with gaps | {withGaps} |");
        if (compileErrors > 0)
            sb.AppendLine($"| C# compile errors | {compileErrors} |");
        if (portedTests > 0 || skippedTests > 0)
            sb.AppendLine($"| Tests converted | {portedTests}{(skippedTests > 0 ? $" ({skippedTests} skipped)" : "")} |");
        sb.AppendLine();

        if (withGaps == 0)
            sb.AppendLine("Every source file converted with no unmapped constructs. \u2705");
        else
            sb.AppendLine(
                "Files with gaps are still emitted, but every unmapped construct is left as a Rust " +
                "`todo!()` marker (it will `panic!` if reached and may stop the crate compiling). Each is " +
                "listed below so nothing is silently mistranslated.");
        sb.AppendLine();

        // ---- Ranked unmapped constructs ----
        var noteCounts = sources.SelectMany(s => s.Notes)
            .Concat(tests.SelectMany(t => t.Notes))
            .GroupBy(n => n, StringComparer.Ordinal)
            .Select(g => (Note: g.Key, Count: g.Count()))
            .OrderByDescending(x => x.Count)
            .ToList();

        if (noteCounts.Count > 0)
        {
            sb.AppendLine("## Unmapped constructs (ranked)");
            sb.AppendLine();
            sb.AppendLine("| count | construct |");
            sb.AppendLine("|---:|---|");
            foreach (var (note, count) in noteCounts.Take(40))
                sb.AppendLine($"| {count} | {note.Replace("|", "\\|")} |");
            sb.AppendLine();
        }

        // ---- Per-file detail (only files with gaps, to keep the report focused) ----
        var gapFiles = sources.Where(s => s.Notes.Count > 0 || s.Threw).ToList();
        if (gapFiles.Count > 0)
        {
            sb.AppendLine("## Files with gaps");
            sb.AppendLine();
            foreach (var s in gapFiles.OrderByDescending(s => s.Notes.Count))
            {
                sb.AppendLine($"- **{Path.GetFileName(s.Tree.FilePath)}** — {s.Notes.Count} gap(s)");
                foreach (var note in s.Notes.Take(10))
                    sb.AppendLine($"  - {note}");
            }

            sb.AppendLine();
        }

        // ---- How to use the output ----
        sb.AppendLine("## Running the output");
        sb.AppendLine();
        if (singleFile)
        {
            sb.AppendLine("This was a single-file conversion, so the output is a standalone `.rs` file " +
                          "(no crate). Move it into a Rust project to build it.");
        }
        else
        {
            sb.AppendLine("The output is a Rust crate. From this folder:");
            sb.AppendLine();
            sb.AppendLine("```");
            sb.AppendLine("cargo build");
            if (portedTests > 0) sb.AppendLine("cargo test");
            sb.AppendLine("```");
        }

        return sb.ToString();
    }

    public static string BuildJson(List<ConvUnit> sources, List<ConvUnit> tests, int portedTests,
        int skippedTests, bool singleFile, bool analysisFailed, int compileErrors = 0)
    {
        static object FileEntry(ConvUnit unit) => new
        {
            sourcePath = unit.Tree.FilePath,
            generatedModule = unit.ModName,
            kind = unit.IsTest ? "test" : "source",
            lowered = !unit.Threw,
            rendered = !unit.Notes.Any(n => n.StartsWith("file: could not render", StringComparison.Ordinal)),
            gapCount = unit.Notes.Count,
            notes = unit.Notes,
            testCount = unit.TestCount
        };

        var files = sources.Concat(tests).Select(FileEntry).ToList();
        var internalFailures = sources.Concat(tests).Count(unit => unit.Threw
            || unit.Notes.Any(n => n.StartsWith("file: could not render", StringComparison.Ordinal)));
        var payload = new
        {
            schemaVersion = 1,
            generatedAtUtc = DateTimeOffset.UtcNow,
            outputKind = singleFile ? "single-file" : "crate",
            summary = new
            {
                sourceFiles = sources.Count,
                loweredWithoutRecordedGaps = sources.Count(s => s.Notes.Count == 0 && !s.Threw),
                sourceFilesWithGaps = sources.Count(s => s.Notes.Count > 0 || s.Threw),
                testsConverted = portedTests,
                testsSkipped = skippedTests,
                compileErrors,
                analysisFailed,
                internalFailures
            },
            files
        };

        return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
    }
}
