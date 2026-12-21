### Security

- Signed organization policy can now cap native-block `OPTION (TIMEOUT_SECONDS)` and `OPTION (RETRY)`
  via `execution.maxNativeBlockTimeoutSeconds` (`Engine:MaxNativeBlockTimeoutSeconds`) and
  `execution.maxNativeBlockRetries` (`Engine:MaxNativeBlockRetries`). The lower of local
  configuration and signed policy wins, and blocks above the ceiling fail before any SQL is sent.
