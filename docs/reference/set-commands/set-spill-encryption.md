# SET SPILL_ENCRYPTION
Controls whether data buffers spilled to local disk during heavy queries are encrypted at rest.

## Syntax
```text
SET SPILL_ENCRYPTION ON|OFF;
```

## Parameters
- **ON** — Encrypt spilled buffers at rest (default).
- **OFF** — Spill buffers are written unencrypted where deployment and enrolled organization policy permit it.

## Example
```sql
-- Disable spill encryption for a benchmarking session (non-sensitive data)
SET SPILL_ENCRYPTION OFF;

SELECT * INTO #data FROM SalesDB.dbo.LargeTable;

SET SPILL_ENCRYPTION ON;
```

## Notes
- Corresponding `appsettings.json` key: `Security:SpillEncryptionEnabled`.
- A deployment or enrolled policy can require encryption with `Security:RequireSpillEncryption`.
  The engine then encrypts spills and rejects `OFF`. See [Resource governance](../../../SECURITY.md#6-resource-governance).
- See also: `SET SPILL_COMPRESSION`, the `Security:SpillFormat` administrator setting.
- Default: ON.

## References
- [SET Commands](README.md)
