### Security

- **Build tooling: patched `cross-spawn` and `glob`.** The VS Code extension, its UI and the browser
  lint toolchain move to `cross-spawn` 7.1.2 (GHSA-ghv9-86vm-4v8m, command injection on Windows when
  spawning batch files) and `glob` 14.0.7 (GHSA-qxr8-q827-836c). Lockfiles only; no version ranges
  changed.
