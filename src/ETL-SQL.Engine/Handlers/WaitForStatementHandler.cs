using System;
using System.Globalization;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles WAITFOR DELAY, WAITFOR TIME and WAIT UNTIL.
/// A delay or time is written as 'hh:mm:ss' or 'hh:mm:ss.fff'.
/// </summary>
public class WaitForStatementHandler : IStatementHandler
{
    public Type SupportedStatementType => typeof(WaitForStatement);

    // Hours below 24, minutes, and optional seconds and fraction. TimeSpan.TryParse reads '3' and '24:00:00' as days.
    private static readonly string[] s_formats = [@"h\:m", @"h\:m\:s", @"h\:m\:s\.FFFFFFF"];

    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (WaitForStatement)statement;

        if (stmt.Type == WaitType.Delay)
        {
            var delay = await ReadTimeAsync(stmt, context, "WAITFOR DELAY");
            if (context.IsVerbose) context.Log($"[WaitFor] Pausing for {delay}");
            await Task.Delay(delay, context.CancellationToken);
        }
        else if (stmt.Type == WaitType.Time)
        {
            var targetTime = await ReadTimeAsync(stmt, context, "WAITFOR TIME");
            var waitDuration = targetTime - DateTime.Now.TimeOfDay;
            // The time has passed today, so it is the time of tomorrow.
            if (waitDuration <= TimeSpan.Zero) waitDuration += TimeSpan.FromHours(24);

            if (context.IsVerbose) context.Log($"[WaitFor] Waiting until {targetTime} (duration: {waitDuration})");
            await Task.Delay(waitDuration, context.CancellationToken);
        }
        else // WaitType.Until
        {
            if (context.IsVerbose) context.Log($"[WaitFor] Polling until condition is met: {stmt.Expression.ToSql()}");

            context.CancellationToken.ThrowIfCancellationRequested();
            // COMPAT_BREAK: 0.24 — a DECIMAL or SMALLINT 0 and the text 'false' were true (#441).
            while (!await context.EvaluateCondition(stmt.Expression, new Row()))
                await Task.Delay(TimeSpan.FromMilliseconds(200), context.CancellationToken);

            if (context.IsVerbose) context.Log("[WaitFor] Condition met.");
        }
    }

    private static async Task<TimeSpan> ReadTimeAsync(WaitForStatement stmt, IExecutionContext context, string name)
    {
        var value = await context.EvaluateOperand(stmt.Expression, new Row());
        if (value is TimeOnly time) return time.ToTimeSpan();

        var text = (value is null or DBNull ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "").Trim();
        var negative = text.StartsWith('-');
        // COMPAT_BREAK: 0.24 — '3' and '24:00:00' were days, and NULL was no wait (#441).
        if (!TimeSpan.TryParseExact(negative ? text[1..] : text, s_formats, CultureInfo.InvariantCulture, out var parsed))
            throw new ExecutionException(
                $"{name}: invalid time format '{text}'. Expected 'hh:mm:ss' or 'hh:mm:ss.fff', less than 24 hours.");
        if (negative && parsed != TimeSpan.Zero)
            throw new ExecutionException($"{name}: the time must be non-negative.");
        return parsed;
    }
}
