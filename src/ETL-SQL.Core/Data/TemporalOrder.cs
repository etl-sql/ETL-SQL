using System;

namespace ETL_SQL.Core.Data;

/// <summary>
/// The bands values order in among dates and durations (FND-024, #235): every negative duration,
/// then dates and times of day, then every duration of 24 hours or more.
/// </summary>
public enum TemporalBand
{
    NegativeDuration = 0,
    Calendar = 1,
    LongDuration = 2,
}

/// <summary>
/// A value's place in temporal order: its band, then ticks within the band. In
/// <see cref="TemporalBand.Calendar"/> the ticks are a <see cref="DateTime"/>'s; in the duration
/// bands they are the duration's own, so no duration is shifted, clamped or anchored to a date.
/// </summary>
public readonly record struct TemporalOrder(TemporalBand Band, long Ticks) : IComparable<TemporalOrder>
{
    public int CompareTo(TemporalOrder other)
    {
        int byBand = Band.CompareTo(other.Band);
        return byBand != 0 ? byBand : Ticks.CompareTo(other.Ticks);
    }
}
