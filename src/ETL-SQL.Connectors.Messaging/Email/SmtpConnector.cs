using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Data;

namespace ETL_SQL.Connectors.Email
{
    /// <summary>
    /// Connector for sending emails via SMTP.
    /// </summary>
    public class SmtpConnector : IConnector
    {
        internal static readonly WriteContract Contract = new(ReplaceMethod.Sends, ChangeMethod.NotSupported);
        public WriteContract DescribeWrites(IReadOnlyDictionary<string, string> options) => Contract;

        public string Name => "SMTP";
        public IReadOnlyList<string> Aliases => new[] { "EMAIL" };

        public Task<string> GetVersionAsync(IExecutionContext context, string connectionString)
        {
            return Task.FromResult("MailKit 4.15.1");
        }

        public HashSet<string> GetSupportedFunctions() => new();
        public HashSet<string> GetSupportedKeywords() => new();

        public Dictionary<string, string[]> GetSupportedOptions() => new()
        {
            { "HOST", Array.Empty<string>() },
            { "PORT", Array.Empty<string>() },
            { "USERNAME", Array.Empty<string>() },
            { "PASSWORD", Array.Empty<string>() },
            { "USE_SSL", new[] { "TRUE", "FALSE" } },
            { "DEFAULT_FROM", Array.Empty<string>() },
            { "TIMEOUT_SECONDS", Array.Empty<string>() },
            { "ALLOW_PLAINTEXT_AUTH", new[] { "OFF", "ON" } }
        };

        public Dictionary<string, string[]> GetOptionValues() => new()
        {
            { "USE_SSL", new[] { "TRUE", "FALSE" } },
            { "ALLOW_PLAINTEXT_AUTH", new[] { "OFF", "ON" } }
        };

        public string GetHelp() => "SMTP Connector: Integrated email notification service.";

        public IDataSource CreateDataSource(IExecutionContext context, string connectionString, Dictionary<string, string>? options = null)
        {
            return new SmtpDataSource(context, options ?? new Dictionary<string, string>());
        }

        public Task<IEnumerable<string>> GetTablesAsync(IExecutionContext context, string connectionString) => throw new NotSupportedException("Use IDataSource.GetTablesAsync instead.");
        public Task<IEnumerable<string>> GetViewsAsync(IExecutionContext context, string connectionString) => Task.FromResult(Enumerable.Empty<string>());

        public Task<IEnumerable<string>> GetColumnsAsync(IExecutionContext context, string connectionString, string tableName) =>
            Task.FromResult(new[] { "To", "Cc", "Bcc", "Subject", "Body", "Attachments" }.AsEnumerable());

        public Task<IEnumerable<string>> GetProceduresAsync(IExecutionContext context, string connectionString) => Task.FromResult(Enumerable.Empty<string>());

        public string BuildConnectionString(Dictionary<string, string> properties) =>
            ConnectionStringBuilder.Build(Name, properties);

        public string? GetHost(string connectionString, Dictionary<string, string>? options = null)
        {
            if (options != null && options.TryGetValue("HOST", out var host)) return host;
            return null;
        }
    }
}
