using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Data;

/// <summary>How a connector replaces everything in a destination.</summary>
public enum ReplaceMethod
{
    /// <summary>The connector does not say, so the engine refuses to replace anything there.</summary>
    Undeclared,
    NotSupported,

    /// <summary>There is nothing to replace: each row is sent, as an e-mail for example.</summary>
    Sends,

    /// <summary>
    /// The new rows are written beside the destination and swapped in with one operation. Nothing is locked while the
    /// batches are read, so they need not be saved first.
    /// </summary>
    Staged,

    /// <summary>
    /// The table is emptied and filled in one transaction, or behind a savepoint in an open one. It stays locked while
    /// the batches are read, so the engine saves the whole result before it makes the call.
    /// </summary>
    Transaction,

    /// <summary>Emptied, then filled. A failure part way leaves it empty or partly filled.</summary>
    EmptyThenFill
}

/// <summary>How a connector takes the result of an UPDATE, DELETE or MERGE that the engine computed.</summary>
public enum ChangeMethod
{
    /// <summary>The connector does not say, so the engine refuses to change anything there.</summary>
    Undeclared,
    NotSupported,

    /// <summary>All rows are written back, after a check that nobody changed them (<see cref="ICheckedReplacement"/>).</summary>
    CheckedRewrite,

    /// <summary>
    /// Only the matching rows are written, and of those only what the statement sets (<see cref="IRowChanges"/>).
    /// A table that does not support that is rewritten as for <see cref="CheckedRewrite"/>.
    /// </summary>
    ByRow,

    /// <summary>All rows are written back. Another session's change in between is not noticed.</summary>
    Rewrite
}

/// <summary>Statements that the connector's own system can run, so that the engine does not compute them.</summary>
[Flags]
public enum NativeChanges
{
    None = 0,
    UpdateAndDelete = 1,

    /// <summary>When the source is on the same connection path.</summary>
    Merge = 2
}

/// <summary>The statements that a <see cref="WriteNotice"/> is about.</summary>
[Flags]
public enum WriteAction
{
    Replace = 1,
    UpdateAndDelete = 2,
    Merge = 4,
    Change = UpdateAndDelete | Merge,
    Add = 8
}

public enum NoticeLevel
{
    /// <summary>The statement can never work there.</summary>
    Refused,

    /// <summary>The statement works, but the author should know this.</summary>
    Notice
}

/// <summary>Something a script author should know before writing to a connector. It never contains data or an option's value.</summary>
public sealed record WriteNotice(WriteAction Action, NoticeLevel Level, string Code, string Text, string? Instead = null)
{
    /// <summary>The error of a refused statement.</summary>
    public string ErrorFor(string connector) => $"{connector} [{Code}]: {Text} Nothing was changed. {Instead}".TrimEnd();
}

/// <summary>What a statement is about to do to a table (#633).</summary>
public sealed record WritePlan(WriteAction Action);

/// <summary>What a connector says after a write (#633).</summary>
/// <param name="Confirmed">The rows that the system says it took. Null if the system does not say.</param>
/// <param name="Skipped">The rows that were left out because an option of the connection or statement asks for it.</param>
public readonly record struct WriteResult(long? Confirmed, long Skipped = 0)
{
    public static readonly WriteResult NotStated = new(null);

    /// <summary>
    /// Stops the statement when rows are missing. A connector calls this before it commits, so that the write is undone.
    /// The engine calls it after every write.
    /// </summary>
    public void RequireAll(string connector, long sent)
    {
        // COMPAT_BREAK: 0.25 — a write that lost rows without an error succeeded (#633).
        if (Confirmed is { } confirmed && confirmed + Skipped != sent)
            throw new ExecutionException(
                $"{connector} [ROWS_NOT_CONFIRMED]: {sent} rows were sent, and the system confirmed {confirmed}"
                + (Skipped > 0 ? $" and skipped {Skipped}" : "")
                + ". Something in the destination, such as a trigger, left rows out or added some. Check the destination before you run the statement again.");
    }
}

/// <summary>
/// #343: what a connector says about its writes. The engine and the linter read this and never look at which connector it
/// is. See docs/architecture/decisions/connector-write-contract.md.
/// </summary>
public sealed record WriteContract(ReplaceMethod Replace, ChangeMethod Change)
{
    /// <summary>
    /// A replacement writes the query's columns. The columns found in the rows being replaced must not reshape it.
    /// </summary>
    public bool KeepsQueryColumns { get; init; }

    /// <summary>Added rows must arrive in one call, because the connector checks the write before it sends any.</summary>
    public bool AppendsInOneCall { get; init; }

    /// <summary>
    /// A write names each column in the exact case of the table. The engine finds columns without case, so it looks the
    /// stored names up before it writes.
    /// </summary>
    public bool ExactColumnNames { get; init; }

    public NativeChanges Native { get; init; }

    /// <summary>How the system holds each ETL-SQL type (#636). Empty for a connector that does not answer yet.</summary>
    public IReadOnlyDictionary<string, TypeAnswer> Types { get; init; } = TypeAnswers.None;

    public IReadOnlyList<WriteNotice> Notices { get; init; } = [];

    /// <summary>The error for a statement that this connector never runs, or null if it does run <paramref name="action"/>.</summary>
    public string? RefusalOf(string connector, WriteAction action) =>
        Notices.FirstOrDefault(notice => notice.Level == NoticeLevel.Refused && notice.Action.HasFlag(action))?.ErrorFor(connector);

    public static readonly WriteContract Undeclared = new(ReplaceMethod.Undeclared, ChangeMethod.Undeclared);
    public static readonly WriteContract ReadOnly = new(ReplaceMethod.NotSupported, ChangeMethod.NotSupported);

    /// <summary>
    /// For a system where ETL-SQL could only empty a table and then fill it (#260). A failure in between would lose the old
    /// rows, so every statement that needs it is refused. What the system runs itself still works.
    /// </summary>
    public static readonly WriteContract RefusesReplacement = new(ReplaceMethod.NotSupported, ChangeMethod.NotSupported)
    {
        Notices =
        [
            new(WriteAction.Replace, NoticeLevel.Refused, "REPLACE_UNSAFE",
                "the table would be emptied before the new rows are written, so a failure could lose the old rows.",
                "Use INSERT INTO with another, empty table, or TRUNCATE TABLE and then INSERT INTO if this table may be empty after a failure."),
            new(WriteAction.Change, NoticeLevel.Refused, "REPLACE_UNSAFE",
                "ETL-SQL would have to empty the table and write all rows back, so a failure could lose them.",
                "Load the changes into a table of the same connection and run the statement there, inside EXECUTE ... BEGIN ... END.")
        ]
    };

    /// <summary>Every file format: a new file beside the old one, then one rename.</summary>
    public static readonly WriteContract StagedFile = new(ReplaceMethod.Staged, ChangeMethod.Rewrite) { KeepsQueryColumns = true };
}
