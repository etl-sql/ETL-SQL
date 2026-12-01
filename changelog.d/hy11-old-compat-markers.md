### Internal

- **Old compatibility markers retired (HY11).** The `COMPAT_BREAK` markers from v0.10 to v0.17
  are gone. None guarded an old code path; each annotated today's stricter behavior. Their
  regression tests stay as ordinary tests without the `CompatBreak` trait, and
  `BREAKING_CHANGES.md` keeps the history.
