using System.Linq;

namespace ETL_SQL.Core.Dialects;

/// <summary>
/// A database that is not known. It gets only what every database reads in the same way. The engine runs everything else.
/// </summary>
public class StandardDialect(string name) : SqlDialect
{
    public override string Name => name;

    private static readonly SqlForms s_forms = new(Standard)
    {
        // Some databases drop the fraction, and MySQL gives NULL for a division by zero.
        { "/", call => call.IsNotZero(1) && (call.Kind(0) == SqlKind.Fraction || call.Kind(1) == SqlKind.Fraction) ? $"{call[0]} / {call[1]}" : null },
        { "AVG", "AVG({0} * 1.0)" }, { "AVG:DISTINCT", "AVG(DISTINCT {0} * 1.0)" },
        { "LIKE", call => call.Text(1) is { } pattern && !pattern.Any(c => c is '[' or '\\') ? $"{call[0]} LIKE {call[1]}" : null },
        { "GETDATE NOW SYSDATE CURRENT_TIMESTAMP", "CURRENT_TIMESTAMP" }, { "CURRENT_DATE", "CURRENT_DATE" },
        { "CAST:INT", call => call.Kind(0) == SqlKind.Whole ? $"CAST({call[0]} AS INTEGER)" : null },
    };

    public override SqlForms Forms => s_forms;

    // The database may be MySQL.
    public override bool ReadsDateAsNumber => true;
    public override string? WriteBoolean(bool value, bool isResult) => null;
    public override string? WriteConditionAsValue(string condition, bool isResult) => null;
    public override string? WriteValueAsCondition(string value) => null;
    public override bool HasFullJoin => false;
    public override bool HasLimit => false;
}
