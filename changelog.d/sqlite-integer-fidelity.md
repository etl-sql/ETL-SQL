### Fixed

- **Large integers written to SQLite keep their exact value (#188).** An integer that ETL-SQL computed or
  cast, such as `CAST(id AS BIGINT)`, was written to SQLite as text with a decimal point. A column with
  `INTEGER` or `NUMERIC` affinity read that text through a double, so 9007199254740993 was stored as
  9007199254740992 with no error, and the largest `BIGINT` was stored as a `REAL`.
  - **What changed:** the SQLite connector binds each value by the declared type of the column it writes.
    For an `INTEGER` or `NUMERIC` column, a value with an integer value is written as that exact 64-bit
    integer, which is the storage class SQLite already gave it. A value outside the 64-bit range, or an
    integer a `REAL` column cannot hold exactly, is refused, and nothing from that write is kept. Text and
    untyped columns, fractional values, text values and integers read from SQLite are written as before.
  - **Compatibility:** a write that used to store a rounded or `REAL` value in such a column now fails
    with an error naming the column and the value. Every value a double holds exactly is stored as
    before.
  - **Performance:** each write reads the table's declared column types once. Not measured.
