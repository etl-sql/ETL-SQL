using System.Collections.ObjectModel;
using System.Text.Json;

namespace ETL_SQL.Core.Governance.WorkerProtocol;

/// <summary>
/// The wire form of the frozen enterprise policy view a parent projected for one job worker (durable dispatch PA P5 c3;
/// the design contract–3.3). The parent serializes the view once; the assignment carries those exact bytes and the
/// execution binding carries their SHA-256 and length; the worker hashes the bytes it decodes and parses only those
/// bytes. The view carries the state exactly (Live, Cached or Unavailable, never reinterpreted), the version, the
/// signed times, the offline deadline, the authoritative hash and the governed values, and nothing else: no document,
/// source, load time or diagnostic text.
/// </summary>
public static class WorkerPolicyView
{
    public const string StatusLive = "Live";
    public const string StatusCached = "Cached";
    public const string StatusUnavailable = "Unavailable";

    public const int MaximumBytes = 1024 * 1024;
    public const int MaximumValues = 4096;
    public const int MaximumKeyLength = 256;
    public const int MaximumValueLength = 64 * 1024;
    public const int MaximumVersionLength = 128;

    /// <summary>
    /// The view's bytes: one JSON object with members in a fixed order and values sorted by key (ordinal, ignoring
    /// case), so one view always has one serialization. Throws <see cref="InvalidOperationException"/> for anything
    /// that is not a worker view this format carries.
    /// </summary>
    public static byte[] Serialize(EffectiveEnterprisePolicy view)
    {
        ArgumentNullException.ThrowIfNull(view);
        Validate(view.IsWorkerView, view.IsEnrolled, view.IsAvailable, view.Status, view.PolicyVersion, view.PolicyHash,
            view.IssuedAtUtc, view.ExpiresAtUtc, view.OfflineDeadlineUtc, view.ConfigurationValues,
            static () => new InvalidOperationException("The enterprise policy view cannot be carried to a worker."));

        var bytes = WorkerProtocolJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("status", view.Status);
            writer.WriteBoolean("available", view.IsAvailable);
            WriteNullable(writer, "version", view.PolicyVersion);
            WriteNullable(writer, "hash", view.PolicyHash);
            WriteTime(writer, "issuedAt", view.IssuedAtUtc);
            WriteTime(writer, "expiresAt", view.ExpiresAtUtc);
            WriteTime(writer, "offlineDeadline", view.OfflineDeadlineUtc);
            writer.WriteStartObject("values");
            foreach (var (key, value) in view.ConfigurationValues.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                         .ThenBy(pair => pair.Key, StringComparer.Ordinal))
                WriteNullable(writer, key, value);
            writer.WriteEndObject();
            writer.WriteEndObject();
        });
        if (bytes.Length > MaximumBytes)
            throw new InvalidOperationException("The enterprise policy view is too large to carry to a worker.");
        return bytes;
    }

    /// <summary>
    /// Parses view bytes the worker has already hashed against its binding. Anything malformed, unknown or
    /// inconsistent refuses <see cref="WorkerRejectionCode.PolicyUnsupported"/>. The result is a worker view
    /// (<see cref="EffectiveEnterprisePolicy.IsWorkerView"/>) with no document.
    /// </summary>
    public static EffectiveEnterprisePolicy Parse(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length > MaximumBytes) throw Refused();
        JsonDocument document;
        try
        {
            document = WorkerProtocolJson.Parse(bytes);
        }
        catch (WorkerProtocolException)
        {
            throw Refused();
        }

        using (document)
        {
            try
            {
                var root = document.RootElement;
                WorkerProtocolJson.RequireMembers(root, "status", "available", "version", "hash", "issuedAt", "expiresAt", "offlineDeadline", "values");
                var status = WorkerProtocolJson.String(root, "status", 32);
                var available = WorkerProtocolJson.Bool(root, "available");
                var version = WorkerProtocolJson.NullableString(root, "version", MaximumVersionLength);
                var hash = WorkerProtocolJson.NullableString(root, "hash", 64);
                var issuedAt = NullableTime(root, "issuedAt");
                var expiresAt = NullableTime(root, "expiresAt");
                var offlineDeadline = NullableTime(root, "offlineDeadline");

                var valuesElement = WorkerProtocolJson.Member(root, "values", JsonValueKind.Object);
                var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                foreach (var property in valuesElement.EnumerateObject())
                {
                    if (values.Count == MaximumValues || property.Name.Length is 0 or > MaximumKeyLength) throw Refused();
                    var value = WorkerProtocolJson.NullableString(valuesElement, property.Name, MaximumValueLength);
                    // Two keys that configuration reads as one would leave the winner to enumeration order.
                    if (!values.TryAdd(property.Name, value)) throw Refused();
                }

                Validate(isWorkerView: true, isEnrolled: true, available, status, version, hash, issuedAt, expiresAt, offlineDeadline,
                    values, static () => Refused());
                return new EffectiveEnterprisePolicy(true, available, status, version, Source: null, issuedAt, expiresAt,
                    LoadedAtUtc: null, Document: null, new ReadOnlyDictionary<string, string?>(values))
                {
                    PolicyHash = hash,
                    OfflineDeadlineUtc = offlineDeadline,
                    IsWorkerView = true,
                };
            }
            catch (WorkerProtocolException)
            {
                throw Refused();
            }
        }
    }

    // One set of rules for both directions, so the parent never issues a view the worker refuses.
    private static void Validate(
        bool isWorkerView, bool isEnrolled, bool available, string status, string? version, string? hash,
        DateTimeOffset? issuedAt, DateTimeOffset? expiresAt, DateTimeOffset? offlineDeadline,
        IReadOnlyDictionary<string, string?> values, Func<Exception> fail)
    {
        if (!isWorkerView || !isEnrolled) throw fail();
        var consistent = status switch
        {
            StatusLive => available && offlineDeadline is null,
            StatusCached => available && offlineDeadline is not null,
            StatusUnavailable => !available && version is null && hash is null && issuedAt is null && expiresAt is null
                                 && offlineDeadline is null && values.Count == 0,
            _ => false,
        };
        if (!consistent) throw fail();
        if (available && (hash is null || !WorkerProtocolText.IsLowerHexSha256(hash) || issuedAt is null || expiresAt is null))
            throw fail();
        if (version is { Length: > MaximumVersionLength } || values.Count > MaximumValues) throw fail();
        foreach (var (key, value) in values)
        {
            if (key.Length is 0 or > MaximumKeyLength || value is { Length: > MaximumValueLength }) throw fail();
        }
    }

    private static WorkerProtocolException Refused() => new(WorkerRejectionCode.PolicyUnsupported);

    private static void WriteNullable(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null) writer.WriteNull(name);
        else writer.WriteString(name, value);
    }

    private static void WriteTime(Utf8JsonWriter writer, string name, DateTimeOffset? value)
    {
        if (value is { } time) writer.WriteString(name, WorkerProtocolJson.FormatTimestamp(time));
        else writer.WriteNull(name);
    }

    private static DateTimeOffset? NullableTime(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Null
            ? null
            : WorkerProtocolJson.Timestamp(element, name);
}
