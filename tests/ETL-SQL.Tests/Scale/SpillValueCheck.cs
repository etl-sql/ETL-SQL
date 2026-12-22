using System.Collections;
using ETL_SQL.Engine;
using ETL_SQL.Tests.Core;

namespace ETL_SQL.Tests.Scale;

internal sealed class SpillValueCheck(int rows)
{
    // One bit per expected value proves exact coverage in any readback order.
    private readonly BitArray seen = new(rows);
    private int count;
    private long sum;

    public void Add(object? group, object? value)
    {
        if (group is null or DBNull || value is null or DBNull)
            throw new InvalidDataException("Missing spill field.");
        // Converting any type would hide drift such as a number read back as text. The source emits
        // int groups, and spilled #temp storage returns them as decimal, so both are accepted.
        if (group is not (int or decimal) || value is not decimal n)
            throw new InvalidDataException(
                $"Spill changed a field type: grp {group.GetType().Name}, val {value.GetType().Name}.");
        if (n < 1 || n > rows || n != decimal.Truncate(n))
            throw new InvalidDataException("Invalid spill value.");
        int index = (int)n - 1;
        if (Convert.ToDecimal(group) != index % 10 || seen[index])
            throw new InvalidDataException("Duplicate value or wrong group.");
        seen[index] = true;
        count++;
        sum += index + 1;
    }

    public long Finish() => count == rows ? sum : throw new InvalidDataException("Incomplete spill.");

    public static async Task<long> VerifyAsync(Evaluator evaluator, int rows)
    {
        var check = new SpillValueCheck(rows);
        await foreach (var batch in evaluator.ExecuteQuery(
            TestHelpers.Parse("SELECT grp, val FROM #result;").Statements[0]))
            foreach (var row in batch.Rows)
                check.Add(row["grp"], row["val"]);
        return check.Finish();
    }
}
