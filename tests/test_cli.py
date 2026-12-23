import os
from pathlib import Path
import subprocess
import tempfile
import textwrap
import unittest


ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "src" / "cs2r" / "bin" / "Release" / "net10.0" / "cs2r.dll"


def run(*args, cwd=None):
    return subprocess.run(
        args, cwd=cwd, capture_output=True, text=True, encoding="utf-8", timeout=90
    )


class TranslatorTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.directory = Path(directory.name)

    def translate(self, source):
        return run("dotnet", CLI, source)

    def source(self, text):
        source = self.directory / "Input.cs"
        source.write_text(textwrap.dedent(text).lstrip(), encoding="utf-8")
        return source

    def compile_rust(self, source, library=False):
        translated = self.translate(source)
        self.assertEqual(translated.returncode, 0, translated.stderr)
        rust = self.directory / "output.rs"
        rust.write_text(translated.stdout, encoding="utf-8")
        program = self.directory / ("output.exe" if os.name == "nt" else "output")
        if library:
            program = program.with_suffix(".rlib")
        built = run(
            "rustc", "--edition=2021", "--crate-type", "lib" if library else "bin",
            "-D", "warnings", rust, "-o", program
        )
        self.assertEqual(built.returncode, 0, built.stderr)
        return program

    def test_example(self):
        result = run(self.compile_rust(ROOT / "examples" / "Sum.cs"))
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stdout, "Sum of even numbers through 10:\n30\n")

    def test_runtime_matches_csharp(self):
        source = self.source(r"""
            using System;
            static class Program
            {
                static int AddOne(int value)
                {
                    value = value + 1;
                    return value;
                }

                static bool SideEffect()
                {
                    Console.WriteLine("not reached");
                    return true;
                }

                static int Main()
                {
                    var value = AddOne(int.MaxValue);
                    Console.WriteLine(value);
                    Console.WriteLine(-value);
                    Console.WriteLine(-2147483648);
                    Console.WriteLine(-5 / 2);
                    Console.WriteLine(-5 % 2);
                    Console.WriteLine(int.MinValue % -1);
                    Console.WriteLine(false && SideEffect());
                    Console.WriteLine(true || SideEffect());
                    Console.WriteLine();
                    while (true)
                    {
                        value = value + 1;
                        if (value < -2147483646)
                            continue;
                        else
                            break;
                    }
                    Console.WriteLine(value);
                    return 7;
                }
            }
        """)
        project = self.directory / "reference.csproj"
        project.write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
            '<OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework>'
            '</PropertyGroup></Project>',
            encoding="utf-8",
        )
        built = run("dotnet", "build", project, "--configfile", ROOT / "NuGet.Config", "--nologo")
        self.assertEqual(built.returncode, 0, built.stdout + built.stderr)
        reference = run("dotnet", self.directory / "bin" / "Debug" / "net10.0" / "reference.dll")
        self.assertEqual(reference.returncode, 7, reference.stdout + reference.stderr)
        result = run(self.compile_rust(source))
        self.assertEqual((result.returncode, result.stdout, result.stderr),
                         (reference.returncode, reference.stdout, reference.stderr))

    def test_library_without_main(self):
        source = self.source("public static class Numbers { public static int Twice(int x) => x * 2; }")
        self.assertTrue(self.compile_rust(source, library=True).is_file())

    def test_console_string_preserves_escapes_and_unicode(self):
        source = self.source(r"""
            using System;
            static class Program
            {
                static void Main() => Console.WriteLine("braces {}, \\ \" and \u00e9\U0001f600");
            }
        """)
        result = run(self.compile_rust(source))
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stdout, 'braces {}, \\ " and \u00e9\U0001f600\n')

    def test_source_defined_console_is_not_the_framework_console(self):
        source = self.source("""
            namespace System;
            static class Console
            {
                static void WriteLine(int value) { }
                static void Main() => WriteLine(123);
            }
        """)
        result = run(self.compile_rust(source))
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stdout, "")

    def test_rejected_input_never_emits_partial_rust(self):
        cases = (
            ("static class C { static int Ok() => 1; static string Bad() => \"x\"; }",
             "only int and bool"),
            ("static class C { static int Bad() => missing; }", "CS0103"),
            ("static class C { static int F(int x) => x; static bool F(bool x) => x; }",
             "method overloads"),
            ("#if DEBUG\nstatic class D { }\n#endif\nstatic class C { }",
             "preprocessor directives"),
        )
        for text, diagnostic in cases:
            with self.subTest(diagnostic=diagnostic):
                result = self.translate(self.source(text))
                self.assertEqual(result.returncode, 1)
                self.assertEqual(result.stdout, "")
                self.assertRegex(result.stderr, r"Input\.cs\(\d+,\d+\)")
                self.assertIn(diagnostic, result.stderr)

    def test_cli_usage_and_missing_file(self):
        self.assertEqual(run("dotnet", CLI, "--help").returncode, 0)
        no_args = run("dotnet", CLI)
        self.assertEqual(no_args.returncode, 2)
        self.assertIn("Usage:", no_args.stderr)
        missing = self.translate(self.directory / "missing.cs")
        self.assertEqual(missing.returncode, 1)
        self.assertEqual(missing.stdout, "")
        self.assertIn("missing.cs", missing.stderr)


if __name__ == "__main__":
    unittest.main()
