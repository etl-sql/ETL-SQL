using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Files;
using ETL_SQL.Connectors.Json;
using ETL_SQL.Connectors.Xml;
using ETL_SQL.Core;
using ETL_SQL.Data;

namespace ETL_SQL.Connectors.FlatFile
{
    /// <summary>
    /// Connector for delimited text files (CSV, TSV, Fixed-width, Pipe-delimited).
    /// </summary>
    public class FlatFileConnector : IConnector
    {
        public WriteContract DescribeWrites(IReadOnlyDictionary<string, string> options) => Contract;

        internal static readonly WriteContract Contract = WriteContract.StagedFile with
        {
            Types = TypeAnswers.Of(
                ("BIT", new(TypeFit.Converted, "text")),
                ("TINYINT", new(TypeFit.Converted, "text")),
                ("SMALLINT", new(TypeFit.Converted, "text")),
                ("INT", new(TypeFit.Converted, "text")),
                ("BIGINT", new(TypeFit.Converted, "text")),
                ("DECIMAL", new(TypeFit.Converted, "text")),
                ("REAL", new(TypeFit.Converted, "text")),
                ("FLOAT", new(TypeFit.Converted, "text")),
                ("DATE", new(TypeFit.Converted, "text")),
                ("TIME", new(TypeFit.Converted, "text")),
                ("DATETIME", new(TypeFit.Converted, "text")),
                ("DATETIMEOFFSET", new(TypeFit.Converted, "text")),
                ("UNIQUEIDENTIFIER", new(TypeFit.Converted, "text")),
                ("VARCHAR", new(TypeFit.Exact, "text", Keeps: "with `TRIM = OFF`. Without it, spaces at both ends are left out. A blank text is read as NULL")),
                ("VARBINARY", new(TypeFit.Converted, "hexadecimal text")))
        };

        public string Name => "FLATFILE";
        public IReadOnlyList<string> Aliases => new[] { "CSV" };
        public bool IsFileBased => true;


        public Task<string> GetVersionAsync(IExecutionContext context, string connectionString) => Task.FromResult("FlatFile Engine 1.0");

        public HashSet<string> GetSupportedFunctions() => new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> GetSupportedKeywords() => new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, string[]> GetSupportedOptions() => new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            { "PATH", Array.Empty<string>() },
            { "HEADER", new[] { "ON", "OFF" } },
            { "DELIMITER", new[] { "COMMA", "PIPE", "TAB", "SEMICOLON", "COLON", "TILDE" } },
            { "ROW_DELIMITER", new[] { "LF", "CR", "CRLF", "TILDE", "SEMICOLON", "COLON", "COMMA", "TAB", "PIPE" } },
            { "ENCODING", new[] { "UTF8", "ANSI" } },
            { "BOM", new[] { "ON", "OFF" } },
            { "TEXT_QUALIFIER", new[] { "DOUBLEQUOTE", "SINGLEQUOTE", "DOUBLEQUOTES", "SINGLEQUOTES" } },
            { "ESCAPE_CHAR", Array.Empty<string>() },
            { "NULL_AS", new[] { "NULL", "EMPTY", "BACKSLASH_N" } },
            { "DATE_FORMAT", Array.Empty<string>() },
            { "STRICT_SCHEMA", new[] { "ON", "OFF" } },
            { "IGNORE_EXTRA_COLUMNS", new[] { "ON", "OFF", "TRUE", "FALSE" } },
            { "NULL_MISSING_COLUMNS", new[] { "ON", "OFF", "TRUE", "FALSE" } },
            { "MAP_BY_HEADER_NAME", new[] { "ON", "OFF", "TRUE", "FALSE" } },
            { "START_AT", Array.Empty<string>() },
            { "END_AT", Array.Empty<string>() },
            { "COUNT_AT_END", new[] { "ON", "OFF" } },
            { "COMPRESS", new[] { "ON", "OFF" } },
            { "TRANSACTIONAL", new[] { "ON", "OFF" } },
            { "CULTURE", Array.Empty<string>() },
            { "TRIM", new[] { "ON", "OFF" } },
            { "FORMAT", new[] { "DELIMITED", "FIXED" } },
            { "EXPECTED_HASH", Array.Empty<string>() },
            { "WAIT_FOR_LOCK", new[] { "ON", "OFF", "TRUE", "FALSE" } },
            { "LOCK_TIMEOUT_SEC", Array.Empty<string>() },
            { "TRUNCATE_STRING", new[] { "ON", "OFF" } }
        }.WithEncryption();

        public Dictionary<string, string[]> GetOptionValues() => new(StringComparer.OrdinalIgnoreCase)
        {
            { "HEADER", new[] { "ON", "OFF" } },
            { "DELIMITER", new[] { "COMMA", "PIPE", "TAB", "SEMICOLON", "COLON", "TILDE" } },
            { "ROW_DELIMITER", new[] { "LF", "CR", "CRLF", "TILDE", "SEMICOLON", "COLON", "COMMA", "TAB", "PIPE" } },
            { "ENCODING", new[] { "UTF8", "ANSI", "UTF16", "LATIN1", "UNICODE", "UTF32", "ASCII" } },
            { "BOM", new[] { "ON", "OFF" } },
            { "TEXT_QUALIFIER", new[] { "DOUBLEQUOTE", "SINGLEQUOTE", "DOUBLEQUOTES", "SINGLEQUOTES" } },
            { "NULL_AS", new[] { "NULL", "EMPTY", "BACKSLASH_N" } },
            { "STRICT_SCHEMA", new[] { "ON", "OFF" } },
            { "IGNORE_EXTRA_COLUMNS", new[] { "ON", "OFF" } },
            { "NULL_MISSING_COLUMNS", new[] { "ON", "OFF" } },
            { "MAP_BY_HEADER_NAME", new[] { "ON", "OFF" } },
            { "TRIM", new[] { "ON", "OFF" } },
            { "FORMAT", new[] { "DELIMITED", "FIXED" } },
            { "TRUNCATE_STRING", new[] { "ON", "OFF" } },
            { "TRANSACTIONAL", new[] { "ON", "OFF" } },
            { "ENCRYPT", FileEncryptionHelp.Modes }
        };

        public string GetHelp() =>
            "FLATFILE Connector: High-performance delimited text processing.\n" +
            "Options:\n" +
            "  DELIMITER: COMMA | PIPE | TAB | SEMICOLON | COLON | TILDE | <char>\n" +
            "  HEADER: ON (default) | OFF\n" +
            "  ENCODING: UTF8 | ANSI | UTF16 | LATIN1 | UNICODE | UTF32 | ASCII\n" +
            "  BOM: ON (default) | OFF (byte order mark at the start of a written UTF8/UTF16/UTF32 file)\n" +
            "  CULTURE: Locale for parsing (e.g. 'en-US', 'de-DE')\n" +
            "  TRIM: ON (default) | OFF (Whitespace management)\n" +
            "  TEXT_QUALIFIER: DOUBLEQUOTE | SINGLEQUOTE\n" +
            "  ESCAPE_CHAR: Character used to escape delimiters within fields (e.g. '\\')\n" +
            "  ROW_DELIMITER: LF | CR | CRLF\n" +
            "  NULL_AS: NULL | EMPTY | BACKSLASH_N  (no default — omit to preserve raw strings)\n" +
            "           Pass multiple sentinels as a bracket list: NULL_AS=['NULL','EMPTY']\n" +
            "           The first value in the list is written for nulls on output.\n" +
            "  DATE_FORMAT: Date parsing format string (e.g. 'yyyy-MM-dd')\n" +
            "  STRICT_SCHEMA: ON | OFF (Enforces column counts)\n" +
            "  START_AT: <n> (Skip n lines before the header)\n" +
            "  END_AT: <n> (Skip n rows at the end)\n" +
            "  COUNT_AT_END: ON (Validate row count at trailer)\n" +
            "  COMPRESS: ON | OFF (ZIP archive; adds .zip to the name)\n" +
            FileEncryptionHelp.Text;

        public IDataSource CreateDataSource(IExecutionContext context, string connectionString, Dictionary<string, string>? options = null)
             => CreateDataSource(context, connectionString, options, null);

        public IDataSource CreateDataSource(IExecutionContext context, string connectionString, Dictionary<string, string>? options, IEnumerable<ColumnDefinition>? templateSchema)
        {
            if (connectionString.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                return new JsonDataSource(context, connectionString, options);
            if (connectionString.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                return new XmlDataSource(context, connectionString, options);
            return new FlatFileDataSource(context, connectionString, options, templateSchema);
        }


        public Task<IEnumerable<string>> GetTablesAsync(IExecutionContext context, string connectionString)
        {
            var path = connectionString.Trim('\'', '\"', ' ', '(', ')');
            var fileName = System.IO.Path.GetFileNameWithoutExtension(path);
            if (string.IsNullOrEmpty(fileName)) fileName = "Table";
            return Task.FromResult<IEnumerable<string>>(new[] { fileName, "FILE" });
        }

        public Task<IEnumerable<string>> GetViewsAsync(IExecutionContext context, string connectionString) => Task.FromResult(Enumerable.Empty<string>());

        public Task<IEnumerable<string>> GetColumnsAsync(IExecutionContext context, string connectionString, string tableName) => throw new NotSupportedException("Use IDataSource.GetColumnsAsync instead.");

        public Task<IEnumerable<string>> GetProceduresAsync(IExecutionContext context, string connectionString) => Task.FromResult(Enumerable.Empty<string>());

        public string BuildConnectionString(Dictionary<string, string> properties) =>
            ConnectionStringBuilder.Build(Name, properties);
    }
}
