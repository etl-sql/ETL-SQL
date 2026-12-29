# WAITFOR

Suspends script execution for a duration or until a specific wall-clock time. Use `WAIT UNTIL` for condition polling.

## Syntax
```sql
WAITFOR DELAY 'hh:mm:ss';
WAITFOR TIME  'hh:mm:ss';
WAIT UNTIL condition;
```

## Forms
- **DELAY** — wait for the specified duration (hours:minutes:seconds)
- **TIME** — wait until the wall-clock reaches the given time. If that time has passed today, it waits until tomorrow
- **WAIT UNTIL** — condition polling; this is separate from `WAITFOR`

## Notes
- A delay or time is `hh:mm`, `hh:mm:ss` or `hh:mm:ss.fff`, and is less than 24 hours. Any other value, such as `'3'`, `'24:00:00'` or NULL, is an error.
- Repeat a delay in a `WHILE` loop to wait 24 hours or longer.

## Examples
```sql
-- Wait 30 seconds between retries
WAITFOR DELAY '00:00:30';

-- Wait until midnight before starting a batch
WAITFOR TIME '00:00:00';

-- Poll until a table has data
WAIT UNTIL (SELECT COUNT(*) FROM #Incoming) > 0;
```

> [!NOTE]
> `WAITFOR (<condition>)` has been retired. Use `WAIT UNTIL condition`.

References:
- [Control Flow](README.md)
- [WAIT UNTIL](wait-until.md)
