using System;
using System.Collections.Generic;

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
    Change = UpdateAndDelete | Merge
}

public enum NoticeLevel
{
    /// <summary>The statement can never work there.</summary>
    Refused,

    /// <summary>The statement works, but the author should know this.</summary>
    Notice
}

/// <summary>Something a script author should know before writing to a connector. It never contains data or an option's value.</summary>
public sealed record WriteNotice(WriteAction Action, NoticeLevel Level, string Code, string Text, string? Instead = null);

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

    public NativeChanges Native { get; init; }

    public IReadOnlyList<WriteNotice> Notices { get; init; } = [];

    public static readonly WriteContract Undeclared = new(ReplaceMethod.Undeclared, ChangeMethod.Undeclared);
    public static readonly WriteContract ReadOnly = new(ReplaceMethod.NotSupported, ChangeMethod.NotSupported);

    /// <summary>Every file format: a new file beside the old one, then one rename.</summary>
    public static readonly WriteContract StagedFile = new(ReplaceMethod.Staged, ChangeMethod.Rewrite) { KeepsQueryColumns = true };
}
