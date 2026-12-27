### Security

- PGP output now uses AES-256 and SHA-512. `ENCRYPT FILE ... PGP_KEY`, `SIGN FILE`, and tenant
  bundles used PgpCore's TripleDES and SHA-1 defaults. Keys from `CREATE PGP_KEY_PAIR` now ask
  partners for AES-256 and SHA-512 and protect the private key with AES-256; they used to list only
  TripleDES and SHA-1. Old files and signatures still open.
- Partner specs: `PGP_CIPHER`, `PGP_HASH`, `PGP_COMPRESSION` and `PGP_ARMOR` on `ENCRYPT FILE` and
  `SIGN FILE`. `PGP_CIPHER = 'RECIPIENT'` follows the partner key's own list. TripleDES and SHA-1
  need `PGP_ALLOW_LEGACY = ON`, are logged with a security event, and are refused under the new
  policy `Security:ForbidLegacyCrypto`.
- **Breaking:** `DECRYPT FILE` refuses a PGP file with no integrity packet, because a change to it can't be
  detected. `PGP_REQUIRE_INTEGRITY = OFF` reads it, unless the policy `Security:RequirePgpIntegrity` forbids it.
