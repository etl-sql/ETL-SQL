# FLOOR

Returns the largest integer less than or equal to a number.

## Syntax

```sql
FLOOR(number)
```

## Parameters

- **number** - Numeric value to round down.

## Returns

Returns the largest whole number less than or equal to `number`. The result is a `DECIMAL`, such as `3.0`, unless `number` is an integer or a `FLOAT`. Use `CAST(... AS INT)` to get `3`.

## Null Behavior

Returns `NULL` when `number` is `NULL`.

## Examples

```sql
SELECT FLOOR(3.9) AS rounded_down;
```

```sql
SELECT sku, FLOOR(price) AS floor_price
FROM #catalog;
```

## References

- [Functions](../README.md)
- [CEILING](ceiling.md)
- [ROUND](round.md)
