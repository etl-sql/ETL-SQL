using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Services;

/// <summary>The numbers of <c>FOR</c> and <c>PARALLEL FOR</c>.</summary>
internal readonly record struct NumericLoop(long Start, long End, long Step)
{
    // COMPAT_BREAK: 0.24 — a fraction was rounded, NULL was 0, and a step of 0 did not end (#450).
    public static async Task<NumericLoop> ReadAsync(
        IExecutionContext context, string loop, Expression start, Expression end, Expression? step, AstNode at)
    {
        var numbers = new NumericLoop(await Whole(start, "start"), await Whole(end, "end"), step == null ? 1 : await Whole(step, "step"));
        return numbers.Step != 0 ? numbers : throw Refused("the step cannot be 0");

        async Task<long> Whole(Expression expression, string name)
        {
            var value = await context.EvaluateOperand(expression, Row.Empty);
            if (value is null or DBNull) throw Refused($"the {name} cannot be NULL");
            try
            {
                var number = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                if (number == decimal.Truncate(number)) return decimal.ToInt64(number);
            }
            catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
            {
                throw Refused($"the {name} must be a whole number", ex);
            }
            throw Refused($"the {name} must be a whole number");
        }

        ExecutionException Refused(string reason, Exception? cause = null) => cause == null
            ? new($"{loop}: {reason}.", line: at.Line, column: at.Column)
            : new($"{loop}: {reason}.", cause, line: at.Line, column: at.Column);
    }

    public bool RunsMoreThanOnce => Step > 0 ? (Int128)Start + Step <= End : (Int128)Start + Step >= End;

    public IEnumerable<long> Numbers()
    {
        // Int128, because the number after the last one does not always fit in a BIGINT.
        for (Int128 number = Start; Step > 0 ? number <= End : number >= End; number += Step) yield return (long)number;
    }
}
