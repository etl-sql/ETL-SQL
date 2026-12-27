using System.Globalization;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>Runs a script and gives its last result as one line of text: <c>a,b: 1,2 | 3,4</c>.</summary>
internal static class QueryResultText
{
    public const string Spill =
        "SET TEMP_TABLE_SPILL_THRESHOLD = 1; SET EXTERNAL_SORT_CHUNK_SIZE = 1; SET JOIN_SPILL_THRESHOLD = 1; SET WINDOW_SPILL_THRESHOLD = 1; ";

    /// <summary>Setting up the services takes far longer than a query. Each request for an Evaluator gives a new one.</summary>
    internal static readonly Lazy<IServiceProvider> Services = new(() => DependencyInjectionSetup.BuildServiceProvider());

    /// <summary>Checks the result for temp tables stored by row and by column, in memory and on disk.</summary>
    public static async Task AssertEverywhereAsync(string script, string expected, bool sorted = true)
    {
        foreach (var byColumn in new[] { false, true })
            foreach (var spill in new[] { "", Spill })
            {
                var actual = await RunAsync(spill + script, sorted, byColumn);
                Assert.True(expected == actual, $"By column: {byColumn}, spill: {spill.Length > 0}\nExpected: {expected}\nActual:   {actual}");
            }
    }

    public static async Task<string> RunAsync(string script, bool sorted = true, bool byColumn = true, List<string>? log = null)
    {
        var evaluator = Services.Value.GetRequiredService<Evaluator>();
        evaluator.IsPersistentSession = !byColumn;
        var logger = Services.Value.GetRequiredService<ILogger>();
        void Collect(string message, string? session, ConsoleColor color) { lock (log!) log.Add(message); }
        if (log != null) logger.OnMessage += Collect;
        try
        {
            await evaluator.Evaluate(new Parser(new Lexer(script).Tokenize(), script).Parse());
        }
        finally
        {
            if (log != null) logger.OnMessage -= Collect;
        }
        return Describe(evaluator.LastResult!, sorted);
    }

    public static string Describe(DataTable table, bool sorted = true)
    {
        // Read by name, as the hosts do.
        var rows = table.Rows.Select(row => string.Join(",", table.ColumnNames.Select(name =>
            Convert.ToString(row[name] ?? "null", CultureInfo.InvariantCulture))));
        if (sorted) rows = rows.Order(StringComparer.Ordinal);
        return $"{string.Join(",", table.ColumnNames)}: {string.Join(" | ", rows)}";
    }

    public static async Task<string> ErrorAsync(string script)
        => (await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(script))).Message;
}
