### Security

- `CREATE SSH_KEY_PAIR` and `CREATE PGP_KEY_PAIR` make 4096-bit RSA keys by default and refuse fewer
  than 3072 bits. They won't replace an existing key unless `OVERWRITE = ON`, write the private key
  owner-only on Linux and macOS, and warn when it has no passphrase.
- `ENCRYPT FILE ... KEYFILE` refuses RSA keys under 2048 bits and warns under 3072. Old files still
  decrypt, with a warning.
- Enterprise policy-signing keys and Portal `private_key_jwt` workload keys under 2048 bits are
  refused; 2048-bit keys log a warning.
