using System;
using System.Collections.Generic;

namespace ETL_SQL.Core.Dialects;

public interface ISqlDialect
{
    string Name { get; }

    string RewriteIdentifier(string name);
    string RewriteFunctionCall(string functionName, IReadOnlyList<Expression> arguments, Func<Expression, string> compileArg);
    string FormatStringConcat(string left, string right);

    bool SupportsTop { get; }
    /// <summary>Whether <see cref="FormatOffsetLimit"/> writes both LIMIT and OFFSET.</summary>
    bool SupportsLimit { get; }

    /// <summary>True when the source reads <c>NULLS FIRST</c> and <c>NULLS LAST</c> in <c>ORDER BY</c>.</summary>
    bool SupportsNullsOrdering { get; }

    /// <summary>True when an aggregate can have <c>FILTER (WHERE ...)</c>.</summary>
    bool SupportsFilter => false;
    string FormatTop(string compiledTop, bool percent, bool withTies);
    string FormatOffsetLimit(string? compiledOffset, string? compiledLimit);

    string FormatTableAlias(string alias);

    /// <summary>The words after the type that make the database number the rows. Refuses numbers that it cannot give.</summary>
    string FormatIdentity(ColumnDefinition column);

    /// <summary>CREATE TABLE that keeps a table that exists. <paramref name="definition"/> is all that follows the name.</summary>
    string FormatCreateTableIfNotExists(string name, string definition);
}
