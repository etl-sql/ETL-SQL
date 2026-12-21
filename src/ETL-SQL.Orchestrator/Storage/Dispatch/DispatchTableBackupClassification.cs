using System.Text.RegularExpressions;

namespace ETL_SQL.Orchestrator.Storage.Dispatch;

internal enum DispatchBackupClass
{
    AuthoritativeState,
    AuditEvidence,
    IdempotencyLedger,
    CompletionOutbox,
    TransientCoordination
}

internal sealed record DispatchTableClassification(
    string TableName,
    DispatchBackupClass BackupClass,
    bool RequiredForAuthoritativeRestore,
    string Notes);

/// <summary>
/// Freezes the expected dispatch schema version and classifies every dispatch table
/// for backup and restore completeness.
/// </summary>
internal static class DispatchTableBackupClassification
{
    public const int FrozenSchemaVersion = 2;

    private static readonly IReadOnlyDictionary<string, DispatchTableClassification> Registry =
        new Dictionary<string, DispatchTableClassification>(StringComparer.Ordinal)
        {
            ["orchestrator_store_compat"] = new("orchestrator_store_compat", DispatchBackupClass.AuthoritativeState, true, "Schema version and compatibility pin."),
            ["dd_store_nonce"] = new("dd_store_nonce", DispatchBackupClass.AuthoritativeState, true, "Unique store identity nonce preventing cross-restore confusion."),
            ["occurrences"] = new("occurrences", DispatchBackupClass.AuthoritativeState, true, "Durable job and ad-hoc occurrence state machine."),
            ["dispatch_attempts"] = new("dispatch_attempts", DispatchBackupClass.AuthoritativeState, true, "Durable attempt lifecycle, spool binding, and audit import outcome."),
            ["dispatch_reservations"] = new("dispatch_reservations", DispatchBackupClass.AuthoritativeState, true, "Attempt reservation and delivery-gate evidence."),
            ["dispatch_cancels"] = new("dispatch_cancels", DispatchBackupClass.AuthoritativeState, true, "Authoritative cancellation requests."),
            ["dispatch_receipts"] = new("dispatch_receipts", DispatchBackupClass.AuditEvidence, true, "Worker terminal result receipts and digests."),
            ["dispatch_evidence"] = new("dispatch_evidence", DispatchBackupClass.AuditEvidence, true, "Immutable attempt evidence references."),
            ["holds"] = new("holds", DispatchBackupClass.AuthoritativeState, true, "Open and released dispatch holds."),
            ["legacy_holds"] = new("legacy_holds", DispatchBackupClass.AuthoritativeState, true, "Imported legacy history holds."),
            ["reconciliation_dispositions"] = new("reconciliation_dispositions", DispatchBackupClass.AuditEvidence, true, "Operator settlement, attestation, fence, and release audit trail."),
            ["dispatch_operations"] = new("dispatch_operations", DispatchBackupClass.IdempotencyLedger, true, "Durable operation idempotency ledger."),
            ["producers"] = new("producers", DispatchBackupClass.AuthoritativeState, true, "Local retirement and remote continuation tracking per attempt."),
            ["idem_keys"] = new("idem_keys", DispatchBackupClass.IdempotencyLedger, true, "Client idempotency keys and retention windows."),
            ["completion_outbox"] = new("completion_outbox", DispatchBackupClass.CompletionOutbox, true, "Pending resolved run completions for downstream consumers."),
            ["completion_consumers"] = new("completion_consumers", DispatchBackupClass.CompletionOutbox, true, "Registered completion outbox consumers."),
            ["completion_acks"] = new("completion_acks", DispatchBackupClass.CompletionOutbox, true, "Consumer acknowledgement records."),
            ["notification_deliveries"] = new("notification_deliveries", DispatchBackupClass.CompletionOutbox, true, "Notification delivery claim-once ledger."),
            ["dispatch_service_operations"] = new("dispatch_service_operations", DispatchBackupClass.IdempotencyLedger, true, "Idempotent parent-mediated worker service operations."),
            ["dispatch_quarantines"] = new("dispatch_quarantines", DispatchBackupClass.AuthoritativeState, true, "Restored-state and fenced-scope quarantines."),
        };

    public static IReadOnlyCollection<DispatchTableClassification> All => Registry.Values.ToArray();

    public static void VerifyFrozenSchemaVersion(int observedVersion = DispatchSchema.SchemaVersion)
    {
        if (observedVersion != FrozenSchemaVersion)
        {
            throw new InvalidOperationException(
                $"Dispatch schema version {observedVersion} does not match frozen version {FrozenSchemaVersion}.");
        }
    }

    public static IReadOnlyList<string> ExtractSchemaTables()
    {
        var matches = Regex.Matches(DispatchSchema.SchemaSql, @"CREATE\s+TABLE\s+IF\s+NOT\s+EXISTS\s+([a-z0-9_]+)\s*\(",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return matches.Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// Ensures every table created by <see cref="DispatchSchema"/> has an explicit backup classification
    /// and no stale classification entries exist.
    /// </summary>
    public static IReadOnlyList<string> ValidateCompleteness(IEnumerable<string>? schemaTables = null)
    {
        var actual = (schemaTables ?? ExtractSchemaTables()).ToHashSet(StringComparer.Ordinal);
        var problems = new List<string>();

        foreach (var table in actual.OrderBy(t => t, StringComparer.Ordinal))
        {
            if (!Registry.ContainsKey(table))
                problems.Add($"Unclassified dispatch table: {table}");
        }

        foreach (var classified in Registry.Keys.OrderBy(t => t, StringComparer.Ordinal))
        {
            if (!actual.Contains(classified))
                problems.Add($"Stale dispatch table classification: {classified}");
        }

        return problems;
    }
}
