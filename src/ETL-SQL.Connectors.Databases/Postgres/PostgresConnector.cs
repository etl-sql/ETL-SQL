using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core.Diagnostics;
using ETL_SQL.Data;
using Npgsql;

namespace ETL_SQL.Connectors.Postgres
{
    /// <summary>
    /// Connector for PostgreSQL databases using the Npgsql client.
    /// </summary>
    public class PostgresConnector : IConnector, IConnectionDiagnosticAuthProbe
    {
        private static readonly IReadOnlyDictionary<string, TypeAnswer> Types = TypeAnswers.Of(
            ("BIT", new(TypeFit.Exact, "boolean")),
            ("TINYINT", new(TypeFit.Converted, "smallint")),
            ("SMALLINT", new(TypeFit.Exact, "smallint")),
            ("INT", new(TypeFit.Exact, "integer")),
            ("BIGINT", new(TypeFit.Exact, "bigint")),
            ("DECIMAL", new(TypeFit.Exact, "numeric")),
            ("REAL", new(TypeFit.Exact, "real")),
            ("FLOAT", new(TypeFit.Exact, "double precision")),
            ("DATE", new(TypeFit.Exact, "date")),
            ("TIME", new(TypeFit.Exact, "time", Keeps: "to the microsecond")),
            ("DATETIME", new(TypeFit.Exact, "timestamp", Keeps: "to the microsecond")),
            ("DATETIMEOFFSET", new(TypeFit.Converted, "timestamptz", Keeps: "as the moment in UTC, to the microsecond")),
            ("UNIQUEIDENTIFIER", new(TypeFit.Exact, "uuid")),
            ("VARCHAR", new(TypeFit.Exact, "text")),
            ("VARBINARY", new(TypeFit.Exact, "bytea")));

        internal static readonly WriteContract Contract = new(ReplaceMethod.Transaction, ChangeMethod.ByRow) { Native = NativeChanges.UpdateAndDelete, ExactColumnNames = true, Types = Types };
        public WriteContract DescribeWrites(IReadOnlyDictionary<string, string> options) => Contract;

        public string Name => "POSTGRES";
        public IReadOnlyList<string> Aliases => Array.Empty<string>();

        public async Task<string> GetVersionAsync(IExecutionContext context, string connectionString)
        {
            var ds = new PostgresDataSource(context, connectionString, null, null);
            return await ds.GetVersionAsync();
        }

        public HashSet<string> GetSupportedFunctions() => PostgresSyntax.GetSupportedFunctions();
        public HashSet<string> GetSupportedKeywords() => PostgresSyntax.GetSupportedKeywords();
        public HashSet<string> GetExcludedKeywords() => PostgresSyntax.Exclusions;

        public string GetHelp() =>
            "POSTGRES Connector: Used for PostgreSQL database connections.\n" +
            "Options:\n" +
            "  HOST: The target server.\n" +
            "  DATABASE: The target database.\n" +
            "  USER/PASSWORD: Standard credentials.\n" +
            "  PORT: Listening port (Default 5432).\n" +
            "  POOLING: Set to TRUE to enable connection pooling.\n" +
            "  MIN_POOL_SIZE / MAX_POOL_SIZE: Connection pooling bounds.\n" +
            "  CONNECTION_IDLE_LIFETIME: Maximum seconds an idle connection stays in the pool.\n" +
            "  SSL_MODE: Disable, Allow, Prefer, Require, VerifyCA, VerifyFull.\n" +
            "  TRUST_SERVER_CERTIFICATE: Set to TRUE to skip cert validation.\n" +
            "  SEARCH_PATH: Comma-separated schema search path (e.g. 'analytics, public').\n" +
            "  TABLE: Pre-selects a default table context.";

        public Dictionary<string, string[]> GetSupportedOptions() => new(StringComparer.OrdinalIgnoreCase)
        {
            { "HOST", Array.Empty<string>() },
            { "DATABASE", Array.Empty<string>() },
            { "USER", Array.Empty<string>() },
            { "PASSWORD", Array.Empty<string>() },
            { "PORT", Array.Empty<string>() },
            { "POOLING", new[] { "TRUE", "FALSE" } },
            { "MIN_POOL_SIZE", Array.Empty<string>() },
            { "MAX_POOL_SIZE", Array.Empty<string>() },
            { "CONNECTION_IDLE_LIFETIME", Array.Empty<string>() },
            { "SSL_MODE", new[] { "Disable", "Allow", "Prefer", "Require", "VerifyCA", "VerifyFull" } },
            { "TRUST_SERVER_CERTIFICATE", new[] { "TRUE", "FALSE" } },
            { "SEARCH_PATH", Array.Empty<string>() },
            { "TIMEOUT_SECONDS", Array.Empty<string>() },
            { "TABLE", Array.Empty<string>() }
        };

        public Dictionary<string, string[]> GetOptionValues() => new();

        public IDataSource CreateDataSource(IExecutionContext context, string connectionString, Dictionary<string, string>? options = null)
        {
            string? table = null;
            options?.TryGetValue("TABLE", out table);
            return new PostgresDataSource(context, connectionString, table, options);
        }

        public async Task<IEnumerable<string>> GetTablesAsync(IExecutionContext context, string connectionString) => throw new NotSupportedException("Use IDataSource.GetTablesAsync instead.");
        public async Task<IEnumerable<string>> GetViewsAsync(IExecutionContext context, string connectionString) => throw new NotSupportedException("Use IDataSource.GetViewsAsync instead.");
        public async Task<IEnumerable<string>> GetColumnsAsync(IExecutionContext context, string connectionString, string tableName) => throw new NotSupportedException("Use IDataSource.GetColumnsAsync instead.");

        public async Task<IEnumerable<string>> GetProceduresAsync(IExecutionContext context, string connectionString)
        {
            // Security constraint: validate host before connecting
            var host = GetHost(connectionString);
            if (host != null) ETL_SQL.Core.Governance.ConnectorPolicyAuthorizer.EnforceEnterpriseHost(context, host);

            try
            {
                var procs = new List<string>();
                await using var conn = new NpgsqlConnection(connectionString);
                await conn.OpenAsync();
                await using var cmd = new NpgsqlCommand("SELECT routine_name FROM information_schema.routines WHERE routine_schema = 'public' AND routine_type = 'PROCEDURE'", conn);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync()) procs.Add(reader.GetString(0));
                return procs;
            }
            catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or ArgumentException)
            {
                throw ETL_SQL.Connectors.Shared.ConnectorExceptionWrapper.Wrap("Postgres", ex);
            }
        }

        public string BuildConnectionString(Dictionary<string, string> properties) =>
            DatabaseConnectionStringBuilder.Build(Name, properties);

        public string? GetHost(string connectionString, Dictionary<string, string>? options = null) => GetHostStatic(connectionString, options);

        public static string? GetHostStatic(string connectionString, Dictionary<string, string>? options = null)
        {
            if (options != null && options.TryGetValue("HOST", out var host)) return host;

            try
            {
                var builder = new NpgsqlConnectionStringBuilder(connectionString);
                return builder.Host;
            }
            catch { return null; }
        }

        public ETL_SQL.Data.ICatalogMetadataProvider? GetCatalogProvider(string connectionString)
            => new PostgresCatalogProvider(connectionString);

        public async Task<IReadOnlyList<DiagnosticStep>> DiagnoseAuthenticationAsync(
            ConnectionDiagnosticAuthContext context,
            CancellationToken cancellationToken = default)
        {
            try
            {
                var connectionString = BuildDiagnosticConnectionString(context.Target, context.Options);
                await using var conn = new NpgsqlConnection(connectionString);
                await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
                return [new DiagnosticStep("AUTH", DiagnosticStatus.Ok, "Postgres authentication succeeded.")];
            }
            catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or TimeoutException or OperationCanceledException or ArgumentException)
            {
                return
                [
                    new DiagnosticStep("AUTH", DiagnosticStatus.Failed,
                        "Postgres authentication failed.",
                        "Verify HOST, DATABASE, USER/PASSWORD, SSL_MODE, account status, and pg_hba.conf policy.")
                ];
            }
        }

        // The diagnostic engine authorizes GetHost(target, options), which prefers the HOST option.
        // Build from options only when they carry that host, so the probe dials what was authorized.
        internal string BuildDiagnosticConnectionString(string target, IReadOnlyDictionary<string, string>? options)
        {
            if (options is { Count: > 0 } && options.ContainsKey("HOST"))
                return BuildConnectionString(new Dictionary<string, string>(options, StringComparer.OrdinalIgnoreCase));
            return target;
        }
    }
}
