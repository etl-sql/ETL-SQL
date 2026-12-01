### Internal

- **Base images pinned and kept current (RG07).** The Portal, Orchestrator service, sandbox worker
  and lean-worker Dockerfiles pin every base image by digest. Dependabot refreshes those digests
  weekly in one grouped PR and never bumps the Node.js or .NET major, which move through
  `.node-version` and `global.json`. CI pre-pulls the same pinned references.
