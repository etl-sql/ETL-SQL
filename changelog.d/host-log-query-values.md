### Security

- Web hosts no longer write request query values to any log. The Report Player, Portal, Orchestrator and
  workstation editor keep the path and the parameter names and mask every value, at every log level. Report
  parameters sent to the Player stay masked in its log when a later request re-runs the report.

### Fixed

- Request lines in the Portal and Orchestrator application logs had their fields in the wrong order, and
  structured properties carried the wrong names.
