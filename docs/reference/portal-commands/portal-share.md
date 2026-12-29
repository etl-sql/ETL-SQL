# Portal Share Links and Embed Tokens
Create and revoke unauthenticated share links and embed tokens for portal reports inside an `EXECUTE portal` block.

## Syntax
```sql
EXECUTE portal BEGIN
  CREATE SHARE LINK 'External Review' FOR REPORT 'Sales Dashboard' [EXPIRES '2027-12-31'];
  SELECT * FROM eng.share_links('Sales Dashboard');
  REVOKE SHARE LINK 'External Review' FOR REPORT 'Sales Dashboard';

  CREATE EMBED TOKEN 'Wallboard' FOR REPORT 'Sales Dashboard' [EXPIRES '2027-12-31'];
  SELECT * FROM eng.embed_tokens('Sales Dashboard');
  REVOKE EMBED TOKEN 'Wallboard' FOR REPORT 'Sales Dashboard';
END;
```

## Examples
```sql
-- Create a share link with the default seven-day expiry
EXECUTE portal BEGIN
  CREATE SHARE LINK 'External Review' FOR REPORT 'Sales Dashboard';
END;

-- Create a share link that expires at year-end
EXECUTE portal BEGIN
  CREATE SHARE LINK 'Year End Review' FOR REPORT 'Sales Dashboard' EXPIRES '2027-12-31';
END;

-- List all active share links for a report
EXECUTE portal BEGIN
  SELECT * INTO #links FROM eng.share_links('Sales Dashboard');
END;
SELECT name, id, created_at, expires_at FROM #links;

-- Revoke a specific share link using its name and report
EXECUTE portal BEGIN
  REVOKE SHARE LINK 'External Review' FOR REPORT 'Sales Dashboard';
END;

-- Create an embed token for use in an external application
EXECUTE portal BEGIN
  CREATE EMBED TOKEN 'Finance App' FOR REPORT 'Sales Dashboard' EXPIRES '2027-06-30';
END;

-- List all embed tokens for a report
EXECUTE portal BEGIN
  SELECT * INTO #tokens FROM eng.embed_tokens('Sales Dashboard');
END;
SELECT name, id, created_at, expires_at FROM #tokens;

-- Revoke an embed token
EXECUTE portal BEGIN
  REVOKE EMBED TOKEN 'Finance App' FOR REPORT 'Sales Dashboard';
END;
```

## Notes
- **Share links** — The generated URL resolves report metadata as JSON.
- **Embed tokens** — Use the generated embed URL to resolve the report metadata. It returns JSON.
- Both token types can carry an optional `EXPIRES` date (ISO 8601 date or datetime). Omitting `EXPIRES` uses the Portal default expiration.
- **Revocation** — Future resolution requests with a revoked token fail.
- `CREATE SHARE LINK` and `CREATE EMBED TOKEN` return the token and its URL once. The Portal stores only a hash, so `eng.share_links()` and `eng.embed_tokens()` return the name, id, creation timestamp, expiry date, and creator, with `token` and `url` empty.
- **Access** — Treat both URLs as secrets. Normal Portal access checks apply to the report path.
- See: PORTAL_REPORT, PORTAL_PERMISSIONS, PORTAL_SHOW

## References
- [Data Connectors](../../administration/platform/README.md)
- [Portal Admin Commands](README.md)
