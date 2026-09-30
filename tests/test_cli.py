import os
from pathlib import Path
import subprocess
import tempfile
import textwrap
import unittest


ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "src" / "bin" / "Release" / "net10.0" / "cs2r.dll"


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
        return run("dotnet", CLI, source, "-o", self.directory)

    def source(self, text):
        source = self.directory / "Input.cs"
        source.write_text(textwrap.dedent(text).lstrip(), encoding="utf-8")
        return source

    def compile_rust(self, source, library=False, flags=()):
        translated = self.translate(source)
        self.assertEqual(translated.returncode, 0, translated.stderr)
        rust = self.directory / (source.stem.lower() + ".rs")
        program = self.directory / ("output.exe" if os.name == "nt" else "output")
        if library:
            program = program.with_suffix(".rlib")
        built = run(
            "rustc", "--edition=2021", "--crate-type", "lib" if library else "bin",
            "-D", "warnings", *flags, rust, "-o", program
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

    def test_fallible_main_runs_catch_and_finally_then_fails(self):
        source = self.source("""
            using System;
            static class Program
            {
                static int Check(int x)
                {
                    if (x < 0) throw new ArgumentException("negative");
                    return x;
                }
                static int Main()
                {
                    try { Check(-1); }
                    catch (ArgumentException) { Console.WriteLine("caught"); }
                    finally { Console.WriteLine("finally"); }
                    Check(-2);
                    Console.WriteLine("not reached");
                    return 0;
                }
            }
        """)
        result = run(self.compile_rust(source, flags=("-A", "unused_parens")))
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(result.stdout, "caught\nfinally\n")
        self.assertIn("negative", result.stderr)

    def test_expression_bodied_accessors(self):
        source = self.source("""
            using System;
            class Counter
            {
                private int _value;
                public int Value { get => _value; set => _value = value * 2; }
            }
            static class Program
            {
                static void Main()
                {
                    var counter = new Counter();
                    counter.Value = 3;
                    Console.WriteLine(counter.Value);
                }
            }
        """)
        result = run(self.compile_rust(source))
        self.assertEqual(result.stdout, "6\n")

    def test_nested_field_writes_make_their_root_mutable(self):
        source = self.source("""
            using System;
            using System.Collections.Generic;
            class Item { public int Value; }
            class Box { public Item Inner = new Item(); }
            static class Program
            {
                static void Change(List<Item> items) { items[0].Value += 1; }
                static void Main()
                {
                    var items = new List<Item> { new Item() };
                    items[0].Value = 9;
                    Change(items);
                    var box = new Box();
                    box.Inner.Value = 4;
                    var item = items[0];
                    item.Value += box.Inner.Value;
                    items[0] = item;
                    Console.WriteLine(items[0].Value);
                }
            }
        """)
        result = run(self.compile_rust(source, flags=("--cap-lints", "allow")))
        self.assertEqual(result.stdout, "14\n")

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

    def test_console_bool_uses_clr_casing(self):
        source = self.source("""
            using System;
            static class Program
            {
                static void Main()
                {
                    Console.WriteLine(true);
                    Console.WriteLine(false);
                }
            }
        """)
        result = run(self.compile_rust(source))
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stdout, "True\nFalse\n")

    def test_single_file_keeps_common_global_usings(self):
        source = self.source("""
            static class Program
            {
                static void Main() => Console.WriteLine(Math.Max(3, 4));
            }
        """)
        result = run(self.compile_rust(source))
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stdout, "4\n")

    def test_main_with_args_uses_process_arguments(self):
        source = self.source("""
            using System;
            static class Program
            {
                static int Main(string[] args)
                {
                    Console.WriteLine(args.Length);
                    return 0;
                }
            }
        """)
        program = self.compile_rust(source)
        result = run(program, "one", "two")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stdout, "2\n")

    def test_checked_integer_addition_panics_instead_of_wrapping(self):
        source = self.source("""
            using System;
            static class Program
            {
                static int CheckedAdd(int left, int right)
                {
                    checked { return left + right; }
                }

                static void Main() => Console.WriteLine(CheckedAdd(int.MaxValue, 1));
            }
        """)
        result = run(self.compile_rust(source))
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("OverflowException", result.stderr)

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
            ("static class C { static int Bad() => missing; }", "CS0103"),
            ("static class C { static int Bad() => ; }", "CS1525"),
        )
        for text, diagnostic in cases:
            with self.subTest(diagnostic=diagnostic):
                result = self.translate(self.source(text))
                self.assertEqual(result.returncode, 1)
                self.assertFalse((self.directory / "input.rs").exists())
                self.assertRegex(result.stderr, r"Input\.cs\(\d+,\d+\)")
                self.assertIn(diagnostic, result.stderr)

    def test_unknown_option_is_rejected(self):
        result = run("dotnet", CLI, self.source("class A { }"), "--nope", cwd=self.directory)
        self.assertEqual(result.returncode, 1)
        self.assertIn("unknown option '--nope'", result.stderr)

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
