using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>
    /// DD-C0-R1 inventory sweep. Every effect-capable primitive call site in the projects a script
    /// run reaches (connectors, engine, core, gateway) must belong to a file the inventory enumerates and
    /// classifies, with the exact site count per pattern. A new direct effect, in a new file or an enumerated
    /// one, fails here until the design contract and <c>EffectRouteInventory.json</c> classify it.
    /// The sweep is a pattern search: it cannot see effects reached through reflection or runtime-loaded code.
    /// </summary>
    public sealed class EffectRouteInventorySweepTests
    {
        private const string ManifestRelativePath = "tests/ETL-SQL.Tests/Orchestration/Dispatch/EffectRouteInventory.json";

        [Fact]
        public void EveryEffectCapableCallSiteIsEnumeratedAndClassified()
        {
            var root = FindRepoRoot();
            var manifest = Manifest.Load(Path.Combine(root, ManifestRelativePath));
            var findings = Compare(manifest, Scan(Path.Combine(root, "src"), manifest));
            Assert.True(findings.Count == 0, "Effect route inventory drift:\n" + string.Join("\n", findings));
        }

        [Fact]
        public void EveryEnumeratedFileHasADefinedRouteWithARetryContract()
        {
            var manifest = Manifest.Load(Path.Combine(FindRepoRoot(), ManifestRelativePath));
            Assert.NotEmpty(manifest.Files);
            Assert.All(manifest.Files, f => Assert.True(manifest.Routes.ContainsKey(f.Value.Route), $"{f.Key}: route {f.Value.Route} is not defined"));
            Assert.All(manifest.Routes, r =>
            {
                Assert.False(string.IsNullOrWhiteSpace(r.Value.Retry), $"{r.Key} has no retry classification");
                Assert.False(string.IsNullOrWhiteSpace(r.Value.Ddc), $"{r.Key} has no durable dispatch disposition");
            });
        }

        /// <summary>
        /// Negative control: a direct effect added outside the enumerated sites, in a new file and in an enumerated
        /// file, is reported. Runs the same scanner over a copy of one enumerated file plus an injected one.
        /// </summary>
        [Fact]
        public void ADirectEffectOutsideTheEnumeratedSitesIsDetected()
        {
            var root = FindRepoRoot();
            var manifest = Manifest.Load(Path.Combine(root, ManifestRelativePath));
            var listed = manifest.Files.First(f => f.Key.StartsWith("ETL-SQL.Engine/", StringComparison.Ordinal)).Key;
            var temp = Path.Combine(Path.GetTempPath(), "etlsql-effect-sweep-" + Guid.NewGuid().ToString("N"));
            try
            {
                var copy = Path.Combine(temp, listed);
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(Path.Combine(root, "src", listed), copy);
                var narrowed = manifest with { Files = new Dictionary<string, ManifestFile>(StringComparer.Ordinal) { [listed] = manifest.Files[listed] } };
                Assert.Empty(Compare(narrowed, Scan(temp, narrowed)));

                File.AppendAllText(copy, "\n// injected\nclass Injected { void M() { System.IO.File.WriteAllText(\"x\", \"y\"); } }\n");
                // Archive writes name no filesystem primitive, so scan them separately.
                File.AppendAllText(copy, "class InjectedArchive { void M() { System.IO.Compression.ZipFile.Open(\"x\", System.IO.Compression.ZipArchiveMode.Create); } }\n");
                var injected = Path.Combine(temp, "ETL-SQL.Engine", "Handlers", "InjectedDirectEffect.cs");
                Directory.CreateDirectory(Path.GetDirectoryName(injected)!);
                File.WriteAllText(injected, "class D { async System.Threading.Tasks.Task M(System.Net.Http.HttpClient c) { await c.PostAsync(\"u\", null); } }");

                var findings = Compare(narrowed, Scan(temp, narrowed));
                Assert.Contains(findings, f => f.Contains("ETL-SQL.Engine/Handlers/InjectedDirectEffect.cs", StringComparison.Ordinal) && f.Contains("http", StringComparison.Ordinal));
                Assert.Contains(findings, f => f.Contains(listed, StringComparison.Ordinal) && f.Contains("filesystem", StringComparison.Ordinal));
                Assert.Contains(findings, f => f.Contains(listed, StringComparison.Ordinal) && f.Contains("archive", StringComparison.Ordinal));
            }
            finally
            {
                if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
            }
        }

        internal static Dictionary<string, Dictionary<string, int>> Scan(string sourceRoot, Manifest manifest)
        {
            var patterns = manifest.Patterns.ToDictionary(p => p.Key, p => new Regex(p.Value, RegexOptions.CultureInvariant));
            var result = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
            foreach (var project in manifest.Roots)
            {
                var dir = Path.Combine(sourceRoot, project);
                if (!Directory.Exists(dir)) continue;
                foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(sourceRoot, file).Replace('\\', '/');
                    if (rel.Split('/').Any(part => part is "obj" or "bin")) continue;
                    var text = File.ReadAllText(file);
                    var counts = patterns
                        .Select(p => (p.Key, Count: p.Value.Matches(text).Count))
                        .Where(p => p.Count > 0)
                        .ToDictionary(p => p.Key, p => p.Count, StringComparer.Ordinal);
                    if (counts.Count > 0) result[rel] = counts;
                }
            }

            return result;
        }

        internal static List<string> Compare(Manifest manifest, Dictionary<string, Dictionary<string, int>> scanned)
        {
            var findings = new List<string>();
            foreach (var (file, counts) in scanned.OrderBy(f => f.Key, StringComparer.Ordinal))
            {
                if (!manifest.Files.TryGetValue(file, out var listed))
                {
                    findings.Add($"UNENUMERATED {file}: {Describe(counts)}");
                    continue;
                }

                foreach (var key in counts.Keys.Union(listed.Sites.Keys).OrderBy(k => k, StringComparer.Ordinal))
                {
                    counts.TryGetValue(key, out var actual);
                    listed.Sites.TryGetValue(key, out var expected);
                    if (actual != expected) findings.Add($"CHANGED {file}: {key} {expected} -> {actual}");
                }
            }

            foreach (var file in manifest.Files.Keys.Where(f => !scanned.ContainsKey(f)).OrderBy(f => f, StringComparer.Ordinal))
            {
                findings.Add($"REMOVED {file}: enumerated sites no longer found");
            }

            return findings;
        }

        private static string Describe(Dictionary<string, int> counts) =>
            string.Join(", ", counts.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}={c.Value}"));

        private static string FindRepoRoot()
        {
            var current = AppDomain.CurrentDomain.BaseDirectory;
            while (current != null)
            {
                if (File.Exists(Path.Combine(current, "ETL-SQL.slnx"))) return current;
                current = Path.GetDirectoryName(current);
            }

            throw new DirectoryNotFoundException("Could not locate repository root containing ETL-SQL.slnx.");
        }

        internal sealed record ManifestFile(string Route, Dictionary<string, int> Sites);

        internal sealed record ManifestRoute(string What, string Retry, string Ddc);

        internal sealed record Manifest(
            IReadOnlyList<string> Roots,
            IReadOnlyDictionary<string, string> Patterns,
            IReadOnlyDictionary<string, ManifestRoute> Routes,
            IReadOnlyDictionary<string, ManifestFile> Files)
        {
            private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

            public static Manifest Load(string path) =>
                JsonSerializer.Deserialize<Manifest>(File.ReadAllText(path), Options)
                ?? throw new InvalidDataException($"Empty effect route manifest: {path}");
        }
    }
}
