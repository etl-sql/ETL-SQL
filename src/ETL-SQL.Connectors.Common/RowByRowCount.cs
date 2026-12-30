using ETL_SQL.Data;

namespace ETL_SQL.Connectors.Shared;

/// <summary>Counts the rows of a write that sends each one in a statement of its own (#633).</summary>
public sealed class RowByRowCount(string connector)
{
    private long _sent;
    private long _confirmed;

    /// <summary>Set when the system gives no count, or one that says nothing about these rows.</summary>
    public bool NotStated { get; set; }

    /// <param name="affected">The driver's number for one row. A trigger's own rows can raise it, and -1 means that there is none.</param>
    public void Add(int affected)
    {
        _sent++;
        if (affected < 0) NotStated = true;
        else if (affected > 0) _confirmed++;
    }

    /// <summary>For one statement that changes several rows.</summary>
    public void Add(long affected, int rows)
    {
        _sent += rows;
        if (affected < 0) NotStated = true;
        else _confirmed += Math.Min(affected, rows);
    }

    /// <summary>The result, or an error if the system took fewer rows. Call it before the commit.</summary>
    public WriteResult Result()
    {
        var result = NotStated ? WriteResult.NotStated : new WriteResult(_confirmed);
        result.RequireAll(connector, _sent);
        return result;
    }
}
