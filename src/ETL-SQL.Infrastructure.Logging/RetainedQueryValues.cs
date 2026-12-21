namespace ETL_SQL.Common;

/// <summary>
/// Query values a host keeps after their request ends, such as report parameters held by a session. A later
/// run can write them to a log, so they stay masked with the values of whichever request is being served.
/// </summary>
public sealed class RetainedQueryValues(Func<string?> currentQuery, int capacity = 256)
{
    private readonly object _gate = new();
    private readonly LinkedList<string> _values = new();
    private string _encoded = "";

    public void Retain(string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        var part = Uri.EscapeDataString(value);
        lock (_gate)
        {
            _values.Remove(part);
            _values.AddLast(part);
            if (_values.Count > capacity) _values.RemoveFirst();
            _encoded = string.Join('&', _values);
        }
    }

    /// <summary>The current raw query followed by the retained values, for <see cref="RequestQueryMask"/>.</summary>
    public string? Query()
    {
        var retained = Volatile.Read(ref _encoded);
        var current = currentQuery();
        return retained.Length == 0 ? current : string.IsNullOrEmpty(current) ? retained : current + "&" + retained;
    }
}
