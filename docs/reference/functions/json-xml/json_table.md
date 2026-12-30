# JSON_TABLE

Projects rows and columns from nested JSON data.

## Syntax

```sql
SELECT * FROM JSON_TABLE(json, row_path COLUMNS (...))
```

## Parameters

- **json** - JSON string or expression.
- **row_path** - JSONPath expression that selects rows.
- **COLUMNS (...)** - Column list. A column has one of these forms:
  - `name type PATH path [DEFAULT value ON EMPTY] [DEFAULT value ON ERROR]` - the value at the path.
  - `name type EXISTS PATH path` - `1` if the path exists, else `0`.
  - `name FOR ORDINALITY` - the number of the row, from 1.

## Returns

Declared `COLUMNS` keep their names. Without a column list, scalar array elements use `value` and object rows keep their property names.

## Null Behavior

Returns no rows when `json` is `NULL` or not valid JSON, or when `row_path` matches no rows.

A column is `NULL`, or its `DEFAULT ... ON EMPTY` value, when its path does not exist. It is `NULL`, or its
`DEFAULT ... ON ERROR` value, when the value does not fit the type.

## Remarks

- Use `JSON_TABLE` when the expected JSON schema is known.
- Use [`OPENJSON`](openjson.md) for exploratory expansion of object properties or array items.

## Examples

```sql
SELECT *
FROM JSON_TABLE(
  '[{"id":1},{"id":2}]',
  '$[*]' COLUMNS (id INT PATH '$.id')
);
```

```sql
SELECT order_id, item_id
FROM #orders
CROSS APPLY JSON_TABLE(
  payload_json,
  '$.items[*]' COLUMNS (item_id INT PATH '$.id')
) AS items;
```

## References

- [Functions](../README.md)
- [OPENJSON](openjson.md)
- [JSON_QUERY](json_query.md)
