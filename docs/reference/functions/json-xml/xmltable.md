# XMLTABLE

Projects rows and columns from XML data using XPath expressions.

## Syntax

```sql
SELECT * FROM XMLTABLE(xml, row_xpath [COLUMNS (...)])
```

## Parameters

- **xml** - XML string or XML expression.
- **row_xpath** - XPath expression that selects rows.
- **COLUMNS (...)** - Column list. A column has one of these forms:
  - `name type PATH path [DEFAULT value ON EMPTY] [DEFAULT value ON ERROR]` - the value at the path.
  - `name type EXISTS PATH path` - `1` if the path exists, else `0`.
  - `name FOR ORDINALITY` - the number of the row, from 1.

  Each path is an XPath expression that starts at the row, such as `name`, `@id`, `.` or `count(item)`.

## Returns

Returns a table shaped by the `COLUMNS` clause. Without `COLUMNS`, the attributes and child elements of the rows are the
columns, or there is one column `VALUE` if the rows have no child elements.

## Null Behavior

Returns no rows when `xml` is `NULL` or `row_xpath` matches no rows. XML that is not well formed is an error.

A column is `NULL`, or its `DEFAULT ... ON EMPTY` value, when its path does not exist. It is `NULL`, or its
`DEFAULT ... ON ERROR` value, when the value does not fit the type.

## Remarks

- Use `XMLTABLE` when XML needs to be transformed into relational rows.
- Use [`XMLVALUE`](xmlvalue.md) for scalar extraction.
- Use [`XMLQUERY`](xmlquery.md) for XML fragments.

## Examples

```sql
SELECT *
FROM XMLTABLE(
  '<root><row><id>1</id><name>A</name></row></root>',
  '/root/row' COLUMNS (
    id INT PATH 'id',
    name VARCHAR(100) PATH 'name'
  )
);
```

## References

- [Functions](../README.md)
- [XMLVALUE](xmlvalue.md)
- [XMLQUERY](xmlquery.md)
