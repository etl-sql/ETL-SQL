using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Diagnostics;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Statements
{
    /// <summary>
    /// Covers TEST CONNECTION parsing (including the soft-keyword guarantee that "test" remains a
    /// usable identifier) and the governed diagnostic handler's behaviour for a non-network connection.
    /// Socket-level DNS/TCP/TLS paths are exercised by manual/end-to-end verification.
    /// </summary>
    public class StmtTestConnectionTests
    {
        private static Script Parse(string sql)
        {
            var lexer = new Lexer(sql);
            var parser = new Parser(lexer.Tokenize());
            return parser.Parse();
        }

        private static async Task Execute(string sql, Evaluator evaluator)
        {
            var script = Parse(sql);
            await evaluator.Evaluate(script);
        }

        [Fact]
        public void ParsesTestConnection()
        {
            var script = Parse("TEST CONNECTION prod;");
            var stmt = Assert.IsType<TestConnectionStatement>(script.Statements.Single());
            Assert.Equal("prod", stmt.ConnectionName);
            Assert.Null(stmt.IntoTable);
        }

        [Fact]
        public void ParsesTestConnectionIntoTempTable()
        {
            var script = Parse("TEST CONNECTION prod INTO #diag;");
            var stmt = Assert.IsType<TestConnectionStatement>(script.Statements.Single());
            Assert.Equal("prod", stmt.ConnectionName);
            Assert.Equal("#diag", stmt.IntoTable);
        }

        [Fact]
        public void TestRemainsAUsableIdentifier()
        {
            // The soft keyword must not reserve "test": these must still parse without error.
            _ = Parse("SELECT * FROM test;");
            _ = Parse("CREATE TABLE test (id INT);");
        }

        [Fact]
        public async Task MissingConnectionThrows()
        {
            var evaluator = ETL_SQL.Program.ServiceProvider.GetRequiredService<Evaluator>();
            await Assert.ThrowsAsync<ExecutionException>(() => Execute("TEST CONNECTION does_not_exist;", evaluator));
        }

        [Fact]
        public async Task ReachableTcpEndpointReportsDnsAndTcpOk()
        {
            var evaluator = ETL_SQL.Program.ServiceProvider.GetRequiredService<Evaluator>();
            var context = (IExecutionContext)evaluator;
            context.PreviewLimit = 0; // don't open the datasource on CREATE

            using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
                await Execute(
                    $"CREATE CONNECTION diag_tcp AS MSSQL(SERVER='127.0.0.1', PORT={port}, DATABASE='x', USERNAME='u', PASSWORD='p');",
                    evaluator);
                await Execute("TEST CONNECTION diag_tcp;", evaluator);

                var table = Assert.IsType<DataTable>(context.LastResult);
                Assert.Equal("layer status detail remedy".Split(' '), table.ColumnNames);
                var status = table.Rows.ToDictionary(r => (string)r["layer"]!, r => (string)r["status"]!);

                Assert.Equal("OK", status.GetValueOrDefault("DNS"));
                Assert.Equal("OK", status.GetValueOrDefault("TCP"));
                Assert.Equal("FAILED", status.GetValueOrDefault("AUTH"));
            }
            finally
            {
                listener.Stop();
            }
        }

        [Fact]
        public async Task PortalCoreEntryPoint_ReachableTcp_ReportsDnsAndTcpOk()
        {
            // Exercises the context-free overload the Portal "Test connection" button uses:
            // connection details in, governed DNS+TCP probe out, no IExecutionContext.
            var provider = ETL_SQL.Program.ServiceProvider;
            var registry = provider.GetRequiredService<ETL_SQL.Data.IConnectorRegistry>();
            var security = ((IExecutionContext)provider.GetRequiredService<Evaluator>()).SecurityService;
            var engine = new ETL_SQL.Core.Diagnostics.ConnectionDiagnosticEngine(registry);

            using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
                var snapshot = ETL_SQL.Core.Governance.ExecutionPolicySnapshot.Capture(
                    ETL_SQL.Core.Governance.EnterprisePolicyRuntime.Current, "unit",
                    ETL_SQL.Core.Governance.ScriptExecutionMode.Batch, "unit-test");
                var options = new System.Collections.Generic.Dictionary<string, string>
                {
                    ["SERVER"] = "127.0.0.1",
                    ["PORT"] = port.ToString(),
                };

                var report = await engine.DiagnoseAsync(
                    "probe", "MSSQL", "Server=127.0.0.1", options, security, snapshot, 5, default);

                var status = report.Steps.ToDictionary(s => s.Layer, s => s.Status);
                Assert.Equal(ETL_SQL.Core.Diagnostics.DiagnosticStatus.Ok, status.GetValueOrDefault("DNS"));
                Assert.Equal(ETL_SQL.Core.Diagnostics.DiagnosticStatus.Ok, status.GetValueOrDefault("TCP"));
                Assert.Equal(ETL_SQL.Core.Diagnostics.DiagnosticStatus.Failed, status.GetValueOrDefault("AUTH"));
            }
            finally
            {
                listener.Stop();
            }
        }

        [Fact]
        public async Task AuthProbeConnector_AddsAuthOkWithoutLeakingSecret()
        {
            var registry = new TestConnectorRegistry(new AuthProbeConnector());
            var security = ((IExecutionContext)ETL_SQL.Program.ServiceProvider.GetRequiredService<Evaluator>()).SecurityService;
            var engine = new ConnectionDiagnosticEngine(registry);
            var snapshot = ETL_SQL.Core.Governance.ExecutionPolicySnapshot.Capture(
                ETL_SQL.Core.Governance.EnterprisePolicyRuntime.Current, "unit",
                ETL_SQL.Core.Governance.ScriptExecutionMode.Batch, "unit-test");

            using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
                var report = await engine.DiagnoseAsync(
                    "probe", "AUTHMOCK", "127.0.0.1",
                    new Dictionary<string, string>
                    {
                        ["HOST"] = "127.0.0.1",
                        ["PORT"] = port.ToString(),
                        ["PASSWORD"] = "super-secret-value"
                    },
                    security, snapshot, 5, default);

                var auth = report.Steps.Single(s => s.Layer == "AUTH");
                Assert.Equal(DiagnosticStatus.Ok, auth.Status);
                Assert.DoesNotContain("super-secret-value", string.Join(" ", report.Steps.Select(s => s.Detail + " " + s.Remedy)));
            }
            finally
            {
                listener.Stop();
            }
        }

        [Fact]
        public async Task KeyFileOutsideThePathGuard_IsDeniedBeforeAnyProbe()
        {
            // An auth probe loads the key itself. Without the guard, a test could authenticate
            // anywhere with the service account's own SSH key.
            var registry = new TestConnectorRegistry(new AuthProbeConnector());
            var security = ((IExecutionContext)ETL_SQL.Program.ServiceProvider.GetRequiredService<Evaluator>()).SecurityService;
            var engine = new ConnectionDiagnosticEngine(registry);
            var snapshot = ETL_SQL.Core.Governance.ExecutionPolicySnapshot.Capture(
                ETL_SQL.Core.Governance.EnterprisePolicyRuntime.Current, "unit",
                ETL_SQL.Core.Governance.ScriptExecutionMode.Batch, "unit-test");
            var serviceKey = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "id_rsa");

            var report = await engine.DiagnoseAsync(
                "probe", "AUTHMOCK", "127.0.0.1",
                new Dictionary<string, string> { ["HOST"] = "127.0.0.1", ["PORT"] = "22", ["KEYFILE"] = serviceKey },
                security, snapshot, 5, default);

            var policy = Assert.Single(report.Steps);
            Assert.Equal("POLICY", policy.Layer);
            Assert.Equal(DiagnosticStatus.Denied, policy.Status);
            Assert.Contains("KEYFILE", policy.Detail);
        }

        [Fact]
        public async Task NonNetworkConnectionReportsPolicyOkAndNetworkSkipped()
        {
            var evaluator = ETL_SQL.Program.ServiceProvider.GetRequiredService<Evaluator>();
            var context = (IExecutionContext)evaluator;

            await Execute("CREATE CONNECTION diag_mock AS MOCKDB();", evaluator);
            await Execute("TEST CONNECTION diag_mock;", evaluator);

            var table = Assert.IsType<DataTable>(context.LastResult);
            Assert.Equal(new[] { "layer", "status", "detail", "remedy" }, table.ColumnNames.ToArray());

            var policy = table.Rows.Single(r => (string?)r["layer"] == "POLICY");
            Assert.Equal("OK", policy["status"]);

            var network = table.Rows.Single(r => (string?)r["layer"] == "NETWORK");
            Assert.Equal("SKIPPED", network["status"]);
        }

        // REST without a URL passed as "a local/file connector" (#746).
        [Theory]
        [InlineData("REST", "", "BASE_URL=http://169.254.169.254/", DiagnosticStatus.Failed, "Set the URL option")]
        [InlineData("REST", "", "URL=items", DiagnosticStatus.Failed, "Set the URL option")]
        [InlineData("WEBHOOK", "", "", DiagnosticStatus.Failed, "Set the URL option")]
        [InlineData("SMTP", "", "", DiagnosticStatus.Failed, "Set the HOST option")]
        [InlineData("ACTIVE_DIRECTORY", "", "DOMAIN=corp.example", DiagnosticStatus.Skipped, null)]
        [InlineData("ODBC", "Driver={Some Driver}", "", DiagnosticStatus.Skipped, null)]
        [InlineData("ODBC", "Driver={Some Driver};Database=db", "", DiagnosticStatus.Skipped, null)]
        // The other options are in the target too, and they name no host (#754).
        [InlineData("POSTGRES", "Database=db;Username=etl_user;Password=x", "", DiagnosticStatus.Failed, "Set the HOST option")]
        [InlineData("POSTGRES", "Port=5432", "PORT=5432", DiagnosticStatus.Failed, "Set the HOST option")]
        [InlineData("MSSQL", "Initial Catalog=db;User ID=etl_user;Password=x", "", DiagnosticStatus.Failed, "option")]
        [InlineData("ORACLE", "User Id=etl_user;Password=x", "", DiagnosticStatus.Failed, "option")]
        [InlineData("SQLITE", "Data Source=:memory:", "", DiagnosticStatus.Skipped, null)]
        [InlineData("DIRECTORY", "C:/data", "", DiagnosticStatus.Skipped, null)]
        public async Task A_connection_that_names_no_host(string type, string target, string option, DiagnosticStatus expected, string? remedy)
        {
            var provider = ETL_SQL.Program.ServiceProvider;
            var engine = new ConnectionDiagnosticEngine(provider.GetRequiredService<IConnectorRegistry>());
            var options = option.Length == 0 ? [] : new Dictionary<string, string> { [option.Split('=')[0]] = option.Split('=', 2)[1] };

            var report = await engine.DiagnoseTargetAsync(provider.GetRequiredService<Evaluator>(), "c", type, target, options, 1);

            var step = report.Steps.Single(s => s.Layer == "NETWORK");
            Assert.Equal(expected, step.Status);
            Assert.Equal(expected == DiagnosticStatus.Skipped, report.Succeeded);
            if (remedy != null) Assert.Contains(remedy, step.Remedy);
        }

        // #754: the target is made of the options that the script gives.
        [Theory]
        [InlineData("POSTGRES(DATABASE='db', USER='etl_user', PASSWORD='x')")]
        [InlineData("MSSQL(DATABASE='db', USER='etl_user', PASSWORD='x')")]
        [InlineData("MYSQL(DATABASE='db', USER='etl_user', PASSWORD='x')")]
        [InlineData("ORACLE(USER='etl_user', PASSWORD='x')")]
        [InlineData("SNOWFLAKE(DATABASE='db', USER='etl_user', PASSWORD='x')")]
        public async Task A_connection_with_other_options_and_no_host_fails_its_test(string connection)
        {
            var evaluator = ETL_SQL.Program.ServiceProvider.GetRequiredService<Evaluator>();
            await Execute($"CREATE CONNECTION no_host AS {connection};", evaluator);
            await Execute("TEST CONNECTION no_host;", evaluator);

            var table = Assert.IsType<DataTable>(((IExecutionContext)evaluator).LastResult);
            Assert.Contains(table.Rows, row => (string?)row["status"] == "FAILED");
        }

        // The test got the display name of the connection, such as POSTGRES, instead of its text, so it never saw the host (#754).
        [Theory]
        [InlineData("POSTGRES('Host=db.invalid;Database=db;Username=etl_user;Password=x')")]
        [InlineData("MSSQL('Server=db.invalid;Database=db;User ID=etl_user;Password=x')")]
        [InlineData("MYSQL('Server=db.invalid;Database=db;User ID=etl_user;Password=x')")]
        public async Task A_connection_given_as_one_text_has_its_host_tested(string connection)
        {
            var evaluator = ETL_SQL.Program.ServiceProvider.GetRequiredService<Evaluator>();
            await Execute($"CREATE CONNECTION as_text AS {connection};", evaluator);
            await Execute("TEST CONNECTION as_text;", evaluator);

            var table = Assert.IsType<DataTable>(((IExecutionContext)evaluator).LastResult);
            var dns = Assert.Single(table.Rows, row => (string?)row["layer"] == "DNS");
            Assert.Equal("FAILED", dns["status"]);
            Assert.Contains("db.invalid", (string?)dns["detail"]);
            Assert.DoesNotContain(table.Rows, row => $"{row["detail"]}{row["remedy"]}".Contains("etl_user"));
        }

        [Fact]
        public async Task DiagnoseTargetAsync_SerializesDiagnosticStatusAsString()
        {
            var evaluator = ETL_SQL.Program.ServiceProvider.GetRequiredService<Evaluator>();
            var context = (IExecutionContext)evaluator;
            var registry = ETL_SQL.Program.ServiceProvider.GetRequiredService<IConnectorRegistry>();
            var engine = new ConnectionDiagnosticEngine(registry);

            var report = await engine.DiagnoseTargetAsync(
                context,
                "mock_target",
                "MOCKDB",
                string.Empty,
                new Dictionary<string, string>(),
                1);

            Assert.True(report.Succeeded);
            var json = System.Text.Json.JsonSerializer.Serialize(report);
            Assert.Contains("\"Status\":\"Ok\"", json);
            Assert.Contains("\"Status\":\"Skipped\"", json);
            Assert.DoesNotContain("\"Status\":0", json);
        }

        private sealed class AuthProbeConnector : IConnector, IConnectionDiagnosticAuthProbe
        {
            public string Name => "AUTHMOCK";
            public IReadOnlyList<string> Aliases => [];
            public Task<string> GetVersionAsync(IExecutionContext context, string connectionString) => Task.FromResult("authmock");
            public HashSet<string> GetSupportedFunctions() => [];
            public HashSet<string> GetSupportedKeywords() => [];
            public Dictionary<string, string[]> GetSupportedOptions() => [];
            public Dictionary<string, string[]> GetOptionValues() => [];
            public string GetHelp() => "Auth probe mock.";
            public IDataSource CreateDataSource(IExecutionContext context, string connectionString, Dictionary<string, string>? options = null) =>
                throw new System.NotSupportedException();
            public Task<IEnumerable<string>> GetTablesAsync(IExecutionContext context, string connectionString) => Task.FromResult(Enumerable.Empty<string>());
            public Task<IEnumerable<string>> GetViewsAsync(IExecutionContext context, string connectionString) => Task.FromResult(Enumerable.Empty<string>());
            public Task<IEnumerable<string>> GetColumnsAsync(IExecutionContext context, string connectionString, string tableName) => Task.FromResult(Enumerable.Empty<string>());
            public Task<IEnumerable<string>> GetProceduresAsync(IExecutionContext context, string connectionString) => Task.FromResult(Enumerable.Empty<string>());
            public string? GetHost(string connectionString, Dictionary<string, string>? options = null) => options?.GetValueOrDefault("HOST") ?? connectionString;

            public Task<IReadOnlyList<DiagnosticStep>> DiagnoseAuthenticationAsync(
                ConnectionDiagnosticAuthContext context,
                CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<DiagnosticStep>>(
                    [new DiagnosticStep("AUTH", DiagnosticStatus.Ok, "Mock authentication succeeded.")]);
        }

        private sealed class TestConnectorRegistry(IConnector connector) : IConnectorRegistry
        {
            public void Register(IConnector connector) { }
            public IConnector? GetConnector(string name) =>
                string.Equals(name, connector.Name, System.StringComparison.OrdinalIgnoreCase) ? connector : null;
            public IEnumerable<string> GetRegisteredNames() => [connector.Name];
            public HashSet<string> GetAllConnectorKeywords() => [];
            public HashSet<string> GetAllConnectorFunctions() => [];
            public Dictionary<string, string[]> GetAllConnectorOptionValues() => [];
            public IEnumerable<ConnectorSchemaDescriptor> GetAllConnectorSchemas() => [connector.GetSchemaDescriptor()];
            public ConnectorSchemaDescriptor? GetConnectorSchema(string connectorType) =>
                string.Equals(connectorType, connector.Name, System.StringComparison.OrdinalIgnoreCase) ? connector.GetSchemaDescriptor() : null;
        }
    }
}
