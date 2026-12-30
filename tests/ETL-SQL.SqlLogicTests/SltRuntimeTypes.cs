using ETL_SQL.Data;

namespace ETL_SQL.SqlLogicTests;

internal static class SltRuntimeTypes
{
    private static readonly Dictionary<string, Type> Names = new Type[]
    {
        typeof(bool), typeof(byte), typeof(sbyte), typeof(short), typeof(ushort), typeof(int), typeof(uint),
        typeof(long), typeof(ulong), typeof(float), typeof(double), typeof(decimal), typeof(string), typeof(byte[]),
        typeof(Guid), typeof(DateTime), typeof(DateTimeOffset), typeof(TimeSpan), typeof(DateOnly), typeof(TimeOnly)
    }.ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);

    internal static string[] Parse(string text)
    {
        var names = text.Split(',', StringSplitOptions.TrimEntries);
        foreach (var name in names)
        {
            if (name.Equals("Any", StringComparison.OrdinalIgnoreCase) || name.Equals("Null", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!Names.ContainsKey(name.EndsWith('?') ? name[..^1] : name))
                throw new FormatException($"Unknown CLR assertion '{name}'.");
        }
        return names;
    }

    private static long s_declaredColumns;

    /// <summary>How many result columns had a declared type, so that a run can show that it checked some.</summary>
    internal static long DeclaredColumns => Interlocked.Read(ref s_declaredColumns);

    /// <summary>A declared type must be true for every value of its column (#634).</summary>
    internal static void VerifyDeclared(DataTable? table, int line)
    {
        if (table == null) return;
        for (int i = 0; i < table.Schema.ColumnCount; i++)
        {
            if (table.Schema.TypeAt(i) is not { } type) continue;
            Interlocked.Increment(ref s_declaredColumns);
            foreach (var row in table.Rows)
                if (!type.Holds(row[i]))
                    throw new InvalidDataException(
                        $"Line {line}: column '{table.Schema.GetName(i)}' is declared {type}, but has the {row[i]!.GetType().Name} value '{row[i]}'.");
        }
    }

    internal static void Verify(string[] names, DataTable? table, int line)
    {
        if (table == null || names.Length != table.ColumnNames.Count)
            throw new InvalidDataException($"Line {line}: CLR assertion requires a result with {names.Length} columns.");

        for (int i = 0; i < names.Length; i++)
        {
            var name = names[i];
            if (name.Equals("Any", StringComparison.OrdinalIgnoreCase)) continue;
            bool onlyNull = name.Equals("Null", StringComparison.OrdinalIgnoreCase);
            bool nullable = name.EndsWith('?');
            var expected = onlyNull ? null : Names[name.TrimEnd('?')];
            bool observed = false;
            foreach (var row in table.Rows)
            {
                var value = row[i];
                if (value is null or DBNull)
                {
                    if (onlyNull) observed = true;
                    if (onlyNull || nullable) continue;
                }
                else if (value.GetType() == expected)
                {
                    observed = true;
                    continue;
                }
                throw new InvalidDataException($"Line {line}, column {i + 1}: expected {name}, got {value?.GetType().Name ?? "NULL"}.");
            }
            if (!observed)
                throw new InvalidDataException($"Line {line}, column {i + 1}: no values observed for {name}.");
        }
    }
}
