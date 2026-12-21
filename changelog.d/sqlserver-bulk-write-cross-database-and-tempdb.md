### Fixed

- **SQL Server bulk writes keep typed values for other databases and named temp tables (#176
  follow-up).** The typed bulk write described only tables in the connection's database and bare
  `#name` temp tables. So `OtherDb.dbo.Table`, `tempdb..#t`, `tempdb.dbo.#t` and `"#t"` still staged
  text, and a scaled decimal such as `1.00` failed to load into an `INT` column. Overwriting
  (`TRUNCATE`) `tempdb..#t`, `[#t]` or `"#t"` failed because the name was re-quoted part by part.
  - **What changed:** SQL Server splits the destination name. A `#`/`##` object is described from
    `tempdb`, and a same-instance three-part name from the named database. The `TRUNCATE` and read
    statements keep bracketed, quoted and omitted name parts as written.
  - **Unchanged:** a linked-server (four-part) destination, or one whose columns the login cannot see,
    keeps text staging. The lookup needs no permission beyond the write itself.
