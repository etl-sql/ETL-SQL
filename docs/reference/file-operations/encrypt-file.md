# ENCRYPT / DECRYPT FILE

Encrypts or decrypts a local file with a password, an SSH RSA key or a PGP key, or every file in a
directory tree with a password. With PGP, a file can also be signed while it is encrypted and its
signature checked while it is decrypted.

## Syntax

```sql
-- Files
ENCRYPT FILE '<source>' [TO [DIRECTORY] '<destination>']
    { PASSWORD '<passphrase>'
    | KEYFILE '<rsa_public_key.pem>'
    | PGP_KEY '<recipient_public_key.asc>'
        [SIGNING_KEY '<your_private_key.asc>' [SIGNING_PASSWORD '<key_passphrase>']] }
    [WITH (OVERWRITE = ON | OFF, DELETE_SOURCE = ON | OFF
           -- PGP_KEY only:
           , PGP_CIPHER = 'AES256' | 'AES192' | 'AES128' | 'CAMELLIA256' | 'RECIPIENT' | 'TRIPLEDES'
           , PGP_HASH = 'SHA512' | 'SHA384' | 'SHA256' | 'SHA1'      -- with SIGNING_KEY
           , PGP_COMPRESSION = 'NONE' | 'ZIP' | 'ZLIB' | 'BZIP2'
           , PGP_ARMOR = ON | OFF
           , PGP_ALLOW_LEGACY = ON | OFF)];

DECRYPT FILE '<source>' [TO [DIRECTORY] '<destination>']
    { PASSWORD '<passphrase>'
    | KEYFILE '<rsa_private_key.pem>' [PASSWORD '<key_passphrase>']
    | PGP_KEY '<your_private_key.asc>' [PASSWORD '<key_passphrase>']
        [VERIFY_KEY '<sender_public_key.asc>'] }
    [WITH (OVERWRITE = ON | OFF, DELETE_SOURCE = ON | OFF
           , PGP_REQUIRE_INTEGRITY = ON | OFF)];   -- PGP_KEY only

-- Directories (password only)
ENCRYPT DIRECTORY '<source_dir>' TO '<destination_dir>' PASSWORD '<passphrase>' [WITH (OVERWRITE = ON | OFF)];
DECRYPT DIRECTORY '<source_dir>' TO '<destination_dir>' PASSWORD '<passphrase>' [WITH (OVERWRITE = ON | OFF)];
```

`PASSWORD` also takes the parenthesized form `PASSWORD('<passphrase>')`. Any value can be a variable.

## Semantics

| Method | `ENCRYPT FILE` uses | `DECRYPT FILE` needs | Format |
| :--- | :--- | :--- | :--- |
| `PASSWORD` | the passphrase | the same passphrase | AES-256 with an HMAC-SHA256 tag; the key is derived with PBKDF2-SHA256 (600,000 iterations, random salt). ETL-SQL's own format: decrypt it with `DECRYPT FILE`. |
| `KEYFILE` | a PEM RSA **public** key | the matching PEM RSA **private** key, plus `PASSWORD` if that key is encrypted | A random AES-256 key, wrapped with RSA-OAEP-SHA256. ETL-SQL's own format. |
| `PGP_KEY` | an OpenPGP **public** key | the matching OpenPGP **private** key, plus `PASSWORD` for its passphrase | Standard OpenPGP, readable by GnuPG and other PGP tools. AES-256 with an integrity packet by default; signatures use SHA-512. See [PGP algorithms](#pgp-algorithms). |

- Give exactly one method. `KEYFILE` with `PGP_KEY`, or `PASSWORD` with a key on `ENCRYPT FILE`, is a
  syntax error, because the statement would otherwise use one and ignore the other. There is no
  `ALGORITHM` option: the method is selected by `PASSWORD`, `KEYFILE`, or `PGP_KEY`, and each uses
  the fixed format in the table above.
- [CREATE PGP_KEY_PAIR](create-pgp-key-pair.md) writes `public.asc` and `private.asc` into a folder.
  [CREATE SSH_KEY_PAIR](create-ssh-key-pair.md) with `ALGORITHM = 'RSA'` writes `id_rsa` and
  `id_rsa.pub`. An ECDSA key cannot be used with `KEYFILE`.
- `ENCRYPT FILE ... KEYFILE` refuses an RSA key under 2048 bits, before anything is written, and logs
  a warning for a key under 3072 bits. `DECRYPT FILE` still opens files made with a small key, with a
  warning, so old files stay readable. (Changed in 0.24; before, any key size was used silently.)
- `TO` is optional on `ENCRYPT FILE` and `DECRYPT FILE` (and never encrypts in place). When omitted
  on `ENCRYPT FILE`, it writes next to the source with `.pgp` appended for `PGP_KEY`, or `.enc`
  appended for `PASSWORD` and `KEYFILE`. When omitted on `DECRYPT FILE`, it removes a `.pgp` or
  `.enc` suffix and errors on any other file name rather than guessing. `TO DIRECTORY '<dir>'`
  writes that same derived filename inside `<dir>` (creating `<dir>` if needed). Existing
  destinations follow `OVERWRITE`. `DATE_SUFFIX` is not supported on `ENCRYPT FILE` or
  `DECRYPT FILE` (only `COPY`, `MOVE`, and `RENAME`).
- Source and destination are local paths. `TO` a remote connection (SFTP, FTP, cloud storage) is
  rejected rather than uploading the unencrypted file: encrypt locally, then `COPY FILE` the result
  to the connection, as the vendor-drop example does.
- The source file is left in place unless `DELETE_SOURCE = ON` (see the vendor-drop example).
- `ENCRYPT DIRECTORY` encrypts every file, subfolders included, and writes each one as `<name>.enc`
  under the destination with the same folder layout. `DECRYPT DIRECTORY` decrypts only `.enc` files
  and removes that suffix.
- **Signing (PGP only).** `SIGNING_KEY` is your OpenPGP **private** key; the file is encrypted and
  signed in one pass, the way most partners that require signed files expect. `SIGNING_PASSWORD` is
  that key's passphrase.
- **Verifying (PGP only).** `VERIFY_KEY` is the sender's OpenPGP **public** key. `DECRYPT FILE` then
  fails, and writes nothing, when the file is unsigned, signed by another key, or changed after it
  was signed. Without `VERIFY_KEY` a signed file decrypts like any other and its signature is not
  checked.
- `SIGNING_KEY` and `VERIFY_KEY` with `PASSWORD` or `KEYFILE`, `VERIFY_KEY` on `ENCRYPT FILE`, and
  `SIGNING_KEY` on `DECRYPT FILE` are syntax errors.
- The script's master password (`USE PASSWORD` or `--pass`) protects connection strings and secrets
  in the script. It is never used to encrypt or decrypt files: a file passphrase has to travel with
  the file, so give `PASSWORD` on the statement.

## Options

- **`OVERWRITE`** — `ON` (default) replaces an existing destination; `OFF` fails instead.
- **`DELETE_SOURCE`** — `OFF` (default) keeps the source; `ON` deletes the source file after the
  output is written. A failed run or `SET WHAT_IF ON` never deletes it. A destination that is the
  source itself, or a directory source, is refused before anything runs. Directories (`ENCRYPT DIRECTORY`) do not take it.

Any other `WITH` option is a syntax error that lists the accepted options.

### PGP algorithms

The defaults are modern, so most scripts set nothing. Use these options when a partner's spec asks
for something else. They work with `PGP_KEY` only.

| Option | Default | Values |
| :--- | :--- | :--- |
| `PGP_CIPHER` | `AES256` | `AES256`, `AES192`, `AES128`, `CAMELLIA256`, `RECIPIENT`. `TRIPLEDES` needs `PGP_ALLOW_LEGACY = ON`. |
| `PGP_HASH` | `SHA512` | `SHA512`, `SHA384`, `SHA256`. `SHA1` needs `PGP_ALLOW_LEGACY = ON`. On `ENCRYPT FILE` it needs `SIGNING_KEY`, since it is the signature hash. |
| `PGP_COMPRESSION` | `NONE` | `NONE`, `ZIP`, `ZLIB`, `BZIP2`. Compressing before encrypting can leak information about the content; prefer `COMPRESS FILE` first when the partner allows it. |
| `PGP_ARMOR` | `ON` | `ON` writes ASCII (`-----BEGIN PGP MESSAGE-----`). `OFF` writes binary. |
| `PGP_ALLOW_LEGACY` | `OFF` | `ON` allows `TRIPLEDES` and `SHA1`, for partners whose software can read nothing newer. |
| `PGP_REQUIRE_INTEGRITY` (`DECRYPT FILE`) | `OFF` | `ON` refuses a file that has no integrity packet. |

- `RECIPIENT` takes the first cipher from the partner key's own preference list. It skips legacy
  ciphers unless `PGP_ALLOW_LEGACY = ON`, and fails when the key lists nothing else. A key with no
  list gets AES-256.
- Legacy output logs a warning and records a security event every run. Organization policy
  `Security:ForbidLegacyCrypto` refuses it outright.
- Reading never needs these options. `DECRYPT FILE` and `VERIFY FILE SIGNATURE` open whatever the
  file uses, old 3DES, CAST5 and SHA-1 files included.
- A file with no integrity packet (old PGP software) still decrypts, with a warning that changes to it
  can't be detected. `PGP_REQUIRE_INTEGRITY = ON`, or the policy `Security:RequirePgpIntegrity`,
  refuses it instead and writes nothing.
- Before 0.24.0, PGP output was TripleDES with SHA-1 signatures. See
  [BREAKING_CHANGES.md](../../../BREAKING_CHANGES.md).

## Examples

### 1. Password round trip

```sql
DECLARE @pass VARCHAR = 'correct-horse-battery-staple';

ENCRYPT FILE 'staging/payroll.csv' TO 'staging/payroll.csv.enc' PASSWORD @pass;
DELETE FILE 'staging/payroll.csv';

DECRYPT FILE 'staging/payroll.csv.enc' TO 'staging/payroll.csv' PASSWORD @pass WITH (OVERWRITE = OFF);
```

### 2. Vendor drop: compress, encrypt to the partner's PGP key, send, clean up

```sql
CREATE CONNECTION sftp_drop AS SFTP(HOST='sftp.partner.com', USER='partner_agent', KEYFILE='certs/sftp_id.rsa');

DECLARE @local_csv VARCHAR = 'staging/partner_feed.csv';
DECLARE @local_zip VARCHAR = 'staging/partner_feed.zip';
DECLARE @local_pgp VARCHAR = 'staging/partner_feed.zip.pgp';

-- Compress first: encrypted data does not compress. Each step removes its input once its
-- output is written, so no plaintext copy is left behind.
COMPRESS FILE @local_csv TO @local_zip WITH (DELETE_SOURCE = ON);

-- Encrypt to the partner's public key; only they can decrypt it
ENCRYPT FILE @local_zip TO @local_pgp PGP_KEY 'certs/partner_public.asc' WITH (DELETE_SOURCE = ON);

SEND FILE @local_pgp TO '/inbound/partner_feed.zip.pgp' AT sftp_drop WITH (OVERWRITE = TRUE);
DELETE FILE @local_pgp;
```

### 3. Decrypt a file a partner encrypted to your PGP key

```sql
DECRYPT FILE 'inbound/orders.csv.pgp' TO 'staging/orders.csv'
    PGP_KEY 'certs/our_private.asc' PASSWORD 'private-key-passphrase';
```

### 4. Signed exchange with a partner

Send a file the partner can trust came from you, and accept only files they signed.

```sql
-- Outbound: encrypt to the partner, sign with our key
ENCRYPT FILE 'staging/remittance.csv' TO 'outbound/remittance.csv.pgp'
    PGP_KEY 'certs/partner_public.asc'
    SIGNING_KEY 'certs/our_private.asc' SIGNING_PASSWORD @our_key_passphrase;

-- Inbound: decrypt with our key, refuse anything the partner did not sign
DECRYPT FILE 'inbound/orders.csv.pgp' TO 'staging/orders.csv'
    PGP_KEY 'certs/our_private.asc' PASSWORD @our_key_passphrase
    VERIFY_KEY 'certs/partner_public.asc';
```

### 5. A partner that specifies its algorithms

```sql
-- Partner spec: AES-128, SHA-256 signatures, ZIP compression, binary output
ENCRYPT FILE 'staging/claims.csv' TO 'outbound/claims.csv.pgp'
    PGP_KEY 'certs/partner_public.asc'
    SIGNING_KEY 'certs/our_private.asc' SIGNING_PASSWORD @our_key_passphrase
    WITH (PGP_CIPHER = 'AES128', PGP_HASH = 'SHA256', PGP_COMPRESSION = 'ZIP', PGP_ARMOR = OFF);

-- An old partner system that reads only TripleDES. Logged every run.
ENCRYPT FILE 'staging/claims.csv' TO 'outbound/legacy/claims.csv.pgp'
    PGP_KEY 'certs/legacy_partner_public.asc'
    WITH (PGP_CIPHER = 'TRIPLEDES', PGP_ALLOW_LEGACY = ON);
```

### 6. SSH RSA key pair

```sql
CREATE SSH_KEY_PAIR 'certs/ledger' WITH (BITS = 4096, ALGORITHM = 'RSA');

ENCRYPT FILE 'staging/ledger.csv' TO 'staging/ledger.csv.enc' KEYFILE 'certs/ledger/id_rsa.pub';
DECRYPT FILE 'staging/ledger.csv.enc' TO 'restore/ledger.csv' KEYFILE 'certs/ledger/id_rsa';
```

### 7. A whole directory

```sql
ENCRYPT DIRECTORY 'exports/2026-11/' TO 'vault/2026-11/' PASSWORD 'archive-passphrase';
DECRYPT DIRECTORY 'vault/2026-11/' TO 'restore/2026-11/' PASSWORD 'archive-passphrase';
```

## Guardrails

- **Compress before encrypting.** Compressing encrypted data saves nothing; the linter warns when
  `COMPRESS FILE` follows `ENCRYPT FILE` on the same path.
- **Remove the plaintext.** Encryption keeps the source unless `DELETE_SOURCE = ON`.
- **Keep passphrases out of saved scripts.** A literal password is visible to anyone who can read the
  script. Prefer an `ENC:` value or a prompted password; see [USE](../variables-parameters/use.md).
- Destination paths pass the same file-system policy and file-type checks as every other write.

## Errors

- **`DECRYPT FILE without TO requires a '.pgp' or '.enc' file extension on '<source>', or specify TO '<destination>'.`**
  — the input file does not end in `.pgp` or `.enc`; pass an explicit `TO` path.
- **`ENCRYPT FILE requires a PASSWORD, KEYFILE or PGP_KEY clause.`** — no method was given. Add one;
  the master password is not a fallback.
- **`Destination file already exists and OVERWRITE is OFF: <path>`** — remove the file or set
  `OVERWRITE = ON`.
- **`ENCRYPT FILE takes KEYFILE (an SSH RSA key) or PGP_KEY, not both.`** — pick one method.
- **`ENCRYPT FILE with PGP_KEY encrypts to a public key and takes no PASSWORD.`** — drop `PASSWORD`;
  it is only the private-key passphrase on `DECRYPT FILE`.
- **`ENCRYPT DIRECTORY does not support KEYFILE or PGP_KEY.`** — directories use `PASSWORD` only.
- **`SIGNING_KEY works with PGP_KEY only.`** / **`VERIFY_KEY works with PGP_KEY only.`** —
  `PASSWORD` and `KEYFILE` files carry no signature.
- **`Could not sign with '<key>': the SIGNING_PASSWORD is wrong for this SIGNING_KEY.`**
- **`Could not sign with '<key>': SIGNING_KEY must be your PGP private key, not a public key.`**
- **`Could not verify '<file>': it is not signed.`** — the sender did not sign it. Ask them to, or
  drop `VERIFY_KEY` if an unsigned file is acceptable.
- **`Could not verify '<file>': it was not signed by the VERIFY_KEY '<key>', or it was changed after
  it was signed.`** — check you have the sender's current public key; otherwise treat the file as
  untrusted.
- **`Could not decrypt '<file>': the file was changed after it was encrypted.`** — the PGP integrity
  check failed.
- **`ENCRYPT FILE has no WITH option '<key>'.`** — the message lists the accepted options.
- **`PGP_CIPHER = 'TRIPLEDES' is a legacy cipher. Set PGP_ALLOW_LEGACY = ON ...`** (or `PGP_HASH = 'SHA1'`)
  — use a modern value, or opt in when the partner truly needs it.
- **`ENCRYPT FILE takes PGP_CIPHER, ... only with PGP_KEY.`** — PGP options do nothing for `PASSWORD`
  or `KEYFILE`.
- **`PGP_HASH sets the signature hash, so ENCRYPT FILE needs SIGNING_KEY to use it.`**
- **`PGP_CIPHER = 'RECIPIENT': the recipient key lists only legacy ciphers.`** — name a cipher the
  partner can read, or opt in.
- **`... asked for legacy PGP output ..., and policy Security:ForbidLegacyCrypto forbids it.`** — your
  organization does not allow legacy output. Talk to the partner about a modern format.
- **`Could not decrypt '<file>': it has no integrity check (an old PGP format) ...`** — integrity is
  required by the statement or by policy. Ask the sender to re-send with current PGP software.
- **`DELETE_SOURCE would delete the output`** / **`DELETE_SOURCE deletes a file, and '<path>' is a
  directory`** — refused before anything runs; write elsewhere, or use `DELETE DIRECTORY`.
- **`Could not decrypt '<file>': the password is wrong, or the file was changed after it was encrypted.`**
- **`Could not decrypt '<file>': the private key does not match the public key the file was encrypted to.`**
  — the `KEYFILE` is not the partner of the key used to encrypt.
- **`Could not decrypt '<file>': it was not encrypted with PASSWORD by ETL-SQL.`** (or `KEYFILE`) —
  the file is plain text or used another method; decrypt it with the method that encrypted it.
- Other PGP failures name the cause: no matching private key (with the key IDs the file was
  encrypted to), a wrong passphrase, or input that is not PGP data.
- A failed decrypt writes no output and leaves an existing destination unchanged. Messages never
  include passwords or key contents.

## References

- [File Operations Reference](README.md)
- [COMPRESS FILE](compress-file.md)
- [SEND FILE](send-file.md)
- [RECEIVE FILE](receive-file.md)
- [ETL Cookbook: Secure Vendor Handshake](../../cookbooks/etl/secure-vendor-handshake.md)
- [ETL Cookbook: Automated SFTP Bursting](../../cookbooks/etl/automated-sftp-bursting.md)
- [Syntax Index](../../syntax-index.md)
