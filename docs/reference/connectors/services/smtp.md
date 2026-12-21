# SMTP

Outbound-only email connector used with the `SEND EMAIL` statement and report subscription delivery.

Aliases: `EMAIL`

## Options

| Option | Description | Mandatory |
| :--- | :--- | :---: |
| `PORT` | SMTP server port (default: `587`) | No |
| `USERNAME` | Authentication username | No |
| `PASSWORD` | Authentication password | No |
| `USE_SSL` | Require TLS (`TRUE`/`FALSE`, default: `FALSE`). `TRUE` uses implicit TLS on port 465 and required STARTTLS on any other port. With `FALSE`, a connection that logs in still requires STARTTLS; one without a login uses STARTTLS when the server offers it | No |
| `ALLOW_PLAINTEXT_AUTH` | `OFF` (default) or `ON`. `ON` lets `USERNAME` and `PASSWORD` go to a server that offers no STARTTLS, in clear text. Logged as a warning each time, and the linter flags it | No |
| `DEFAULT_FROM` | Default sender address when `FROM` is omitted in `SEND EMAIL` | No |

The host is supplied as the traditional connection-string argument (e.g. `SMTP('smtp.example.com', …)`).

## Authentication

SMTP email connector supports:
- **Authenticated SMTP**: Supply `USERNAME` (or `USER`) and `PASSWORD`. The login is only sent over TLS. If the server offers no STARTTLS, the send fails before the login goes out. Since 0.24 this is the default; before, the login went in clear text. For an old internal server that can't do TLS, set `ALLOW_PLAINTEXT_AUTH = ON`.
- **Anonymous Relay**: Omit credentials for trusted internal relays.

## Examples

```sql
-- Gmail with TLS
CREATE CONNECTION mailer AS SMTP('smtp.gmail.com', PORT=587, USERNAME='alerts@example.com', PASSWORD='apppassword',
         USE_SSL=TRUE, DEFAULT_FROM='alerts@example.com');

SEND EMAIL
    TO 'ops@example.com'
    FROM 'alerts@example.com'
    SUBJECT 'Nightly Load Complete'
    BODY 'All records processed.'
    AT mailer;
```

## Troubleshooting

- **Authentication Failed**: For Office 365 / Gmail, use App Passwords or OAuth2 relay.
- **TLS Handshake Error**: With `USE_SSL=TRUE`, use port 465 for implicit TLS or 587 for STARTTLS; a server that offers neither needs `USE_SSL=FALSE`, and if it also needs a login, `ALLOW_PLAINTEXT_AUTH = ON`.
- **"does not offer STARTTLS, so USERNAME and PASSWORD were not sent"**: The server can't do TLS on that port. Try its TLS port with `USE_SSL = TRUE`. If it truly has none, `ALLOW_PLAINTEXT_AUTH = ON` sends the login in clear text.

## References

- [Service Connectors](README.md)
- [Connectors](../README.md)
- [SEND EMAIL](../../file-operations/send-email.md)
