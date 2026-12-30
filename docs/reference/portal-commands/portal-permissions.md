# GRANT / REVOKE

Grant or revoke a Portal group's access to a folder inside an `EXECUTE` block. Use the folder path and the group name.

## Syntax

```sql
EXECUTE portal BEGIN
  GRANT READ ON FOLDER '/Finance' TO GROUP 'Analysts';
  REVOKE READ ON FOLDER '/Finance' FROM GROUP 'Analysts';
END;
```

- **Permission** — Choose `READ`, `EXECUTE` or `MANAGE`. Specify the same permission when revoking a grant.
- **Group** — Use an existing group. To give an individual access, add that user to the appropriate group.

## Examples

Allow the reporting team to run reports in the Finance folder.

```sql
EXECUTE portal BEGIN
  GRANT EXECUTE ON FOLDER '/Finance' TO GROUP 'Reporting';
END;
```

## References

- [Portal connector](../connectors/services/portal.md)
- [Portal admin commands](README.md)
