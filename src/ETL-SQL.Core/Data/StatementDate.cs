using System;

namespace ETL_SQL.Core.Data;

/// <summary>
/// The one date a statement reads for date-relative temporal comparison (FND-024 D-6, #235). A
/// TIME value from zero up to 24 hours compares with dates and time-of-day text as that time on
/// this date, and time-of-day text read as a date takes this date. The bound session fixes it
/// when each statement starts, so every comparison, hash key, parallel worker and spill pass in
/// the statement agrees, even when midnight passes while it runs. With no session bound, it is
/// today, read on each call as before.
/// </summary>
public static class StatementDate
{
    private static readonly TimeSpan OneDay = TimeSpan.FromDays(1);

    /// <summary>
    /// The bound statement's date, or today where no statement is running. Its kind is
    /// <see cref="DateTimeKind.Unspecified"/>, as time-of-day text parsed to before, so a value
    /// built on it writes no UTC offset.
    /// </summary>
    public static DateTime Today => DateTime.SpecifyKind(
        DateTextOrder.BoundSession?.StatementDate ?? DateTime.Today, DateTimeKind.Unspecified);

    /// <summary>
    /// The value a join keys on: a 0–24 h TIME becomes that time on <see cref="Today"/>, the same
    /// point the comparator places it at, so a hash join matches it with dates and time-of-day text
    /// exactly as a nested loop does. Every other value, including a negative or 24 h+ duration, is
    /// returned unchanged. Joins only: grouping, aggregates, windows and spill keep TIME a duration.
    /// </summary>
    public static object? ForJoinKey(object? value) =>
        value is TimeSpan span && span >= TimeSpan.Zero && span < OneDay ? Today + span : value;
}
