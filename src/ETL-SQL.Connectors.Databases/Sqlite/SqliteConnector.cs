using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Data;
using Microsoft.Data.Sqlite;

namespace ETL_SQL.Connectors.Sqlite
{
    public class SqliteConnector : IConnector
    {
        private static readonly IReadOnlyDictionary<string, TypeAnswer> Types = TypeAnswers.Of(
            ("BIT", new(TypeFit.Converted, "INTEGER")),
            ("TINYINT", new(TypeFit.Converted, "INTEGER")),
            ("SMALLINT", new(TypeFit.Converted, "INTEGER")),
            ("INT", new(TypeFit.Converted, "INTEGER")),
            ("BIGINT", new(TypeFit.Exact, "INTEGER")),
            ("DECIMAL", new(TypeFit.Converted, "TEXT")),
            ("REAL", new(TypeFit.Converted, "REAL")),
            ("FLOAT", new(TypeFit.Exact, "REAL")),
            ("DATE", new(TypeFit.Converted, "TEXT")),
            ("TIME", new(TypeFit.Converted, "TEXT")),
            ("DATETIME", new(TypeFit.Converted, "TEXT")),
            ("DATETIMEOFFSET", new(TypeFit.Converted, "TEXT")),
            ("UNIQUEIDENTIFIER", new(TypeFit.Converted, "TEXT")),
            ("VARCHAR", new(TypeFit.Exact, "TEXT")),
            ("VARBINARY", new(TypeFit.Exact, "BLOB")));

        internal static readonly WriteContract Contract = new(ReplaceMethod.NotSupported, ChangeMethod.Rewrite)
        {
            Types = Types,
            Notices =
            [
                new(WriteAction.UpdateAndDelete, NoticeLevel.Refused, "ETLSQL-SQLITE-PROFILE-Mutation",
                    "ETL-SQL does not run UPDATE or DELETE on SQLite.", "Run the statement inside EXECUTE ... BEGIN ... END.")
            ]
        };
        public WriteContract DescribeWrites(IReadOnlyDictionary<string, string> options) => Contract;

        public string Name => "SQLITE";
        public IReadOnlyList<string> Aliases => new[] { "SQLITE3" };
        // SQLite is SQL-capable even though its Data Source may be a file. SqliteDataSource resolves
        // the Data Source component itself so a full provider connection string is never mistaken
        // for a filesystem path by the generic file-connector handler.
        public bool IsFileBased => false;

        public async Task<string> GetVersionAsync(IExecutionContext context, string connectionString)
        {
            await using var ds = new SqliteDataSource(context, connectionString, null, null);
            return await ds.GetVersionAsync();
        }

        public HashSet<string> GetSupportedFunctions() => SqliteSyntax.GetSupportedFunctions();
        public HashSet<string> GetSupportedKeywords() => SqliteSyntax.GetSupportedKeywords();
        public HashSet<string> GetExcludedKeywords() => SqliteSyntax.Exclusions;

        public string GetHelp() =>
            "SQLITE Connector: Connects to local or in-memory SQLite databases.\n" +
            "Options:\n" +
            "  DATABASE: File path to the SQLite database (e.g., C:\\data\\sqlite.db) or ':memory:'.\n" +
            "  MODE: Open mode (ReadWriteCreate, ReadWrite, ReadOnly, Memory). Use 'ReadOnly' to reject writes.\n" +
            "  JOURNAL_MODE: Journal mode applied on open (DELETE, TRUNCATE, PERSIST, WAL, MEMORY, OFF).\n" +
            "  BUSY_TIMEOUT_MS: Non-negative lock wait timeout in milliseconds applied on open.\n" +
            "  TIMEOUT_SECONDS: Connection timeout in seconds.\n" +
            "  TABLE: Pre-selects a default table context.\n" +
            "Positional form:\n" +
            "  CREATE CONNECTION ro_db AS SQLITE('Data Source=app.db;Mode=ReadOnly;');";

        public Dictionary<string, string[]> GetSupportedOptions() => new(StringComparer.OrdinalIgnoreCase)
        {
            { "DATABASE", Array.Empty<string>() },
            { "MODE", new[] { "ReadWriteCreate", "ReadWrite", "ReadOnly", "Memory" } },
            { "JOURNAL_MODE", new[] { "DELETE", "TRUNCATE", "PERSIST", "WAL", "MEMORY", "OFF" } },
            { "BUSY_TIMEOUT_MS", Array.Empty<string>() },
            { "TIMEOUT_SECONDS", Array.Empty<string>() },
            { "TABLE", Array.Empty<string>() }
        };

        public Dictionary<string, string[]> GetOptionValues() => new();

        public IDataSource CreateDataSource(IExecutionContext context, string connectionString, Dictionary<string, string>? options = null)
        {
            string? table = null;
            options?.TryGetValue("TABLE", out table);
            return new SqliteDataSource(context, connectionString, table, options);
        }

        public Task<IEnumerable<string>> GetTablesAsync(IExecutionContext context, string connectionString) => throw new NotSupportedException("Use IDataSource.GetTablesAsync instead.");
        public Task<IEnumerable<string>> GetViewsAsync(IExecutionContext context, string connectionString) => throw new NotSupportedException("Use IDataSource.GetViewsAsync instead.");
        public Task<IEnumerable<string>> GetColumnsAsync(IExecutionContext context, string connectionString, string tableName) => throw new NotSupportedException("Use IDataSource.GetColumnsAsync instead.");
        public Task<IEnumerable<string>> GetProceduresAsync(IExecutionContext context, string connectionString) => Task.FromResult<IEnumerable<string>>(Array.Empty<string>());

        public string BuildConnectionString(Dictionary<string, string> properties)
        {
            if (properties.TryGetValue("JOURNAL_MODE", out var journalMode))
                SqliteDataSource.ValidateJournalMode(journalMode);

            if (properties.TryGetValue("BUSY_TIMEOUT_MS", out var busyTimeout))
                SqliteDataSource.ValidateBusyTimeoutMs(busyTimeout);

            string path = properties.GetValueOrDefault("DATABASE", "");
            if (string.IsNullOrEmpty(path))
            {
                return "Data Source=:memory:";
            }

            var builder = new SqliteConnectionStringBuilder();
            builder.DataSource = path;

            if (properties.TryGetValue("MODE", out var modeStr) && !string.IsNullOrWhiteSpace(modeStr))
            {
                if (!Enum.TryParse<SqliteOpenMode>(modeStr.Trim(), ignoreCase: true, out var parsedMode)
                    || !Enum.IsDefined(parsedMode))
                {
                    throw new ETL_SQL.Core.Common.Exceptions.ExecutionException(
                        $"Invalid SQLITE MODE '{modeStr}'. Allowed values: ReadWriteCreate, ReadWrite, ReadOnly, Memory.");
                }
                builder.Mode = parsedMode;
            }

            if (properties.TryGetValue("TIMEOUT_SECONDS", out var timeoutStr) && int.TryParse(timeoutStr, out var timeout))
            {
                builder.DefaultTimeout = timeout;
            }

            return builder.ConnectionString;
        }

        public string? GetHost(string connectionString, Dictionary<string, string>? options = null) => null;
    }
}
