using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Connectors.Shared;
using Oracle.ManagedDataAccess.Client;
using Oracle.ManagedDataAccess.Types;

namespace ETL_SQL.Connectors.Oracle
{
    /// <summary>
    /// Logs what native statements write with DBMS_OUTPUT, if the connection has DBMS_OUTPUT = TRUE. Oracle keeps
    /// the lines in the session until the client asks for them. Disposing logs the lines that a failed statement left.
    /// </summary>
    internal sealed class OracleServerOutput : IAsyncDisposable
    {
        internal const string Option = "DBMS_OUTPUT";
        private const int LinesPerRead = 100;
        private const int LongestLine = 32767;
        private const int MaxLines = 10_000;
        private const int MaxCharacters = 10_000_000;
        private const string Restart = "BEGIN DBMS_OUTPUT.DISABLE; DBMS_OUTPUT.ENABLE(NULL); END;";
        private const int CleanupTimeoutSeconds = 10;

        private readonly OracleConnection _connection;
        private readonly IExecutionContext _context;
        private readonly int _timeoutSeconds;

        private OracleServerOutput(OracleConnection connection, IExecutionContext context, int timeoutSeconds)
        {
            _connection = connection;
            _context = context;
            _timeoutSeconds = timeoutSeconds;
        }

        /// <summary>Null if the connection doesn't have the option.</summary>
        public static async Task<OracleServerOutput?> StartAsync(
            OracleConnection connection, IExecutionContext context, IReadOnlyDictionary<string, string>? options,
            int timeoutSeconds, CancellationToken cancellationToken)
        {
            if (!ConnectorOptionValues.IsTrue(options, Option)) return null;

            var output = new OracleServerOutput(connection, context, timeoutSeconds);
            // A pooled session can still hold lines of an earlier run. DISABLE drops them.
            await output.RunAsync(Restart, timeoutSeconds, cancellationToken);
            return output;
        }

        /// <summary>
        /// Logs the lines written so far, up to a limit. The statement has already run, so a failure here is logged and doesn't fail it.
        /// </summary>
        public Task LogAsync(CancellationToken cancellationToken) => LogAsync(_timeoutSeconds, cancellationToken);

        private async Task LogAsync(int timeoutSeconds, CancellationToken cancellationToken)
        {
            try
            {
                using var command = _connection.CreateCommand();
                command.CommandText = "BEGIN DBMS_OUTPUT.GET_LINES(:lines, :count); END;";
                command.BindByName = true;
                command.CommandTimeout = timeoutSeconds;
                var lines = new OracleParameter("lines", OracleDbType.Varchar2, LinesPerRead, null, ParameterDirection.Output)
                {
                    CollectionType = OracleCollectionType.PLSQLAssociativeArray,
                    ArrayBindSize = new int[LinesPerRead]
                };
                Array.Fill(lines.ArrayBindSize, LongestLine);
                var count = new OracleParameter("count", OracleDbType.Int32, ParameterDirection.InputOutput);
                command.Parameters.Add(lines);
                command.Parameters.Add(count);

                int read, logged = 0;
                long characters = 0;
                do
                {
                    count.Value = LinesPerRead;
                    await command.ExecuteNonQueryAsync(cancellationToken);
                    read = ((OracleDecimal)count.Value).ToInt32();
                    if (read == 0) break;
                    if (logged >= MaxLines || characters >= MaxCharacters)
                    {
                        _context.Log($"The rest of the DBMS_OUTPUT lines is not shown after {logged} lines.", ConsoleColor.Yellow);
                        await RunAsync(Restart, timeoutSeconds, cancellationToken);
                        break;
                    }
                    var values = (OracleString[])lines.Value;
                    for (int i = 0; i < read; i++)
                    {
                        var line = values[i].IsNull ? string.Empty : values[i].Value;
                        _context.Log(line, ConsoleColor.Cyan);
                        logged++;
                        characters += line.Length;
                    }
                } while (read == LinesPerRead);
            }
            catch (Exception ex) when (IsProviderFailure(ex) && !cancellationToken.IsCancellationRequested)
            {
                _context.Log($"The DBMS_OUTPUT lines of an Oracle statement could not be read: {ex.Message}", ConsoleColor.Yellow);
            }
        }

        public async ValueTask DisposeAsync()
        {
            // Without the token of the run, so that a cancelled statement still shows how far it came. One deadline
            // covers all of it, so that it can't hold up the run.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(CleanupTimeoutSeconds));
            try
            {
                await LogAsync(CleanupTimeoutSeconds, deadline.Token);
                await RunAsync("BEGIN DBMS_OUTPUT.DISABLE; END;", CleanupTimeoutSeconds, deadline.Token);
            }
            catch (Exception ex) when (IsProviderFailure(ex) || ex is OperationCanceledException)
            {
                _context.Log($"Reading the DBMS_OUTPUT lines of an Oracle statement did not finish: {ex.Message}", ConsoleColor.Yellow);
            }
        }

        private async Task RunAsync(string sql, int timeoutSeconds, CancellationToken cancellationToken)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = sql;
            command.CommandTimeout = timeoutSeconds;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        private static bool IsProviderFailure(Exception ex) => ex is OracleException or InvalidOperationException;
    }
}
