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

        var columns = new[] {
            "DateKey", "Date", "FullDateISO", "Year", "Quarter", "YearQuarter",
            "Month", "MonthName", "MonthShortName", "YearMonth", "Day", "DayOfWeek",
            "DayName", "DayShortName", "DayOfYear", "ISOWeek", "IsWeekend", "IsWeekday",
            "IsMonthStart", "IsMonthEnd", "IsQuarterStart", "IsQuarterEnd", "IsYearStart",
            "IsYearEnd", "FiscalYear", "FiscalQuarter", "RelativeDays"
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

                row["DateKey"] = dt.Year * 10000 + dt.Month * 100 + dt.Day;
                row["Date"] = dt;
                row["FullDateISO"] = dt.ToString("yyyy-MM-dd");
                row["Year"] = dt.Year;
                row["Quarter"] = quarter;
                row["YearQuarter"] = $"{dt.Year}-Q{quarter}";
                row["Month"] = dt.Month;
                // COMPAT_BREAK: 0.24 — the names were in the language of the server (#434).
                row["MonthName"] = dt.ToString("MMMM", System.Globalization.CultureInfo.InvariantCulture);
                row["MonthShortName"] = dt.ToString("MMM", System.Globalization.CultureInfo.InvariantCulture);
                row["YearMonth"] = dt.Year * 100 + dt.Month;
                row["Day"] = dt.Day;
                // COMPAT_BREAK: 0.24 — Sunday was 0 (#417).
                row["DayOfWeek"] = dt.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)dt.DayOfWeek;
                row["DayName"] = dt.ToString("dddd", System.Globalization.CultureInfo.InvariantCulture);
                row["DayShortName"] = dt.ToString("ddd", System.Globalization.CultureInfo.InvariantCulture);
                row["DayOfYear"] = dt.DayOfYear;
                row["ISOWeek"] = System.Globalization.ISOWeek.GetWeekOfYear(dt);
                row["IsWeekend"] = isWeekend;
                row["IsWeekday"] = !isWeekend;
                row["IsMonthStart"] = dt.Day == 1;
                row["IsMonthEnd"] = isMonthEnd;
                row["IsQuarterStart"] = dt.Day == 1 && (dt.Month == 1 || dt.Month == 4 || dt.Month == 7 || dt.Month == 10);
                row["IsQuarterEnd"] = isMonthEnd && (dt.Month == 3 || dt.Month == 6 || dt.Month == 9 || dt.Month == 12);
                row["IsYearStart"] = dt.Day == 1 && dt.Month == 1;
                row["IsYearEnd"] = dt.Day == 31 && dt.Month == 12;
                row["FiscalYear"] = dt.Year;
                row["FiscalQuarter"] = $"FQ{quarter}";
                row["RelativeDays"] = (dt.Date - today).Days;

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
            await DestinationReplacement.ReplaceAsync(context, stmt.Target.TableName, destination, createdHere, Batches(), context.CancellationToken);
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
