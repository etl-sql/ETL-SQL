using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Execution;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Services;
using ETL_SQL.Services;
using Microsoft.Extensions.Configuration;

namespace ETL_SQL.SqlLogicTests
{
    /// <summary>
    /// The pass with a saved session (#348). Before the first query after a change, the tables are saved, and the file
    /// goes on in a new engine that loaded them. So every expected result is also checked on tables that were read back.
    /// </summary>
    public partial class SltRunner
    {
        private static long _sessionsReopened;

        /// <summary>How often a runner in this process saved its tables and loaded them into a new engine.</summary>
        public static long SessionsReopened => Interlocked.Read(ref _sessionsReopened);

        public bool UseSavedSession { get; } = Environment.GetEnvironmentVariable("ETL_SQL_SLT_SAVED_SESSION") == "1";

        private readonly string _sessionFolder = Path.Combine(Path.GetTempPath(), $"etlsql_slt_session_{Guid.NewGuid():N}");
        private SessionStateManager? _sessions;
        private bool _changedSinceSave;

        /// <summary>
        /// The file made something that a session does not keep, such as a view, or a transaction is open. A session keeps
        /// indexes, but by the name of the table, which this pass changes. SavedTableRuleTests covers them.
        /// </summary>
        private bool _hasMoreThanTables;

        private SessionStateManager Sessions(ILogger logger, SecurityService security, IConfiguration configuration) =>
            _sessions ??= new SessionStateManager(logger, security, configuration, new SqliteSessionMetadataStoreFactory(), _sessionFolder);

        private void KeepInSession(Evaluator evaluator)
        {
            evaluator.IsPersistentSession = true;
            evaluator.SessionId = "slt";
            evaluator.SessionRoot = _sessionFolder;
        }

        private async Task ReopenSessionBeforeAsync(Script script, string sql, bool isQuery)
        {
            if (!isQuery)
            {
                _changedSinceSave = true;
                _hasMoreThanTables |= !script.Statements.All(statement => statement is CreateTableStatement or DropTableStatement
                    or TruncateTableStatement or AlterTableStatement or InsertStatement
                    or UpdateStatement or DeleteStatement or MergeStatement or SelectStatement);
                return;
            }
            // A value such as @@ROWCOUNT belongs to the engine that ran the statement before.
            if (!_changedSinceSave || _hasMoreThanTables || sql.Contains("@@")) return;
            _changedSinceSave = false;

            // A session keeps the tables whose name starts with '#'. The corpus uses plain names.
            var plain = _evaluator.Connections.Where(c => c.Value is InMemoryDataSource && !c.Key.StartsWith('#')).Select(c => c.Key).ToList();
            if (plain.Any(name => _evaluator.Connections.ContainsKey("#" + name))) return;
            foreach (var name in plain) Rename(_evaluator, name, "#" + name);
            await _sessions!.SaveSession("slt", _evaluator);

            var previous = _evaluator;
            _evaluator = CreateEvaluator(_logger);
            await InitializeAsync();
            await _evaluator.LoadSessionState((await _sessions.LoadSession("slt", null, _sessionFolder))!);
            foreach (var name in plain) Rename(_evaluator, "#" + name, name);
            await previous.DisposeAsync();
            Interlocked.Increment(ref _sessionsReopened);
        }

        private static void Rename(Evaluator evaluator, string from, string to)
        {
            if (!evaluator.Connections.Remove(from, out var table))
                throw new InvalidOperationException($"The session did not keep the table {from}.");
            evaluator.Connections[to] = table;
        }
    }
}
