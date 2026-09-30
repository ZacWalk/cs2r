# Using cs2r

```text
cs2r <input> [output]
cs2r <input>... -o <output>
```

From a checkout, replace `cs2r` with `dotnet run --project src -c Release --no-build --`.

| Argument | Meaning |
|---|---|
| `<input>` | A `.cs` file, or a folder containing a `.slnx`, `.sln` or `.csproj` |
| `[output]`, `-o`, `--out` | Output folder; the default is `generated/<name>`. With several inputs, `-o` is required |
| `-c`, `--configuration` | MSBuild configuration for projects; the default is `Debug` |
| `-h`, `--help` | Show help |

## Inputs

A single file becomes one standalone Rust file. It must compile as C#. Its tests are not ported and are reported as skipped.

A project or solution becomes a Cargo library with its NUnit tests as Rust tests. cs2r asks MSBuild for source files, references, global usings, defines, nullable settings and language version. It also restores NuGet packages, so the .NET SDK version the project asks for must be installed. C# compile errors do not stop a project conversion, but code near them may be wrong or missing.

If a project references another project, convert them together so that the shared types are known:

```sh
cs2r src/App src/Library -o generated/app
```

cs2r warns when a referenced project is not included, and suggests the command to run.

## Output folder

`cs2r-manifest.json` lists the files cs2r wrote. A later run replaces those files, so do not keep manual edits in them. Other files are left alone. If a new output file would overwrite one that is not in the manifest, the run stops without changing anything.

## Reading the report

Read `report.md` after each conversion, or `report.json` from a script.

| Entry | Meaning | What to do |
|---|---|---|
| Gap | A construct was not translated, or part of it was dropped | Write that part by hand, or change the C# and convert again |
| Behaviour warning | The code was translated, but may behave differently | Compare the generated Rust with the C# |
| Skipped test | An NUnit test was not ported | Port it by hand |
| Compile error | The C# did not compile as cs2r loaded it | Check that the project builds with `dotnet build`, then convert again |

A report with no gaps or warnings is not proof of correctness. Always compile the Rust and test it.

## Known limitations

### Shared objects

In C#, two variables can refer to the same object. The generated Rust often stores a separate copy instead:

```csharp
var item = items[0];
item.Value = 9;      // C# also changes items[0]; the Rust may not
```

cs2r warns where it finds a change like this. It checks one method at a time, so it cannot find every case. Changing the original directly (`items[0].Value = 9`), or storing the changed value back (`items[0] = item`), avoids the problem. Passing an object to a method that changes it works.

### Rust that does not compile

Some C# is translated without a gap or warning, but `rustc` rejects the result. Two common cases can be rewritten in the C# first:

| C# | Use instead |
|---|---|
| `foreach (var item in items) item.Value = 9;` | `for (int i = 0; i < items.Count; i++) items[i].Value = 9;` |
| `counter.Value += 1;` where `Value` has its own `get` and `set` code | `counter.Value = counter.Value + 1;` |

### Exceptions

- `throw` becomes a Rust `Result`, which `catch` can handle. An exception that leaves `Main` ends the program with an error.
- Errors raised by the .NET runtime, such as division by zero or a bad index, become Rust panics. `catch` does not handle them.
- `catch` for a specific type matches only that type, not types derived from it. `catch (Exception)` handles every thrown exception.
- Exception filters (`when`) are ignored.
- If a `try` block can leave early through `break`, `continue`, `yield` or a `return` on only some paths, its `catch` blocks do not run, and `finally` may be skipped.

Each of these is reported where cs2r detects it.

### C# versions

cs2r reads C# up to version 13 and part of C# 14. The `field` keyword and `extension` blocks are reported as gaps. User-defined compound assignment operators cannot be parsed.

When projects ask for different language versions, all are read with the newest one.
