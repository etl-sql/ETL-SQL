using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Files;
using ETL_SQL.Data;

namespace ETL_SQL.Connectors.Json
{
    /// <summary>
    /// Connector for JSON data files.
    /// </summary>
    public class JsonConnector : IConnector
    {
        public WriteContract DescribeWrites(IReadOnlyDictionary<string, string> options) => Contract;

        internal static readonly WriteContract Contract = WriteContract.StagedFile with
        {
            Types = TypeAnswers.Of(
                ("BIT", new(TypeFit.Exact, "true or false")),
                ("TINYINT", new(TypeFit.Converted, "number")),
                ("SMALLINT", new(TypeFit.Converted, "number")),
                ("INT", new(TypeFit.Converted, "number")),
                ("BIGINT", new(TypeFit.Converted, "number")),
                ("DECIMAL", new(TypeFit.Exact, "number")),
                ("REAL", new(TypeFit.Converted, "number")),
                ("FLOAT", new(TypeFit.Converted, "number")),
                ("DATE", new(TypeFit.Converted, "string")),
                ("TIME", new(TypeFit.Converted, "string")),
                ("DATETIME", new(TypeFit.Converted, "string")),
                ("DATETIMEOFFSET", new(TypeFit.Converted, "string")),
                ("UNIQUEIDENTIFIER", new(TypeFit.Converted, "string")),
                ("VARCHAR", new(TypeFit.Exact, "string", Keeps: "with `TRIM = OFF`. Without it, spaces at both ends are left out")),
                ("VARBINARY", new(TypeFit.Converted, "base64 string")))
        };

        public string Name => "JSON";
        public IReadOnlyList<string> Aliases => Array.Empty<string>();
        public bool IsFileBased => true;


        public Task<string> GetVersionAsync(IExecutionContext context, string connectionString) => Task.FromResult("JSON FlatFile Engine 1.0");

        public HashSet<string> GetSupportedFunctions() => new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> GetSupportedKeywords() => new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, string[]> GetSupportedOptions() => new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            { "PATH", Array.Empty<string>() },
            { "ROOT_PATH", Array.Empty<string>() },
            { "COMPRESS", new[] { "ON", "OFF" } },
            { "ENCODING", new[] { "UTF8", "ANSI", "UTF16", "UNICODE", "LATIN1" } },
            { "TRIM", new[] { "ON", "OFF" } },
            { "TRANSACTIONAL", new[] { "ON", "OFF", "TRUE", "FALSE" } }
        }.WithEncryption();

        public Dictionary<string, string[]> GetOptionValues() => new(StringComparer.OrdinalIgnoreCase)
        {
            { "ENCRYPT", FileEncryptionHelp.Modes }
        };

        public string GetHelp() =>
            "JSON Connector: Connects to JSON files.\n" +
            "Options:\n" +
            "  ROOT_PATH: JSONPath to the data array (e.g. '$.Rows')\n" +
            "  COMPRESS: ON | OFF (ZIP archive; adds .zip to the name)\n" +
            FileEncryptionHelp.Text + "\n" +
            "  TRANSACTIONAL: ON | OFF (Accepted for older scripts; every write is staged and renamed atomically)";

        public IDataSource CreateDataSource(IExecutionContext context, string connectionString, Dictionary<string, string>? options = null)
        {
            return new JsonDataSource(context, connectionString, options);
        }

        public Task<IEnumerable<string>> GetTablesAsync(IExecutionContext context, string connectionString) => Task.FromResult<IEnumerable<string>>(new[] { "FILE" });

        public Task<IEnumerable<string>> GetViewsAsync(IExecutionContext context, string connectionString) => Task.FromResult(Enumerable.Empty<string>());

        public Task<IEnumerable<string>> GetColumnsAsync(IExecutionContext context, string connectionString, string tableName) => Task.FromResult(Enumerable.Empty<string>());

        public Task<IEnumerable<string>> GetProceduresAsync(IExecutionContext context, string connectionString) => Task.FromResult(Enumerable.Empty<string>());

        public string BuildConnectionString(Dictionary<string, string> properties) =>
            ConnectionStringBuilder.Build(Name, properties);
    }
}
