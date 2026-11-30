### Internal

- Certified Shared SaaS portable import (SA09). A tenant bundle exported from a Shared store that
  also holds another tenant imports into a new tenant beside a bystander on a second Shared store.
  Every job, schedule and notification arrives disabled, with its owner and access grants. A
  tampered payload, a manifest edited after signing, a replayed delta and an out-of-order delta
  are each refused before anything is written. Three gaps found here are tracked separately:
  recording applied deltas, importing chunked content, and signing in to a Shared Portal for the
  Portal half.
