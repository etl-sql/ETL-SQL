### Internal

- Reconcile cold worker audit directories against durable import records before cleanup and retry outstanding imports.
- Remove private spool copies left by an interrupted import when the host starts.
- Keep both folders when an orphaned audit folder has the same name as one already in quarantine.
