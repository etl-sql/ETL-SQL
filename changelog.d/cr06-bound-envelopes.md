### Security

- Report snapshots and Portal secrets are now bound to their tenant and name or storage key.
  Before, a ciphertext copied from one row or file into another still decrypted. New snapshots use
  `ETLSNAP2`, and new secrets use `dp2:` and `ps2:`. Old `ETLSNAP1`, `dp:` and `km1:` values still read.
- A snapshot protected with the machine key is re-encrypted under the configured key when it's read,
  with a warning. `Portal:Dataset:RefuseMachineBoundSnapshots` refuses it instead.
- A `KEYFILE`-encrypted file whose header gives a wrapped-key length other than the RSA key size
  fails before memory is allocated.
