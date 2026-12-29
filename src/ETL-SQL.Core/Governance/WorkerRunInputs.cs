using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;

namespace ETL_SQL.Core.Governance;

/// <summary>
/// What the Orchestrator hands a one-shot worker at start-up over the worker's standard input:
/// the run's variable values and its single-run identity key. Neither travels in the command line
/// (which other local users can list) or in the environment. The worker reads the payload once,
/// before any script text runs, and standard input is at end-of-file afterwards, exactly as it was
/// when the Orchestrator closed it unread.
/// </summary>
/// <param name="Includes">
/// Record 46a B-3 for a hosted run in a child: the scripts the run may include, fixed at admission, with the texts
/// admission captured (the execution snapshot). Null for a run that is not bound. When present, even empty, the worker
/// attaches it before any script text runs: an included script runs from its captured text, and one not listed is
/// refused (<see cref="ArtifactBinding.VerifyIncluded"/>).
/// </param>
/// <param name="JobId">The job whose state the run reads and saves (#605); none for a run that is not a job.</param>
/// <param name="JobStateRefused">The run may not use that state; a script that does fails.</param>
/// <param name="JobName">The name of the job, for messages only.</param>
public sealed record WorkerRunInputs(
    IReadOnlyDictionary<string, string> Variables,
    string? IdentityKey, int QueueWaitMs = 0, IReadOnlyList<BoundArtifact>? Includes = null,
    JobId JobId = default, bool JobStateRefused = false, string? JobName = null)
{
    public string? ReportPipe { get; init; }

    /// <summary>Hidden <c>run</c> option that tells the worker to read this payload.</summary>
    public const string CommandLineFlag = "--inputs-stdin";

    /// <summary>Upper bound on the payload, in characters, so a bad writer cannot exhaust memory.</summary>
    public const int MaximumChars = 4 * 1024 * 1024;

    private const int FormatVersion = 1;

    /// <summary>Names no value: the payload carries secrets, so its text is never echoed.</summary>
    public const string InvalidPayloadMessage =
        "The run inputs passed by the Orchestrator were missing or malformed, so the job did not run.";

    public static bool IsValidVariableName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var clean = name.StartsWith('@') ? name[1..] : name;
        return clean.Length > 0 && clean.All(c => char.IsLetterOrDigit(c) || c == '_');
    }

    /// <summary>Normalizes a variable name to its <c>@name</c> form, rejecting anything else.</summary>
    public static string NormalizeVariableName(string name)
    {
        if (!IsValidVariableName(name))
            throw new ArgumentException("Invalid variable override name.", nameof(name));
        return name.StartsWith('@') ? name : "@" + name;
    }

    public string Serialize()
    {
        if (QueueWaitMs < 0)
            throw new InvalidDataException(InvalidPayloadMessage);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", FormatVersion);
            writer.WriteStartObject("variables");
            foreach (var (name, value) in Variables)
                writer.WriteString(NormalizeVariableName(name), value);
            writer.WriteEndObject();
            if (!string.IsNullOrEmpty(IdentityKey))
                writer.WriteString("identityKey", IdentityKey);
            if (QueueWaitMs > 0)
                writer.WriteNumber("queueWaitMs", QueueWaitMs);
            if (JobId.IsAssigned)
                writer.WriteString("jobId", JobId.Value);
            if (JobStateRefused)
                writer.WriteBoolean("jobStateRefused", true);
            if (ReportPipe is not null)
                writer.WriteString("reportPipe", ReportPipe);
            if (!string.IsNullOrWhiteSpace(JobName))
                writer.WriteString("jobName", JobName);
            if (Includes is not null)
            {
                writer.WriteStartArray("includes");
                foreach (var artifact in Includes)
                {
                    if (!IsValidArtifact(artifact.CanonicalName, artifact.Sha256, artifact.Text))
                        throw new InvalidDataException(InvalidPayloadMessage);
                    writer.WriteStartObject();
                    writer.WriteString("name", artifact.CanonicalName);
                    writer.WriteString("sha256", artifact.Sha256);
                    if (artifact.Text is not null)
                        writer.WriteString("text", artifact.Text);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>
    /// Reads the whole of <paramref name="reader"/> (up to <see cref="MaximumChars"/>) and parses it.
    /// Any problem throws <see cref="InvalidDataException"/> with <see cref="InvalidPayloadMessage"/>,
    /// never with the payload text.
    /// </summary>
    public static async Task<WorkerRunInputs> ReadAsync(TextReader reader, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var buffer = new char[8192];
        var text = new System.Text.StringBuilder();
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (text.Length + read > MaximumChars)
                throw new InvalidDataException(InvalidPayloadMessage);
            text.Append(buffer, 0, read);
        }
        return Parse(text.ToString());
    }

    public static WorkerRunInputs Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaximumChars)
            throw new InvalidDataException(InvalidPayloadMessage);
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("v", out var version)
                || version.ValueKind != JsonValueKind.Number
                || version.GetInt32() != FormatVersion
                || !root.TryGetProperty("variables", out var variablesElement)
                || variablesElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException(InvalidPayloadMessage);
            }

            var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in variablesElement.EnumerateObject())
            {
                if (!IsValidVariableName(property.Name) || property.Value.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException(InvalidPayloadMessage);
                if (!variables.TryAdd(NormalizeVariableName(property.Name), property.Value.GetString()!))
                    throw new InvalidDataException(InvalidPayloadMessage);
            }

            string? identityKey = null;
            if (root.TryGetProperty("identityKey", out var keyElement))
            {
                if (keyElement.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(keyElement.GetString()))
                    throw new InvalidDataException(InvalidPayloadMessage);
                identityKey = keyElement.GetString();
            }

            int? queueWaitMs = null;
            var jobId = JobId.None;
            var jobStateRefused = false;
            string? jobName = null;
            string? reportPipe = null;
            List<BoundArtifact>? includes = null;
            foreach (var property in root.EnumerateObject())
            {
                if (property.NameEquals("includes"))
                {
                    if (includes is not null || property.Value.ValueKind != JsonValueKind.Array)
                        throw new InvalidDataException(InvalidPayloadMessage);
                    includes = ParseIncludes(property.Value);
                    continue;
                }
                if (property.NameEquals("jobId"))
                {
                    if (jobId.IsAssigned || property.Value.ValueKind != JsonValueKind.String)
                        throw new InvalidDataException(InvalidPayloadMessage);
                    jobId = JobId.From(property.Value.GetString());
                    if (!jobId.IsAssigned) throw new InvalidDataException(InvalidPayloadMessage);
                    continue;
                }
                if (property.NameEquals("jobStateRefused"))
                {
                    if (jobStateRefused || property.Value.ValueKind != JsonValueKind.True)
                        throw new InvalidDataException(InvalidPayloadMessage);
                    jobStateRefused = true;
                    continue;
                }
                if (property.NameEquals("reportPipe"))
                {
                    if (reportPipe is not null || property.Value.ValueKind != JsonValueKind.String
                        || !long.TryParse(property.Value.GetString(), out var handle) || handle <= 2)
                        throw new InvalidDataException(InvalidPayloadMessage);
                    reportPipe = property.Value.GetString();
                    continue;
                }
                if (property.NameEquals("jobName"))
                {
                    if (jobName is not null || property.Value.ValueKind != JsonValueKind.String
                        || string.IsNullOrWhiteSpace(property.Value.GetString()))
                        throw new InvalidDataException(InvalidPayloadMessage);
                    jobName = property.Value.GetString();
                    continue;
                }
                if (property.NameEquals("queueWaitMs"))
                {
                    if (queueWaitMs.HasValue || property.Value.ValueKind != JsonValueKind.Number
                        || !property.Value.TryGetInt32(out var wait) || wait < 0)
                        throw new InvalidDataException(InvalidPayloadMessage);
                    queueWaitMs = wait;
                    continue;
                }
                if (property.Name is not ("v" or "variables" or "identityKey"))
                    throw new InvalidDataException(InvalidPayloadMessage);
            }

            return new WorkerRunInputs(variables, identityKey, queueWaitMs ?? 0, includes, jobId, jobStateRefused, jobName) { ReportPipe = reportPipe };
        }
        catch (JsonException)
        {
            throw new InvalidDataException(InvalidPayloadMessage);
        }
        catch (FormatException)
        {
            throw new InvalidDataException(InvalidPayloadMessage);
        }
    }

    /// <summary>
    /// Attaches the run's include manifest for the current flow, or returns null when the run is not bound. Called
    /// once, before any script text runs; the scope lasts for the whole run.
    /// </summary>
    public IDisposable? AttachIncludes() =>
        Includes is null ? null : ArtifactBinding.Attach(new ArtifactBinding(Includes));

    private static List<BoundArtifact> ParseIncludes(JsonElement array)
    {
        var includes = new List<BoundArtifact>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in array.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException(InvalidPayloadMessage);
            string? name = null, sha256 = null, text = null;
            foreach (var field in entry.EnumerateObject())
            {
                if (field.Value.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException(InvalidPayloadMessage);
                if (field.NameEquals("name") && name is null) name = field.Value.GetString();
                else if (field.NameEquals("sha256") && sha256 is null) sha256 = field.Value.GetString();
                else if (field.NameEquals("text") && text is null) text = field.Value.GetString();
                else throw new InvalidDataException(InvalidPayloadMessage);
            }
            if (!IsValidArtifact(name, sha256, text) || !names.Add(name!))
                throw new InvalidDataException(InvalidPayloadMessage);
            includes.Add(new BoundArtifact(name!, sha256!, text));
        }
        return includes;
    }

    /// <summary>
    /// A bound script has a name and a lowercase hex SHA-256, exactly as admission computes it, and a captured text,
    /// when there is one, has that digest.
    /// </summary>
    private static bool IsValidArtifact(string? name, string? sha256, string? text) =>
        !string.IsNullOrWhiteSpace(name)
        && sha256 is { Length: 64 }
        && sha256.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
        && (text is null || string.Equals(ArtifactBinding.DigestOf(text), sha256, StringComparison.Ordinal));
}
