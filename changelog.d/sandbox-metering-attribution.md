### Security

- **Sandboxed scheduled runs are metered by what actually ran, not by how they failed.** A run
  that failed after its container started was recorded with no concurrency unit when the failure
  surfaced as an exception, which would have let a tenant hold sandboxes that were never charged.
  Only failures before tenant code starts (admission, workspace, prepare, isolation evidence) are
  now free.
- **A sandbox can no longer report its own success.** The run's JSON envelope shares stdout with
  script output, so a script could print an envelope-shaped line and then be killed, leaving that
  line last. An envelope that claims success on a non-zero exit, or names an exit code the process
  did not return, is now ignored: the run is a failure without counters, and an out-of-memory kill
  is reported as one.
