### Fixed

- **A `TIME` join with text or dates gives the same rows in every join strategy (#235).** A `TIME`
  value from zero up to 24 hours compares with time-of-day text such as `'10:30:00'` and with dates as
  that time on a date. A hash join keyed it as a duration instead, so `JOIN … ON t.start_time = s.text`
  found the rows in a small join and none once the join used a hash table or spilled to disk.
  - **What changed:** each statement now reads its date once, when it starts. Filters, nested-loop,
    hash, merge and spilled joins, and parallel workers all use that date, even when midnight passes
    while the statement runs.
  - **Compatibility:** nothing changes for a statement that does not run across midnight. A
    statement that does now compares against its start date throughout. Two `TIME` values still
    compare by duration alone, and negative or 24-hour-plus values still equal no date or text.
    Only text with no date part takes the statement's date: ISO text such as
    `'2026-02-05T12:00:00'` keeps its own date (#243).
