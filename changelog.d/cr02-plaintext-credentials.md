### Security

- SMTP logins are only sent over TLS. A connection with `USERNAME` and `PASSWORD` used to send them in
  clear text when the server offered no STARTTLS; now the send fails first. FTP with a `USER` and
  `PASSWORD` needs `USE_SSL`. For an old server that can't do TLS, `ALLOW_PLAINTEXT_AUTH = ON` keeps
  the old behavior, logs a warning each run, and is flagged by the linter.
- An SFTP MD5 host-key pin or an FTP SHA-1 certificate pin still matches, with a warning to switch to
  SHA-256.
