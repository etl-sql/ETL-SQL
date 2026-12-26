# SET ALLOW_RECURSIVE_LAYERS

Sets the maximum directory depth for recursive file operations in the current session. The configured limit is five levels by default.

## Syntax

```sql
SET ALLOW_RECURSIVE_LAYERS = <n>;
```

## Parameters

- **n** — A positive integer. Traversal fails when it reaches a depth greater than this value.
- **Local directories** — To exceed `Security:MaxRecursiveNestingDepth`, both the running script and the traversed path must be in approved safe zones. Enterprise policy ceilings still apply.
- **Remote directories** — You can lower the limit. Local safe zones cannot authorize deeper remote traversal.
- **Scope** — This setting leaves nested script calls and recursive CTE iterations unchanged.

## Example

For a script and input directory in approved safe zones, allow up to seven levels while listing files.

```sql
SET ALLOW_RECURSIVE_LAYERS = 7;
SELECT file_name FROM FILE_LIST('input', TRUE);
```

## References

- [SET Commands](README.md)
- [FILE_LIST](../functions/file-path/file_list.md)
- [SYNC DIRECTORY](../file-operations/sync-directory.md)
- [Security configuration](../../administration/platform/config/security-configuration.md)
