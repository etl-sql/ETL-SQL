using System.Text.Json;

namespace ETL_SQL.Core.Governance;

public sealed record WorkerReport(JsonElement Manifest, string[] Dependencies)
{
    public const int MaximumBytes = 64 * 1024 * 1024;

    public async Task WriteAsync(Stream pipe, CancellationToken ct)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(this);
        if (data.Length > MaximumBytes) throw new InvalidDataException("Report result exceeds 64 MiB.");
        await pipe.WriteAsync(BitConverter.GetBytes(data.Length), ct);
        await pipe.WriteAsync(data, ct);
    }

    public static async Task<WorkerReport> ReadAsync(Stream pipe, CancellationToken ct)
    {
        var header = new byte[sizeof(int)];
        await pipe.ReadExactlyAsync(header, ct);
        var length = BitConverter.ToInt32(header);
        if (length is <= 0 or > MaximumBytes) throw new InvalidDataException("Invalid report result size.");
        var data = new byte[length];
        await pipe.ReadExactlyAsync(data, ct);
        var report = JsonSerializer.Deserialize<WorkerReport>(data);
        if (report is not { Manifest.ValueKind: JsonValueKind.Object, Dependencies: not null })
            throw new InvalidDataException("Missing report manifest or dependencies.");
        return report;
    }
}

public interface IReportWorker
{
    Task<(ScriptExecutionResult Result, WorkerReport? Report)> ExecuteReportAsync(
        string script, string? sessionId, CancellationToken ct, string? jobName, ExecutionIdentity? identity);
}
