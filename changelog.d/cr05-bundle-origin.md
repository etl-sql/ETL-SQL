### Security

- Tenant bundle `validate`, `preflight` and `import`, and `etl-sql-tenant-validator`, require a verified
  operator signature by default. `--allow-unsigned` skips the check and logs a warning.
  `--require-signature` still works and changes nothing.
- The Portal reads the forwarded client-certificate header only from addresses listed in
  `Portal:PolicyAuthority:TrustedProxies`. A header from anywhere else is ignored and audited.
