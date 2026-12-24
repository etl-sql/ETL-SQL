using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace ETL_SQL.Engine.Services;

/// <summary>The outer names that a subquery is known to read. The set only grows.</summary>
internal sealed class OuterReads(IEnumerable<string> names)
{
    private ImmutableSortedSet<string> _names = names.ToImmutableSortedSet(StringComparer.OrdinalIgnoreCase);

    public ImmutableSortedSet<string> Names => _names;

    public void Add(IReadOnlyCollection<string> names)
    {
        if (names.Count > 0) ImmutableInterlocked.Update(ref _names, static (known, more) => known.Union(more), names);
    }

    /// <summary>One run of a subquery. <paramref name="depth"/> is the place of its outer row in the stack.</summary>
    public sealed class Frame(int depth)
    {
        public int Depth { get; } = depth;
        public HashSet<string> Names { get; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
