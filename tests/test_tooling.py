import json
from pathlib import Path
import subprocess
import tempfile
import textwrap
import unittest


ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "src" / "bin" / "Release" / "net10.0" / "cs2r.dll"


def run(*args):
    return subprocess.run(
        [str(arg) for arg in args],
        capture_output=True,
        text=True,
        encoding="utf-8",
        timeout=180,
    )


class ToolingRegressionTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.directory = Path(directory.name)

    def write(self, relative, text):
        path = self.directory / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(textwrap.dedent(text).lstrip(), encoding="utf-8")
        return path

    def translate(self, *inputs, out="out"):
        return run("dotnet", CLI, *inputs, "-o", self.directory / out)

    def report(self, out="out"):
        return json.loads(
            (self.directory / out / "report.json").read_text(encoding="utf-8")
        )

    def test_two_inputs_without_output_flag_are_rejected(self):
        first = self.write("First.cs", "static class First { }")
        second = self.write("Second.cs", "static class Second { }")
        result = run("dotnet", CLI, first, second)
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertIn("-o", result.stderr)

    def test_legacy_positional_output_still_works(self):
        source = self.write("Legacy.cs", "static class Legacy { }")
        output = self.directory / "legacy-output"
        result = run("dotnet", CLI, source, output)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertTrue((output / "report.json").is_file())

    def test_test_filename_does_not_hide_production_source(self):
        source = self.write(
            "Contest.cs",
            "public static class Contest { public static int Twice(int value) => value * 2; }",
        )
        result = self.translate(source)
        self.assertEqual(result.returncode, 0, result.stderr)
        units = [
            unit
            for unit in self.report()["files"]
            if unit["sourcePath"].replace("\\", "/").endswith("/Contest.cs")
        ]
        self.assertEqual([unit["kind"] for unit in units], ["source"])

    def test_mixed_file_keeps_production_and_test_members(self):
        project = self.directory / "Mixed"
        self.write(
            "Mixed/Mixed.csproj",
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
            "<TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>",
        )
        self.write(
            "Mixed/Bundle.cs",
            """
            using NUnit.Framework;
            public static class Helper { public static int One() => 1; }
            [TestFixture]
            public class BundleTests
            {
                [Test] public void Passes() { Assert.AreEqual(1, Helper.One()); }
            }
            """,
        )
        result = self.translate(project)
        self.assertEqual(result.returncode, 0, result.stderr)
        report = self.report()
        self.assertEqual(report["summary"]["testsConverted"], 1)
        self.assertTrue(any(unit["kind"] == "source" for unit in report["files"]))

    def test_single_file_test_is_reported_as_skipped(self):
        source = self.write(
            "SingleTest.cs",
            """
            using System;
            public sealed class TestAttribute : Attribute { }
            public static class Assert
            {
                public static void AreEqual(int expected, int actual) { }
            }
            public sealed class SingleTest
            {
                [Test] public void Passes() { Assert.AreEqual(1, 1); }
            }
            """,
        )
        converted = self.translate(source)
        self.assertEqual(converted.returncode, 0, converted.stderr)
        summary = self.report()["summary"]
        self.assertEqual(summary["testsConverted"], 0)
        self.assertEqual(summary["testsSkipped"], 1)
        self.assertGreater(summary["sourceFiles"], 0)

    def test_ignored_and_delta_tests_are_skipped(self):
        project = self.directory / "Skipped"
        self.write(
            "Skipped/Skipped.csproj",
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
            "<TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>",
        )
        self.write(
            "Skipped/Checks.cs",
            """
            using NUnit.Framework;
            [TestFixture]
            public class Checks
            {
                [Test] public void Passes() { Assert.AreEqual(2, 1 + 1); }
                [Test, Ignore("pending")] public void Ignored() { Assert.AreEqual(1, 2); }
                [Test, Explicit] public void Explicit() { Assert.AreEqual(1, 2); }
                [Test] public void Delta() { Assert.AreEqual(1.0, 1.0000001, 0.01); }
            }
            [TestFixture, Ignore("fixture")]
            public class IgnoredChecks
            {
                [Test] public void IgnoredByFixture() { Assert.AreEqual(1, 2); }
            }
            """,
        )
        result = self.translate(project)
        self.assertEqual(result.returncode, 0, result.stderr)
        summary = self.report()["summary"]
        self.assertEqual(summary["testsConverted"], 1)
        self.assertEqual(summary["testsSkipped"], 4)

    def test_fixture_helper_call_is_skipped_instead_of_unresolved(self):
        project = self.directory / "FixtureHelper"
        self.write(
            "FixtureHelper/FixtureHelper.csproj",
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
            "<TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>",
        )
        self.write(
            "FixtureHelper/Checks.cs",
            """
            using NUnit.Framework;
            public class Checks
            {
                private static int Twice(int value) => value * 2;
                [Test] public void Doubles() { Assert.AreEqual(4, Twice(2)); }
            }
            """,
        )
        converted = self.translate(project)
        self.assertEqual(converted.returncode, 0, converted.stderr)
        summary = self.report()["summary"]
        self.assertEqual(summary["testsConverted"], 0)
        self.assertEqual(summary["testsSkipped"], 1)
        notes = " ".join(
            note for unit in self.report()["files"] for note in unit["notes"]
        ).lower()
        self.assertIn("fixture helper", notes)

    def test_setup_body_is_emitted_without_fixture_fields(self):
        project = self.directory / "SetupOnly"
        self.write(
            "SetupOnly/SetupOnly.csproj",
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
            "<TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>",
        )
        self.write(
            "SetupOnly/Checks.cs",
            """
            using NUnit.Framework;
            public class Checks
            {
                [OneTimeSetUp] public void ArrangeOnce() { Assert.AreEqual(7, 7); }
                [SetUp] public void Arrange() { Assert.AreEqual(8, 8); }
                [Test] public void Passes() { Assert.AreEqual(2, 2); }
            }
            """,
        )
        converted = self.translate(project)
        self.assertEqual(converted.returncode, 0, converted.stderr)
        generated = "\n".join(
            path.read_text(encoding="utf-8")
            for path in (self.directory / "out" / "src").rglob("*.rs")
        )
        self.assertIn("assert_eq!(7, 7)", generated)
        self.assertIn("assert_eq!(8, 8)", generated)

    def test_teardown_is_reported_and_test_is_skipped(self):
        project = self.directory / "TearDownOnly"
        self.write(
            "TearDownOnly/TearDownOnly.csproj",
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
            "<TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>",
        )
        self.write(
            "TearDownOnly/Checks.cs",
            """
            using NUnit.Framework;
            public class Checks
            {
                [Test] public void Passes() { Assert.AreEqual(1, 1); }
                [TearDown] public void Cleanup() { }
            }
            """,
        )
        converted = self.translate(project)
        self.assertEqual(converted.returncode, 0, converted.stderr)
        summary = self.report()["summary"]
        self.assertEqual(summary["testsConverted"], 0)
        self.assertEqual(summary["testsSkipped"], 1)
        notes = " ".join(
            note for unit in self.report()["files"] for note in unit["notes"]
        ).lower()
        self.assertIn("teardown", notes)

    def test_rerun_removes_only_manifest_listed_files(self):
        project = self.directory / "Original"
        self.write(
            "Original/Original.csproj",
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
            "<TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>",
        )
        self.write("Original/Original.cs", "static class Original { }")
        first = self.translate(project)
        self.assertEqual(first.returncode, 0, first.stderr)

        output = self.directory / "out"
        user_file = output / "user.txt"
        stale_file = output / "old.rs"
        source_user_file = output / "src" / "user-note.txt"
        user_file.write_text("keep", encoding="utf-8")
        stale_file.write_text("stale", encoding="utf-8")
        source_user_file.write_text("keep too", encoding="utf-8")
        manifest_path = output / "cs2r-manifest.json"
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        manifest_path.write_text(
            json.dumps(manifest + ["old.rs"]), encoding="utf-8"
        )

        second = self.translate(project)
        self.assertEqual(second.returncode, 0, second.stderr)
        self.assertFalse(stale_file.exists())
        self.assertTrue(user_file.exists())
        self.assertTrue(source_user_file.exists())
        rewritten = json.loads(manifest_path.read_text(encoding="utf-8"))
        self.assertIn("report.json", rewritten)
        self.assertNotIn("user.txt", rewritten)

    def test_nonempty_untracked_output_is_never_overwritten(self):
        project = self.directory / "Unsafe"
        self.write(
            "Unsafe/Unsafe.csproj",
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
            "<TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>",
        )
        self.write("Unsafe/Unsafe.cs", "static class Unsafe { }")
        output = self.directory / "occupied"
        output.mkdir()
        sentinel = output / "Cargo.toml"
        sentinel.write_text("[package]\nname = \"user\"\n", encoding="utf-8")
        converted = run("dotnet", CLI, project, "-o", output)
        self.assertEqual(converted.returncode, 1)
        self.assertIn("Refusing", converted.stderr)
        self.assertIn('name = "user"', sentinel.read_text(encoding="utf-8"))

    def test_legacy_generated_output_is_adopted_on_first_run(self):
        project = self.directory / "LegacyOutput"
        self.write(
            "LegacyOutput/LegacyOutput.csproj",
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
            "<TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>",
        )
        self.write("LegacyOutput/LegacyOutput.cs", "static class LegacyOutput { }")
        output = self.directory / "legacy"
        (output / "src").mkdir(parents=True)
        (output / "Cargo.toml").write_text(
            '[package]\nname = "converted"\nversion = "0.1.0"\n',
            encoding="utf-8",
        )
        (output / "src" / "lib.rs").write_text(
            "// AUTO-GENERATED module index.\n",
            encoding="utf-8",
        )
        converted = run("dotnet", CLI, project, "-o", output)
        self.assertEqual(converted.returncode, 0, converted.stderr)
        self.assertTrue((output / "cs2r-manifest.json").is_file())

    def test_project_inside_bin_path_keeps_sources(self):
        project = self.directory / "bin" / "Project"
        self.write(
            "bin/Project/Project.csproj",
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
            "<TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>",
        )
        self.write(
            "bin/Project/Hello.cs",
            "public static class Hello { public static int One() => 1; }",
        )
        result = self.translate(project)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertGreaterEqual(self.report()["summary"]["sourceFiles"], 1)

    def test_solution_backslash_project_paths_are_normalized(self):
        solution = self.directory / "Solution"
        self.write(
            "Solution/Library/Library.csproj",
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
            "<TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>",
        )
        self.write(
            "Solution/Library/Hello.cs",
            "public static class Hello { public static int One() => 1; }",
        )
        self.write(
            "Solution/Solution.sln",
            r"""
            Microsoft Visual Studio Solution File, Format Version 12.00
            # Visual Studio Version 17
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Library", "Library\Library.csproj", "{11111111-1111-1111-1111-111111111111}"
            EndProject
            Global
            EndGlobal
            """,
        )
        result = self.translate(solution)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertGreaterEqual(self.report()["summary"]["sourceFiles"], 1)

    def test_broken_project_reports_msbuild_error(self):
        project = self.directory / "Broken"
        self.write(
            "Broken/Broken.csproj",
            '<Project Sdk="Microsoft.NET.Sdk"><Import Project="missing.props" /></Project>',
        )
        result = self.translate(project)
        self.assertEqual(result.returncode, 1)
        self.assertIn("missing.props", result.stderr)

    def test_project_defines_and_compile_errors_are_reported(self):
        project = self.directory / "Options"
        self.write(
            "Options/Options.csproj",
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
            "<TargetFramework>net10.0</TargetFramework><DefineConstants>FOO</DefineConstants>"
            "</PropertyGroup></Project>",
        )
        self.write(
            "Options/Options.cs",
            """
            public static class Options
            {
            #if FOO && NET10_0_OR_GREATER
                public static int Value() => 1;
            #else
                public static int Value() => 2;
            #endif
            }
            """,
        )
        converted = self.translate(project)
        self.assertEqual(converted.returncode, 0, converted.stderr)
        self.assertEqual(self.report()["summary"]["compileErrors"], 0)
        generated = " ".join(
            path.read_text(encoding="utf-8")
            for path in (self.directory / "out" / "src").rglob("*.rs")
        )
        self.assertRegex(generated, r"pub fn options_value\(\) -> i32 \{\s*1\s*\}")
        self.assertNotRegex(generated, r"pub fn options_value\(\) -> i32 \{\s*2\s*\}")

        self.write(
            "Options/Broken.cs",
            "public static class Broken { public static int Bad() => missing; }",
        )
        failed = self.translate(project, out="bad-out")
        self.assertEqual(failed.returncode, 0, failed.stderr)
        self.assertGreater(self.report("bad-out")["summary"]["compileErrors"], 0)

    def test_project_configuration_selects_matching_conditional_branch(self):
        project = self.directory / "Configuration"
        self.write(
            "Configuration/Configuration.csproj",
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
            "<TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>",
        )
        self.write(
            "Configuration/Configuration.cs",
            """
            public static class Configuration
            {
            #if DEBUG
                public static int Value() => 1;
            #else
                public static int Value() => 2;
            #endif
            }
            """,
        )
        debug = run("dotnet", CLI, project, "-o", self.directory / "debug")
        release = run(
            "dotnet", CLI, project, "-o", self.directory / "release",
            "-c", "Release",
        )
        self.assertEqual(debug.returncode, 0, debug.stderr)
        self.assertEqual(release.returncode, 0, release.stderr)
        debug_rust = "\n".join(
            path.read_text(encoding="utf-8")
            for path in (self.directory / "debug" / "src").rglob("*.rs")
        )
        release_rust = "\n".join(
            path.read_text(encoding="utf-8")
            for path in (self.directory / "release" / "src").rglob("*.rs")
        )
        self.assertRegex(debug_rust, r"pub fn configuration_value\(\) -> i32 \{\s*1\s*\}")
        self.assertRegex(release_rust, r"pub fn configuration_value\(\) -> i32 \{\s*2\s*\}")

    def test_project_checked_overflow_setting_reaches_generated_rust(self):
        project = self.directory / "CheckedProject"
        self.write(
            "CheckedProject/CheckedProject.csproj",
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
            "<TargetFramework>net10.0</TargetFramework>"
            "<CheckForOverflowUnderflow>true</CheckForOverflowUnderflow>"
            "</PropertyGroup></Project>",
        )
        self.write(
            "CheckedProject/CheckedProject.cs",
            "public static class CheckedProject { public static int Add(int a, int b) => a + b; }",
        )
        converted = self.translate(project)
        self.assertEqual(converted.returncode, 0, converted.stderr)
        rust = "\n".join(
            path.read_text(encoding="utf-8")
            for path in (self.directory / "out" / "src").rglob("*.rs")
        )
        self.assertIn("checked_add", rust)

    def test_checked_narrowing_conversion_is_reported(self):
        source = self.write(
            "CheckedCast.cs",
            "public static class CheckedCast { public static int Narrow(long value) => checked((int)value); }",
        )
        converted = self.translate(source)
        self.assertEqual(converted.returncode, 0, converted.stderr)
        notes = " ".join(
            note for unit in self.report()["files"] for note in unit["notes"]
        ).lower()
        self.assertIn("checked conversion", notes)

    def test_multiple_single_files_keep_default_bcl_usings(self):
        first = self.write(
            "LooseA.cs",
            "public static class LooseA { public static int Four() => Math.Max(3, 4); }",
        )
        second = self.write(
            "LooseB.cs",
            "public static class LooseB { public static int Five() => LooseA.Four() + 1; }",
        )
        result = self.translate(first, second, out="loose")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(self.report("loose")["summary"]["compileErrors"], 0)

    def test_project_implicit_usings_do_not_inject_system_numerics(self):
        project = self.directory / "NoNumerics"
        self.write(
            "NoNumerics/NoNumerics.csproj",
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
            "<TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings>"
            "</PropertyGroup></Project>",
        )
        self.write(
            "NoNumerics/Domain.cs",
            "namespace Domain { public sealed class Complex { } }",
        )
        self.write(
            "NoNumerics/Use.cs",
            """
            using Domain;
            namespace App;
            public static class Use
            {
                public static Complex Create() => new Complex();
            }
            """,
        )
        converted = self.translate(project)
        self.assertEqual(converted.returncode, 0, converted.stderr)
        self.assertEqual(self.report()["summary"]["compileErrors"], 0)

    def test_multiple_project_inputs_resolve_each_other_without_duplicate_metadata(self):
        first = self.directory / "First"
        second = self.directory / "Second"
        self.write(
            "First/First.csproj",
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
            "<TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>",
        )
        self.write(
            "First/Number.cs",
            "namespace Shared { public sealed class Number { public int Value => 42; } }",
        )
        self.write(
            "Second/Second.csproj",
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
            "<TargetFramework>net10.0</TargetFramework></PropertyGroup>"
            '<ItemGroup><ProjectReference Include="../First/First.csproj" /></ItemGroup></Project>',
        )
        self.write(
            "Second/Reader.cs",
            "namespace Consumer { public static class Reader { public static int Read() => new Shared.Number().Value; } }",
        )
        converted = self.translate(first, second, out="combined")
        self.assertEqual(converted.returncode, 0, converted.stderr)
        summary = self.report("combined")["summary"]
        self.assertEqual(summary["compileErrors"], 0)
        self.assertEqual(summary["sourceFiles"], 2)

    def test_distinct_csharp_names_cannot_collide_after_snake_case(self):
        source = self.write(
            "Names.cs",
            """
            public static class Names
            {
                public static int GetHTTP() => 1;
                public static int GetHttp() => 2;
                public static int Total() => GetHTTP() + GetHttp();
            }
            """,
        )
        converted = self.translate(source)
        self.assertEqual(converted.returncode, 0, converted.stderr)
        rust = self.directory / "out" / "names.rs"
        output = self.directory / "names.rlib"
        built = run(
            "rustc", "--edition=2021", "--crate-type", "lib", "-D", "warnings",
            rust, "-o", output,
        )
        self.assertEqual(built.returncode, 0, built.stderr)

    def test_field_name_collision_is_reported_instead_of_emitted_twice(self):
        source = self.write(
            "Collision.cs",
            """
            public sealed class Collision
            {
                private int id;
                public int ID;
                public int Id { get; set; }
                public Collision() { id = 1; ID = 2; Id = 3; }
                public int Sum() => id + ID + Id;
            }
            """,
        )
        converted = self.translate(source)
        self.assertEqual(converted.returncode, 0, converted.stderr)
        report = self.report()
        self.assertEqual(report["summary"]["sourceFilesWithGaps"], 1)
        self.assertIn(
            "field name collision",
            " ".join(report["files"][0]["notes"]).lower(),
        )
        rust = (self.directory / "out" / "collision.rs").read_text(encoding="utf-8")
        self.assertIn("pub id: i32", rust)
        self.assertIn("pub id_2: i32", rust)
        self.assertIn("pub id_3: i32", rust)
        built = run(
            "rustc", "--edition=2021", "--crate-type", "lib", "-D", "warnings",
            self.directory / "out" / "collision.rs", "-o",
            self.directory / "collision.rlib",
        )
        self.assertEqual(built.returncode, 0, built.stderr)

    def test_fallible_call_in_lambda_is_a_reported_gap(self):
        source = self.write(
            "FallibleLambda.cs",
            """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            public static class FallibleLambda
            {
                public static int Parse(string value)
                {
                    throw new InvalidOperationException();
                }

                public static List<int> Values() =>
                    new[] { "a" }.Select(value => Parse(value)).ToList();
            }
            """,
        )
        converted = self.translate(source)
        self.assertEqual(converted.returncode, 0, converted.stderr)
        report = self.report()
        self.assertGreater(report["summary"]["sourceFilesWithGaps"], 0)
        notes = " ".join(
            note for unit in report["files"] for note in unit["notes"]
        ).lower()
        self.assertIn("fallible call inside lambda", notes)

    def test_culture_sensitive_string_compare_to_is_reported(self):
        source = self.write(
            "CultureCompare.cs",
            "public static class CultureCompare { public static int Compare(string a, string b) => a.CompareTo(b); }",
        )
        converted = self.translate(source)
        self.assertEqual(converted.returncode, 0, converted.stderr)
        report = self.report()
        self.assertGreater(report["summary"]["sourceFilesWithGaps"], 0)
        notes = " ".join(
            note for unit in report["files"] for note in unit["notes"]
        ).lower()
        self.assertIn("current culture", notes)

    def test_reference_equality_is_reported_instead_of_value_equality(self):
        source = self.write(
            "ReferenceEquality.cs",
            """
            public sealed class Item { public int Value; }
            public static class ReferenceEquality
            {
                public static bool Same(Item left, Item right) => left == right;
            }
            """,
        )
        converted = self.translate(source)
        self.assertEqual(converted.returncode, 0, converted.stderr)
        report = self.report()
        self.assertGreater(report["summary"]["sourceFilesWithGaps"], 0)
        notes = " ".join(
            note for unit in report["files"] for note in unit["notes"]
        ).lower()
        self.assertIn("reference equality", notes)

    def test_decimal_precision_is_reported(self):
        source = self.write(
            "Decimal.cs",
            "public static class DecimalValue { public static decimal Value() => 0.1m + 0.2m; }",
        )
        converted = self.translate(source)
        self.assertEqual(converted.returncode, 0, converted.stderr)
        report = self.report()
        self.assertGreater(report["summary"]["sourceFilesWithGaps"], 0)
        notes = " ".join(
            note for unit in report["files"] for note in unit["notes"]
        ).lower()
        self.assertIn("system.decimal", notes)

    def test_string_max_is_reported_for_culture_ordering(self):
        source = self.write(
            "StringMax.cs",
            """
            using System.Collections.Generic;
            using System.Linq;
            public static class StringMax
            {
                public static string Maximum() => new List<string> { "a", "B" }.Max();
            }
            """,
        )
        converted = self.translate(source)
        self.assertEqual(converted.returncode, 0, converted.stderr)
        report = self.report()
        self.assertGreater(report["summary"]["sourceFilesWithGaps"], 0)
        notes = " ".join(
            note for unit in report["files"] for note in unit["notes"]
        ).lower()
        self.assertIn("culture-sensitive string comparison", notes)

    def test_signed_decimal_padding_is_reported_instead_of_misformatted(self):
        source = self.write(
            "SignedPadding.cs",
            "public static class SignedPadding { public static string Format() => $\"{-5:D3}\"; }",
        )
        converted = self.translate(source)
        self.assertEqual(converted.returncode, 0, converted.stderr)
        report = self.report()
        self.assertGreater(report["summary"]["sourceFilesWithGaps"], 0)
        notes = " ".join(
            note for unit in report["files"] for note in unit["notes"]
        ).lower()
        self.assertIn("interpolation format", notes)

    def test_floating_interpolation_reports_culture_dependency(self):
        source = self.write(
            "FloatingFormat.cs",
            "public static class FloatingFormat { public static string Format(double value) => $\"{value:F2}\"; }",
        )
        converted = self.translate(source)
        self.assertEqual(converted.returncode, 0, converted.stderr)
        report = self.report()
        self.assertGreater(report["summary"]["sourceFilesWithGaps"], 0)
        notes = " ".join(
            note for unit in report["files"] for note in unit["notes"]
        ).lower()
        self.assertIn("culture", notes)

    def test_round_digits_is_not_confused_with_midpoint_mode(self):
        source = self.write(
            "RoundDigits.cs",
            "public static class RoundDigits { public static double Value() => Math.Round(2.67, 1); }",
        )
        converted = self.translate(source)
        self.assertEqual(converted.returncode, 0, converted.stderr)
        report = self.report()
        self.assertGreater(report["summary"]["sourceFilesWithGaps"], 0)
        notes = " ".join(
            note for unit in report["files"] for note in unit["notes"]
        ).lower()
        self.assertIn("math.round", notes)

    def test_cross_namespace_type_collision_is_reported(self):
        project = self.directory / "CollidingTypes"
        self.write(
            "CollidingTypes/CollidingTypes.csproj",
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
            "<TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>",
        )
        self.write(
            "CollidingTypes/A.cs",
            "namespace A { public sealed class Thing { } }",
        )
        self.write(
            "CollidingTypes/B.cs",
            "namespace B { public sealed class Thing { } }",
        )
        converted = self.translate(project)
        self.assertEqual(converted.returncode, 0, converted.stderr)
        report = self.report()
        self.assertEqual(report["summary"]["sourceFilesWithGaps"], 2)
        notes = " ".join(
            note for unit in report["files"] for note in unit["notes"]
        ).lower()
        self.assertIn("generated name collision", notes)

    def convert_one(self, text):
        result = self.translate(self.write("Input.cs", text))
        self.assertEqual(result.returncode, 0, result.stderr)
        unit, = self.report()["files"]
        return unit

    def convert_statements(self, statements):
        return self.convert_one("""
            using System; using System.Collections.Generic;
            class Item { public int Value; }
            static class Program
            {
                static int Check(int x) { if (x < 0) throw new ArgumentException("x"); return x; }
                static void Change(Item item) { item.Value = 7; }
                static void Run(List<Item> items, int[] a, int[] b, int n)
                {
                    %s
                }
            }
        """ % statements)

    def test_conversions_in_subfolders_are_preserved(self):
        source = self.write("Numbers.cs", "public static class Numbers { }")
        for out in ("out/nested", "out", "out"):
            result = self.translate(source, out=out)
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertTrue((self.directory / "out/nested/numbers.rs").is_file(), out)

    def test_mixed_language_versions_and_custom_usings(self):
        for name, version, body in (
            ("Old", "10.0", "public class Old { public List<int> Values = new(); }"),
            ("New", "13.0", 'public class New { public StringBuilder Text = new(); '
                            'public int[] Items = [1, 2]; }'),
        ):
            self.write(
                f"{name}/{name}.csproj",
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
                '<TargetFramework>net10.0</TargetFramework>'
                f'<LangVersion>{version}</LangVersion><ImplicitUsings>enable</ImplicitUsings>'
                '</PropertyGroup><ItemGroup><Using Include="System.Text" /></ItemGroup></Project>',
            )
            self.write(f"{name}/{name}.cs", body)
        result = self.translate(self.directory / "Old", self.directory / "New")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(self.report()["summary"]["compileErrors"], 0, result.stderr)

    def test_comma_separated_defines_are_split(self):
        self.write(
            "Defines/Defines.csproj",
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
            '<TargetFramework>net10.0</TargetFramework>'
            '<DefineConstants>FIRST,SECOND</DefineConstants></PropertyGroup></Project>',
        )
        self.write("Defines/Value.cs", """
            #if !FIRST || !SECOND
            #error missing define
            #endif
            public class Value { }
        """)
        result = self.translate(self.directory / "Defines")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(self.report()["summary"]["compileErrors"], 0, result.stderr)

    def test_unconverted_project_reference_is_explained(self):
        properties = '<PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>'
        self.write("Lib/Lib.csproj", f'<Project Sdk="Microsoft.NET.Sdk">{properties}</Project>')
        self.write("Lib/Shared.cs", "public class Shared { }")
        self.write(
            "App/App.csproj",
            f'<Project Sdk="Microsoft.NET.Sdk">{properties}<ItemGroup>'
            '<ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup></Project>',
        )
        self.write("App/User.cs", "public class User { public Shared Item; }")
        result = self.translate(self.directory / "App")
        self.assertIn("Lib.csproj", result.stderr)
        self.assertIn("Convert them together", result.stderr)
        both = self.translate(self.directory / "App", self.directory / "Lib", out="both")
        self.assertNotIn("Convert them together", both.stderr)
        self.assertEqual(self.report("both")["summary"]["compileErrors"], 0, both.stderr)

    def test_catch_that_cannot_run_is_a_gap(self):
        unit = self.convert_statements(
            "while (true) { try { Check(n); break; } catch (ArgumentException) { n = 0; } }")
        self.assertIn("catch blocks are never run", str(unit["notes"]))

    def test_catch_of_runtime_fault_is_a_warning(self):
        unit = self.convert_statements(
            "try { n = 10 / n; } catch (DivideByZeroException) { n = 0; }")
        self.assertEqual(unit["notes"], [])
        self.assertIn("Rust panics", str(unit["warnings"]))

    def test_changing_a_shared_object_is_a_warning(self):
        for statements in (
            "var item = items[0]; item.Value = 9; Console.WriteLine(items[0].Value);",
            "var c = a; c[0] = 1; Console.WriteLine(a[0]);",
            "var item = new Item(); items.Add(item); item.Value = 3;",
        ):
            with self.subTest(statements):
                self.assertIn("separate copies", str(self.convert_statements(statements)["warnings"]))

    def test_unshared_changes_are_not_warned_about(self):
        for statements in (
            "var item = new Item(); Change(item); Console.WriteLine(item.Value);",
            "var item = items[0]; item.Value = 9; items[0] = item;",
            "var item = items[0]; Console.WriteLine(item.Value);",
            "var c = new[] { 1 }; var d = new[] { 2 }; var t = c; c = d; d = t; c[0] = 9;",
        ):
            with self.subTest(statements):
                self.assertEqual(self.convert_statements(statements)["warnings"], [])

    def test_csharp_14_members_are_gaps(self):
        unit = self.convert_one("""
            public class Named { public string Name { get => field; set => field = value; } }
            public static class Extensions { extension(int n) { public int Twice() => n * 2; } }
        """)
        self.assertIn("`field` keyword", str(unit["notes"]))
        self.assertIn("`extension(int n)` block", str(unit["notes"]))

    def test_unsupported_csharp_14_syntax_is_explained(self):
        source = self.write(
            "Input.cs", "public class A { public int V; public void operator +=(int n) { V += n; } }")
        result = self.translate(source)
        self.assertEqual(result.returncode, 1)
        self.assertIn("C# up to version 13", result.stderr)

    def test_ambiguous_projects_are_rejected(self):
        project = self.directory / "Ambiguous"
        self.write("Ambiguous/One.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        self.write("Ambiguous/Two.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />")
        result = self.translate(project)
        self.assertEqual(result.returncode, 1)
        self.assertIn("One.csproj", result.stderr)
        self.assertIn("Two.csproj", result.stderr)


if __name__ == "__main__":
    unittest.main()
