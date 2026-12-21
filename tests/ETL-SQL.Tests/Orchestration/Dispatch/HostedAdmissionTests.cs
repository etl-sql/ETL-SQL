using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Data.Sqlite;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>
    /// durable dispatch c3: the E-6 route classifier and the hosted admission boundary. The classifier fails closed:
    /// what it cannot classify is refused.
    /// </summary>
    public class HostedAdmissionTests
    {
        private static readonly Dictionary<string, string> Catalog = new(StringComparer.OrdinalIgnoreCase)
        {
            ["sales"] = "MSSQL",
            ["events"] = "KAFKA",
            ["control"] = "ORCH",
        };

        private static string? CatalogType(string alias) => Catalog.GetValueOrDefault(alias);

        private static IReadOnlyList<RouteRefusal> Classify(string script) =>
            EffectRouteClassifier.Classify(script, CatalogType);

        private static UnsupportedRoute Single(string script) =>
            Assert.Single(Classify(script)).Route;

        // ---- Classifier ----------------------------------------------------------------------------------

        [Theory]
        [InlineData("SELECT 1 AS x INTO #t;")]
        [InlineData("INSERT INTO sales.dbo_orders (id) VALUES (1);")]
        [InlineData("CREATE CONNECTION w AS MSSQL('Server=x'); INSERT INTO w.t (id) VALUES (1);")]
        [InlineData("CREATE PROCEDURE p AS BEGIN INSERT INTO sales.t (id) VALUES (1); END; EXECUTE p;")]
        [InlineData("EXEC('INSERT INTO sales.t (id) VALUES (1);');")]
        [InlineData("INSERT INTO staging (id) VALUES (1);")]
        // EXECUTE TOOL is accounted at its launch (X-5, Security disposition 2026-12-15, EXECUTE TOOL only).
        [InlineData("EXECUTE TOOL 'pack';")]
        public void AScriptReachingOnlySupportedRoutesIsAdmissible(string script) =>
            Assert.Empty(Classify(script));

        // Record 46a B-2: a literal include is a dependency for admission to bind, not a refusal.
        [Fact]
        public void ALiteralIncludeIsListedForBindingNotRefused()
        {
            var analysis = EffectRouteClassifier.Analyze("PRINT 'a';\nRUN SCRIPT 'jobs/other.etlsql';", CatalogType);
            Assert.Empty(analysis.Refusals);
            Assert.Equal(new IncludedTarget("jobs/other.etlsql", 2), Assert.Single(analysis.Includes));
        }

        [Theory]
        [InlineData("DECLARE @p VARCHAR(100) = 'other.etlsql'; RUN SCRIPT @p;", UnsupportedRoute.UnresolvedDependency)]
        [InlineData("DECLARE @s VARCHAR(100) = 'SELECT 1'; EXEC(@s);", UnsupportedRoute.DynamicScript)]
        [InlineData("EXECUTE archive_orders;", UnsupportedRoute.UnresolvedProcedure)]
        [InlineData("INSERT INTO events.topic (id) VALUES (1);", UnsupportedRoute.UnsupportedConnector)]
        [InlineData("EXECUTE control BEGIN TRIGGER JOB nightly; END;", UnsupportedRoute.UnsupportedConnector)]
        [InlineData("CREATE CONNECTION k AS KAFKA(BOOTSTRAP='b:9092'); INSERT INTO k.topic (id) VALUES (1);", UnsupportedRoute.UnsupportedConnector)]
        [InlineData("INSERT INTO unknown_conn.t (id) VALUES (1);", UnsupportedRoute.UnresolvedConnection)]
        [InlineData("SELECT FROM WHERE;", UnsupportedRoute.Unparsed)]
        public void EachUnsupportedRouteIsRefused(string script, UnsupportedRoute expected) =>
            Assert.Contains(Classify(script), refusal => refusal.Route == expected);

        // Security review of c3 (finding 1): job and bundle statements route to a remote connection through AT.
        [Theory]
        [InlineData("TRIGGER JOB nightly AT control;", UnsupportedRoute.UnsupportedConnector)]
        [InlineData("ENABLE JOB nightly AT control;", UnsupportedRoute.UnsupportedConnector)]
        [InlineData("TRIGGER JOB nightly AT nowhere;", UnsupportedRoute.UnresolvedConnection)]
        public void ARemoteRoutingClauseIsAConnection(string script, UnsupportedRoute expected) =>
            Assert.Contains(Classify(script), refusal => refusal.Route == expected);

        [Theory]
        [InlineData("At")]
        [InlineData("OrchestratorAlias")]
        [InlineData("SourceConnectionName")]
        public void RoutingPropertiesNameConnections(string property) =>
            Assert.True(EffectRouteClassifier.NamesConnection(property));

        // Finding 2: a script declaration does not hide the catalog connection of the same name.
        [Fact]
        public void ADeclarationDoesNotShadowAnUnsupportedCatalogConnection() =>
            Assert.Contains(Classify("IF 1 = 0 BEGIN CREATE CONNECTION events AS MSSQL('x'); END; INSERT INTO events.topic (id) VALUES (1);"),
                refusal => refusal is { Route: UnsupportedRoute.UnsupportedConnector, Subject: "KAFKA" });

        // Finding 3: only an unconditional top-level definition before the call resolves a procedure.
        [Theory]
        [InlineData("EXECUTE p; CREATE PROCEDURE p AS BEGIN PRINT 'x'; END;")]
        [InlineData("IF 1 = 0 BEGIN CREATE PROCEDURE p AS BEGIN PRINT 'x'; END; END; EXECUTE p;")]
        [InlineData("CREATE PROCEDURE p AS BEGIN PRINT 'x'; END; DROP PROCEDURE p; EXECUTE p;")]
        [InlineData("GOTO later;\nCREATE PROCEDURE p AS BEGIN PRINT 'x'; END;\nlater:\nEXECUTE p;")]
        [InlineData("CREATE PROCEDURE p AS BEGIN PRINT 'x'; END;\nEXEC('GOTO x; x: PRINT 1;');\nEXECUTE p;")]
        public void AProcedureNotCertainlyDefinedByTheScriptIsUnresolved(string script) =>
            Assert.Contains(Classify(script), refusal => refusal.Route == UnsupportedRoute.UnresolvedProcedure);

        // A resumed run skips every top-level statement before its label, definitions included.
        [Fact]
        public void ALabelDeniesDefinitionCreditEvenOutsideAPersistentSession() =>
            Assert.Contains(Classify("CREATE PROCEDURE p AS BEGIN PRINT 'x'; END;\nresume_here:\nEXECUTE p;"),
                refusal => refusal.Route == UnsupportedRoute.UnresolvedProcedure);

        [Fact]
        public void AProcedureCallingItselfOrAnEarlierOneIsResolved() =>
            Assert.Empty(Classify("CREATE PROCEDURE a AS BEGIN PRINT 'x'; END; CREATE PROCEDURE b AS BEGIN EXECUTE a; END; EXECUTE b;"));

        /// <summary>AST properties that look like a connection name but are not one the statement routes to.</summary>
        private static readonly HashSet<string> NotRoutingConnections = new(StringComparer.Ordinal)
        {
            "ConnectionType", // the connector type in CREATE and ALTER CONNECTION, checked as a declaration
            "RemotePath", // a file path on the transfer's own ConnectionName
        };

        [Fact]
        public void EveryAstPropertyThatNamesAConnectionIsClassified()
        {
            var suspicious = typeof(ETL_SQL.Core.AstNode).Assembly.GetTypes()
                .Where(type => typeof(ETL_SQL.Core.AstNode).IsAssignableFrom(type))
                .SelectMany(type => type.GetProperties().Select(property => (type, property)))
                .Where(pair => pair.property.PropertyType == typeof(string) || typeof(ETL_SQL.Core.Expression).IsAssignableFrom(pair.property.PropertyType))
                .Where(pair => pair.property.Name == "At"
                               || pair.property.Name.Contains("Conn", StringComparison.OrdinalIgnoreCase)
                               || pair.property.Name.Contains("Remote", StringComparison.OrdinalIgnoreCase)
                               || pair.property.Name.Contains("Orchestrator", StringComparison.OrdinalIgnoreCase))
                .Where(pair => !EffectRouteClassifier.NamesConnection(pair.property.Name) && !NotRoutingConnections.Contains(pair.property.Name))
                .Select(pair => $"{pair.type.Name}.{pair.property.Name}")
                .Distinct()
                .ToList();
            Assert.True(suspicious.Count == 0, "Unclassified connection-like properties: " + string.Join(", ", suspicious));
        }

        [Fact]
        public void ARouteNestedInControlFlowOrAProcedureIsFound()
        {
            const string script =
                "CREATE PROCEDURE p AS\n" +
                "BEGIN\n" +
                "    IF 1 = 1\n" +
                "    BEGIN\n" +
                "        WHILE 1 = 0 BEGIN INSERT INTO events.topic (id) VALUES (1); END\n" +
                "    END\n" +
                "END;";

            var refusal = Assert.Single(Classify(script));
            Assert.Equal(UnsupportedRoute.UnsupportedConnector, refusal.Route);
            Assert.Equal("KAFKA", refusal.Subject);
        }

        [Fact]
        public void LiteralExecTextIsClassifiedTransitively() =>
            Assert.Equal(UnsupportedRoute.UnsupportedConnector, Single("EXEC('INSERT INTO events.topic (id) VALUES (1);');"));

        [Fact]
        public void AConnectionRedeclaredAsAnUnsupportedTypeIsRefused() =>
            Assert.Contains(Classify("CREATE CONNECTION w AS MSSQL('x'); ALTER CONNECTION w AS KAFKA(BOOTSTRAP='b'); INSERT INTO w.t (id) VALUES (1);"),
                refusal => refusal.Route == UnsupportedRoute.UnsupportedConnector);

        // Record 46 X-2: labels are admitted; the run refuses to resume from a checkpoint instead
        // (CheckpointResumeRefusalTests).
        [Fact]
        public void ATopLevelLabelIsAdmitted() =>
            Assert.Empty(Classify("step_one:\nINSERT INTO sales.t (id) VALUES (1);"));

        [Fact]
        public void ARefusalNamesItsLineAndAnIdentifierButNoData()
        {
            var refusal = Assert.Single(Classify("PRINT 'a';\nPRINT 'b';\nINSERT INTO events.topic (secret) VALUES ('do-not-leak');"));
            Assert.Equal(3, refusal.Line);
            Assert.Equal("KAFKA", refusal.Subject);
        }

        [Fact]
        public void EveryAliasOfAnUnsupportedConnectorIsListed()
        {
            // Name and Aliases are constants; the logger is never touched.
            foreach (var connector in new ETL_SQL.Data.IConnector[]
                     {
                         new ETL_SQL.Connectors.Kafka.KafkaConnector(),
                         new ETL_SQL.Connectors.Orchestrator.OrchestratorConnector(null!),
                     })
            {
                Assert.Contains(connector.Name, EffectRouteClassifier.UnsupportedConnectorTypes);
                Assert.All(connector.Aliases, alias => Assert.Contains(alias, EffectRouteClassifier.UnsupportedConnectorTypes));
            }
        }

        /// <summary>Each route the inventory marks unsupported for DD, and the classifier rule that refuses it.</summary>
        private static readonly Dictionary<string, string> UnsupportedInventoryRoutes = new(StringComparer.Ordinal)
        {
            ["HTTP-ORCHESTRATOR"] = "INSERT INTO control.jobs (id) VALUES (1);",
            ["KAFKA"] = "INSERT INTO events.topic (id) VALUES (1);",
        };

        [Fact]
        public void EveryRouteTheInventoryMarksUnsupportedIsRefused()
        {
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root is not null && !File.Exists(Path.Combine(root.FullName, "ETL-SQL.slnx"))) root = root.Parent;
            var inventory = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(root!.FullName,
                "tests", "ETL-SQL.Tests", "Orchestration", "Dispatch", "EffectRouteInventory.json")));
            var unsupported = inventory.RootElement.GetProperty("routes").EnumerateObject()
                .Where(route => route.Value.GetProperty("ddc").GetString()!.Contains("unsupported", StringComparison.OrdinalIgnoreCase))
                .Select(route => route.Name)
                .ToList();

            Assert.Equal(UnsupportedInventoryRoutes.Keys.Order(), unsupported.Order());
            Assert.All(UnsupportedInventoryRoutes, route => Assert.NotEmpty(Classify(route.Value)));
        }

        // ---- Admission boundary ----------------------------------------------------------------------------

        private const string CleanScript = "INSERT INTO sales.t (id) VALUES (1);";
        private const string KafkaScript = "INSERT INTO events.topic (id) VALUES (1);";

        private static ScriptBinding BindingOf(byte[] script) =>
            new(Convert.ToHexString(SHA256.HashData(script)).ToLowerInvariant(), script.Length, "r1-in-process");

        private static async Task<DispatchTestEnvironment> NewEnvironmentAsync()
        {
            var path = Path.Combine(Path.GetTempPath(), $"etlsql_dd_{Guid.NewGuid():N}.db");
            var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = true }.ToString();
            return await DispatchTestEnvironment.CreateAsync(connectionString, new SqliteOrchestratorDialect(connectionString),
                DispatchStoreProvider.Sqlite(connectionString), () => SqliteFiles.DeleteAsync(path));
        }

        private static async Task<(AdmitResult Admit, byte[] Script, ScriptBinding Binding)> AdmitAsync(
            DispatchTestEnvironment env, string job, string script)
        {
            var bytes = Encoding.UTF8.GetBytes(script);
            var binding = BindingOf(bytes);
            var fence = await env.LeaseAsync(job);
            var outcome = await env.Store.AdmitAsync(new AdmitRequest(
                Guid.NewGuid().ToString("N"), "user:alice", "run-now", binding, job, "owner-a", fence, await env.GenerationAsync(job)), env.Node);
            Assert.True(outcome.Kind == DispatchOutcomeKind.Acknowledged, outcome + " " + outcome.Error);
            return (outcome.Value!, bytes, binding);
        }

        private static HostedAdmission Admission(DispatchTestEnvironment env) => new(env.Store, env.Node, CatalogType);

        private static readonly ExecutorProducer Executor = new("r1-executor", "node-a#1", "pid:1");

        private static Task<string?> PhaseAsync(DispatchTestEnvironment env, string attemptId) =>
            env.TextAsync("SELECT phase FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", attemptId));

        [Fact]
        public async Task AnAdmissibleScriptRunsOnceUnderItsGrant()
        {
            await using var env = await NewEnvironmentAsync();
            var (admit, script, binding) = await AdmitAsync(env, await env.CreateJobAsync("c3-clean"), CleanScript);
            var runs = 0;

            var result = await Admission(env).RunAsync(admit.AttemptId, binding, script, Executor, async (grant, _) =>
            {
                runs++;
                Assert.Equal(admit.AttemptId, grant.AttemptId);
                await env.ExecuteIfGrantedAsync(new DispatchOutcome<AuthorizationGrant>(DispatchOutcomeKind.Acknowledged, grant, null, null));
                return grant.ProducerId;
            });

            Assert.Equal(HostedAdmissionStatus.Ran, result.Status);
            Assert.Equal(1, runs);
            Assert.False(string.IsNullOrEmpty(result.Value));
            Assert.Equal(1, await env.EffectCountAsync());
            Assert.Equal("DeliveryPossible", await PhaseAsync(env, admit.AttemptId));
        }

        [Fact]
        public async Task AnUnsupportedRouteClosesTheAttemptAsUndeliveredWithoutAuthorization()
        {
            await using var env = await NewEnvironmentAsync();
            var (admit, script, binding) = await AdmitAsync(env, await env.CreateJobAsync("c3-kafka"), KafkaScript);

            var result = await Admission(env).RunAsync<int>(admit.AttemptId, binding, script, Executor,
                (_, _) => throw new InvalidOperationException("must not run"));

            Assert.Equal(HostedAdmissionStatus.UnsupportedRoute, result.Status);
            Assert.Null(result.Authorization);
            Assert.Equal(DispatchOutcomeKind.Acknowledged, result.Closure!.Kind);
            Assert.Equal(UnsupportedRoute.UnsupportedConnector, Assert.Single(result.Refusals).Route);
            Assert.Equal("ClosedUndelivered", await PhaseAsync(env, admit.AttemptId));
            Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM producers;"));
        }

        [Fact]
        public async Task AScriptThatIsNotTheBoundOneTouchesNothing()
        {
            await using var env = await NewEnvironmentAsync();
            var (admit, _, binding) = await AdmitAsync(env, await env.CreateJobAsync("c3-mismatch"), CleanScript);
            var substituted = Encoding.UTF8.GetBytes(KafkaScript);

            var result = await Admission(env).RunAsync<int>(admit.AttemptId, binding, substituted, Executor,
                (_, _) => throw new InvalidOperationException("must not run"));

            Assert.Equal(HostedAdmissionStatus.ScriptMismatch, result.Status);
            Assert.Null(result.Authorization);
            Assert.Null(result.Closure);
            Assert.Equal("Created", await PhaseAsync(env, admit.AttemptId));
        }

        [Fact]
        public async Task WithoutAnAcknowledgedAuthNothingRuns()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("c3-disabled");
            var (admit, script, binding) = await AdmitAsync(env, job, CleanScript);
            await env.ExecAsync("UPDATE jobs SET is_enabled = 0 WHERE id = @j;", ("@j", job));

            var result = await Admission(env).RunAsync<int>(admit.AttemptId, binding, script, Executor,
                (_, _) => throw new InvalidOperationException("must not run"));

            Assert.Equal(HostedAdmissionStatus.NotAuthorized, result.Status);
            Assert.Equal(DispatchOutcomeKind.Refused, result.Authorization!.Kind);
            Assert.Equal(0, await env.EffectCountAsync());
        }

        [Fact]
        public async Task TheGrantIsSingleUse()
        {
            await using var env = await NewEnvironmentAsync();
            var (admit, script, binding) = await AdmitAsync(env, await env.CreateJobAsync("c3-single-use"), CleanScript);
            var admission = Admission(env);
            var runs = 0;

            var first = await admission.RunAsync(admit.AttemptId, binding, script, Executor, (_, _) => Task.FromResult(++runs));
            var second = await admission.RunAsync(admit.AttemptId, binding, script, Executor, (_, _) => Task.FromResult(++runs));

            Assert.Equal(HostedAdmissionStatus.Ran, first.Status);
            Assert.Equal(HostedAdmissionStatus.NotAuthorized, second.Status);
            Assert.Equal(1, runs);
        }
    }
}
