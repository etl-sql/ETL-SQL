using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace ETL_SQL.Connectors.MySql
{
    /// <summary>
    /// Logs the warnings of a native statement. A note, such as "Unknown table" from DROP TABLE IF EXISTS, is left
    /// out, and values are masked, because nobody asked for them in the log. MySQL keeps the warnings of the last statement only, so a block shows those.
    /// </summary>
    internal sealed class ServerWarnings : IDisposable
    {
        private const int MaxLogged = 20;

        private readonly MySqlConnection _connection;
        private readonly IExecutionContext _context;
        private bool _reported;

        public ServerWarnings(MySqlConnection connection, IExecutionContext context)
        {
            _connection = connection;
            _context = context;
            connection.InfoMessage += OnInfoMessage;
        }

        public void Dispose() => _connection.InfoMessage -= OnInfoMessage;

        private void OnInfoMessage(object sender, MySqlInfoMessageEventArgs e)
        {
            _reported = true;
            Log(e.Errors.Select(error => (error.Level, (int)error.ErrorCode, error.Message)));
        }

        /// <summary>
        /// The driver raises its event only for a statement without rows, so this asks the server. The statement has
        /// already run, so a failure here is logged and doesn't fail it.
        /// </summary>
        public async Task LogAfterRowsAsync(MySqlTransaction? transaction, CancellationToken cancellationToken)
        {
            if (_reported) return;
            try
            {
                var found = new List<(string, int, string)>();
                await using var command = new MySqlCommand("SHOW WARNINGS", _connection, transaction);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    found.Add((reader.GetString(0), reader.GetInt32(1), reader.GetString(2)));
                Log(found);
            }
            catch (Exception ex) when (ex is MySqlException or InvalidOperationException && !cancellationToken.IsCancellationRequested)
            {
                _context.Log($"The warnings of a MySQL statement could not be read: {ex.Message}", ConsoleColor.Yellow);
            }
        }

        // Everything before the first quoted text that isn't a column or key name.
        private static readonly Regex BeforeValue = new(
            @"^(?>(?:\b(?:column|key) '[^']*'|[^'])*)(?=')", RegexOptions.CultureInvariant);

        // The last such name at the end. The server doesn't escape a quote in a value, so an earlier one can be data.
        private static readonly Regex AfterValue = new(
            @"^.*'(?<name> for (?:column|key) '[^']*'(?: at row \d+)?)$", RegexOptions.CultureInvariant | RegexOptions.Singleline);

        /// <summary>The message with its value masked. The names of a column and a key stay.</summary>
        internal static string WithoutValues(string message)
        {
            var before = BeforeValue.Match(message);
            if (!before.Success) return message;
            return $"{before.Value}'***'{AfterValue.Match(message[(before.Length + 1)..]).Groups["name"].Value}";
        }

        private void Log(IEnumerable<(string Level, int Code, string Message)> messages)
        {
            var warnings = messages.Where(m => m.Level != "Note").ToList();
            foreach (var warning in warnings.Take(MaxLogged))
                _context.Log($"MySQL warning {warning.Code}: {WithoutValues(warning.Message)}", ConsoleColor.Yellow);
            if (warnings.Count > MaxLogged)
                _context.Log($"{warnings.Count - MaxLogged} more MySQL warnings are not shown.", ConsoleColor.Yellow);
        }
    }
}
