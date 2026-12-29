# ENCRYPT / DECRYPT FILE

Encrypts or decrypts a local file with a password or a PGP key, or every file in a directory tree with a
password. The result is standard OpenPGP: GnuPG, Gpg4win, Kleopatra and other PGP tools open it. With a key,
a file can also be signed while it is encrypted and its signature checked while it is decrypted.

## Syntax

```sql
-- Files
ENCRYPT FILE '<source>' [TO [DIRECTORY] '<destination>']
    { PASSWORD '<passphrase>'
    | PGP_KEY '<recipient_public_key.asc>'
        [SIGNING_KEY '<your_private_key.asc>' [SIGNING_PASSWORD '<key_passphrase>']] }
    [WITH (OVERWRITE = ON | OFF, DELETE_SOURCE = ON | OFF
           , PGP_CIPHER = 'AES256' | 'AES192' | 'AES128' | 'CAMELLIA256' | 'TRIPLEDES'
                        | 'RECIPIENT'                               -- with PGP_KEY
           , PGP_HASH = 'SHA512' | 'SHA384' | 'SHA256' | 'SHA1'      -- with SIGNING_KEY
           , PGP_COMPRESSION = 'NONE' | 'ZIP' | 'ZLIB' | 'BZIP2'
           , PGP_ARMOR = ON | OFF
           , PGP_ALLOW_LEGACY = ON | OFF)];

DECRYPT FILE '<source>' [TO [DIRECTORY] '<destination>']
    { PASSWORD '<passphrase>'
    | PGP_KEY '<your_private_key.asc>' [PASSWORD '<key_passphrase>']
        [VERIFY_KEY '<sender_public_key.asc>']
    | KEYFILE '<rsa_private_key.pem>' [PASSWORD '<key_passphrase>'] }   -- files from before 0.24
    [WITH (OVERWRITE = ON | OFF, DELETE_SOURCE = ON | OFF
           , PGP_REQUIRE_INTEGRITY = ON | OFF)];

-- Directories (password only)
ENCRYPT DIRECTORY '<source_dir>' TO '<destination_dir>' PASSWORD '<passphrase>' [WITH (OVERWRITE = ON | OFF)];
DECRYPT DIRECTORY '<source_dir>' TO '<destination_dir>' PASSWORD '<passphrase>' [WITH (OVERWRITE = ON | OFF)];
```

`PASSWORD` also takes the parenthesized form `PASSWORD('<passphrase>')`. Any value can be a variable.

## Semantics

| Method | `ENCRYPT FILE` uses | `DECRYPT FILE` needs | Use it for |
| :--- | :--- | :--- | :--- |
| `PGP_KEY` | the recipient's **public** key | the matching **private** key, plus `PASSWORD` for its passphrase | A partner or an automated system. No password has to be shared, and the file can be signed. |
| `PASSWORD` | the passphrase | the same passphrase | A person. Send the passphrase separately from the file, such as by phone. |

Both write AES-256 with an integrity packet by default. See [PGP algorithms](#pgp-algorithms).

- Give exactly one method. `PASSWORD` with a key on `ENCRYPT FILE` is a syntax error, because the statement
  would otherwise use one and ignore the other.
- **Files from before 0.24.** `PASSWORD` and `KEYFILE` wrote a format that only ETL-SQL reads, as `.enc`.
  `DECRYPT FILE` and `DECRYPT DIRECTORY` still open those files with the same `PASSWORD` or `KEYFILE`; they
  look at the content, not the name. `KEYFILE` encrypts no new files. To give an old file to somebody else,
  decrypt it and encrypt it again.
- [CREATE PGP_KEY_PAIR](create-pgp-key-pair.md) writes `public.asc` and `private.asc` into a folder.
  Give `public.asc` to the people who send you files, and keep `private.asc`.
- `TO` is optional on `ENCRYPT FILE` and `DECRYPT FILE` (and never encrypts in place). When omitted
  on `ENCRYPT FILE`, it writes next to the source with `.pgp` appended. When omitted on
  `DECRYPT FILE`, it removes a `.pgp`, `.gpg` or `.enc` suffix and errors on any other file name rather than guessing. `TO DIRECTORY '<dir>'`
  writes that same derived filename inside `<dir>` (creating `<dir>` if needed). Existing
  destinations follow `OVERWRITE`. `DATE_SUFFIX` is not supported on `ENCRYPT FILE` or
  `DECRYPT FILE` (only `COPY`, `MOVE`, and `RENAME`).
- Source and destination are local paths. `TO` a remote connection (SFTP, FTP, cloud storage) is
  rejected rather than uploading the unencrypted file: encrypt locally, then `COPY FILE` the result
  to the connection, as the vendor-drop example does.
- The source file is left in place unless `DELETE_SOURCE = ON` (see the vendor-drop example).
- `ENCRYPT DIRECTORY` encrypts every file, subfolders included, and writes each one as `<name>.pgp`
  under the destination with the same folder layout. `DECRYPT DIRECTORY` decrypts only `.pgp`,
  `.gpg` and `.enc` files and removes that suffix.
- **Signing (with `PGP_KEY`).** `SIGNING_KEY` is your OpenPGP **private** key; the file is encrypted and
  signed in one pass, the way most partners that require signed files expect. `SIGNING_PASSWORD` is
  that key's passphrase.
- **Verifying (with `PGP_KEY`).** `VERIFY_KEY` is the sender's OpenPGP **public** key. `DECRYPT FILE` then
  fails, and writes nothing, when the file is unsigned, signed by another key, or changed after it
  was signed. Without `VERIFY_KEY` a signed file decrypts like any other and its signature is not
  checked.
- `SIGNING_KEY` with `PASSWORD`, `VERIFY_KEY` without `PGP_KEY`, `VERIFY_KEY` on `ENCRYPT FILE`, and
  `SIGNING_KEY` on `DECRYPT FILE` are syntax errors.
- The script's master password (`USE PASSWORD` or `--pass`) protects connection strings and secrets
  in the script. It is never used to encrypt or decrypt files: a file passphrase has to travel with
  the file, so give `PASSWORD` on the statement.

Directory operations check planned local file paths before creating output, including in `WHAT_IF`. A rejected plan leaves the destination unchanged. An I/O failure during execution can still leave partial output.

## Options

- **`OVERWRITE`** — `ON` (default) replaces an existing destination; `OFF` fails instead.
- **`DELETE_SOURCE`** — `OFF` (default) keeps the source; `ON` deletes the source file after the
  output is written. A failed run or `SET WHAT_IF ON` never deletes it. A destination that is the
  source itself, or a directory source, is refused before anything runs. Directories (`ENCRYPT DIRECTORY`) do not take it.

Any other `WITH` option is a syntax error that lists the accepted options.

### PGP algorithms

The defaults are modern, so most scripts set nothing. Use these options when a partner's spec asks
for something else. They work with `PGP_KEY` and with `PASSWORD`.

| Option | Default | Values |
| :--- | :--- | :--- |
| `PGP_CIPHER` | `AES256` | `AES256`, `AES192`, `AES128`, `CAMELLIA256`, `RECIPIENT`. `TRIPLEDES` needs `PGP_ALLOW_LEGACY = ON`. |
| `PGP_HASH` | `SHA512` | `SHA512`, `SHA384`, `SHA256`. `SHA1` needs `PGP_ALLOW_LEGACY = ON`. On `ENCRYPT FILE` it needs `SIGNING_KEY`, since it is the signature hash. |
| `PGP_COMPRESSION` | `NONE` | `NONE`, `ZIP`, `ZLIB`, `BZIP2`. Compressing before encrypting can leak information about the content; prefer `COMPRESS FILE` first when the partner allows it. |
| `PGP_ARMOR` | `ON` | `ON` writes ASCII (`-----BEGIN PGP MESSAGE-----`). `OFF` writes binary. |
| `PGP_ALLOW_LEGACY` | `OFF` | `ON` allows `TRIPLEDES` and `SHA1`, for partners whose software can read nothing newer. |
| `PGP_REQUIRE_INTEGRITY` (`DECRYPT FILE`) | `ON` | Refuses a file that has no integrity packet. `OFF` reads it with a warning. |

- `RECIPIENT` needs `PGP_KEY`. It takes the first cipher from the partner key's own preference list. It skips legacy
  ciphers unless `PGP_ALLOW_LEGACY = ON`, and fails when the key lists nothing else. A key with no
  list gets AES-256.
- Legacy output logs a warning and records a security event every run. Organization policy
  `Security:ForbidLegacyCrypto` refuses it outright.
- Reading doesn't need the other options. `DECRYPT FILE` and `VERIFY FILE SIGNATURE` open whatever the
  file uses, old 3DES, CAST5 and SHA-1 files included.
- A change to a file with no integrity packet (old PGP software) can't be detected, so such a
  file is refused. `PGP_REQUIRE_INTEGRITY = OFF` on `DECRYPT FILE` reads it with a warning.
  `DECRYPT DIRECTORY` always refuses it, and the policy `Security:RequirePgpIntegrity` refuses it everywhere.
- Before 0.24, PGP output was TripleDES with SHA-1 signatures. See
  [BREAKING_CHANGES.md](../../../BREAKING_CHANGES.md).

## Examples

### 1. Password round trip

```sql
DECLARE @pass VARCHAR = 'correct-horse-battery-staple';

ENCRYPT FILE 'staging/payroll.csv' TO 'staging/payroll.csv.pgp' PASSWORD @pass;
DELETE FILE 'staging/payroll.csv';

DECRYPT FILE 'staging/payroll.csv.pgp' TO 'staging/payroll.csv' PASSWORD @pass WITH (OVERWRITE = OFF);
```

Without ETL-SQL, the receiver runs `gpg --output payroll.csv --decrypt payroll.csv.pgp` and types the
passphrase, or opens the file with Kleopatra.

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

### 6. A whole directory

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

- **`DECRYPT FILE without TO requires a '.pgp', '.gpg' or '.enc' file extension on '<source>', or specify TO '<destination>'.`**
  — the input file has another ending; pass an explicit `TO` path.
- **`ENCRYPT FILE requires a PASSWORD or PGP_KEY clause.`** — no method was given. Add one;
  the master password is not a fallback.
- **`Destination file already exists and OVERWRITE is OFF: <path>`** — remove the file or set
  `OVERWRITE = ON`.
- **`KEYFILE no longer encrypts files, because only ETL-SQL can open the result. ...`** — use `PGP_KEY`
  with the recipient's public key.
- **`PGP_KEY '<key>' can sign but not encrypt.`** — ask the recipient for a public key with an encryption key.
- **`PGP_KEY '<key>' is not a PGP public key.`** — the file holds something else, such as an SSH key.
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
- **`DECRYPT FILE takes PGP_REQUIRE_INTEGRITY only with PASSWORD or PGP_KEY.`** — it does nothing for `KEYFILE`.
- **`PGP_HASH sets the signature hash, so ENCRYPT FILE needs SIGNING_KEY to use it.`**
- **`PGP_CIPHER = 'RECIPIENT': the recipient key lists only legacy ciphers.`** — name a cipher the
  partner can read, or opt in.
- **`... asked for legacy PGP output ..., and policy Security:ForbidLegacyCrypto forbids it.`** — your
  organization does not allow legacy output. Talk to the partner about a modern format.
- **`Could not decrypt '<file>': it has no integrity check (an old PGP format) ...`** — an
  integrity check is needed here, or policy requires it. Ask the sender to re-send with current PGP software.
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
