# Sharing Reports and Embed Tokens

Use a named share link or embed token to let an application resolve a report through the Portal API. Keep the generated URL private. Anyone who has it can request the report metadata.

## Create and revoke a share link

Use a configured Portal connection. If you omit `EXPIRES`, the Portal sets an expiry seven days after creation. For a custom expiry, supply a future ISO 8601 timestamp.

```sql
EXECUTE portal BEGIN
    CREATE SHARE LINK 'Monthly review' FOR REPORT '/Sales/MonthlyOverview';
END;
```

Revoke the link by name and report when the review ends.

```sql
EXECUTE portal BEGIN
    REVOKE SHARE LINK 'Monthly review' FOR REPORT '/Sales/MonthlyOverview';
END;
```

## Create an embed token

```sql
EXECUTE portal BEGIN
    CREATE EMBED TOKEN 'Operations display' FOR REPORT '/Operations/LiveStatus';
END;
```

The creation response includes the URL once. A GET request to the returned `/api/share/{token}` or `/api/embed/{token}` URL returns JSON with the report ID, name, folder, report path and expiry. The response contains no rendered report HTML. Opening the report path still requires normal Portal access.

```sql
EXECUTE portal BEGIN
    REVOKE EMBED TOKEN 'Operations display' FOR REPORT '/Operations/LiveStatus';
END;
```

## Related guides

- [Share link and embed token reference](../../../reference/portal-commands/portal-share.md)
- [Exporting and subscriptions](exporting-and-subscriptions.md)
