### Fixed

- **SQL Server bulk writes keep typed values (#176 follow-up).** `SqlServerDataSource.WriteBatches`
  staged every value as text before `SqlBulkCopy`, so loads depended on how a value printed. After
  the #176 exact Parquet decimal read, a JSON → Parquet → SQL Server load of integer ids failed with
  `'1.000000000000000000' of type String … cannot be converted to type int`. The same happened for
  any scale-preserving decimal source, such as a SQL Server `DECIMAL(38,18)` column.
  - **What changed:** the writer now reads the destination column types once per write and passes a
    value typed when its kind matches the column.
  - **What now loads:** integral decimals of any scale into integer columns, exact decimals into
    `DECIMAL`/`NUMERIC`/`MONEY`, full-precision `datetime2`/`datetimeoffset`/`time` values (including
    `TimeOnly`), `byte[]`/`ReadOnlyMemory<byte>` into binary columns, `Guid` into `uniqueidentifier`,
    and integers into `BIT`.
  - **What is unchanged:** other combinations keep the previous text staging. Fractional values
    bound for integer or `BIT` columns are still rejected rather than rounded, and text columns
    receive the same text as before. Destinations SQL Server cannot describe from the current
    database (another database, a linked server) also keep the previous behavior.

  Changed: `SqlServerDataSource.cs` and `SqlServerBulkValueStaging.cs`; tests in
  `SqlServerBulkWriteTypeFidelityTests`; docs in `docs/reference/connectors/databases/mssql.md`.
