### Security

- An unknown Postgres or MySQL `SSL_MODE` now fails the connection and lists the valid modes. A typo
  like `VerifyFul` used to fall back to the driver default, which doesn't check the server. Postgres
  `Allow` and MySQL `Disabled` are now accepted, and `verify-full` style spellings work.
- The new lint rule `ConnectionTransportSecurity` reports an unknown `SSL_MODE` as an error and notes
  modes that don't check the server's certificate.
