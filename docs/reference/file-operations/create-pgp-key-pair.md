# CREATE PGP KEY PAIR
Generates an OpenPGP key pair (RSA) and writes the private and public key files to the specified path.

The compatibility spelling CREATE PGP_KEY_PAIR remains accepted.

## Syntax

```sql
  CREATE PGP KEY PAIR 'output_path'
    WITH (
      BITS       = 3072 | 4096,
      IDENTITY   = 'User Name <email@example.com>',
      PASSPHRASE = '<passphrase>',
      OVERWRITE  = ON | OFF
    );
```

`output_path` is a folder. The public key is written to `public.asc` and the private key to
`private.asc` inside it, both ASCII-armored.

The key tells partners to send AES-256, AES-192 or AES-128 and SHA-512, SHA-384 or SHA-256, in that
order. A passphrase protects the private key with AES-256. Keys made before 0.24.0 listed only
TripleDES and SHA-1, and protected the private key with TripleDES; they still work, but a partner
whose software follows the key's list will send TripleDES. Generate a new pair and send partners the
new public key when you can.

## Options
- **BITS** — key size in bits: 4096 by default, at least 3072
- **IDENTITY** — optional OpenPGP user ID. Defaults to `ETL-SQL User <user@etl-sql.local>`.
- **PASSPHRASE** — passphrase to protect the private key. Optional, but without one a warning is logged.
- **OVERWRITE** — `ON` replaces an existing `public.asc`/`private.asc`. Default `OFF`: an existing key is an error.

The private key is created owner-only (mode 0600) on Linux and macOS. Changed in 0.24: the default
was 2048 bits, any size was accepted, and an existing key was replaced without a word.

```sql
-- Generate a 4096-bit PGP key pair
CREATE PGP KEY PAIR 'C:\keys\internal_pgp'
  WITH (
    BITS       = 4096, 
    IDENTITY   = 'ETL-SQL Service <etl@company.com>', 
    PASSPHRASE = @pgp_passphrase
  );

-- Encrypt to the public key; no passphrase is needed
ENCRYPT FILE 'data.csv' TO 'data.pgp' PGP_KEY 'C:\keys\internal_pgp\public.asc';

-- Decrypt with the private key and its passphrase
DECRYPT FILE 'data.pgp' TO 'data_restored.csv'
  PGP_KEY 'C:\keys\internal_pgp\private.asc'
  PASSWORD @pgp_passphrase;
```

## References
- [Specialized Operations](../../administration/platform/README.md)
