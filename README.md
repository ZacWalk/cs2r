# cs2r

`cs2r` is an experimental command-line tool that translates a single C# file into Rust. It uses [Roslyn](https://github.com/dotnet/roslyn) to parse and type-check the input. The generated Rust uses only the standard library.

## Try it

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and [Rust](https://rust-lang.org/tools/install/). From the repository root in PowerShell 7 or a Unix shell:

```sh
dotnet build src/cs2r -c Release
mkdir artifacts
dotnet run --project src/cs2r -c Release --no-build -- examples/Sum.cs > artifacts/sum.rs
rustc --edition 2021 artifacts/sum.rs --out-dir artifacts
```

Run `.\artifacts\sum.exe` on Windows or `./artifacts/sum` on Unix. The example adds the even numbers through 10 and prints `30`.

## Supported C#

The translator handles one static class with static methods, `int` and `bool` values, simple arithmetic and control flow, and basic `Console.WriteLine` calls. Use `void Main()` or `int Main()` for an executable, or `rustc --crate-type lib` when there is no `Main`.

It does not convert `.csproj` files, objects, generics, or third-party dependencies. Unsupported input is reported on stderr with a source location, and no partial Rust is emitted. Some runtime behavior differs: number formatting is locale-independent, and invalid integer division or remainder panics instead of throwing a .NET exception.

Run `python -m unittest discover -s tests` after the Release build to test translation, Rust compilation, and execution.
