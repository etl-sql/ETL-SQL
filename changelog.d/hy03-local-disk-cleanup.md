### Internal

- **Reclaiming local disk space (HY03).** CONTRIBUTING.md lists the untracked output folders that
  are safe to delete (`release-validation/`, `scratch/`, `logs/`, `release/`), gives a path-limited
  `git clean -ndX` preview and removal, and explains why a bare `git clean -fdX` is unsafe: it
  also deletes local agent files, editor settings, `node_modules/` and the prepared browser-asset
  manifests.
