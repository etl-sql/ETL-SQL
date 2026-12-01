### Security

- **Build tooling: patched `minimatch`.** The VS Code extension, its UI and the VSIX packager move to
  `minimatch` 11.0.10 (GHSA-cf2h-pxjq-68xw, GHSA-c859-jr93-m5j4, GHSA-hqmv-qgp3-jx75: quadratic
  pattern compile time, inexact `escape()` output and unbounded pattern-cache growth). Lockfiles only;
  no version ranges changed.
