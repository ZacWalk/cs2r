# cs2r

`cs2r` is an experimental C# to Rust translator. It uses Roslyn to analyse C# and generates either a standalone Rust file or a Cargo library with translated NUnit tests.

## Try it

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and [stable Rust](https://rust-lang.org/tools/install/). From the repository root:

```sh
dotnet build src -c Release
dotnet run --project src -c Release --no-build -- examples/Sum.cs generated/sum
rustc --edition 2021 generated/sum/sum.rs --out-dir generated/sum
```

Run `.\generated\sum\sum.exe` on Windows or `./generated/sum/sum` on Unix. The example prints the sum of even numbers through 10 (`30`).

For a project or solution, pass the **folder** containing its `.slnx`, `.sln` or `.csproj`. To combine related projects, pass multiple folders followed by `-o <output>`.

```sh
dotnet run --project src -c Release --no-build -- tests/Test generated/test
cargo test --manifest-path generated/test/Cargo.toml
```

Conversion is best effort. Check `report.md` or `report.json` in the output folder for gaps and skipped tests. Unsupported constructs can produce `todo!()` placeholders. Always compile and test the result.

Project conversions resolve MSBuild compile items, references, language version, target-framework symbols and nullable settings. Pass `-c Debug|Release|...` to select the same configuration as the project build (the default is `Debug`). `report.json` also records C# compile errors. Later runs replace only files tracked by `cs2r-manifest.json` and preserve unrelated files. NUnit tests are ported for project/solution inputs; single-file output is standalone Rust and reports tests as skipped.

## Tests

With PowerShell 7.4+ and Python 3, run `pwsh scripts/test.ps1`. GitHub Actions runs the same checks: native C# NUnit tests, the corresponding Rust tests and CLI integration tests.

Optional: `pwsh scripts/download-samples.ps1` fetches [eight pinned Git repositories](scripts/samples.json) into the ignored `samples/` folder. `pwsh scripts/test.ps1 -Samples` also converts their selected projects and writes reports under `artifacts/samples/`. It does not build the external ports.
