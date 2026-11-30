### Fixed

- `etl-sql-tenant-validator` and `etl-sql admin tenant import` no longer reject every bundle built
  from a real Portal export as containing secret material. The Portal's list of what it never
  exports mentions private keys, and the validator's check for PEM private keys matched that
  wording. The check now matches only the uppercase PEM header, and the Portal note now says
  "key material", so new bundles also validate with older validators.

### Internal

- Certified the Shared SaaS customer exit (SA11). A tenant exported from a Shared store that also
  holds another tenant verifies and decrypts with the standalone validator and the customer key
  after the source is gone. Enterprise preflight lists every binding before anything changes, and
  nothing of the other tenant appears in the bundle. Backward promotion to Team or Solo stays
  refused.
- The temporary tenant-import guard treats `portal-host` as "no tenant" only for lineage rows,
  where it is the untenanted partition. Elsewhere it is a tenant ID like any other.
