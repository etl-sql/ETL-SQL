# LN

Returns the natural logarithm (base e) of a number. `LN` is an alias for [`LOG`](log.md).

## Syntax

```sql
LN(number)
```

## Parameters

- **number** - Positive numeric value.

## Returns

Returns the natural logarithm of `number`.

## Null Behavior

Returns `NULL` when `number` is `NULL`.

## Remarks

Use [`LOG10`](log10.md) when you need base-10 logarithms.

## Examples

```sql
SELECT LN(EXP(1)) AS natural_log_value;
```

```sql
SELECT metric_id, LN(amount) AS log_amount
FROM #metrics
WHERE amount > 0;
```

## References

- [Functions](../README.md)
- [LOG](log.md)
- [LOG10](log10.md)
- [EXP](exp.md)
