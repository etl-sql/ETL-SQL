using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Data.Sqlite;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>
    /// durable dispatch must stay dormant: no product path reaches the new
    /// authority, and the active store's behaviour and schema are unchanged.
    /// </summary>
    public sealed class DispatchDormancyTests
    {
        private static readonly string[] AuthorityTypeNames =
        {
            "DispatchAuthorityStore", "DispatchSchema", "DispatchStoreProvider", "NodeAuthorityStore",
            "SqliteDispatchStoreProvider", "PostgresDispatchStoreProvider", "DispatchTx",
            "HostedAdmission", "HostedRecordedRun", "HostedProcessRun",
        };

        private static string RepositoryRoot()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ETL-SQL.slnx")))
                directory = directory.Parent;
            return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
        }

        private static readonly string[] DefaultOffHostWiringAllowlist =
        {
            Path.Combine("src", "ETL-SQL.Orchestrator.Service", "JobApiEndpoints.DispatchCutover.cs"),
            Path.Combine("src", "ETL-SQL.Orchestrator.Service", "Program.cs"),
            Path.Combine("src", "ETL-SQL.Orchestrator", "Scheduling", "SchedulerService.cs"),
        };

        [Fact]
        public void NoProductSourceOutsideTheDispatchFolderReferencesTheAuthority()
        {
            var root = RepositoryRoot();
            var dispatchFolder = Path.Combine(root, "src", "ETL-SQL.Orchestrator", "Storage", "Dispatch") + Path.DirectorySeparatorChar;
            var sources = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                            && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                .ToList();
            Assert.True(sources.Count > 100, "The sweep must see the product source.");

            var allowset = DefaultOffHostWiringAllowlist.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var offenders = sources
                .Where(f => !f.StartsWith(dispatchFolder, StringComparison.OrdinalIgnoreCase))
                .Where(f => !allowset.Contains(Path.GetRelativePath(root, f)))
                .Where(f =>
                {
                    var text = File.ReadAllText(f);
                    return text.Contains("Storage.Dispatch", StringComparison.Ordinal)
                           || AuthorityTypeNames.Any(name => text.Contains(name, StringComparison.Ordinal));
                })
                .Select(f => Path.GetRelativePath(root, f))
                .ToList();
            Assert.Empty(offenders);
            Assert.False(new ColdCutoverOptions().Enabled);
        }

        [Fact]
        public void AuthorityTypesAreNotPublic()
        {
            var types = typeof(RelationalJobHistoryStore).Assembly.GetTypes()
                .Where(t => t.Namespace == "ETL_SQL.Orchestrator.Storage.Dispatch")
                .ToList();
            Assert.NotEmpty(types);
            Assert.DoesNotContain(types, t => t.IsVisible);
        }

        [Fact]
        public async Task ActiveStoreBootstrapCreatesNoDispatchSchema()
        {
            var path = Path.Combine(Path.GetTempPath(), $"etlsql_dd_dormant_{Guid.NewGuid():N}.db");
            var cs = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
            try
            {
                var dialect = new SqliteOrchestratorDialect(cs);
                await new RelationalJobHistoryStore(dialect).InitializeAsync();
                await using var connection = dialect.CreateConnection();
                await connection.OpenAsync();
                var tables = await dialect.GetTableNamesAsync(connection);
                foreach (var table in new[] { "orchestrator_store_compat", "occurrences", "dispatch_attempts", "holds", "producers", "legacy_holds" })
                    Assert.DoesNotContain(table, tables);
                Assert.DoesNotContain("dd_version", await dialect.GetColumnNamesAsync(connection, "job_history"));
                Assert.DoesNotContain("occurrence_seq", await dialect.GetColumnNamesAsync(connection, "jobs"));
            }
            finally
            {
                await SqliteFiles.DeleteAsync(path);
            }
        }
    }
}
