### Fixed

- **ODBC procedure discovery reports a failed connection.** Listing procedures on an ODBC connection
  that could not open (bad DSN, missing driver, malformed string) returned an empty list, as if the
  database had no procedures. It now raises the ODBC connector error, like the Postgres, Oracle and
  SQL Server connectors (`OdbcConnector.cs`).
