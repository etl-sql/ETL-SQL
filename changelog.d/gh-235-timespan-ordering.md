### Fixed

- **`TIME` values order by duration (#235).** `ORDER BY` on a `TIME` column put zero and positive
  values under 24 hours before every negative value, and ordered negative or 24-hour-plus values as
  text, so `-01:00:00.5` sorted before `-02:00:00`. In-memory sorts, Arrow and JSON spill gave the same
  wrong order.
  - **What changed:** two `TIME` values compare by their exact signed length, with no rounding or
    clamping, even at the largest durations. `ORDER BY`, window ordering, `MIN`, `MAX`, `<`, `>`,
    `BETWEEN`, `=`, `IN`, `DISTINCT`, `GROUP BY` and joins all use that order, also when a join or
    `DISTINCT` spills to disk, where a `TIME` value used to come back as text.
  - **Against dates and text:** a `TIME` value from zero up to 24 hours still compares with text such
    as `'10:30:00'` and with dates as that time today. A negative `TIME` value comes before every date
    and a 24-hour-plus value after every date, whatever today's date is, and neither is ever equal to
    a date.
  - **Text stays text:** text such as `'-02:00:00'` or `'1.02:00:00'` is not a time of day, so it
    compares as text and is never equal to a `TIME` value. Write `CAST('-02:00:00' AS TIME)` to compare
    it as a duration.
  - **Compatibility:** results change only where `TIME` values are negative or at least 24 hours.
    Time-of-day values sort and compare as before.
