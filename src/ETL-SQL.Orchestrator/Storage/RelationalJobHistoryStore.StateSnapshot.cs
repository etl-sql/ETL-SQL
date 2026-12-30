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
    public Task<WorkerJobState?> ReadJobStateSnapshotAsync(JobId jobIdRef, CancellationToken cancellationToken = default) =>
        ReadJobStateSnapshotAsync(jobIdRef, null, cancellationToken);

    internal async Task<WorkerJobState?> ReadJobStateSnapshotAsync(JobId jobIdRef, string? tenant, CancellationToken cancellationToken)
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
            command.CommandText = "SELECT state_revision FROM jobs WHERE id = @jobId";
            if (tenant != null)
            {
                command.CommandText += " AND tenant_id = @tenant";
                command.AddParam("@tenant", tenant);
            }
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

    internal async Task<bool> CommitSandboxStateAsync(JobId owner, string tenant, WorkerJobStateDelta delta, CancellationToken ct)
    {
        using var connection = _dialect.CreateConnection();
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE jobs SET state_revision = state_revision + @increment
            WHERE id = @jobId AND tenant_id = @tenant AND state_revision = @revision;
            """;
        command.AddParam("@increment", delta.IsEmpty ? 0 : 1);
        command.AddParam("@jobId", owner.Require());
        command.AddParam("@tenant", tenant);
        command.AddParam("@revision", delta.BaseRevision);
        if (await command.ExecuteNonQueryAsync(ct) != 1) return false;

        var now = DateTime.UtcNow.ToString("o");
        foreach (var entry in delta.Set.Concat(delta.Remove.Select(key => new WorkerJobStateEntry(key, null))))
        {
            using var write = connection.CreateCommand();
            write.Transaction = transaction;
            write.CommandText = """
                INSERT INTO job_state (job_id, state_key, state_value, updated_at)
                VALUES (@jobId, @key, @value, @at)
                ON CONFLICT (job_id, state_key) DO UPDATE
                SET state_value = EXCLUDED.state_value, updated_at = EXCLUDED.updated_at;
                """;
            write.AddParam("@jobId", owner.Require());
            write.AddParam("@key", entry.Key);
            write.AddParam("@value", (object?)entry.Value ?? DBNull.Value);
            write.AddParam("@at", now);
            await write.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return true;
    }
}
