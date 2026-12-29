using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ETL_SQL.Core.Governance.WorkerProtocol;

/// <summary>The worker state member travels separately from script input, output and logs.</summary>
public sealed record SandboxWorkerState(string JobId, Guid Assignment, WorkerJobState Snapshot)
{
    public const string RequiredVariable = "ETLSQL_SANDBOX_STATE_REQUIRED";
    public const string SnapshotFile = "state.json";
    public const string ResultDirectory = "/run/etl-sql/job-state";
    public const string ResultFile = "result.json";
    private const int MaximumLength = 8 * 1024 * 1024;

    public Task WriteSnapshotAsync(string path, CancellationToken ct) =>
        WriteAsync(path, writer => WorkerAssignmentWriter.WriteState(writer, Snapshot), ct);

    public Task WriteResultAsync(string path, AssignmentJobStateView view, CancellationToken ct)
    {
        var delta = WorkerJobStateDelta.TryCreate(view.BaseRevision, view.Changes)
            ?? throw new InvalidDataException("Sandbox job state exceeds the worker limits.");
        return WriteAsync(path, writer => WorkerReportFrame.WriteDelta(writer, delta), ct);
    }

    private async Task WriteAsync(string path, Action<Utf8JsonWriter> body, CancellationToken ct)
    {
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true);
        await using var writer = new Utf8JsonWriter(output);
        writer.WriteStartObject();
        writer.WriteString("jobId", JobId);
        writer.WriteString("assignment", Assignment);
        body(writer);
        writer.WriteEndObject();
        await writer.FlushAsync(ct);
    }

    private static async Task<JsonDocument> ReadAsync(string path, CancellationToken ct)
    {
        var file = new FileInfo(path);
        if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length is <= 0 or > MaximumLength)
            throw new InvalidDataException("Missing or invalid sandbox state file.");
        await using var input = file.OpenRead();
        var bytes = new byte[checked((int)file.Length)];
        await input.ReadExactlyAsync(bytes, ct);
        return JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 6, AllowDuplicateProperties = false });
    }

    public static async Task<SandboxWorkerState> ReadSnapshotAsync(string path, CancellationToken ct)
    {
        using var document = await ReadAsync(path, ct);
        var root = document.RootElement;
        WorkerProtocolJson.RequireMembers(root, "jobId", "assignment", "state");
        var id = root.GetProperty("jobId").GetString();
        var assignment = root.GetProperty("assignment").GetGuid();
        if (!WorkerJobIds.IsValid(id) || assignment == Guid.Empty)
            throw new InvalidDataException("Invalid sandbox state owner.");
        return new(id!, assignment, WorkerAssignmentReader.ReadState(root)
            ?? throw new InvalidDataException("Missing sandbox state snapshot."));
    }

    public async Task<WorkerJobStateDelta> ReadResultAsync(string path, CancellationToken ct)
    {
        using var document = await ReadAsync(path, ct);
        var root = document.RootElement;
        WorkerProtocolJson.RequireMembers(root, "jobId", "assignment", "state");
        var delta = WorkerReportFrame.ReadDelta(root);
        if (root.GetProperty("jobId").GetString() != JobId || root.GetProperty("assignment").GetGuid() != Assignment ||
            delta == null || delta.BaseRevision != Snapshot.BaseRevision)
            throw new InvalidDataException("Sandbox state result does not match its assignment.");
        return delta;
    }
}
