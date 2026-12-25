# ROUND

Rounds a number to the specified number of decimal places.

## Syntax

```sql
ROUND(number, decimals)
```

## Parameters

- **number** - Numeric value to round.
- **decimals** - Number of decimal places to keep. Negative values round to the left of the decimal point.

## Returns

Returns the rounded numeric value. The result is a `DECIMAL`, such as `3.0`, unless `number` is an integer or a `FLOAT`. Use `CAST(... AS INT)` to get `3`.

## Null Behavior

Returns `NULL` when any required argument is `NULL`.

## Examples

```sql
SELECT ROUND(3.14159, 2) AS rounded_value;
```

```sql
SELECT ROUND(amount, 2) AS rounded_amount
FROM #prices;
```

## References

- [Functions](../README.md)
- [FLOOR](floor.md)
- [CEILING](ceiling.md)
- [TRUNCATE](../math/truncate.md)
