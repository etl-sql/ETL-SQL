using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Files;
using ETL_SQL.Data;

namespace ETL_SQL.Connectors.Avro
{
    /// <summary>
    /// Connector for Apache Avro data files.
    /// </summary>
    public class AvroConnector : IConnector
    {
        public WriteContract DescribeWrites(IReadOnlyDictionary<string, string> options) => WriteContract.StagedFile;

        public string Name => "AVRO";
        public IReadOnlyList<string> Aliases => Array.Empty<string>();
        public bool IsFileBased => true;


        public Task<string> GetVersionAsync(IExecutionContext context, string connectionString) => Task.FromResult("Avro Data Connector v1.0 (Apache.Avro)");

        public HashSet<string> GetSupportedFunctions() => new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> GetSupportedKeywords() => new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, string[]> GetSupportedOptions() => new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            { "PATH", Array.Empty<string>() },
            { "SCHEMA_FILE", Array.Empty<string>() }
        }.WithEncryption();

        public Dictionary<string, string[]> GetOptionValues() => new(StringComparer.OrdinalIgnoreCase)
        {
            { "ENCRYPT", FileEncryptionHelp.Modes }
        };

        public string GetHelp() =>
            "Avro Connector: Connects to Apache Avro files.\n" +
            "Options:\n" +
            "  SCHEMA_FILE: Optional path to an Avro schema (.avsc) file.\n" +
            FileEncryptionHelp.Text;

        public IDataSource CreateDataSource(IExecutionContext context, string connectionString, Dictionary<string, string>? options = null)
            => new AvroDataSource(context, connectionString, options);

        public Task<IEnumerable<string>> GetTablesAsync(IExecutionContext context, string connectionString) => Task.FromResult(Enumerable.Empty<string>());
        public Task<IEnumerable<string>> GetViewsAsync(IExecutionContext context, string connectionString) => Task.FromResult(Enumerable.Empty<string>());
        public Task<IEnumerable<string>> GetColumnsAsync(IExecutionContext context, string connectionString, string tableName) => Task.FromResult(Enumerable.Empty<string>());
        public Task<IEnumerable<string>> GetProceduresAsync(IExecutionContext context, string connectionString) => Task.FromResult(Enumerable.Empty<string>());

        public string BuildConnectionString(Dictionary<string, string> properties) =>
            ConnectionStringBuilder.Build(Name, properties);
    }
}
