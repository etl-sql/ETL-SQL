using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Files;
using ETL_SQL.Data;

namespace ETL_SQL.Connectors.Xml
{
    /// <summary>
    /// Connector for XML data files.
    /// Supports XPath-based data extraction.
    /// </summary>
    public class XmlConnector : IConnector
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
                ("VARCHAR", new(TypeFit.Exact, "text", Keeps: "with `TRIM = OFF`. Without it, spaces at both ends are left out")),
                ("VARBINARY", new(TypeFit.Converted, "base64 text")))
        };

        public string Name => "XML";
        public IReadOnlyList<string> Aliases => Array.Empty<string>();
        public bool IsFileBased => true;


        public Task<string> GetVersionAsync(IExecutionContext context, string connectionString) => Task.FromResult("XML FlatFile Engine 1.0");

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
            "XML Connector: Connects to XML files.\n" +
            "Options:\n" +
            "  ROOT_PATH: Path to the element that contains the rows (e.g. '/Envelope/Catalog')\n" +
            "  COMPRESS: ON | OFF (ZIP archive; adds .zip to the name)\n" +
            FileEncryptionHelp.Text + "\n" +
            "  TRANSACTIONAL: ON | OFF (Accepted for older scripts; every write is staged and renamed atomically)";

        public IDataSource CreateDataSource(IExecutionContext context, string connectionString, Dictionary<string, string>? options = null)
        {
            return new XmlDataSource(context, connectionString, options);
        }

        // Matches XmlDataSource.GetTablesAsync: an XML connection exposes one table, ROOT.
        public Task<IEnumerable<string>> GetTablesAsync(IExecutionContext context, string connectionString) => Task.FromResult<IEnumerable<string>>(new[] { "ROOT" });

        public Task<IEnumerable<string>> GetViewsAsync(IExecutionContext context, string connectionString) => Task.FromResult(Enumerable.Empty<string>());

        public Task<IEnumerable<string>> GetColumnsAsync(IExecutionContext context, string connectionString, string tableName) => Task.FromResult(Enumerable.Empty<string>());

        public Task<IEnumerable<string>> GetProceduresAsync(IExecutionContext context, string connectionString) => Task.FromResult(Enumerable.Empty<string>());

        public string BuildConnectionString(Dictionary<string, string> properties) =>
            ConnectionStringBuilder.Build(Name, properties);
    }
}
