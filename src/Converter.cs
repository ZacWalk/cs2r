using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace cs2r.Pipeline;

/// <summary>
///     The single conversion flow: lower every C# source file to the typed IR, run the whole-program
///     ownership/borrow analyses, port any NUnit tests to Rust <c>#[test]</c>s, and emit the result.
///     C# exceptions are lowered to real Rust <c>Result</c> error handling: the fallibility solver marks
///     every method that can throw, then <see cref="ResultLowering" /> flips those to <c>Result&lt;T&gt;</c>,
///     turns <c>throw</c> into <c>return Err(Error::Variant(..))</c>, threads <c>?</c> through fallible
///     call sites, and declares a crate-wide <c>enum Error</c>. Unsupported constructs are emitted as
///     <c>todo!()</c> markers and recorded in the report rather than pruned, so the output is always
///     complete (if not always compiling).
/// </summary>
internal static class Converter
{
    public static int Run(CSharpCompilation compilation, IReadOnlyList<SyntaxTree> trees, string outputDir,
        bool singleFile, int compileErrors = 0, IReadOnlyList<string>? inputWarnings = null)
    {
        var stagingDir = OutputManifest.BeginRun(outputDir);
        try
        {
            var result = RunCore(
                compilation, trees, stagingDir, outputDir, singleFile, compileErrors,
                inputWarnings ?? Array.Empty<string>());
            OutputManifest.Commit(stagingDir, outputDir);
            return result;
        }
        finally
        {
            OutputManifest.Discard(stagingDir);
        }
    }

    private static int RunCore(
        CSharpCompilation compilation,
        IReadOnlyList<SyntaxTree> trees,
        string outputDir,
        string displayedOutputDir,
        bool singleFile,
        int compileErrors,
        IReadOnlyList<string> inputWarnings)
    {
        Directory.CreateDirectory(outputDir);

        var sources = new List<ConvUnit>();
        var tests = new List<ConvUnit>();
        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        var synthEnums = new Dictionary<string, IrEnum>(StringComparer.Ordinal);

        // Per-phase timings. The whole-program analyses dominate conversion on real projects, and
        // several are fixpoints, so knowing WHICH one is slow is the difference between guessing and
        // fixing. Off by default; set CS2R_TIMING=1 to see them.
        var showPhases = Environment.GetEnvironmentVariable("CS2R_TIMING") == "1";
        var phaseTimer = System.Diagnostics.Stopwatch.StartNew();

        void Phase(string label)
        {
            if (showPhases) Console.WriteLine($"[timing]   {label}: {phaseTimer.ElapsedMilliseconds} ms");
            phaseTimer.Restart();
        }

        string Unique(SyntaxTree tree)
        {
            var ns = StructuredCrate.NamespaceToPath(tree);
            var stem = Naming.ToSnake(Path.GetFileNameWithoutExtension(tree.FilePath));
            var baseName = Naming.ToFlatModule(ns.Count == 0 ? stem : string.Join("_", ns) + "_" + stem);
            var name = baseName;
            var n = 2;
            while (!usedNames.Add(name)) name = $"{baseName}_{n++}";
            return name;
        }

        // ---- Lower every non-test source file (emit-everything: gaps stay as todo!() markers). ----
        // First collect the whole-program object-downcast pairs (`x is IFace`) so each interface trait
        // can declare the cross-cast methods its downcasts need.
        Translate.ResetNullabilityFacts();
        Translate.DowncastPairs = CollectDowncastPairs(compilation, trees);

        var aliasing = new ReferenceAliasing(compilation);
        foreach (var tree in trees)
        {
            if (tree.FilePath == "_GlobalUsings.cs" || (!singleFile && IsPureTestFile(tree))) continue;

            var root = (CompilationUnitSyntax)tree.GetRoot();
            if (!root.DescendantNodes().Any(n => n is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax))
                continue;

            var model = compilation.GetSemanticModel(tree);
            var lowerer = new Translate(model, compilation) { Standalone = singleFile };
            var module = new IrModule(StructuredCrate.NamespaceToPath(tree) is { Count: > 0 } ns
                ? ns
                : new List<string> { Naming.ToSnake(Path.GetFileNameWithoutExtension(tree.FilePath)) });
            var threw = false;

            try
            {
                foreach (var decl in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
                    switch (decl)
                    {
                        case InterfaceDeclarationSyntax iface: lowerer.LowerInterface(module, iface); break;
                        case EnumDeclarationSyntax en: lowerer.LowerEnum(module, en); break;
                        case ExtensionDeclarationSyntax extension:
                            lowerer.Notes.Add($"extension: `extension{extension.ParameterList}` block (C# 14) is not converted");
                            break;
                        case TypeDeclarationSyntax tds: lowerer.LowerInto(module, tds); break;
                    }

                foreach (var t in lowerer.ThreadEscapingTypeNames) module.ThreadEscapingTypeNames.Add(t);
            }
            catch (Exception ex)
            {
                threw = true;
                lowerer.Notes.Add($"file: could not lower ({ex.GetType().Name}: {ex.Message})");
            }

            foreach (var kv in lowerer.SynthesizedBclEnums) synthEnums.TryAdd(kv.Key, kv.Value);

            sources.Add(new ConvUnit(tree, Unique(tree), module, lowerer.Notes.ToList(),
                StructuredCrate.NamespaceToPath(tree), StructuredCrate.TopLevelExports(tree), false, threw, 0)
            {
                UnmappedTypeCandidates = lowerer.UnmappedTypeCandidates,
                Warnings = lowerer.Warnings.Concat(aliasing.Analyze(tree)).ToList()
            });
        }

        // ---- Port NUnit [Test] methods from test files to Rust #[test] functions. ----
        var portedTests = 0;
        var skippedTests = 0;
        foreach (var tree in trees)
        {
            if (tree.FilePath == "_GlobalUsings.cs") continue;

            var root = (CompilationUnitSyntax)tree.GetRoot();
            var methods = root.DescendantNodes().OfType<MethodDeclarationSyntax>().Where(Translate.IsTestMethod)
                .ToList();
            if (methods.Count == 0) continue;

            var model = compilation.GetSemanticModel(tree);
            var modName = Unique(tree);
            var module = new IrModule(new List<string> { modName });
            var notes = new List<string>();

            if (singleFile)
            {
                skippedTests += methods.Count;
                notes.Add("test: single-file output does not emit Rust #[test] functions; use project input");
                tests.Add(new ConvUnit(
                    tree, modName, module, notes, new List<string>(), new List<string>(), true, false, 0));
                continue;
            }

            foreach (var tm in methods)
            {
                if (Translate.IsIgnoredTest(tm))
                {
                    notes.Add($"test: ignored `{tm.Identifier.Text}` (NUnit [Ignore]/[Explicit])");
                    skippedTests++;
                    continue;
                }

                if (tm.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault() is { } owner
                    && UsesUnsupportedFixtureMethod(tm, owner, model))
                {
                    notes.Add($"test: skipped `{tm.Identifier.Text}` (fixture helper method is not a fixture prelude)");
                    skippedTests++;
                    continue;
                }

                var lowerer = new Translate(model, compilation);
                if (tm.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault() is { } fixtureClass)
                    lowerer.SetTestFixture(fixtureClass);

                List<IrFunction> fns;
                try
                {
                    fns = lowerer.LowerTestMethods(tm).ToList();
                }
                catch
                {
                    notes.Add($"test: could not port `{tm.Identifier.Text}`");
                    skippedTests++;
                    continue;
                }

                foreach (var kv in lowerer.SynthesizedBclEnums) synthEnums.TryAdd(kv.Key, kv.Value);

                // A test that hit a mapping gap is reported and skipped (so cargo test runs the rest),
                // rather than emitted as a broken/never-panicking #[test].
                if (lowerer.Notes.Count != 0 || fns.Any(f => f.Body.Count == 0))
                {
                    notes.Add($"test: skipped `{tm.Identifier.Text}` (unmapped construct)");
                    notes.AddRange(lowerer.Notes.Select(note =>
                        $"test: `{tm.Identifier.Text}`: {note}"));
                    skippedTests++;
                    continue;
                }

                foreach (var fn in fns)
                {
                    module.Functions.Add(fn);
                    portedTests++;
                }
            }

            if (module.Functions.Count == 0)
            {
                tests.Add(new ConvUnit(tree, modName, module, notes, new List<string>(),
                    new List<string>(), true, false, 0));
                continue;
            }

            tests.Add(new ConvUnit(tree, modName, module, notes, new List<string>(),
                new List<string>(), true, false, module.Functions.Count));
        }

        // ---- Whole-program analyses (real error handling: Result-based, not panic). ----
        Phase("lower");
        var live = sources.Where(u => !u.Threw).Concat(tests.Where(u => u.Module.Functions.Count > 0)).ToList();
        var modules = live.Select(u => u.Module).ToList();
        IReadOnlyCollection<string> errorVariants = Array.Empty<string>();
        var analysisFailed = false;

        // Synthesized BCL enums are `Copy` (C-like), so the borrow analysis passes them by value.
        // User-defined C-like enums (non-ADT — no payloads) also derive `Copy` in codegen, so they too
        // pass by value (and compare with `==`/cast `as i32` without a deref) — register them all.
        var copyEnums = synthEnums.Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var m in modules)
            foreach (var en in m.Enums)
                if (!en.IsAdt)
                    copyEnums.Add(en.Name);
        MutabilityAnalysis.CopyEnumNames = copyEnums;
        try
        {
            var allFunctions = modules.SelectMany(module =>
                    module.Structs.SelectMany(st => st.Methods).Concat(module.Functions))
                .ToList();
            MutabilityAnalysis.MutableReceiverMethods =
                new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            var mutabilityChanged = true;
            var mutabilityRounds = 0;
            while (mutabilityChanged)
            {
                mutabilityRounds++;
                foreach (var fn in allFunctions) MutabilityAnalysis.Run(fn);
                mutabilityChanged = false;
                foreach (var fn in allFunctions)
                    if (fn is { Self: SelfKind.RefMut, Symbol: not null }
                        && MutabilityAnalysis.MutableReceiverMethods.Add(fn.Symbol))
                        mutabilityChanged = true;
            }

            Phase($"mutability ({mutabilityRounds} rounds, {allFunctions.Count} fns)");
            OwnershipSolver.Solve(modules);
            OwnershipSolver.BoxCrossModuleRecursion(modules);
            Phase("ownership");
            SmartPointerLowering.Run(modules);
            Phase("smart-pointer");
            RustCodeGen.CalleeParamStrategies = RustCodeGen.BuildParamStrategies(modules);
            RustCodeGen.PropagateParamMutability(modules);
            RustCodeGen.PropagateCallSiteMutability(modules);
            Phase("param-mutability");
            // Rebuild: the mutability propagation above upgrades params (Move -> Ref/RefMut), and clone
            // insertion must see the FINAL strategies or it will clone into a by-reference slot.
            RustCodeGen.CalleeParamStrategies = RustCodeGen.BuildParamStrategies(modules);
            RustCodeGen.InsertClones(modules);
            Phase("clone-insertion");

            // Real error handling: C# exceptions -> Rust `Result`. The fallibility solver marks every
            // method that can throw (directly or transitively); ResultLowering then flips those to
            // `Result<T>`, turns `throw` into `return Err(Error::Variant(..))`, threads `?` through
            // fallible call sites, and returns the `Error` variants to declare crate-wide. Runs LAST so
            // the Ok/Err/? wrappers are seen only by the code generator.
            var fallibleSyms = FallibilityAnalysis.Run(modules);
            errorVariants = ResultLowering.Run(modules, fallibleSyms);
            PropagateFallibilityToInterfaces(modules);
            foreach (var unit in live)
            foreach (var gap in unit.Module.Structs.SelectMany(structure => structure.Methods)
                         .Concat(unit.Module.Functions)
                         .SelectMany(function => function.Gaps)
                         .Distinct(StringComparer.Ordinal))
                if (!unit.Notes.Contains(gap, StringComparer.Ordinal))
                    unit.Notes.Add(gap);
            Phase("result-lowering");
        }
        catch (Exception ex)
        {
            analysisFailed = true;
            Console.Error.WriteLine($"[transpiler] warning: whole-program analysis error ({ex.GetType().Name}); " +
                                    "emitting best-effort output.");
        }

        // ---- Render. ----
        // Rebuild once more: everything above may still have adjusted a parameter, and call-site
        // adaptation is only correct if the map matches the signatures actually rendered.
        RustCodeGen.CalleeParamStrategies = RustCodeGen.BuildParamStrategies(modules);
        RustCodeGen.ThreadSafeTraitNames = RustCodeGen.BuildThreadSafeTraitNames(modules);
        RustCodeGen.ThreadSafeStructNames = modules.SelectMany(module => module.Structs)
            .Where(st => st.InterfaceImpls.Any(impl => RustCodeGen.ThreadSafeTraitNames.Contains(impl.TraitName)))
            .Select(st => st.Name)
            .ToHashSet(StringComparer.Ordinal);
        RustCodeGen.CloneTypeNames = modules.SelectMany(module => module.Enums)
            .Select(en => en.Name)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var u in sources.Concat(tests))
            u.Body = SafeRender(u);
        Phase("render");

        // The final IR is authoritative for emitted module-level symbols. The syntax-based export list
        // PREDICTS names (a static class's free functions, say) and can name items codegen never
        // emitted, which becomes an unresolved `pub use` in the prelude (E0432). Keep only predicted
        // names the IR actually produced, then add the pub functions/statics the syntax pass misses
        // (same-assembly C# callers reference internal methods and static fields too).
        foreach (var u in sources)
        {
            // A file that failed to lower or render emits nothing, so it exports nothing. Re-exporting
            // its predicted symbols leaves the prelude full of unresolved imports (E0432), and an
            // unresolved import is fatal to name resolution for the whole crate.
            var emitted = new HashSet<string>(StringComparer.Ordinal);
            var emittedTypes = new HashSet<string>(StringComparer.Ordinal);
            if (!u.Threw && !u.Notes.Any(n => n.StartsWith("file: could not render", StringComparison.Ordinal)))
            {
                foreach (var s in u.Module.Structs) emitted.Add(s.Name);
                foreach (var e in u.Module.Enums) emitted.Add(e.Name);
                foreach (var tr in u.Module.Traits) emitted.Add(tr.Name);
                foreach (var f in u.Module.Functions) emitted.Add(f.Name);
                foreach (var s in u.Module.Statics) emitted.Add(s.Name);
                foreach (var s in u.Module.Structs) emittedTypes.Add(s.Name);
                foreach (var e in u.Module.Enums) emittedTypes.Add(e.Name);
                foreach (var tr in u.Module.Traits) emittedTypes.Add(tr.Name);
            }

            var exports = u.Exports.Where(emitted.Contains).ToHashSet(StringComparer.Ordinal);
            // The prediction is syntax-based and misses types the lowerer FLATTENS out of a containing
            // class (K4os's `LL.tableType_t`), which then resolve nowhere else in the crate. The IR is
            // authoritative for what exists, so export every type it actually emitted.
            exports.UnionWith(emittedTypes);
            exports.UnionWith(u.Module.Functions.Where(f => f.IsPublic && emitted.Contains(f.Name))
                .Select(f => f.Name));
            exports.UnionWith(u.Module.Statics.Where(f => f.IsPublic && emitted.Contains(f.Name))
                .Select(f => f.Name));
            u.Exports.Clear();
            u.Exports.AddRange(exports.Order(StringComparer.Ordinal));
        }

        foreach (var collision in sources
                     .Where(source => !source.Threw)
                     .SelectMany(source => source.Module.Structs.Select(structure => (source, Name: structure.Name))
                         .Concat(source.Module.Enums.Select(enumType => (source, Name: enumType.Name)))
                         .Concat(source.Module.Traits.Select(trait => (source, Name: trait.Name)))
                         .Concat(source.Module.Functions.Select(function => (source, Name: function.Name)))
                         .Concat(source.Module.Statics.Select(field => (source, Name: field.Name))))
                     .GroupBy(item => item.Name, StringComparer.Ordinal)
                     .Where(group => group.Select(item => item.source).Distinct().Count() > 1))
        {
            var locations = collision.Select(item =>
                    $"{Path.GetFileName(item.source.Tree.FilePath)}:{string.Join(".", item.source.Namespace)}")
                .Distinct(StringComparer.Ordinal)
                .ToList();
            foreach (var unit in collision.Select(item => item.source).Distinct())
                unit.Notes.Add(
                    $"crate: generated name collision `{collision.Key}` across {string.Join(", ", locations)}");
        }

        // ---- Emit. ----
        // Synthesized BCL enums (referenced but source-less, e.g. JsonValueKind) go once into the
        // prelude, unless a converted user type already owns that name (avoids a prelude collision).
        var userTypeNames = sources.SelectMany(s => s.Exports).ToHashSet(StringComparer.Ordinal);
        var preludeItems = synthEnums.Values
            .Where(e => !userTypeNames.Contains(e.Name))
            .Select(RenderSynthesizedEnum)
            .ToList();

        // The crate-wide error type for exception-based `Result` lowering (only when something throws).
        if (errorVariants.Count > 0)
            preludeItems.Add(RenderErrorEnum(errorVariants));

        if (singleFile)
            EmitSingleFile(outputDir, sources, preludeItems);
        else
            EmitCrate(outputDir, sources, tests, preludeItems);

        var report = ReportWriter.Build(
            sources, tests, portedTests, skippedTests, singleFile, compileErrors, inputWarnings);
        File.WriteAllText(Path.Combine(outputDir, "report.md"), report);
        var jsonReport = ReportWriter.BuildJson(
            sources, tests, portedTests, skippedTests, singleFile, analysisFailed, compileErrors, inputWarnings);
        File.WriteAllText(Path.Combine(outputDir, "report.json"), jsonReport);

        Console.WriteLine($"  source files    : {sources.Count}");
        Console.WriteLine($"  tests converted : {portedTests}"
                          + (skippedTests > 0 ? $" ({skippedTests} skipped)" : string.Empty));
        Console.WriteLine($"  gaps            : {sources.Sum(s => s.Notes.Count)} construct(s) unmapped");
        Console.WriteLine($"  warnings        : {sources.Sum(s => s.Warnings.Count)} place(s) may behave differently");
        Console.WriteLine($"  output          : {displayedOutputDir}");
        Console.WriteLine($"  report          : {Path.Combine(displayedOutputDir, "report.md")}");
        if (!singleFile)
        {
            Console.WriteLine();
            Console.WriteLine(
                $"Next: cd {displayedOutputDir} && cargo build"
                + (portedTests > 0 ? "   (or: cargo test)" : string.Empty));
        }

        return analysisFailed ? 2 : 0;
    }

    // After `Result` lowering, an inherent method may have become fallible (`ReturnType` is now a
    // `ResultType`). Its interface forwarding stub and the trait method it satisfies must match, or the
    // `impl Trait for T` fails to type-check (E0308: the stub returns `Result<T>` where the trait says
    // `T`). Propagate the `Result` wrapper to (a) each `IrInterfaceImpl` method whose inherent method is
    // fallible, and (b) the corresponding trait declaration's method — keyed by (trait, method) name.
    private static void PropagateFallibilityToInterfaces(IReadOnlyList<IrModule> modules)
    {
        // (trait name, method name) pairs whose implementation became fallible.
        var fallibleTraitMethods = new HashSet<(string, string)>();

        foreach (var m in modules)
            foreach (var st in m.Structs)
                foreach (var im in st.InterfaceImpls)
                    foreach (var method in im.Methods)
                    {
                        var inherent = st.Methods.FirstOrDefault(f => f.Name == method.Name);
                        if (inherent?.ReturnType is ResultType)
                            fallibleTraitMethods.Add((im.TraitName, method.Name));
                    }

        if (fallibleTraitMethods.Count == 0) return;

        // Every implementation of a now-fallible trait method must return `Result` to match the trait —
        // including a SIBLING impl whose own method never throws (its forwarding stub is wrapped in `Ok`
        // at render time). Update each impl method's return type.
        foreach (var m in modules)
            foreach (var st in m.Structs)
                for (var ii = 0; ii < st.InterfaceImpls.Count; ii++)
                {
                    var im = st.InterfaceImpls[ii];
                    var methods = im.Methods.ToList();
                    var changed = false;
                    for (var j = 0; j < methods.Count; j++)
                        if (methods[j].ReturnType is not ResultType
                            && fallibleTraitMethods.Contains((im.TraitName, methods[j].Name)))
                        {
                            methods[j] = methods[j] with { ReturnType = new ResultType(methods[j].ReturnType) };
                            changed = true;
                        }

                    if (changed) st.InterfaceImpls[ii] = im with { Methods = methods };
                }

        // And the trait declaration's method signatures.
        foreach (var m in modules)
            for (var ti = 0; ti < m.Traits.Count; ti++)
            {
                var tr = m.Traits[ti];
                var methods = tr.Methods.ToList();
                var changed = false;
                for (var j = 0; j < methods.Count; j++)
                    if (methods[j].ReturnType is not ResultType
                        && fallibleTraitMethods.Contains((tr.Name, methods[j].Name)))
                    {
                        methods[j] = methods[j] with { ReturnType = new ResultType(methods[j].ReturnType) };
                        changed = true;
                    }

                if (changed) m.Traits[ti] = tr with { Methods = methods };
            }
    }

    private static string SafeRender(ConvUnit u)
    {
        if (u.Threw) return $"// The transpiler could not lower this file.\n";
        try
        {
            var rust = RustCodeGen.Render(u.Module);
            NoteUnmappedTypesReaching(u, rust);
            return rust;
        }
        catch (Exception ex)
        {
            // Record WHERE it failed: a bare exception name loses a whole file with no way to find the
            // codegen bug behind it. Prefer the innermost frame in OUR code over the BCL frame on top.
            var frames = ex.StackTrace?.Split('\n').Select(f => f.Trim()) ?? Enumerable.Empty<string>();
            var frame = frames.FirstOrDefault(f => f.Contains("cs2r.", StringComparison.Ordinal))
                        ?? frames.FirstOrDefault() ?? string.Empty;
            u.Notes.Add($"file: could not render ({ex.GetType().Name}: {frame})");
            return $"// The transpiler could not render this file ({ex.GetType().Name}).\n";
        }
    }

    // A type the crate doesn't declare is only a gap once its name actually reaches the emitted Rust:
    // the lowerer also sees external types in positions that are fully mapped away (`Array.Copy`'s
    // `Array` receiver). The body is tokenised into identifiers ONCE and probed per candidate, so this
    // stays linear in the rendered size rather than re-scanning it for every candidate.
    private static void NoteUnmappedTypesReaching(ConvUnit u, string rust)
    {
        if (u.UnmappedTypeCandidates.Count == 0) return;

        var identifiers = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < rust.Length;)
        {
            if (!char.IsLetter(rust[i]) && rust[i] != '_') { i++; continue; }

            var start = i;
            while (i < rust.Length && (char.IsLetterOrDigit(rust[i]) || rust[i] == '_')) i++;
            identifiers.Add(rust[start..i]);
        }

        foreach (var name in u.UnmappedTypeCandidates.OrderBy(n => n, StringComparer.Ordinal))
            if (identifiers.Contains(name))
                u.Notes.Add($"unmapped type: `{name}`");
    }

    // A single .cs -> a single .rs (best effort). Standalone file, so prepend the common std imports
    // the generated code may reference; richer BCL shims are only available in the folder/crate mode.
    private static void EmitSingleFile(string outputDir, List<ConvUnit> sources,
        IReadOnlyList<string> preludeItems)
    {
        var stem = sources.Count > 0
            ? Naming.ToSnake(Path.GetFileNameWithoutExtension(sources[0].Tree.FilePath))
            : "output";
        var body = "// Generated from C# by the transpiler.\n" +
                   "#![allow(unused_imports, unused_variables, dead_code)]\n" +
                   "use std::cell::RefCell;\nuse std::collections::{HashMap, HashSet, VecDeque};\n" +
                   "use std::rc::Rc;\nuse std::sync::{Arc, LazyLock, Mutex};\n\n" +
                   string.Concat(preludeItems.Select(item => item + "\n\n")) +
                   string.Join("\n", sources.Select(s => s.Body));
        var entries = sources.SelectMany(s => s.Module.Functions).Where(f =>
            f.Symbol is
            {
                Name: "Main", IsStatic: true, Arity: 0,
                Parameters.Length: 0 or 1, ContainingType.Arity: 0,
                ReturnType.SpecialType: SpecialType.System_Void or SpecialType.System_Int32
            } main
            && (main.Parameters.Length == 0
                || main.Parameters[0].Type is IArrayTypeSymbol
                {
                    Rank: 1,
                    ElementType.SpecialType: SpecialType.System_String
                })).ToList();
        if (entries is [var entry])
        {
            var argument = entry.Params.Count == 0
                ? string.Empty
                : "std::env::args().skip(1).collect::<Vec<String>>()";
            if (entry.Params.Count == 1)
                argument = entry.Params[0].Strategy switch
                {
                    OwnershipStrategy.Ref => $"&({argument})",
                    OwnershipStrategy.RefMut => $"&mut ({argument})",
                    _ => argument
                };
            var call = $"{entry.Name}({argument})";
            var returnsCode = entry.Symbol!.ReturnType.SpecialType == SpecialType.System_Int32;
            body += entry.ReturnType is ResultType
                ? $"\nfn main() {{\n    match {call} {{\n" +
                  $"        Ok({(returnsCode ? "code" : "_")}) => {(returnsCode ? "std::process::exit(code)" : "{}")},\n" +
                  "        Err(error) => {\n" +
                  "            eprintln!(\"Unhandled exception: {error:?}\");\n" +
                  "            std::process::exit(1);\n        }\n    }\n}\n"
                : $"\nfn main() {{ {(returnsCode ? $"std::process::exit({call})" : call)}; }}\n";
        }
        File.WriteAllText(Path.Combine(outputDir, $"{stem}.rs"), body);
    }

    private static void EmitCrate(string outputDir, List<ConvUnit> sources, List<ConvUnit> tests,
        IReadOnlyList<string> preludeItems)
    {
        var files = new List<FileUnit>();
        foreach (var u in sources)
            files.Add(new FileUnit(u.ModName, new List<string>(), u.Body, false, u.Exports, u.Namespace));

        // Tests go in flat modules resolving cross-refs through the prelude glob (empty namespace).
        foreach (var u in tests.Where(u => u.Module.Functions.Count > 0))
            files.Add(new FileUnit(u.ModName, new List<string>(), u.Body, true, new List<string>(),
                new List<string>()));

        StructuredCrate.Write(outputDir, "converted", files, preludeItems);
    }

    // A synthesized BCL enum -> a faithful C-like Rust enum (Copy + PartialEq for `==`/`switch`).
    private static string RenderSynthesizedEnum(IrEnum e) =>
        "#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]\n" +
        $"pub enum {e.Name} {{ {string.Join(", ", e.Variants.Select(v => v.Name))} }}";

    // The crate-wide exception type. Each C# exception maps to a variant carrying its message string;
    // `Result<T>` aliases `std::result::Result<T, Error>` so a fallible `fn` reads `-> Result<T>`.
    private static string RenderErrorEnum(IReadOnlyCollection<string> variants)
    {
        var arms = string.Join("\n", variants.Select(v => $"    {v}(String),"));
        return "#[derive(Debug, Clone)]\n" +
               $"pub enum Error {{\n{arms}\n}}\n" +
               "pub type Result<T> = std::result::Result<T, Error>;";
    }

    // Whole-program scan for object-downcast pairs: for each `x is IFace` / `x as IFace` where the
    // scrutinee and target are both corpus non-generic interfaces, record source -> target so the
    // source interface's trait can declare an `as_iface` cross-cast method.
    private static Dictionary<INamedTypeSymbol, HashSet<INamedTypeSymbol>> CollectDowncastPairs(
        CSharpCompilation compilation, IReadOnlyList<SyntaxTree> trees)
    {
        var pairs = new Dictionary<INamedTypeSymbol, HashSet<INamedTypeSymbol>>(SymbolEqualityComparer.Default);

        void AddPair(SemanticModel model, ExpressionSyntax scrut, TypeSyntax? targetSyntax)
        {
            if (targetSyntax is null
                || model.GetTypeInfo(targetSyntax).Type is not INamedTypeSymbol
                    { TypeKind: TypeKind.Interface, IsGenericType: false, DeclaringSyntaxReferences.Length: > 0 } target
                || model.GetTypeInfo(scrut).Type is not INamedTypeSymbol
                    { TypeKind: TypeKind.Interface, IsGenericType: false, DeclaringSyntaxReferences.Length: > 0 } source
                || SymbolEqualityComparer.Default.Equals(source, target))
                return;

            if (!pairs.TryGetValue(source, out var set))
                pairs[source] = set = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            set.Add(target);
        }

        foreach (var tree in trees)
        {
            if (tree.FilePath == "_GlobalUsings.cs") continue;
            var model = compilation.GetSemanticModel(tree);
            var root = tree.GetRoot();

            foreach (var isExpr in root.DescendantNodes().OfType<IsPatternExpressionSyntax>())
                AddPair(model, isExpr.Expression, isExpr.Pattern switch
                {
                    DeclarationPatternSyntax dp => dp.Type,
                    TypePatternSyntax tp => tp.Type,
                    _ => null
                });

            foreach (var asExpr in root.DescendantNodes().OfType<BinaryExpressionSyntax>()
                         .Where(b => b.IsKind(SyntaxKind.AsExpression)))
                AddPair(model, asExpr.Left, asExpr.Right as TypeSyntax);
        }

        return pairs;
    }

    internal static bool IsPureTestFile(SyntaxTree tree)
    {
        var types = tree.GetRoot().DescendantNodes().OfType<BaseTypeDeclarationSyntax>().ToList();
        return types.Count > 0
               && types.All(type => type is TypeDeclarationSyntax declaration
                   && declaration.Members.OfType<MethodDeclarationSyntax>().Any(Translate.IsTestMethod)
                   && !declaration.Members.OfType<MethodDeclarationSyntax>().Any(method =>
                       !Translate.IsTestMethod(method) && !Translate.IsFixtureLifecycleMethod(method))
                   && !declaration.Members.Any(member => member is PropertyDeclarationSyntax
                                                              or EventDeclarationSyntax
                                                              or DelegateDeclarationSyntax
                                                              or BaseTypeDeclarationSyntax));
    }

    private static bool UsesUnsupportedFixtureMethod(
        MethodDeclarationSyntax test,
        TypeDeclarationSyntax fixture,
        SemanticModel model)
    {
        var fixtureSymbol = model.GetDeclaredSymbol(fixture);
        if (fixtureSymbol is null) return false;

        return test.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Select(invocation => model.GetSymbolInfo(invocation).Symbol as IMethodSymbol)
            .Any(method => method is not null
                && SymbolEqualityComparer.Default.Equals(method.ContainingType, fixtureSymbol)
                && method.DeclaringSyntaxReferences.Length > 0);
    }
}

/// <summary>A source or test file as it moves through conversion.</summary>
internal sealed class ConvUnit
{
    public ConvUnit(SyntaxTree tree, string modName, IrModule module, List<string> notes, List<string> ns,
        List<string> exports, bool isTest, bool threw, int testCount)
    {
        Tree = tree;
        ModName = modName;
        Module = module;
        Notes = notes;
        Namespace = ns;
        Exports = exports;
        IsTest = isTest;
        Threw = threw;
        TestCount = testCount;
    }

    public SyntaxTree Tree { get; }
    public string ModName { get; }
    public IrModule Module { get; }
    public List<string> Notes { get; }
    public List<string> Namespace { get; }
    public List<string> Exports { get; }
    public bool IsTest { get; }
    public bool Threw { get; }
    public int TestCount { get; }
    public string Body { get; set; } = string.Empty;

    /// <summary>Code that converted but may behave differently from the C#, unlike <see cref="Notes"/>,
    /// which are constructs with no translation.</summary>
    public List<string> Warnings { get; init; } = new();

    /// <summary>External type names this file referenced that the crate does not declare. Promoted to
    /// <see cref="Notes"/> once rendering confirms the name actually reached the output.</summary>
    public HashSet<string> UnmappedTypeCandidates { get; set; } = new(StringComparer.Ordinal);
}
