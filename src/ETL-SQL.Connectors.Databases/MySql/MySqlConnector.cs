using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core.Diagnostics;
using ETL_SQL.Data;
using MySqlConnector;

namespace ETL_SQL.Connectors.MySql
{
    /// <summary>
    /// Connector for MySQL and MariaDB databases using the MySqlConnector client.
    /// </summary>
    public class MySqlConnector : IConnector, IConnectionDiagnosticAuthProbe
    {
        private static readonly IReadOnlyDictionary<string, TypeAnswer> Types = TypeAnswers.Of(
            ("BIT", new(TypeFit.Exact, "tinyint(1)")),
            ("TINYINT", new(TypeFit.Exact, "tinyint unsigned")),
            ("SMALLINT", new(TypeFit.Exact, "smallint")),
            ("INT", new(TypeFit.Exact, "int")),
            ("BIGINT", new(TypeFit.Exact, "bigint")),
            ("DECIMAL", new(TypeFit.Exact, "decimal(p, s)")),
            ("REAL", new(TypeFit.Exact, "float")),
            ("FLOAT", new(TypeFit.Exact, "double")),
            ("DATE", new(TypeFit.Converted, "date")),
            ("TIME", new(TypeFit.Exact, "time(6)", Keeps: "to the microsecond")),
            ("DATETIME", new(TypeFit.Exact, "datetime(6)", Keeps: "to the microsecond")),
            ("DATETIMEOFFSET", new(TypeFit.Converted, "datetime(6)", Keeps: "as the moment in UTC, to the microsecond", Back: "... AT TIME ZONE 'UTC'")),
            ("UNIQUEIDENTIFIER", new(TypeFit.Exact, "char(36)")),
            ("VARCHAR", new(TypeFit.Exact, "longtext")),
            ("VARBINARY", new(TypeFit.Exact, "longblob")));

        internal static readonly WriteContract Contract = new(ReplaceMethod.Transaction, ChangeMethod.ByRow) { Native = NativeChanges.UpdateAndDelete, AppendsInOneCall = true, Types = Types };
        public WriteContract DescribeWrites(IReadOnlyDictionary<string, string> options) => Contract;

        public string Name => "MYSQL";
        public IReadOnlyList<string> Aliases => new[] { "MARIADB" };

        public async Task<string> GetVersionAsync(IExecutionContext context, string connectionString)
        {
            var ds = new MySqlDataSource(context, connectionString, null, null);
            return await ds.GetVersionAsync();
        }

        public HashSet<string> GetSupportedFunctions() => MySqlSyntax.GetSupportedFunctions();
        public HashSet<string> GetSupportedKeywords() => MySqlSyntax.GetSupportedKeywords();
        public HashSet<string> GetExcludedKeywords() => MySqlSyntax.Exclusions;

        public string GetHelp() =>
            "MYSQL/MARIADB Connector: Used for MySQL and MariaDB database connections.\n" +
            "Options:\n" +
            "  HOST/SERVER: The target server.\n" +
            "  DATABASE: The target database.\n" +
            "  USER/UID: Standard credential user name.\n" +
            "  PASSWORD/PWD: Standard credential password.\n" +
            "  PORT: Listening port (Default 3306).\n" +
            "  POOLING: Set to TRUE to enable connection pooling.\n" +
            "  MIN_POOL_SIZE / MAX_POOL_SIZE: Connection pooling bounds.\n" +
            "  CONNECTION_IDLE_TIMEOUT: Seconds before idle pooled connections are removed.\n" +
            "  CONNECTION_LIFETIME: Maximum age in seconds for pooled connections.\n" +
            "  SSL_MODE: None, Disabled, Preferred, Required, VerifyCA, VerifyFull.\n" +
            "  ALLOW_PUBLIC_KEY_RETRIEVAL: Set to TRUE to allow public key retrieval.\n" +
            "  ALLOW_USER_VARIABLES: Set to TRUE to allow user-defined variables in queries.\n" +
            "  TIMEOUT_SECONDS: Command timeout in seconds.\n" +
            "  TABLE: Pre-selects a default table context.";

        public Dictionary<string, string[]> GetSupportedOptions() => new(StringComparer.OrdinalIgnoreCase)
        {
            { "HOST", Array.Empty<string>() },
            { "SERVER", Array.Empty<string>() },
            { "DATABASE", Array.Empty<string>() },
            { "USER", Array.Empty<string>() },
            { "UID", Array.Empty<string>() },
            { "PASSWORD", Array.Empty<string>() },
            { "PORT", Array.Empty<string>() },
            { "POOLING", new[] { "TRUE", "FALSE" } },
            { "MIN_POOL_SIZE", Array.Empty<string>() },
            { "MAX_POOL_SIZE", Array.Empty<string>() },
            { "CONNECTION_IDLE_TIMEOUT", Array.Empty<string>() },
            { "CONNECTION_LIFETIME", Array.Empty<string>() },
            { "SSL_MODE", new[] { "None", "Disabled", "Preferred", "Required", "VerifyCA", "VerifyFull" } },
            { "ALLOW_PUBLIC_KEY_RETRIEVAL", new[] { "TRUE", "FALSE" } },
            { "ALLOW_USER_VARIABLES", new[] { "TRUE", "FALSE" } },
            { "TIMEOUT_SECONDS", Array.Empty<string>() },
            { "TABLE", Array.Empty<string>() }
        };

        public Dictionary<string, string[]> GetOptionValues() => new();

        public IDataSource CreateDataSource(IExecutionContext context, string connectionString, Dictionary<string, string>? options = null)
        {
            string? table = null;
            options?.TryGetValue("TABLE", out table);
            return new MySqlDataSource(context, connectionString, table, options);
        }

        public async Task<IEnumerable<string>> GetTablesAsync(IExecutionContext context, string connectionString) => throw new NotSupportedException("Use IDataSource.GetTablesAsync instead.");
        public async Task<IEnumerable<string>> GetViewsAsync(IExecutionContext context, string connectionString) => throw new NotSupportedException("Use IDataSource.GetViewsAsync instead.");
        public async Task<IEnumerable<string>> GetColumnsAsync(IExecutionContext context, string connectionString, string tableName) => throw new NotSupportedException("Use IDataSource.GetColumnsAsync instead.");

        public async Task<IEnumerable<string>> GetProceduresAsync(IExecutionContext context, string connectionString)
        {
            // Security constraint: validate host before connecting
            var host = GetHost(connectionString);
            if (host != null) ETL_SQL.Core.Governance.ConnectorPolicyAuthorizer.EnforceEnterpriseHost(context, host);

            var dbBuilder = new MySqlConnectionStringBuilder(connectionString);
            var schema = dbBuilder.Database;

            try
            {
                var procs = new List<string>();
                await using var conn = new MySqlConnection(connectionString);
                await conn.OpenAsync();
                await using var cmd = new MySqlCommand("SELECT ROUTINE_NAME FROM information_schema.routines WHERE ROUTINE_SCHEMA = @schema AND ROUTINE_TYPE = 'PROCEDURE'", conn);
                cmd.Parameters.AddWithValue("@schema", schema);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync()) procs.Add(reader.GetString(0));
                return procs;
            }
            catch (Exception ex) when (ex is MySqlException or InvalidOperationException)
            {
                throw ConnectorExceptionWrapper.Wrap("MySql", ex);
            }
        }

        public string BuildConnectionString(Dictionary<string, string> properties) =>
            DatabaseConnectionStringBuilder.Build(Name, properties);

        public string? GetHost(string connectionString, Dictionary<string, string>? options = null) => GetHostStatic(connectionString, options);

        public static string? GetHostStatic(string connectionString, Dictionary<string, string>? options = null)
        {
            if (options != null && options.TryGetValue("HOST", out var host)) return host;
            if (options != null && options.TryGetValue("SERVER", out var server)) return server;

            try
            {
                var builder = new MySqlConnectionStringBuilder(connectionString);
                return builder.Server;
            }
            catch { return null; }
        }

        public ICatalogMetadataProvider? GetCatalogProvider(string connectionString)
            => new MySqlCatalogProvider(connectionString);

        public async Task<IReadOnlyList<DiagnosticStep>> DiagnoseAuthenticationAsync(
            ConnectionDiagnosticAuthContext context,
            CancellationToken cancellationToken = default)
        {
            try
            {
                var connectionString = BuildDiagnosticConnectionString(context.Target, context.Options);
                await using var conn = new MySqlConnection(connectionString);
                await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
                return [new DiagnosticStep("AUTH", DiagnosticStatus.Ok, "MySQL authentication succeeded.")];
            }
            catch (Exception ex) when (ex is MySqlException or InvalidOperationException or TimeoutException or OperationCanceledException or ArgumentException)
            {
                return
                [
                    new DiagnosticStep("AUTH", DiagnosticStatus.Failed,
                        "MySQL authentication failed.",
                        "Verify HOST/SERVER, DATABASE, USER/PASSWORD, SSL_MODE, account status, and server authentication plugin policy.")
                ];
            }
        }

        // The diagnostic engine authorizes GetHost(target, options), which prefers HOST then SERVER.
        // Build from options only when they carry that host, so the probe dials what was authorized.
        internal string BuildDiagnosticConnectionString(string target, IReadOnlyDictionary<string, string>? options)
        {
            if (options is { Count: > 0 } && (options.ContainsKey("HOST") || options.ContainsKey("SERVER")))
                return BuildConnectionString(new Dictionary<string, string>(options, StringComparer.OrdinalIgnoreCase));
            return target;
        }
    }
}
