using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Files;
using ETL_SQL.Data;

namespace ETL_SQL.Connectors.Parquet
{
    /// <summary>
    /// Connector for Apache Parquet columnar storage files.
    /// Supports high-performance reading and writing of columnar data.
    /// </summary>
    public class ParquetConnector : IConnector
    {
        public WriteContract DescribeWrites(IReadOnlyDictionary<string, string> options) => Contract;

        internal static readonly WriteContract Contract = WriteContract.StagedFile with
        {
            Types = TypeAnswers.Of(
                ("BIT", new(TypeFit.Exact, "BOOLEAN")),
                ("TINYINT", new(TypeFit.Exact, "UINT_8")),
                ("SMALLINT", new(TypeFit.Exact, "INT_16")),
                ("INT", new(TypeFit.Exact, "INT32")),
                ("BIGINT", new(TypeFit.Exact, "INT64")),
                ("DECIMAL", new(TypeFit.Checked, "DECIMAL(38, 18 or more)", "DECIMAL(38,18)", Back: "...")),
                ("REAL", new(TypeFit.Converted, "DOUBLE")),
                ("FLOAT", new(TypeFit.Exact, "DOUBLE")),
                ("DATE", new(TypeFit.Exact, "DATE")),
                ("TIME", new(TypeFit.Converted, "STRING")),
                ("DATETIME", new(TypeFit.Exact, "INT96")),
                ("DATETIMEOFFSET", new(TypeFit.Converted, "STRING")),
                ("UNIQUEIDENTIFIER", new(TypeFit.Converted, "STRING")),
                ("VARCHAR", new(TypeFit.Exact, "STRING")),
                ("VARBINARY", new(TypeFit.Exact, "BYTE_ARRAY")))
        };

        public string Name => "PARQUET";
        public IReadOnlyList<string> Aliases => Array.Empty<string>();
        public bool IsFileBased => true;


        public Task<string> GetVersionAsync(IExecutionContext context, string connectionString) => Task.FromResult("Parquet Engine 1.0 (Parquet.Net)");

        public HashSet<string> GetSupportedFunctions() => new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> GetSupportedKeywords() => new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, string[]> GetSupportedOptions() => new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            { "PATH", Array.Empty<string>() },
            { "COMPRESSION", new[] { "SNAPPY", "GZIP", "LZO", "BROTLI", "LZ4", "ZSTD", "UNCOMPRESSED" } },
            { "TRANSACTIONAL", new[] { "ON", "OFF", "TRUE", "FALSE" } }
        }.WithEncryption();

        public Dictionary<string, string[]> GetOptionValues() => new(StringComparer.OrdinalIgnoreCase)
        {
            { "ENCRYPT", FileEncryptionHelp.Modes }
        };

        public string GetHelp() =>
            "Parquet Connector: Connects to Apache Parquet files.\n" +
            "Options:\n" +
            "  COMPRESSION: SNAPPY (default) | GZIP | LZO | BROTLI | LZ4 | ZSTD | UNCOMPRESSED\n" +
            FileEncryptionHelp.Text + "\n" +
            "  TRANSACTIONAL: ON | OFF (Accepted for older scripts; every write is staged and renamed atomically)";

        public IDataSource CreateDataSource(IExecutionContext context, string connectionString, Dictionary<string, string>? options = null)
            => new ParquetDataSource(context, connectionString, options);

        public Task<IEnumerable<string>> GetTablesAsync(IExecutionContext context, string connectionString) => Task.FromResult<IEnumerable<string>>(new[] { "FILE" });
        public Task<IEnumerable<string>> GetViewsAsync(IExecutionContext context, string connectionString) => Task.FromResult(Enumerable.Empty<string>());
        public Task<IEnumerable<string>> GetColumnsAsync(IExecutionContext context, string connectionString, string tableName) => Task.FromResult(Enumerable.Empty<string>());
        public Task<IEnumerable<string>> GetProceduresAsync(IExecutionContext context, string connectionString) => Task.FromResult(Enumerable.Empty<string>());

        public string BuildConnectionString(Dictionary<string, string> properties) =>
            ConnectionStringBuilder.Build(Name, properties);
    }
}
