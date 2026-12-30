using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using ETL_SQL.Engine.Services;

namespace ETL_SQL.Engine.Handlers;

/// <summary>
/// Handles the GENERATE CALENDAR statement, creating a standard Date/Calendar dimension #temp table.
/// </summary>
public class GenerateCalendarStatementHandler(ILogger logger) : IStatementHandler
{
    private readonly ILogger _logger = logger;

    public Type SupportedStatementType => typeof(GenerateCalendarStatement);

    // Remove this lookup shim when pre-0.25 calendar references retire.
    private static void AddLegacyCalendarAliases(TableSchema schema)
    {
        foreach (var column in schema.ColumnNames)
            if (column.Contains('_'))
                schema.AddAlias(column.Replace("_", ""), schema.GetIndex(column));
    }

    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (GenerateCalendarStatement)statement;

        var startVal = await context.EvaluationContext.EvaluateOperand(stmt.StartDate, new Row());
        var endVal = await context.EvaluationContext.EvaluateOperand(stmt.EndDate, new Row());

        if (!EvaluationUtils.TryToDateTime(startVal, out var startDate))
        {
            throw new ExecutionException($"Invalid start date for GENERATE CALENDAR: {TypeConverter.MessageText(startVal)}");
        }

        if (!EvaluationUtils.TryToDateTime(endVal, out var endDate))
        {
            throw new ExecutionException($"Invalid end date for GENERATE CALENDAR: {TypeConverter.MessageText(endVal)}");
        }

        if (endDate < startDate)
        {
            throw new ExecutionException($"End date {endDate:yyyy-MM-dd} cannot be earlier than start date {startDate:yyyy-MM-dd} in GENERATE CALENDAR.");
        }

        // Target DataSource setup
        var createdHere = !context.Connections.ContainsKey(stmt.Target.TableName);
        if (stmt.Target.TableName.StartsWith("#") && !context.Connections.ContainsKey(stmt.Target.TableName))
        {
            context.Connections[stmt.Target.TableName] = new InMemoryDataSource
            {
                Validator = context as IDataValidator,
                ExecutionContext = context,
                MaxInMemoryBatches = context.MaxInMemoryBatches
            };
        }

        var destination = await DestinationReplacement.ResolveTargetAsync(context, stmt.Target);
        if (destination == null)
        {
            throw new ExecutionException($"Could not resolve target data source: {stmt.Target.TableName}");
        }

        // PD-9 (#188): a persistent SQLite destination is refused before it is emptied.
        ETL_SQL.Engine.Services.SqliteExecutionProfile.EnsureNotReplaced("GENERATE CALENDAR", stmt.Target, destination, context);

        // #234 C-5: a preview stops here, before the destination is emptied or written.
        if (await DestinationReplacement.StopForWhatIfAsync(context, stmt.Target.TableName, createdHere))
        {
            long expectedDays = startDate.Date <= endDate.Date ? (long)(endDate.Date - startDate.Date).TotalDays + 1 : 0;
            WriteOutcomeTracker.RecordDryRun(context, stmt.Target, expectedDays, statement: stmt);
            _logger.WriteLine($"WHAT IF: Would replace {stmt.Target.TableName} with the calendar rows.", ConsoleColor.Yellow);
            return;
        }

        // COMPAT_BREAK: 0.25 — calendar output uses lower snake_case (#608).
        var columns = new[] {
            "date_key", "date", "full_date_iso", "year", "quarter", "year_quarter",
            "month", "month_name", "month_short_name", "year_month", "day", "day_of_week",
            "day_name", "day_short_name", "day_of_year", "iso_week", "is_weekend", "is_weekday",
            "is_month_start", "is_month_end", "is_quarter_start", "is_quarter_end", "is_year_start",
            "is_year_end", "fiscal_year", "fiscal_quarter", "relative_days"
        };

        var today = DateTime.Today;
        int totalRows = 0;

        // #234 C-1: a staged file destination keeps its old contents until the whole calendar is written.
        async IAsyncEnumerable<DataTable> Batches()
        {
            var batch = new DataTable();
            batch.SetColumns(columns);

            var yielded = false;
            for (var dt = startDate.Date; dt <= endDate.Date; dt = dt.AddDays(1))
            {
                var row = batch.NewRow();
                int quarter = ((dt.Month - 1) / 3) + 1;
                bool isWeekend = dt.DayOfWeek == DayOfWeek.Saturday || dt.DayOfWeek == DayOfWeek.Sunday;
                bool isMonthEnd = dt.Day == DateTime.DaysInMonth(dt.Year, dt.Month);

                row["date_key"] = dt.Year * 10000 + dt.Month * 100 + dt.Day;
                row["date"] = dt;
                row["full_date_iso"] = dt.ToString("yyyy-MM-dd");
                row["year"] = dt.Year;
                row["quarter"] = quarter;
                row["year_quarter"] = $"{dt.Year}-Q{quarter}";
                row["month"] = dt.Month;
                // COMPAT_BREAK: 0.24 — the names were in the language of the server (#434).
                row["month_name"] = dt.ToString("MMMM", System.Globalization.CultureInfo.InvariantCulture);
                row["month_short_name"] = dt.ToString("MMM", System.Globalization.CultureInfo.InvariantCulture);
                row["year_month"] = dt.Year * 100 + dt.Month;
                row["day"] = dt.Day;
                // COMPAT_BREAK: 0.24 — Sunday was 0 (#417).
                row["day_of_week"] = dt.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)dt.DayOfWeek;
                row["day_name"] = dt.ToString("dddd", System.Globalization.CultureInfo.InvariantCulture);
                row["day_short_name"] = dt.ToString("ddd", System.Globalization.CultureInfo.InvariantCulture);
                row["day_of_year"] = dt.DayOfYear;
                row["iso_week"] = System.Globalization.ISOWeek.GetWeekOfYear(dt);
                row["is_weekend"] = isWeekend;
                row["is_weekday"] = !isWeekend;
                row["is_month_start"] = dt.Day == 1;
                row["is_month_end"] = isMonthEnd;
                row["is_quarter_start"] = dt.Day == 1 && (dt.Month == 1 || dt.Month == 4 || dt.Month == 7 || dt.Month == 10);
                row["is_quarter_end"] = isMonthEnd && (dt.Month == 3 || dt.Month == 6 || dt.Month == 9 || dt.Month == 12);
                row["is_year_start"] = dt.Day == 1 && dt.Month == 1;
                row["is_year_end"] = dt.Day == 31 && dt.Month == 12;
                row["fiscal_year"] = dt.Year;
                row["fiscal_quarter"] = $"FQ{quarter}";
                row["relative_days"] = (dt.Date - today).Days;

                await batch.AddRowAsync(row);
                totalRows++;

                if (batch.Rows.Count >= context.EffectiveBatchSize)
                {
                    yield return batch;
                    yielded = true;
                    batch = new DataTable();
                    batch.SetColumns(columns);

                }
            }

            if (batch.Rows.Count > 0 || (!yielded && DestinationReplacement.IsStaged(destination)))
                yield return batch;
        }

        using var writeScope = WriteOutcomeTracker.BeginTargetWrite(context, stmt.Target, destination, stmt);
        try
        {
            var aliases = new TableSchema(columns);
            AddLegacyCalendarAliases(aliases);
            await DestinationReplacement.ReplaceAsync(context, stmt.Target.TableName, destination, createdHere,
                Batches(), context.CancellationToken, aliases);
            WriteOutcomeTracker.Complete(writeScope, totalRows, destination, context);
        }
        catch (Exception ex)
        {
            writeScope.Fail(totalRows, ex.Message);
            throw;
        }

        context.Telemetry.RowsProcessed += totalRows;
        _logger.Info("Generated CALENDAR table with {RowCount} rows into {Target}", totalRows, stmt.Target.TableName);
    }
}
