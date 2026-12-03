### Internal

- **Test harness fixes for CI on v0.24.0.** The Docker integration lane failed 11 tests with
  "the configured user limit (128) on the number of inotify instances has been reached". Each
  service provider watches `appsettings.json`, and the suite builds hundreds it never disposes.
  The test module now sets `DOTNET_USE_POLLING_FILE_WATCHER=1`, so watchers poll and hold no
  inotify instance (`CoreTestSetup.cs`, `TestIsolationTests.TestProcess_WatchesFilesByPolling`).
  `ParameterUtilityTests.LeavesSqlStringsIdentifiersAndCommentsAlone` failed on the Windows runners,
  whose checkout gives the raw string CRLF endings; the test now normalizes them.
