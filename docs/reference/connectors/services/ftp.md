# FTP

File Transfer Protocol, with optional TLS (FTPS). Used with `SEND FILE` / `RECEIVE FILE` and remote
file operations, not `SELECT`/`INSERT`.

Aliases: `FTP_CONN`

> [!IMPORTANT]
> Plain FTP sends the user name, password and files unencrypted. Set `USE_SSL` whenever the server
> supports TLS. There is no separate `FTPS` connection type; FTPS is `FTP` with `USE_SSL`.

## Options

| Option | Description | Mandatory |
| :--- | :--- | :---: |
| `HOST` | FTP server address or IP | Yes (structured) |
| `PORT` | Control port (default: `21`; implicit FTPS servers usually listen on `990`) | No |
| `USER` | Login username | No |
| `PASSWORD` | Login password | No |
| `TIMEOUT_SECONDS` | Control and data connection timeout in seconds. Default `30`. Must be a positive integer. | No |
| `USE_SSL` | `OFF` (default), `EXPLICIT` or `IMPLICIT`. `ON` and `TRUE` mean `EXPLICIT`. Any other value is an error and the connection does not open. | No |
| `PASSIVE` | `ON` (default) or `OFF` for active mode. Any other value is an error. | No |
| `CERT_FINGERPRINT` | Optional pinned FTPS TLS certificate SHA-256 (or `SHA1:<hex>`) fingerprint. When set, the certificate must match even if `ALLOW_UNTRUSTED_CERT` is enabled. | No |
| `ALLOW_UNTRUSTED_CERT` | `OFF` (default) or `ON`. By default FTPS validates the TLS certificate against the system trust store; set `ON` only for explicit opt-out on unpinned self-signed endpoints. | No |
| `ALLOW_PLAINTEXT_AUTH` | `OFF` (default) or `ON`. A `USER` and `PASSWORD` need `USE_SSL` unless this is `ON`. `ON` sends the login in clear text and logs a warning each time. Anonymous logins don't need it. | No |

`EXPLICIT` connects in plain text and upgrades with `AUTH TLS` before logging in, which is what most
FTPS servers expect on port 21. `IMPLICIT` starts TLS immediately and is for older servers on a
dedicated port, usually 990. When `USE_SSL` is enabled, FTPS enforces strict TLS certificate validation
unless a matching `CERT_FINGERPRINT` pin is supplied or `ALLOW_UNTRUSTED_CERT='ON'` is explicitly configured.

Since 0.24, a connection with a `USER` and `PASSWORD` and no `USE_SSL` fails before it connects, because FTP would send the password in clear text. Set `USE_SSL = 'EXPLICIT'`. If the server can't do FTPS, set `ALLOW_PLAINTEXT_AUTH = ON` to keep the old behavior. Anonymous logins (no user, `anonymous` or `ftp`) are unchanged.

A `SHA1:` certificate pin still matches, but each connection logs a warning. Pin the SHA-256 fingerprint instead.

## Authentication

FTP connector supports:
- **Standard Credentials**: Set `USER` and `PASSWORD`.
- **Anonymous**: Set `USER='anonymous'` and email address as password.

## Examples

```sql
-- Structured, with TLS before the password is sent
CREATE CONNECTION ftp_src AS FTP(HOST='ftp.example.com', USER='ftpuser', PASSWORD='ftppass', USE_SSL='EXPLICIT');

-- Traditional
CREATE CONNECTION ftp_legacy AS FTP('ftp.example.com', USER='ftpuser', PASSWORD='ftppass', USE_SSL='EXPLICIT');

-- An old server with no TLS: the login goes in clear text, and each run logs a warning
CREATE CONNECTION ftp_plain AS FTP(HOST='ftp.example.com', USER='ftpuser', PASSWORD='ftppass', ALLOW_PLAINTEXT_AUTH=ON);

-- Implicit FTPS on its dedicated port, active mode
CREATE CONNECTION ftps_old AS FTP(HOST='ftp.example.com', PORT=990, USER='ftpuser', PASSWORD='ftppass',
    USE_SSL='IMPLICIT', PASSIVE='OFF');
```

## Troubleshooting

- **Passive mode**: passive mode is the default and works behind most NAT and firewalls. Set
  `PASSIVE='OFF'` only when the server requires active mode.
- **TLS errors**: if `EXPLICIT` fails during the handshake, the server may expect `IMPLICIT` on port
  990. If the server has no TLS, consider [SFTP](sftp.md), which always encrypts.

## References

- [Service Connectors](README.md)
- [Connectors](../README.md)
- [SFTP](sftp.md) · [TRANSFER](../../file-operations/transfer.md)
