### Internal

- `node scripts/repo-inventory.mjs` generates the repository hygiene ledger
  (`docs/architecture/roadmaps/repository-hygiene-ledger.md`). It lists folders, docs subtrees,
  large tracked files, certification results, sample sets, top-level scripts and `COMPAT_BREAK`
  versions, each with its references, last change and a proposed action, and keeps the owner's
  decisions across reruns. The repository hygiene strategy describes how the ledger is used.
