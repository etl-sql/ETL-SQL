### Internal

- **One stated Node.js version (RG06).** `.node-version` is now the only place the build's Node.js
  major is stated. Every workflow and composite action reads it with `node-version-file`, and
  `node-toolchain.mjs`, the release and environment checks read it directly; the browser and VSIX
  toolchain guards take the major from their `engines` pins. `scripts/check-node-version.mjs`, run
  in pre-push, fails when an `engines` pin, its lock file, a workflow or a Dockerfile `node:` stage
  disagrees with `.node-version`.
