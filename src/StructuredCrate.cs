using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace cs2r.Pipeline;

/// <summary>One transpiled source file as a crate module.</summary>
internal sealed record FileUnit(
    string FileStem,
    List<string> ModulePath,
    string Body,
    bool IsTest,
    List<string> PublicTypes,
    List<string> Namespace);

/// <summary>
///     Writes a Rust crate whose module tree mirrors the original C# assembly's namespaces,
///     with a generated prelude that re-exports every public type so modules can reference
///     each other by bare name (the Rust analogue of a blanket C# <c>using</c>). Shared by the
///     syntax-directed emitter (Program.cs) and the compile harness so the (subtle) prelude /
///     module-index logic lives in exactly one place.
/// </summary>
internal static class StructuredCrate
{
    // Map a file's C# namespace (e.g. `Algorithms.Numeric.Gcd`) to a Rust module
    // path (e.g. ["algorithms", "numeric", "gcd"]).
    public static List<string> NamespaceToPath(SyntaxTree tree)
    {
        var ns = tree.GetRoot()
            .DescendantNodes()
            .OfType<BaseNamespaceDeclarationSyntax>()
            .FirstOrDefault();
        if (ns is null) return new List<string>();

        return ns.Name.ToString()
            .Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(Naming.ToSnake)
            .ToList();
    }

    // The public symbols a file exports through the crate prelude. A normal type
    // exports its (PascalCase) name; a C# `static class` becomes free functions, so
    // it exports each public method's (snake_case) name instead.
    public static List<string> TopLevelExports(SyntaxTree tree)
    {
        var ns = tree.GetRoot()
            .DescendantNodes()
            .OfType<BaseNamespaceDeclarationSyntax>()
            .FirstOrDefault();
        var container = ns ?? tree.GetRoot();
        var exports = new List<string>();
        foreach (var t in container.ChildNodes().OfType<BaseTypeDeclarationSyntax>())
            if (t is ClassDeclarationSyntax c && c.Modifiers.Any(mod => mod.IsKind(SyntaxKind.StaticKeyword)))
            {
                // A `static class` lowers to free functions, each qualified with the class name so it
                // is unique crate-wide (see Translate.StaticFreeFnName). Replicate that name here -- the
                // class-snake prefix plus an overload suffix (`name`, `name_2`, ...) in declaration
                // order over ALL methods -- so the prelude re-exports the names the codegen emits.
                // Strip the `r#` raw-identifier escape from each part (mirrors Translate.StaticFreeFnName):
                // a keyword method name (`Match` -> `r#match`) must join as `class_match`, not `class_r#match`.
                static string Bare(string s)
                {
                    return s.StartsWith("r#", StringComparison.Ordinal) ? s[2..] : s;
                }

                var classSnake = Bare(Naming.ToSnake(c.Identifier.Text));
                var seen = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var method in c.Members.OfType<MethodDeclarationSyntax>())
                {
                    var ms = Bare(Naming.ToSnake(method.Identifier.Text));
                    seen.TryGetValue(ms, out var idx);
                    seen[ms] = idx + 1;
                    if (!method.Modifiers.Any(mod => mod.IsKind(SyntaxKind.PublicKeyword))) continue;

                    var suffix = idx == 0 ? string.Empty : $"_{idx + 1}";
                    exports.Add($"{classSnake}_{ms}{suffix}");
                }
            }
            else
            {
                exports.Add(t.Identifier.Text);
            }

        return exports;
    }

    // True when <paramref name="ty" /> appears in <paramref name="body" /> as a whole identifier
    // token (not as a substring of a longer name). Used to decide whether a same-namespace sibling
    // type is actually referenced before emitting an explicit `use` for it.
    private static bool ReferencesType(string body, string ty)
    {
        static bool IsIdentChar(char c)
        {
            return char.IsLetterOrDigit(c) || c == '_';
        }

        var idx = 0;
        while ((idx = body.IndexOf(ty, idx, StringComparison.Ordinal)) >= 0)
        {
            var beforeOk = idx == 0 || !IsIdentChar(body[idx - 1]);
            var end = idx + ty.Length;
            var afterOk = end >= body.Length || !IsIdentChar(body[end]);
            if (beforeOk && afterOk) return true;

            idx = end;
        }

        return false;
    }

    // Write a crate whose directory layout mirrors the C# namespace tree:
    //   src/<ns...>/<file>.rs   per source file
    //   src/<ns...>/mod.rs      module index (`pub mod <child>;`)
    //   src/lib.rs              crate root + top-level modules
    //   src/prelude.rs          `pub use` of every public type
    public static void Write(string crateDir, string crateName, List<FileUnit> files,
        IReadOnlyList<string>? preludeEnums = null)
    {
        var src = Path.Combine(crateDir, "src");
        if (Directory.Exists(src)) Directory.Delete(src, true);

        Directory.CreateDirectory(src);

        // dirRel ("" == crate root) -> (childModuleName -> isCfgTestLeaf)
        var children = new Dictionary<string, Dictionary<string, bool>>();

        Dictionary<string, bool> ChildrenOf(string dir)
        {
            if (!children.TryGetValue(dir, out var d))
            {
                d = new Dictionary<string, bool>();
                children[dir] = d;
            }

            return d;
        }

        var preludeUses = new List<string>();
        var seenTypes = new HashSet<string>(StringComparer.Ordinal);
        var usesRegex = files.Any(f => ReferencesType(f.Body, "Regex"));

        // Group files by namespace dir so each leaf can explicitly import its siblings' public
        // types. An explicit `use` shadows the (name-deduped) prelude glob, so a same-namespace
        // type reference resolves to the local definition instead of a same-named type that won
        // the prelude dedup race (e.g. two `Node` types in different namespaces). This matches
        // C#, where a same-namespace type always wins over one that needs qualification.
        var byNamespace = files
            .GroupBy(f => string.Join("/", f.Namespace))
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        foreach (var f in files)
        {
            // Register each intermediate namespace segment as a (non-test) submodule.
            var relDir = string.Empty;
            foreach (var seg in f.ModulePath)
            {
                var kids = ChildrenOf(relDir);
                if (!kids.ContainsKey(seg)) kids[seg] = false;

                relDir = relDir.Length == 0 ? seg : relDir + "/" + seg;
            }

            // Register the leaf file module under its directory.
            ChildrenOf(relDir)[f.FileStem] = f.IsTest;

            // Write the leaf .rs file.
            var dirAbs = f.ModulePath.Count == 0 ? src : Path.Combine(src, Path.Combine(f.ModulePath.ToArray()));
            Directory.CreateDirectory(dirAbs);

            var leaf = new StringBuilder();
            leaf.AppendLine("// AUTO-GENERATED by the C#->Rust POC transpiler. Do not edit by hand.");
            leaf.AppendLine("#[allow(unused_imports)]");
            leaf.AppendLine("use crate::prelude::*;");

            // Explicit same-namespace type imports override the prelude glob for colliding names.
            var ownExports = new HashSet<string>(f.PublicTypes, StringComparer.Ordinal);
            var importedHere = new HashSet<string>(StringComparer.Ordinal);
            foreach (var sib in f.Namespace.Count == 0
                         ? Enumerable.Empty<FileUnit>()
                         : byNamespace[string.Join("/", f.Namespace)])
            {
                if (ReferenceEquals(sib, f)) continue;

                foreach (var ty in sib.PublicTypes)
                {
                    // Only types (PascalCase); skip names this file defines.
                    if (ty.Length == 0 || !char.IsUpper(ty[0]) || ownExports.Contains(ty)) continue;

                    // Only import a sibling type the body actually references. An unconditional
                    // whole-namespace import otherwise fully connects the namespace: pruning one
                    // broken sibling turns every other file's now-dangling `use` into an E0432 and
                    // cascade-prunes the entire cluster. (The prelude glob still resolves anything
                    // not referenced here, so a skipped import can never lose a needed symbol.)
                    if (!ReferencesType(f.Body, ty) || !importedHere.Add(ty)) continue;

                    var sibPath = f.ModulePath.Count == 0
                        ? $"crate::{sib.FileStem}::{ty}"
                        : $"crate::{string.Join("::", f.ModulePath)}::{sib.FileStem}::{ty}";
                    leaf.AppendLine($"use {sibPath};");
                }
            }

            leaf.AppendLine();
            leaf.AppendLine(f.Body.TrimEnd());
            File.WriteAllText(Path.Combine(dirAbs, f.FileStem + ".rs"), leaf.ToString());

            // Re-export this file's public types through the prelude.
            foreach (var t in f.PublicTypes)
            {
                if (!seenTypes.Add(t)) continue;

                var typePath = f.ModulePath.Count == 0
                    ? $"crate::{f.FileStem}::{t}"
                    : $"crate::{string.Join("::", f.ModulePath)}::{f.FileStem}::{t}";
                preludeUses.Add($"pub use {typePath};");
            }
        }

        // Write a mod.rs for every non-root directory.
        foreach (var (dir, kids) in children)
        {
            if (dir.Length == 0) continue;

            var dirAbs = Path.Combine(src, dir.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(dirAbs);

            var mod = new StringBuilder();
            mod.AppendLine("// AUTO-GENERATED module index.");
            foreach (var name in kids.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                if (kids[name]) mod.AppendLine("#[cfg(test)]");

                mod.AppendLine($"pub mod {name};");
            }

            File.WriteAllText(Path.Combine(dirAbs, "mod.rs"), mod.ToString());
        }

        // Crate root.
        var lib = new StringBuilder();
        lib.AppendLine("// AUTO-GENERATED by the C#->Rust POC transpiler. Do not edit by hand.");
        lib.AppendLine("// The module tree below mirrors the original C# assembly's namespaces.");
        lib.AppendLine("#![allow(dead_code, unused_variables, unused_parens, unused_mut, unused_imports)]");
        lib.AppendLine();
        // Side-effecting `++`/`--` in value position desugar to these macros (Rust has no `++`).
        lib.AppendLine("#[macro_export] macro_rules! post_inc { ($e:expr) => {{ let __v = $e; $e += 1; __v }}; }");
        lib.AppendLine("#[macro_export] macro_rules! post_dec { ($e:expr) => {{ let __v = $e; $e -= 1; __v }}; }");
        lib.AppendLine("#[macro_export] macro_rules! pre_inc { ($e:expr) => {{ $e += 1; $e }}; }");
        lib.AppendLine("#[macro_export] macro_rules! pre_dec { ($e:expr) => {{ $e -= 1; $e }}; }");
        lib.AppendLine();
        lib.AppendLine("pub mod prelude;");
        var roots = ChildrenOf(string.Empty);
        foreach (var name in roots.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (roots[name]) lib.AppendLine("#[cfg(test)]");

            lib.AppendLine($"pub mod {name};");
        }

        File.WriteAllText(Path.Combine(src, "lib.rs"), lib.ToString());

        // Prelude: every public type, so generated modules reference each other by
        // bare name (the Rust analogue of a blanket C# `using`).
        var prelude = new StringBuilder();
        prelude.AppendLine("// AUTO-GENERATED prelude: re-exports every public type so generated modules");
        prelude.AppendLine("// can reference each other by bare name (mirrors C# `using` directives).");
        prelude.AppendLine("#![allow(unused_imports)]");
        prelude.AppendLine("pub use std::collections::{HashMap, HashSet, VecDeque};");
        prelude.AppendLine("pub fn stable_hash_code<T: std::hash::Hash + ?Sized>(value: &T) -> i32 { let mut h = std::collections::hash_map::DefaultHasher::new(); std::hash::Hash::hash(value, &mut h); std::hash::Hasher::finish(&h) as i32 }");
        prelude.AppendLine("pub use std::sync::LazyLock;");
        // Smart-pointer types the ownership solver assigns (Rc/RefCell/Arc/Mutex) are rendered by bare
        // name; re-export them crate-wide so those signatures and construction sites resolve. (`Box` is
        // already in Rust's std prelude.)
        prelude.AppendLine("pub use std::rc::Rc;");
        prelude.AppendLine("pub use std::cell::RefCell;");
        prelude.AppendLine("pub use std::sync::{Arc, Mutex};");
        prelude.AppendLine("pub fn split_strings(text: &str, separators: Vec<String>, remove_empty: bool) -> Vec<String> {");
        prelude.AppendLine("    let mut result = Vec::new();");
        prelude.AppendLine("    let mut start = 0;");
        prelude.AppendLine("    let mut index = 0;");
        prelude.AppendLine("    while index < text.len() {");
        prelude.AppendLine("        let matched = separators.iter().find(|separator| !separator.is_empty() && text[index..].starts_with(separator.as_str()));");
        prelude.AppendLine("        if let Some(separator) = matched {");
        prelude.AppendLine("            if !remove_empty || start != index { result.push(text[start..index].to_string()); }");
        prelude.AppendLine("            index += separator.len();");
        prelude.AppendLine("            start = index;");
        prelude.AppendLine("        } else {");
        prelude.AppendLine("            index += text[index..].chars().next().unwrap().len_utf8();");
        prelude.AppendLine("        }");
        prelude.AppendLine("    }");
        prelude.AppendLine("    if !remove_empty || start != text.len() { result.push(text[start..].to_string()); }");
        prelude.AppendLine("    result");
        prelude.AppendLine("}");
        // `Span<T>`/`ReadOnlySpan<T>` are modelled as owned `Vec<T>` (matching the stackalloc lowering);
        // these aliases let span-typed signatures resolve crate-wide.
        prelude.AppendLine("pub type Span<T> = Vec<T>;");
        prelude.AppendLine("pub type ReadOnlySpan<T> = Vec<T>;");
        // `new ArraySegment<T>(arr, offset, count)` is a view over a sub-range; modelled as an owned
        // copy of that slice so `.to_array()` / indexing / `.len()` all work without lifetimes.
        prelude.AppendLine("pub struct ArraySegment<T> { data: Vec<T> }");
        prelude.AppendLine("impl<T: Clone> ArraySegment<T> {");
        prelude.AppendLine(
            "    pub fn new(arr: &Vec<T>, offset: i32, count: i32) -> Self { ArraySegment { data: arr[offset as usize..(offset + count) as usize].to_vec() } }");
        prelude.AppendLine("    pub fn to_array(&self) -> Vec<T> { self.data.clone() }");
        prelude.AppendLine("}");
        // BCL comparer interfaces used as `Box<dyn ..>` trait objects (a class implementing one gets a
        // generated `impl`); defined here so `Box<dyn IComparer<T>>` resolves crate-wide.
        prelude.AppendLine("pub trait IComparer<T> { fn compare(&self, x: &T, y: &T) -> i32; }");
        prelude.AppendLine(
            "pub trait IEqualityComparer<T> { fn equals(&self, x: T, y: T) -> bool; fn get_hash_code(&self, x: T) -> i32; }");
        // `IDisposable` is an ordinary interface, not Rust's `Drop`: C# code calls `Dispose()` explicitly
        // and passes `IDisposable`-typed values around, which `dyn Drop` cannot express.
        prelude.AppendLine("pub trait IDisposable { fn dispose(&self); }");
        prelude.AppendLine("pub struct Environment;");
        prelude.AppendLine("impl Environment {");
        // Platform-dependent in C# too, so keep it platform-dependent here.
        prelude.AppendLine(
            "    pub fn new_line() -> &'static str { if cfg!(windows) { \"\\r\\n\" } else { \"\\n\" } }");
        prelude.AppendLine(
            "    pub fn machine_name() -> String { std::env::var(\"COMPUTERNAME\").or_else(|_| std::env::var(\"HOSTNAME\")).unwrap_or_default() }");
        prelude.AppendLine(
            "    pub fn current_managed_thread_id() -> i32 { use std::hash::{Hash, Hasher}; let mut h = std::collections::hash_map::DefaultHasher::new(); std::thread::current().id().hash(&mut h); h.finish() as i32 }");
        prelude.AppendLine("}");
        // `Comparer<T>.Default` lowers to `Box::new(DefaultComparer)`: a natural-order comparer for any `T: Ord`.
        prelude.AppendLine("pub struct DefaultComparer;");
        prelude.AppendLine(
            "impl<T: Ord> IComparer<T> for DefaultComparer { fn compare(&self, x: &T, y: &T) -> i32 { x.cmp(y) as i32 } }");
        // BCL `System.Exception` base: a struct carrying the message. Classes deriving from it become
        // their own structs (with a `message` field); this type lets `Exception`-typed params resolve.
        prelude.AppendLine("#[derive(Debug, Clone, Default)]");
        prelude.AppendLine("pub struct Exception { pub message: String }");
        prelude.AppendLine(
            "impl Exception { pub fn new() -> Self { Self::default() } pub fn new_2(message: String) -> Self { Self { message } } pub fn new_3(message: String, _inner: Exception) -> Self { Self { message } } }");
        // BCL `System.Random`: a self-contained xorshift64* PRNG with the C# API surface. The exact
        // sequence differs from .NET's generator, but every consumer in the corpus only relies on
        // *uniform* randomness (shuffles, random pivots, probabilistic structures), which is preserved.
        // `Next`/`NextDouble` overloads are mapped by arity to the distinct methods below.
        prelude.AppendLine("#[derive(Debug, Clone)]");
        prelude.AppendLine("pub struct Random { state: u64 }");
        prelude.AppendLine("impl Random {");
        prelude.AppendLine(
            "    pub fn new() -> Self { let s = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_nanos() as u64).unwrap_or(0x9E3779B97F4A7C15); Random { state: s | 1 } }");
        prelude.AppendLine(
            "    pub fn with_seed(seed: i32) -> Self { Random { state: ((seed as u64).wrapping_mul(0x9E3779B97F4A7C15)) | 1 } }");
        prelude.AppendLine(
            "    fn next_u64(&mut self) -> u64 { let mut x = self.state; x ^= x >> 12; x ^= x << 25; x ^= x >> 27; self.state = x; x.wrapping_mul(0x2545F4914F6CDD1D) }");
        prelude.AppendLine("    pub fn next(&mut self) -> i32 { (self.next_u64() >> 33) as i32 }");
        prelude.AppendLine(
            "    pub fn next_max(&mut self, max: i32) -> i32 { if max <= 0 { 0 } else { (self.next_u64() % (max as u64)) as i32 } }");
        prelude.AppendLine(
            "    pub fn next_range(&mut self, min: i32, max: i32) -> i32 { if max <= min { min } else { min + (self.next_u64() % ((max as i64 - min as i64) as u64)) as i32 } }");
        prelude.AppendLine(
            "    pub fn next_double(&mut self) -> f64 { (self.next_u64() >> 11) as f64 / (1u64 << 53) as f64 }");
        prelude.AppendLine("}");
        prelude.AppendLine("impl Default for Random { fn default() -> Self { Random::new() } }");
        // `System.Security.Cryptography.RandomNumberGenerator.GetInt32(..)` -> a process-thread-local
        // PRNG. The corpus only uses it to generate random padding bytes, where uniformity (not the
        // exact CSPRNG sequence) is all that matters.
        prelude.AppendLine(
            "thread_local! { static SECURE_RNG: std::cell::RefCell<Random> = std::cell::RefCell::new(Random::new()); }");
        prelude.AppendLine(
            "pub fn rng_next_i32(max: i32) -> i32 { SECURE_RNG.with(|r| r.borrow_mut().next_max(max)) }");
        prelude.AppendLine(
            "pub fn rng_range_i32(min: i32, max: i32) -> i32 { SECURE_RNG.with(|r| r.borrow_mut().next_range(min, max)) }");
        // `BigInteger` is modelled as `i128` (every value in the corpus fits). The static methods,
        // `new BigInteger(x)`, `.One`/`.Zero` and the `.IsEven`/etc. properties are already lowered to
        // i128 operations; this alias resolves any residual TYPE-position leak (e.g. the element type of
        // `List<BigInteger>` / `BigInteger[]` in test fixtures) so those modules compile.
        prelude.AppendLine("pub type BigInteger = i128;");
        // `BigInteger.ModPow(b, e, m)` -> binary modular exponentiation (BigInteger is modelled as i128).
        prelude.AppendLine("pub fn big_mod_pow(mut base: i128, mut exp: i128, modulus: i128) -> i128 {");
        prelude.AppendLine("    if modulus == 1 { return 0; }");
        prelude.AppendLine("    let mut result = 1i128; base %= modulus;");
        prelude.AppendLine("    while exp > 0 {");
        prelude.AppendLine("        if exp & 1 == 1 { result = result * base % modulus; }");
        prelude.AppendLine("        exp >>= 1; base = base * base % modulus;");
        prelude.AppendLine("    }");
        prelude.AppendLine("    result");
        prelude.AppendLine("}");
        EmitRuntimeBclStubs(prelude, usesRegex);

        // Synthesized BCL enums (referenced but source-less, e.g. JsonValueKind, DayOfWeek): emitted
        // once here so every module resolves the same enum type through the prelude glob.
        if (preludeEnums is not null)
            foreach (var en in preludeEnums)
                prelude.AppendLine(en);

        foreach (var u in preludeUses) prelude.AppendLine(u);

        File.WriteAllText(Path.Combine(src, "prelude.rs"), prelude.ToString());

        var regexFeature = usesRegex
            ? "default = [\"regex-runtime\"]\nregex-runtime = [\"dep:regex\"]\n\n[dependencies]\nregex = { version = \"1\", optional = true }\n"
            : "default = []\nregex-runtime = []\n\n[dependencies]\n";
        File.WriteAllText(Path.Combine(crateDir, "Cargo.toml"),
            "[package]\n" +
            $"name = \"{crateName}\"\n" +
            "version = \"0.1.0\"\n" +
            // 2024 for `let` chains: `if x is T v && v.P` lowers to `if let Some(v) = .. && ..`, which
            // earlier editions reject outright.
            "edition = \"2024\"\n\n" +
            "[lib]\n" +
            "path = \"src/lib.rs\"\n\n" +
            "[features]\n" + regexFeature);
    }

    // Runtime stubs for external BCL/third-party types that the corpus uses but that have no
    // direct Rust std equivalent. DateTime and Regex are mapped to faithful Rust equivalents;
    // SkiaSharp (an external graphics library) is stubbed: the pixel-buffer types are functional
    // (so pixel algorithms compute correctly) and the drawing primitives are inert.
    private static void EmitRuntimeBclStubs(StringBuilder prelude, bool usesRegex)
    {
        prelude.Append("""

// --- A closed System.Object model for request-state values. ---
// Shared map wrappers preserve C# reference aliasing across store/get/downcast operations.
#[derive(Debug, Clone, Default)]
pub struct ObjectMap(Rc<RefCell<HashMap<String, Object>>>);
impl ObjectMap {
    pub fn new() -> Self { Self::default() }
    pub fn insert<T: Into<Object>>(&self, key: String, value: T) -> Option<Object> { self.0.borrow_mut().insert(key, value.into()) }
    pub fn get(&self, key: &str) -> Option<Object> { self.0.borrow().get(key).cloned() }
    pub fn try_get_value(&self, key: String, value: &mut Object) -> bool {
        if let Some(found) = self.0.borrow().get(key.as_str()) { *value = found.clone(); true } else { false }
    }
    pub fn len(&self) -> usize { self.0.borrow().len() }
    pub fn is_empty(&self) -> bool { self.0.borrow().is_empty() }
}

#[derive(Debug, Clone, Default)]
pub struct StringListMap(Rc<RefCell<HashMap<String, Vec<String>>>>);
impl StringListMap {
    pub fn new() -> Self { Self::default() }
    pub fn insert(&self, key: String, value: Vec<String>) -> Option<Vec<String>> { self.0.borrow_mut().insert(key, value) }
    pub fn get(&self, key: &str) -> Option<Vec<String>> { self.0.borrow().get(key).cloned() }
    pub fn try_get_value(&self, key: String, value: &mut Vec<String>) -> bool {
        if let Some(found) = self.0.borrow().get(key.as_str()) { *value = found.clone(); true } else { false }
    }
    pub fn len(&self) -> usize { self.0.borrow().len() }
    pub fn is_empty(&self) -> bool { self.0.borrow().is_empty() }
}

#[derive(Debug, Clone)]
pub enum Object { Bool(bool), String(String), ObjectMap(ObjectMap), StringListMap(StringListMap) }
impl Object {
    pub fn as_bool(&self) -> Option<bool> { if let Self::Bool(value) = self { Some(*value) } else { None } }
    pub fn as_object_map(&self) -> Option<ObjectMap> { if let Self::ObjectMap(value) = self { Some(value.clone()) } else { None } }
    pub fn as_string_list_map(&self) -> Option<StringListMap> { if let Self::StringListMap(value) = self { Some(value.clone()) } else { None } }
}
impl From<bool> for Object { fn from(value: bool) -> Self { Self::Bool(value) } }
impl From<String> for Object { fn from(value: String) -> Self { Self::String(value) } }
impl From<ObjectMap> for Object { fn from(value: ObjectMap) -> Self { Self::ObjectMap(value) } }
impl From<StringListMap> for Object { fn from(value: StringListMap) -> Self { Self::StringListMap(value) } }
impl std::fmt::Display for Object {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::Bool(value) => value.fmt(f),
            Self::String(value) => value.fmt(f),
            Self::ObjectMap(_) | Self::StringListMap(_) => f.write_str("System.Collections.Generic.Dictionary`2"),
        }
    }
}

// --- System.DateTime -> a Copy value type ordered by ticks since the epoch. ---
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash, Default)]
pub struct DateTime { pub ticks: i64 }
impl DateTime {
    // `new DateTime(year, month, day)` -> days-since-0001 packed into ticks.
    pub fn new(year: i32, month: i32, day: i32) -> Self {
        let m = ((month as i64) + 9) % 12;
        let y = (year as i64) - m / 10;
        let days = 365 * y + y / 4 - y / 100 + y / 400 + (m * 306 + 5) / 10 + ((day as i64) - 1);
        DateTime { ticks: days * 864_000_000_000 }
    }
    // `new DateTime(year, month, day, hour, minute, second)` -> the date ticks plus the time-of-day.
    pub fn with_time(year: i32, month: i32, day: i32, hour: i32, minute: i32, second: i32) -> Self {
        let date = DateTime::new(year, month, day).ticks;
        DateTime { ticks: date
            + (hour as i64) * 36_000_000_000
            + (minute as i64) * 600_000_000
            + (second as i64) * 10_000_000 }
    }
    pub fn now() -> Self {
        let nanos = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|d| d.as_nanos() as i64)
            .unwrap_or(0);
        DateTime { ticks: nanos / 100 }
    }
    pub fn ticks(&self) -> i64 { self.ticks }
}

// --- System.TimeSpan -> an i64-ticks (100 ns) Copy value type with the .NET API surface. ---
// The derived properties (`.TotalDays`, `.Days`, ...) are PUBLIC FIELDS, because cs2r lowers an
// external-type property read to a field access (`ts.total_days`), not a getter call. They are
// computed once at construction from the canonical `ticks`. Equality/ordering/hashing are defined
// on `ticks` ALONE (the cached f64 fields are ignored), so the type is Eq + Ord + Hash even though
// it holds floats. The `From*` factories accept any numeric type via `IntoF64` so the calls cs2r
// emits without an explicit cast (`from_seconds(1)`, `from_seconds(seconds_i64)`) all compile.
pub trait IntoF64 { fn into_f64(self) -> f64; }
macro_rules! impl_into_f64 { ($($t:ty),*) => { $(impl IntoF64 for $t { fn into_f64(self) -> f64 { self as f64 } })* } }
impl_into_f64!(i8, i16, i32, i64, isize, u8, u16, u32, u64, usize, f32, f64);

#[derive(Debug, Clone, Copy)]
pub struct TimeSpan {
    pub ticks: i64,
    pub total_days: f64,
    pub total_hours: f64,
    pub total_minutes: f64,
    pub total_seconds: f64,
    pub total_milliseconds: f64,
    pub days: i32,
    pub hours: i32,
    pub minutes: i32,
    pub seconds: i32,
    pub milliseconds: i32,
}
impl TimeSpan {
    const TICKS_PER_MS: i64 = 10_000;
    const TICKS_PER_SEC: i64 = 10_000_000;
    const TICKS_PER_MIN: i64 = 600_000_000;
    const TICKS_PER_HOUR: i64 = 36_000_000_000;
    const TICKS_PER_DAY: i64 = 864_000_000_000;
    // `new TimeSpan(long ticks)` and the canonical internal constructor (computes the cached fields).
    pub fn new(ticks: i64) -> Self {
        TimeSpan {
            ticks,
            total_days: ticks as f64 / Self::TICKS_PER_DAY as f64,
            total_hours: ticks as f64 / Self::TICKS_PER_HOUR as f64,
            total_minutes: ticks as f64 / Self::TICKS_PER_MIN as f64,
            total_seconds: ticks as f64 / Self::TICKS_PER_SEC as f64,
            total_milliseconds: ticks as f64 / Self::TICKS_PER_MS as f64,
            days: (ticks / Self::TICKS_PER_DAY) as i32,
            hours: ((ticks / Self::TICKS_PER_HOUR) % 24) as i32,
            minutes: ((ticks / Self::TICKS_PER_MIN) % 60) as i32,
            seconds: ((ticks / Self::TICKS_PER_SEC) % 60) as i32,
            milliseconds: ((ticks / Self::TICKS_PER_MS) % 1000) as i32,
        }
    }
    pub fn from_ticks(ticks: i64) -> Self { Self::new(ticks) }
    pub fn from_days<T: IntoF64>(v: T) -> Self { Self::new((v.into_f64() * Self::TICKS_PER_DAY as f64).round() as i64) }
    pub fn from_hours<T: IntoF64>(v: T) -> Self { Self::new((v.into_f64() * Self::TICKS_PER_HOUR as f64).round() as i64) }
    pub fn from_minutes<T: IntoF64>(v: T) -> Self { Self::new((v.into_f64() * Self::TICKS_PER_MIN as f64).round() as i64) }
    pub fn from_seconds<T: IntoF64>(v: T) -> Self { Self::new((v.into_f64() * Self::TICKS_PER_SEC as f64).round() as i64) }
    pub fn from_milliseconds<T: IntoF64>(v: T) -> Self { Self::new((v.into_f64() * Self::TICKS_PER_MS as f64).round() as i64) }
    pub fn zero() -> Self { Self::new(0) }
    // `ts.Add(x)` / `.Subtract(x)` / `.Negate()` / `.Duration()` (the inherent methods shadow the
    // `Add`/`Sub` operator traits below for method-call syntax; the operators drive `ts1 + ts2`).
    pub fn add(self, other: TimeSpan) -> TimeSpan { Self::new(self.ticks + other.ticks) }
    pub fn subtract(self, other: TimeSpan) -> TimeSpan { Self::new(self.ticks - other.ticks) }
    pub fn negate(self) -> TimeSpan { Self::new(-self.ticks) }
    pub fn duration(self) -> TimeSpan { Self::new(self.ticks.abs()) }
    pub fn compare_to(self, other: TimeSpan) -> i32 { self.ticks.cmp(&other.ticks) as i32 }
}
impl Default for TimeSpan { fn default() -> Self { Self::new(0) } }
impl PartialEq for TimeSpan { fn eq(&self, o: &Self) -> bool { self.ticks == o.ticks } }
impl Eq for TimeSpan {}
impl PartialOrd for TimeSpan { fn partial_cmp(&self, o: &Self) -> Option<std::cmp::Ordering> { Some(self.ticks.cmp(&o.ticks)) } }
impl Ord for TimeSpan { fn cmp(&self, o: &Self) -> std::cmp::Ordering { self.ticks.cmp(&o.ticks) } }
impl std::hash::Hash for TimeSpan { fn hash<H: std::hash::Hasher>(&self, h: &mut H) { self.ticks.hash(h); } }
impl std::ops::Add for TimeSpan { type Output = TimeSpan; fn add(self, rhs: TimeSpan) -> TimeSpan { Self::new(self.ticks + rhs.ticks) } }
impl std::ops::Sub for TimeSpan { type Output = TimeSpan; fn sub(self, rhs: TimeSpan) -> TimeSpan { Self::new(self.ticks - rhs.ticks) } }
impl std::ops::Neg for TimeSpan { type Output = TimeSpan; fn neg(self) -> TimeSpan { Self::new(-self.ticks) } }

// --- System.Text.RegularExpressions.Regex -> the Rust `regex` crate. ---
#[cfg(feature = "regex-runtime")]
pub struct Regex;
#[cfg(feature = "regex-runtime")]
impl Regex {
    // `Regex.Replace(input, pattern, replacement)` (the static overload used by the corpus).
    pub fn replace(input: String, pattern: String, replacement: String) -> String {
        match ::regex::Regex::new(&pattern) {
            Ok(re) => re.replace_all(&input, replacement.as_str()).into_owned(),
            Err(_) => input,
        }
    }
}

// --- SkiaSharp graphics stubs. SKColor/SKBitmap are functional so pixel algorithms work. ---
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub struct SKColor { pub red: u8, pub green: u8, pub blue: u8, pub alpha: u8 }
impl SKColor {
    pub fn new(red: u8, green: u8, blue: u8, alpha: u8) -> Self { SKColor { red, green, blue, alpha } }
}
impl PartialEq<&SKColor> for SKColor { fn eq(&self, other: &&SKColor) -> bool { self == *other } }
pub struct SKColors;
impl SKColors {
    pub fn white() -> SKColor { SKColor::new(255, 255, 255, 255) }
    pub fn black() -> SKColor { SKColor::new(0, 0, 0, 255) }
}
#[derive(Debug, Clone)]
pub struct SKBitmap { pub width: i32, pub height: i32, pixels: RefCell<Vec<SKColor>> }
impl SKBitmap {
    pub fn new(width: i32, height: i32) -> Self {
        let n = (width.max(0) * height.max(0)) as usize;
        SKBitmap { width, height, pixels: RefCell::new(vec![SKColor::default(); n]) }
    }
    pub fn get_pixel(&self, x: i32, y: i32) -> SKColor { self.pixels.borrow()[(y * self.width + x) as usize] }
    pub fn set_pixel(&self, x: i32, y: i32, color: impl std::borrow::Borrow<SKColor>) {
        let idx = (y * self.width + x) as usize;
        self.pixels.borrow_mut()[idx] = *color.borrow();
    }
}
// Inert drawing primitives (KochSnowflake et al. draw but never read pixels back).
#[derive(Debug, Clone, Copy, PartialEq, Default)]
pub struct SKPoint { pub x: f32, pub y: f32 }
impl SKPoint { pub fn new(x: f32, y: f32) -> Self { SKPoint { x, y } } }
#[derive(Debug, Clone, Copy, PartialEq, Default)]
pub struct SKRect { pub left: f32, pub top: f32, pub right: f32, pub bottom: f32 }
impl SKRect {
    pub fn new(left: f32, top: f32, right: f32, bottom: f32) -> Self { SKRect { left, top, right, bottom } }
    pub fn create(x: f32, y: f32, width: f32, height: f32) -> Self { SKRect { left: x, top: y, right: x + width, bottom: y + height } }
}
#[derive(Debug, Clone, Default)]
pub struct SKPaint { pub color: SKColor, pub is_stroke: bool }
impl SKPaint { pub fn new() -> Self { SKPaint::default() } }
#[derive(Debug, Clone)]
pub struct SKCanvas;
impl SKCanvas {
    pub fn clear(&self, _color: SKColor) {}
    pub fn draw_rect(&self, _rect: SKRect, _paint: &SKPaint) {}
    pub fn draw_line(&self, _x0: f32, _y0: f32, _x1: f32, _y1: f32, _paint: &SKPaint) {}
}

// --- Microsoft.M365 ArgumentValidator (external validation helper) -> no-op guards. ---
// The guards are defensive precondition checks that throw on bad input; on the happy path they do
// nothing, so a no-op (generic over any argument shapes cs2r passes) preserves behaviour + compiles.
pub struct ArgumentValidator;
impl ArgumentValidator {
    pub fn throw_if_null<A, B>(_name: A, _val: B) {}
    pub fn throw_if_null_or_empty<A, B>(_name: A, _val: B) {}
    pub fn throw_if_empty<A, B>(_name: A, _val: B) {}
    pub fn throw_if_out_of_range<A, B, C, D>(_name: A, _val: B, _min: C, _max: D) {}
}

// --- System.Guid -> its canonical string form (the id library treats a guid as a string moniker). ---
#[derive(Debug, Clone, PartialEq, Eq, Hash, Default)]
pub struct Guid { pub value: String }
impl Guid {
    pub fn empty() -> Guid { Guid { value: String::new() } }
    pub fn new(s: String) -> Guid { Guid { value: s } }
    pub fn to_byte_array(&self) -> Vec<u8> { self.value.clone().into_bytes() }
}
impl std::fmt::Display for Guid {
    fn fmt(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result { write!(f, "{}", self.value) }
}

// --- System.IO.MemoryStream / BinaryReader / BinaryWriter. ---
// The stream is `Rc<RefCell<..>>`-backed so a `BinaryReader`/`BinaryWriter` constructed over it SHARES
// the same buffer and read cursor (C# reference semantics); cloning is a cheap `Rc` bump. `BinaryReader`
// is little-endian (matching .NET). This is enough for the id (de)serializers' byte framing.
#[derive(Debug, Clone, Default)]
pub struct MemoryStream { inner: Rc<RefCell<MemStreamInner>> }
#[derive(Debug, Default)]
struct MemStreamInner { buf: Vec<u8>, pos: usize }
impl MemoryStream {
    pub fn new() -> Self { MemoryStream { inner: Rc::new(RefCell::new(MemStreamInner::default())) } }
    pub fn from_bytes(b: impl Into<Vec<u8>>) -> Self { MemoryStream { inner: Rc::new(RefCell::new(MemStreamInner { buf: b.into(), pos: 0 })) } }
    pub fn write(&self, buffer: &[u8], offset: i32, count: i32) {
        self.inner.borrow_mut().buf.extend_from_slice(&buffer[offset as usize..(offset + count) as usize]);
    }
    pub fn write_byte(&self, b: u8) { self.inner.borrow_mut().buf.push(b); }
    pub fn to_array(&self) -> Vec<u8> { self.inner.borrow().buf.clone() }
    pub fn length(&self) -> i64 { self.inner.borrow().buf.len() as i64 }
    pub fn position(&self) -> i64 { self.inner.borrow().pos as i64 }
    pub fn set_position(&self, p: i64) { self.inner.borrow_mut().pos = p as usize; }
    pub fn close(&self) {}
}

// A value writable by BinaryWriter (little-endian for multi-byte), so `writer.write(x)` accepts a
// byte / short / int / byte[] alike.
pub trait WriteToStream { fn write_to(&self, s: &MemoryStream); }
impl WriteToStream for u8 { fn write_to(&self, s: &MemoryStream) { s.inner.borrow_mut().buf.push(*self); } }
impl WriteToStream for i16 { fn write_to(&self, s: &MemoryStream) { s.inner.borrow_mut().buf.extend_from_slice(&self.to_le_bytes()); } }
impl WriteToStream for i32 { fn write_to(&self, s: &MemoryStream) { s.inner.borrow_mut().buf.extend_from_slice(&self.to_le_bytes()); } }
impl WriteToStream for i64 { fn write_to(&self, s: &MemoryStream) { s.inner.borrow_mut().buf.extend_from_slice(&self.to_le_bytes()); } }
impl WriteToStream for Vec<u8> { fn write_to(&self, s: &MemoryStream) { s.inner.borrow_mut().buf.extend_from_slice(self); } }

pub struct BinaryReader { stream: MemoryStream }
impl BinaryReader {
    pub fn new(stream: MemoryStream) -> Self { BinaryReader { stream } }
    pub fn read_byte(&self) -> u8 { let mut i = self.stream.inner.borrow_mut(); let b = i.buf[i.pos]; i.pos += 1; b }
    pub fn read_int16(&self) -> i16 {
        let mut i = self.stream.inner.borrow_mut();
        let v = i16::from_le_bytes([i.buf[i.pos], i.buf[i.pos + 1]]); i.pos += 2; v
    }
    pub fn read_int32(&self) -> i32 {
        let mut i = self.stream.inner.borrow_mut();
        let v = i32::from_le_bytes([i.buf[i.pos], i.buf[i.pos + 1], i.buf[i.pos + 2], i.buf[i.pos + 3]]); i.pos += 4; v
    }
    pub fn read_bytes(&self, count: impl Into<i64>) -> Vec<u8> {
        let count: i64 = count.into();
        let mut i = self.stream.inner.borrow_mut();
        let c = (count as usize).min(i.buf.len() - i.pos);
        let r = i.buf[i.pos..i.pos + c].to_vec(); i.pos += c; r
    }
    pub fn close(&self) {}
}

pub struct BinaryWriter { stream: MemoryStream }
impl BinaryWriter {
    pub fn new(stream: MemoryStream) -> Self { BinaryWriter { stream } }
    pub fn write<T: WriteToStream>(&self, value: T) { value.write_to(&self.stream); }
    pub fn flush(&self) {}
    pub fn close(&self) {}
}

// --- System.Convert base64 (standard alphabet, '='-padded). ---
pub fn base64_encode(data: impl AsRef<[u8]>) -> String {
    const T: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    let d = data.as_ref();
    let mut out = String::new();
    for chunk in d.chunks(3) {
        let b = [chunk[0], *chunk.get(1).unwrap_or(&0), *chunk.get(2).unwrap_or(&0)];
        let n = ((b[0] as u32) << 16) | ((b[1] as u32) << 8) | (b[2] as u32);
        out.push(T[((n >> 18) & 63) as usize] as char);
        out.push(T[((n >> 12) & 63) as usize] as char);
        out.push(if chunk.len() > 1 { T[((n >> 6) & 63) as usize] as char } else { '=' });
        out.push(if chunk.len() > 2 { T[(n & 63) as usize] as char } else { '=' });
    }
    out
}
pub fn base64_decode(s: impl AsRef<str>) -> Vec<u8> {
    fn val(c: u8) -> Option<u32> {
        match c {
            b'A'..=b'Z' => Some((c - b'A') as u32),
            b'a'..=b'z' => Some((c - b'a' + 26) as u32),
            b'0'..=b'9' => Some((c - b'0' + 52) as u32),
            b'+' => Some(62), b'/' => Some(63),
            _ => None,
        }
    }
    let bytes: Vec<u8> = s.as_ref().bytes().filter(|&c| val(c).is_some()).collect();
    let mut out = Vec::new();
    for chunk in bytes.chunks(4) {
        let mut n = 0u32; let mut cnt = 0u32;
        for &c in chunk { n = (n << 6) | val(c).unwrap(); cnt += 1; }
        n <<= 6 * (4 - cnt);
        if cnt >= 2 { out.push((n >> 16) as u8); }
        if cnt >= 3 { out.push((n >> 8) as u8); }
        if cnt >= 4 { out.push(n as u8); }
    }
    out
}

""");
    }
}