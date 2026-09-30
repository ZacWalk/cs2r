using System.Text;
using System.Text.Json;

namespace cs2r.Pipeline;

/// <summary>Builds the Markdown <c>report.md</c> that accompanies every conversion.</summary>
internal static class ReportWriter
{
    public static string Build(List<ConvUnit> sources, List<ConvUnit> tests, int portedTests, int skippedTests,
        bool singleFile, int compileErrors, IReadOnlyList<string> inputWarnings)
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
        var warnings = sources.Sum(s => s.Warnings.Count);
        if (warnings > 0)
            sb.AppendLine($"| Behaviour warnings | {warnings} |");
        if (compileErrors > 0)
            sb.AppendLine($"| C# compile errors | {compileErrors} |");
        if (portedTests > 0 || skippedTests > 0)
            sb.AppendLine($"| Tests converted | {portedTests}{(skippedTests > 0 ? $" ({skippedTests} skipped)" : "")} |");
        sb.AppendLine();

        foreach (var warning in inputWarnings)
        {
            sb.AppendLine($"> **Warning:** {warning}");
            sb.AppendLine();
        }

        if (compileErrors > 0)
        {
            sb.AppendLine("The C# did not compile cleanly, so types may be missing and the output is best effort. " +
                          "Fix the errors printed by the converter first.");
            sb.AppendLine();
        }

        if (withGaps == 0)
            sb.AppendLine("No unmapped constructs were found. This does not prove that the Rust compiles or " +
                          "behaves the same: build it and run its tests.");
        else
            sb.AppendLine(
                "Files with gaps are still emitted. Most unmapped constructs become a Rust `todo!()` " +
                "marker, which panics if reached and may stop the output compiling.");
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

        var warned = sources.Where(s => s.Warnings.Count > 0).ToList();
        if (warned.Count > 0)
        {
            sb.AppendLine("## Behaviour warnings");
            sb.AppendLine();
            sb.AppendLine("These places converted, but may behave differently from the C#. Check each one.");
            sb.AppendLine();
            foreach (var s in warned)
            {
                sb.AppendLine($"- **{Path.GetFileName(s.Tree.FilePath)}**");
                foreach (var warning in s.Warnings)
                    sb.AppendLine($"  - {warning}");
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
        int skippedTests, bool singleFile, bool analysisFailed, int compileErrors,
        IReadOnlyList<string> inputWarnings)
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
            warnings = unit.Warnings,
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
                internalFailures,
                behaviourWarnings = sources.Sum(s => s.Warnings.Count)
            },
            inputWarnings,
            files
        };

        return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
    }
}
