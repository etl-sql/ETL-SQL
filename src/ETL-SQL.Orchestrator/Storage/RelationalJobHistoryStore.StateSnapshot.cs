using System;
using System.Data;
using System.Data.Common;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance.WorkerProtocol;
using Microsoft.Data.Sqlite;

namespace ETL_SQL.Orchestrator.Storage;

/// <summary>The job's committed state is larger than an assignment may carry; the dispatch is refused.</summary>
public sealed class JobStateSnapshotTooLargeException(string message) : InvalidOperationException(message);

public partial class RelationalJobHistoryStore
{
    /// <summary>
    /// Reads a job's committed state and its <c>state_revision</c> in one read transaction (SQLite deferred; PostgreSQL
    /// REPEATABLE READ), so the entries are exactly the state at that revision (durable dispatch C1; the design contract). Null when the
    /// job does not exist. Throws <see cref="JobStateSnapshotTooLargeException"/> beyond an assignment's bounds
    /// (<see cref="WorkerJobState"/>): a dispatch never carries a partial snapshot.
    /// </summary>
    public async Task<WorkerJobState?> ReadJobStateSnapshotAsync(JobId jobIdRef, CancellationToken cancellationToken = default)
    {
        var jobId = jobIdRef.Require();
        await EnsureInitializedAsync();
        using var connection = _dialect.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        using var transaction = connection is SqliteConnection sqlite
            ? sqlite.BeginTransaction(deferred: true)
            : connection.BeginTransaction(IsolationLevel.RepeatableRead);

        long revision;
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT state_revision FROM jobs WHERE id = @jobId;";
            command.AddParam("@jobId", jobId);
            var value = await command.ExecuteScalarAsync(cancellationToken);
            if (value is null or DBNull) return null;
            revision = Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
        }

        var entries = new List<WorkerJobStateEntry>();
        long bytes = 0;
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT state_key, state_value FROM job_state WHERE job_id = @jobId ORDER BY state_key;";
            command.AddParam("@jobId", jobId);
            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var key = reader.GetString(0);
                var value = reader.IsDBNull(1) ? null : reader.GetString(1);
                bytes += Encoding.UTF8.GetByteCount(key) + (value is null ? 0 : Encoding.UTF8.GetByteCount(value));
                if (entries.Count >= WorkerJobState.MaximumEntries || bytes > WorkerJobState.MaximumBytes
                    || key.Length is 0 or > WorkerJobState.MaximumKeyLength)
                    throw new JobStateSnapshotTooLargeException(
                        $"The job's state exceeds a dispatch snapshot ({WorkerJobState.MaximumEntries} entries, {WorkerJobState.MaximumBytes} bytes, keys of 1-{WorkerJobState.MaximumKeyLength} characters).");
                entries.Add(new WorkerJobStateEntry(key, value));
            }
        }

        await transaction.CommitAsync(cancellationToken);
        // The store's collation orders the rows; an assignment's order is ordinal, which Create applies.
        return WorkerJobState.Create(revision, entries);
    }
}
