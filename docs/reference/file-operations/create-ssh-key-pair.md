# CREATE SSH KEY PAIR
Generates an RSA or ECDSA SSH key pair and writes the private and public key files to the specified path.

The compatibility spelling CREATE SSH_KEY_PAIR remains accepted.

## Syntax

```sql
  CREATE SSH KEY PAIR 'output_path'
    WITH (
      BITS       = 3072 | 4096 | 256 | 384 | 521,
      ALGORITHM  = 'RSA' | 'ECDSA',
      COMMENT    = 'Deployment',
      PASSPHRASE = '<passphrase>',
      OVERWRITE  = ON | OFF
    );
```

`output_path` is a folder. RSA writes `id_rsa` (private) and `id_rsa.pub` (public) into it; ECDSA
writes `id_ecdsa_<bits>` and `id_ecdsa_<bits>.pub`. Both files are PEM.

## Options
- **BITS** — for RSA, the key size in bits: 4096 by default, at least 3072. For ECDSA, the curve: 256 (default), 384 or 521.
- **ALGORITHM** — RSA (default) or ECDSA. Ed25519 isn't supported.
- **COMMENT** — Optional text. The generator does not include it in the PEM files.
- **PASSPHRASE** — passphrase to protect the private key. Optional, but without one a warning is logged, since anyone who can read the file can use the key.
- **OVERWRITE** — `ON` replaces an existing key pair in the folder. Default `OFF`: an existing key is an error, because replacing it makes anything encrypted to the old key unreadable.

The private key is created owner-only (mode 0600) on Linux and macOS. On Windows it gets the folder's
permissions, so keep keys in a folder only the service account can read.

Changed in 0.24: the default was 2048 bits, any size was accepted, and an existing key was replaced
without a word. Scripts that pass `BITS = 2048` now fail; drop `BITS` or use 3072 or more. Scripts
that rerun key generation into the same folder need `OVERWRITE = ON`.

```sql
-- Generate a 4096-bit RSA key pair
CREATE SSH KEY PAIR 'C:\keys\partner_deploy'
  WITH (BITS = 4096, ALGORITHM = 'RSA', PASSPHRASE = @key_passphrase);

-- Use the generated key for SFTP
CREATE CONNECTION DeployServer AS SFTP(
  HOST    = 'sftp.partner.com',
  USER    = 'deploy',
  KEYFILE = 'C:\keys\partner_deploy\id_rsa'
);
```

## References
- [Specialized Operations](../../administration/platform/README.md)
