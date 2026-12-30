using System;
using System.Collections.Generic;
using System.Globalization;

namespace ETL_SQL.Data;

public static class GeneratedColumns
{
    // COMPAT_BREAK: 0.25 — generated ordinals start at one on every path.
    public static string Name(int ordinal) => "column_" + ordinal.ToString(CultureInfo.InvariantCulture);

    public static TableSchema FillBlanks(List<string> names, string legacyPrefix)
    {
        var reserved = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var generated = new List<int>();
        for (int i = 0; i < names.Count; i++)
        {
            if (names[i].Length != 0) continue;
            var stem = Name(i + 1);
            var name = stem;
            for (int suffix = 1; !reserved.Add(name); suffix++)
                name = stem + "_" + suffix.ToString(CultureInfo.InvariantCulture);
            names[i] = name;
            generated.Add(i);
        }

        var schema = new TableSchema(names);
        foreach (var i in generated)
            schema.AddAlias(legacyPrefix + (i + 1).ToString(CultureInfo.InvariantCulture), i);
        return schema;
    }

    public static TableSchema Headerless(IEnumerable<string> names, string legacyPrefix)
    {
        var schema = new TableSchema(names);
        for (var i = 0; i < schema.ColumnCount; i++)
            schema.AddAlias(legacyPrefix + (i + 1).ToString(CultureInfo.InvariantCulture), i);
        return schema;
    }
}
