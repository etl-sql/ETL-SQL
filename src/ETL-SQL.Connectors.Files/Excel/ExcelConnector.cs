using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Files;
using ETL_SQL.Connectors.FlatFile;
using ETL_SQL.Data;

namespace ETL_SQL.Connectors.Excel
{
    public class ExcelConnector : IConnector
    {
        public WriteContract DescribeWrites(IReadOnlyDictionary<string, string> options) => Contract;

        internal static readonly WriteContract Contract = WriteContract.StagedFile with
        {
            Types = TypeAnswers.Of(
                ("BIT", new(TypeFit.Exact, "boolean")),
                ("TINYINT", new(TypeFit.Converted, "number")),
                ("SMALLINT", new(TypeFit.Converted, "number")),
                ("INT", new(TypeFit.Converted, "number")),
                ("BIGINT", new(TypeFit.Checked, "number", "VARCHAR")),
                ("DECIMAL", new(TypeFit.Checked, "number", "VARCHAR", Keeps: "with 15 digits if it has a fraction")),
                ("REAL", new(TypeFit.Converted, "number")),
                ("FLOAT", new(TypeFit.Converted, "number")),
                ("DATE", new(TypeFit.Checked, "date", "VARCHAR")),
                ("TIME", new(TypeFit.Converted, "text")),
                ("DATETIME", new(TypeFit.Checked, "date", "VARCHAR", Keeps: "to the millisecond", Back: "...")),
                ("DATETIMEOFFSET", new(TypeFit.Converted, "text")),
                ("UNIQUEIDENTIFIER", new(TypeFit.Converted, "text")),
                ("VARCHAR", new(TypeFit.Exact, "text", Keeps: "with a line feed for each line break. An empty text is read as NULL. A text that starts like a formula gets a ' in front")),
                ("VARBINARY", new(TypeFit.Converted, "hexadecimal text")))
        };

        public string Name => "EXCEL";
        public IReadOnlyList<string> Aliases => Array.Empty<string>();
        public bool IsFileBased => true;


        public Task<string> GetVersionAsync(IExecutionContext context, string connectionString) => Task.FromResult("Excel Engine 1.0");

        public HashSet<string> GetSupportedFunctions() => new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> GetSupportedKeywords() => new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, string[]> GetSupportedOptions() => new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            { "PATH", Array.Empty<string>() },
            { "SHEET", Array.Empty<string>() },
            { "SHEET_INDEX", Array.Empty<string>() },
            { "START_ROW", Array.Empty<string>() },
            { "HEADER", new[] { "ON", "OFF" } },
            { "RANGE", Array.Empty<string>() },
            { "COMPRESS", new[] { "ON", "OFF" } },
            { "TRANSACTIONAL", new[] { "ON", "OFF", "TRUE", "FALSE" } },
            { "OVERWRITE_WORKBOOK", new[] { "ON", "OFF", "TRUE", "FALSE" } },
            { "IGNORE_EXTRA_COLUMNS", new[] { "ON", "OFF", "TRUE", "FALSE" } },
            { "NULL_MISSING_COLUMNS", new[] { "ON", "OFF", "TRUE", "FALSE" } },
            { "MAP_BY_HEADER_NAME", new[] { "ON", "OFF", "TRUE", "FALSE" } }
        }.WithEncryption();

        public Dictionary<string, string[]> GetOptionValues() => new(StringComparer.OrdinalIgnoreCase)
        {
            { "HEADER", new[] { "ON", "OFF" } },
            { "COMPRESS", new[] { "ON", "OFF" } },
            { "ENCRYPT", FileEncryptionHelp.Modes },
            { "OVERWRITE_WORKBOOK", new[] { "ON", "OFF" } },
            { "IGNORE_EXTRA_COLUMNS", new[] { "ON", "OFF" } },
            { "NULL_MISSING_COLUMNS", new[] { "ON", "OFF" } },
            { "MAP_BY_HEADER_NAME", new[] { "ON", "OFF" } }
        };

        public string GetHelp() =>
            "EXCEL Connector: Connects to Excel workbooks (.xlsx, .xls, .xlsb).\n" +
            "Options:\n" +
            "  SHEET: Name of the sheet to read (default: first sheet; mutually exclusive with SHEET_INDEX)\n" +
            "  SHEET_INDEX: 1-based worksheet position (mutually exclusive with SHEET; reads only)\n" +
            "  START_ROW: 1-based row number where the header or data begins (skips banner rows; reads only)\n" +
            "  HEADER: ON (default) | OFF (First row is column names)\n" +
            "  RANGE: Cell range to read (e.g. 'A1:D100')\n" +
            "  COMPRESS: ON | OFF (ZIP archive; adds .zip to the name)\n" +
            FileEncryptionHelp.Text + "\n" +
            "  OVERWRITE_WORKBOOK: ON | OFF (default: OFF — preserve other sheets on write; ON replaces entire workbook)\n" +
            "  TRANSACTIONAL: ON | OFF (Accepted for older scripts; every write is staged and renamed atomically)";

        public IDataSource CreateDataSource(IExecutionContext context, string connectionString, Dictionary<string, string>? options = null)
            => CreateDataSource(context, connectionString, options, null);

        public IDataSource CreateDataSource(IExecutionContext context, string connectionString, Dictionary<string, string>? options, IEnumerable<ColumnDefinition>? templateSchema)
            => new ExcelDataSource(context, connectionString, options, templateSchema);

        public Task<IEnumerable<string>> GetTablesAsync(IExecutionContext context, string connectionString) => Task.FromResult(Enumerable.Empty<string>());
        public Task<IEnumerable<string>> GetViewsAsync(IExecutionContext context, string connectionString) => Task.FromResult(Enumerable.Empty<string>());
        public Task<IEnumerable<string>> GetColumnsAsync(IExecutionContext context, string connectionString, string tableName) => Task.FromResult(Enumerable.Empty<string>());
        public Task<IEnumerable<string>> GetProceduresAsync(IExecutionContext context, string connectionString) => Task.FromResult(Enumerable.Empty<string>());

        /// <summary>Builds an Excel file path from named properties.</summary>
        public string BuildConnectionString(Dictionary<string, string> properties) =>
            ConnectionStringBuilder.Build(Name, properties);
    }
}
