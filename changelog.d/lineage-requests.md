### Internal

- Hosted workers, which have no lineage catalog, save and read lineage through their parent. The parent files it under the run's own tenant, job and script, and answers only for that tenant. Workers started by the current release still refuse lineage reads and do not save lineage.
