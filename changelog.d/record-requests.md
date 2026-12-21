### Internal

- Hosted workers, which have no orchestration store, read job and run records and keep alert memory and quarantine records through their parent. The parent answers only for the run's own tenant, and a run changes only its own job's records. Workers started by the current release still refuse these.
