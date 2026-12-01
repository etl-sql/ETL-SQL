using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Governance;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.App
{
    /// <summary>
    /// Builds a redacted support archive an administrator can hand to support: system/runtime
    /// configuration, the doctor health snapshot, recent logs, and database file metrics. Every
    /// credential is redacted before anything is written to the archive.
    /// </summary>
    internal static class SupportBundleBuilder
    {
        // Redaction moved to ETL_SQL.Core.Common.SupportBundleRedactor when the Portal gained its
        // own online-safe bundle: two hosts now produce support material, and redaction that is
        // almost the same in two places is worse than none — it yields two artifacts that look
        // equally safe and are not. These forwarders keep the call sites here unchanged.

        private const string RedactedMarker = ETL_SQL.Core.Common.SupportBundleRedactor.RedactedMarker;

        /// <inheritdoc cref="ETL_SQL.Core.Common.SupportBundleRedactor.IsSecretKey"/>
        internal static bool IsSecretKey(string key) =>
            ETL_SQL.Core.Common.SupportBundleRedactor.IsSecretKey(key);

        /// <inheritdoc cref="ETL_SQL.Core.Common.SupportBundleRedactor.RedactConfigJson"/>
        internal static string RedactConfigJson(string json) =>
            ETL_SQL.Core.Common.SupportBundleRedactor.RedactConfigJson(json);

        /// <inheritdoc cref="ETL_SQL.Core.Common.SupportBundleRedactor.RedactDiagnosticText"/>
        internal static string RedactDiagnosticText(string? text) =>
            ETL_SQL.Core.Common.SupportBundleRedactor.RedactDiagnosticText(text);

        internal static async Task<int> RunAsync(CliContext ctx, ILogger logger)
        {
            var outputPath = ResolveOutputPath(ctx.BundleOutput);
            var staging = await CreateStagingDirectoryAsync();

            try
            {
                var config = Program.ServiceProvider.GetService<IConfiguration>();

                await WriteManifestAsync(staging);
                await WriteDoctorSnapshotAsync(staging, logger);
                await WriteRedactedConfigAsync(staging);
                await WriteDatabaseMetricsAsync(staging, config);
                await WriteEnterpriseDiagnosticsAsync(staging);
                CopyRecentLogs(staging, config);

                if (File.Exists(outputPath))
                    File.Delete(outputPath);
                ZipFile.CreateFromDirectory(staging, outputPath, CompressionLevel.Optimal, includeBaseDirectory: false);
                BackupRestoreService.RestrictToOwner(outputPath, isDirectory: false);

                logger.WriteLine($"Support bundle written to: {Path.GetFullPath(outputPath)}", ConsoleColor.Green);
                logger.WriteLine("All credentials were redacted. Review the archive before sharing.", ConsoleColor.Gray);
                return 0;
            }
            catch (Exception ex)
            {
                logger.WriteLine($"Failed to build support bundle: {RedactDiagnosticText(ex.Message)}", ConsoleColor.Red);
                return 1;
            }
            finally
            {
                try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
                catch { /* best-effort cleanup */ }
            }
        }

        /// <summary>
        /// Stages under the same per-user, owner-only root as backup and restore: logs and database
        /// metrics are not for other local users even though credentials are redacted.
        /// </summary>
        internal static async Task<string> CreateStagingDirectoryAsync()
        {
            var staging = Path.Combine(await BackupRestoreService.SecureTempRootAsync(), $"etl-sql-support-{Guid.NewGuid():N}");
            Directory.CreateDirectory(staging);
            BackupRestoreService.RestrictToOwner(staging, isDirectory: true);
            return staging;
        }

        private static string ResolveOutputPath(string? requested)
        {
            if (!string.IsNullOrWhiteSpace(requested))
                return requested.Trim('"', '\'', ' ');
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            return Path.Combine(Directory.GetCurrentDirectory(), $"etl-sql-support-{stamp}.zip");
        }

        private static async Task WriteManifestAsync(string staging)
        {
            var manifest = new JsonObject
            {
                ["generatedUtc"] = DateTime.UtcNow.ToString("o"),
                ["tool"] = "etl-sql admin support-bundle",
                ["toolVersion"] = typeof(SupportBundleBuilder).Assembly.GetName().Version?.ToString() ?? "unknown",
                ["operatingSystem"] = Environment.OSVersion.ToString(),
                ["dotnetRuntime"] = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                ["machineName"] = ETL_SQL.Core.Common.SupportBundleRedactor.RedactedValueMarker,
                ["baseDirectory"] = RedactDiagnosticText(AppDomain.CurrentDomain.BaseDirectory),
            };
            await File.WriteAllTextAsync(
                Path.Combine(staging, "manifest.json"),
                manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }

        private static async Task WriteDoctorSnapshotAsync(string staging, ILogger logger)
        {
            var doctorCtx = new CliContext { Command = "doctor", IsJsonMode = true, DoctorProfile = "full" };
            var originalOut = Console.Out;
            using var captured = new StringWriter();
            try
            {
                Console.SetOut(captured);
                await EngineRunner.RunDoctor(doctorCtx, logger);
            }
            finally
            {
                Console.SetOut(originalOut);
            }

            await File.WriteAllTextAsync(Path.Combine(staging, "doctor-health.json"), RedactDiagnosticText(captured.ToString()));
        }

        private static async Task WriteRedactedConfigAsync(string staging)
        {
            var appSettings = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "appsettings.json");
            if (!File.Exists(appSettings))
            {
                await File.WriteAllTextAsync(
                    Path.Combine(staging, "config-redacted.json"),
                    "{ \"note\": \"appsettings.json was not found next to the executable.\" }");
                return;
            }

            string redacted;
            try
            {
                redacted = RedactConfigJson(await File.ReadAllTextAsync(appSettings));
            }
            catch (Exception ex)
            {
                redacted = $"{{ \"note\": \"appsettings.json could not be parsed for redaction: {RedactDiagnosticText(ex.Message)}\" }}";
            }

            await File.WriteAllTextAsync(Path.Combine(staging, "config-redacted.json"), redacted);
        }

        /// <summary>
        /// Test seam: parses <paramref name="json"/>, redacts it, and returns the redacted JSON text.
        /// </summary>

        private static async Task WriteDatabaseMetricsAsync(string staging, IConfiguration? config)
        {
            var files = new JsonArray();
            void Add(string label, string? path)
            {
                if (string.IsNullOrWhiteSpace(path)) return;
                var entry = new JsonObject { ["name"] = label, ["path"] = RedactDiagnosticText(path) };
                try
                {
                    var fi = new FileInfo(path);
                    entry["exists"] = fi.Exists;
                    if (fi.Exists)
                    {
                        entry["sizeBytes"] = fi.Length;
                        entry["lastWriteUtc"] = fi.LastWriteTimeUtc.ToString("o");
                    }
                }
                catch (Exception ex) { entry["error"] = RedactDiagnosticText(ex.Message); }
                files.Add(entry);
            }

            Add("Portal Database", config?["Portal:DatabasePath"]);
            Add("Orchestrator History DB", config?["Orchestrator:HistoryDbPath"]);

            var metrics = new JsonObject { ["databaseFiles"] = files };
            await File.WriteAllTextAsync(
                Path.Combine(staging, "database-metrics.json"),
                metrics.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }

        private static async Task WriteEnterpriseDiagnosticsAsync(string staging)
        {
            var diagnostics = BuildEnterpriseDiagnostics();
            await File.WriteAllTextAsync(
                Path.Combine(staging, "enterprise-diagnostics.json"),
                diagnostics.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }

        internal static JsonObject BuildEnterpriseDiagnostics(
            EnterpriseEnrollmentStore? store = null,
            EffectiveEnterprisePolicy? policy = null)
        {
            store ??= new EnterpriseEnrollmentStore();
            policy ??= EnterprisePolicyRuntime.Current;

            var status = store.GetStatus();
            var root = new JsonObject
            {
                ["generatedUtc"] = DateTime.UtcNow.ToString("o"),
                ["enrollment"] = BuildEnrollmentDiagnostics(status),
                ["currentPolicy"] = BuildPolicyDiagnostics(policy),
                ["securityEvents"] = JsonSerializer.SerializeToNode(
                    SecurityEventRuntime.GetDiagnostics(),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web))!,
                ["localFiles"] = BuildEnterpriseFileDiagnostics(store.Path)
            };
            return root;
        }

        private static JsonObject BuildEnrollmentDiagnostics(EnterpriseEnrollmentStatus status)
        {
            var result = new JsonObject
            {
                ["isEnrolled"] = status.IsEnrolled,
                ["bootstrapPath"] = RedactDiagnosticText(status.Path)
            };

            if (status.Error is not null)
            {
                result["valid"] = false;
                result["error"] = RedactDiagnosticText(status.Error);
                return result;
            }

            if (status.Enrollment is not { } value)
            {
                result["valid"] = !status.IsEnrolled;
                return result;
            }

            result["valid"] = true;
            result["schemaVersion"] = value.SchemaVersion;
            result["enrollmentId"] = value.EnrollmentId;
            result["machineId"] = value.MachineId;
            result["tenantHash"] = Hash(value.Tenant);
            result["policyEndpoint"] = BuildEndpointDiagnostics(value.PolicyEndpoint);
            result["policySigningKeyConfigured"] = true;
            result["policySigningKeyHash"] = Hash(value.PolicySigningPublicKey);
            result["clientCertificateConfigured"] = !string.IsNullOrWhiteSpace(value.ClientCertificateThumbprint);
            result["clientCertificateThumbprintHash"] = HashNullable(value.ClientCertificateThumbprint);
            result["serviceIdentityConfigured"] = !string.IsNullOrWhiteSpace(value.ServiceIdentity);
            result["maxOfflineHours"] = value.MaxOfflineHours;
            result["failClosed"] = value.FailClosed;
            result["enrolledAtUtc"] = value.EnrolledAtUtc.ToString("o");
            return result;
        }

        private static JsonObject BuildPolicyDiagnostics(EffectiveEnterprisePolicy policy)
        {
            var result = new JsonObject
            {
                ["isEnrolled"] = policy.IsEnrolled,
                ["isAvailable"] = policy.IsAvailable,
                ["status"] = policy.Status,
                ["policyVersion"] = policy.PolicyVersion,
                ["policyHash"] = ComputePolicyHash(policy.Document),
                ["source"] = policy.Source,
                ["issuedAtUtc"] = policy.IssuedAtUtc?.ToString("o"),
                ["expiresAtUtc"] = policy.ExpiresAtUtc?.ToString("o"),
                ["loadedAtUtc"] = policy.LoadedAtUtc?.ToString("o"),
                ["warning"] = RedactDiagnosticText(policy.Error)
            };

            var governedKeys = new JsonArray();
            foreach (var key in policy.ConfigurationValues.Keys.OrderBy(key => key, StringComparer.OrdinalIgnoreCase))
                governedKeys.Add(key);
            result["governedKeys"] = governedKeys;
            return result;
        }

        private static JsonObject BuildEndpointDiagnostics(string endpoint)
        {
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
            {
                return new JsonObject
                {
                    ["configured"] = true,
                    ["validAbsoluteUri"] = false
                };
            }

            return new JsonObject
            {
                ["configured"] = true,
                ["validAbsoluteUri"] = true,
                ["scheme"] = uri.Scheme,
                ["hostHash"] = Hash(uri.IdnHost),
                ["port"] = uri.IsDefaultPort ? null : uri.Port
            };
        }

        private static JsonObject BuildEnterpriseFileDiagnostics(string enrollmentPath)
        {
            var directory = Path.GetDirectoryName(enrollmentPath);
            var cacheDirectory = directory is null ? null : Path.Combine(directory, "cache");
            return new JsonObject
            {
                ["enrollment"] = BuildFileMetric(enrollmentPath),
                ["policyCache"] = cacheDirectory is null ? null : BuildFileMetric(Path.Combine(cacheDirectory, "policy-cache.json")),
                ["securityEventOutbox"] = cacheDirectory is null ? null : BuildFileMetric(Path.Combine(cacheDirectory, "security-events.db"))
            };
        }

        private static JsonObject BuildFileMetric(string path)
        {
            var result = new JsonObject { ["path"] = RedactDiagnosticText(path) };
            try
            {
                var info = new FileInfo(path);
                result["exists"] = info.Exists;
                if (info.Exists)
                {
                    result["sizeBytes"] = info.Length;
                    result["lastWriteUtc"] = info.LastWriteTimeUtc.ToString("o");
                }
            }
            catch (Exception ex)
            {
                result["error"] = RedactDiagnosticText(ex.Message);
            }
            return result;
        }

        private static string? ComputePolicyHash(OrganizationPolicyDocument? document) =>
            document is null ? null : Hash(JsonSerializer.Serialize(document));

        private static string? HashNullable(string? value) =>
            string.IsNullOrWhiteSpace(value) ? null : Hash(value);

        private static string Hash(string value) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

        internal static void CopyRecentLogs(string staging, IConfiguration? config)
        {
            const int maxFilesPerDir = 10;
            var logsDir = Path.Combine(staging, "logs");
            // Logs that could not be copied are named in logs/SKIPPED.txt, so support knows the
            // bundle is incomplete instead of assuming nothing was logged.
            var skipped = new List<string>();

            var sources = new[]
            {
                ("app", config?["Logging:AppLog:Directory"] ?? "logs/app"),
                ("scripts", config?["Logging:ScriptLog:Directory"] ?? "logs/scripts"),
            };

            foreach (var (label, dir) in sources)
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
                    var recent = new DirectoryInfo(dir)
                        .GetFiles("*", SearchOption.TopDirectoryOnly)
                        .OrderByDescending(f => f.LastWriteTimeUtc)
                        .Take(maxFilesPerDir)
                        .ToList();
                    if (recent.Count == 0) continue;

                    var dest = Path.Combine(logsDir, label);
                    Directory.CreateDirectory(dest);
                    foreach (var file in recent)
                    {
                        try
                        {
                            var text = File.ReadAllText(file.FullName);
                            File.WriteAllText(Path.Combine(dest, file.Name), RedactDiagnosticText(text));
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            // A file name can hold control characters (newlines on Unix); clean it so one entry stays one line.
                            skipped.Add($"{label}/{RedactDiagnosticText(ETL_SQL.Core.Common.LogSanitizer.Clean(file.Name)!)}: {ex.GetType().Name}");
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    skipped.Add($"{label} (log directory): {ex.GetType().Name}");
                }
            }

            if (skipped.Count > 0)
            {
                Directory.CreateDirectory(logsDir);
                File.WriteAllLines(Path.Combine(logsDir, "SKIPPED.txt"), skipped);
            }
        }

        /// <summary>
        /// Redacts diagnostic text before it enters a support bundle. This intentionally masks more
        /// than secret keys: URLs, local paths, host/user identifiers, emails, IPs, and table-shaped
        /// rows can all carry private operational data.
        /// </summary>
    }
}
