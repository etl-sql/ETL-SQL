// Known failures of release-candidate jobs that are NOT defects in the candidate, so the candidate
// supervisor reruns the failed jobs on unchanged inputs instead of stopping the release.
// Anything that matches none of these is treated as a real defect.
//
// kind:
//   infra      GitHub or runner trouble. Rerun up to twice (run attempts 1 and 2).
//   flaky      A known timing-sensitive test. Rerun once; a second failure is real. Temporary:
//              each carries the issue that tracks its cause fix and its removal.
//   dependent  Fails because another workflow's job failed. Rerun once that job has succeeded.
// source: 'log' (the job log) or 'annotation' (check-run annotations; jobs that never started
// have no log).
// Add an entry only with the run that proved it, so the list stays reviewable. Remove it once the
// cause is fixed, as on 2026-11-09 for the Studio millisecond budgets (now the median of three
// rounds) and the preflight per-check deadline (now a 180 s hang guard). Remove a flaky entry too
// when its failure stops recurring: on 2026-11-16 `playwright-wait` (#74: folder tree,
// ERR_NO_BUFFER_SPACE, navigation timeouts) and `first-run-sign-in-wait` (#75) went after 137
// first-attempt browser-journey passes with none of them; their tests now report the state needed
// to diagnose a recurrence.
export const candidateFailureSignatures = [
  {
    id: 'checkout-timeout', kind: 'infra', source: 'log',
    pattern: /The action 'Run actions\/checkout@v\d+' has timed out after \d+ minutes/,
    evidence: 'MSI 41710848250 attempts 1-2, 2026-11-03, during a GitHub Git Operations degradation',
  },
  {
    // Quick restarts did not get an arm64 Mac on 2026-12-29; restarts about 25 minutes apart did.
    id: 'runner-not-acquired', kind: 'infra', source: 'annotation', pauseMinutes: 25, maxAttempts: 6,
    pattern: /The job was not acquired by Runner of type hosted even after multiple attempts/,
    evidence: 'Release Certification 41676286923 and 41710847926 (macOS arm64 capacity), 2026-11-03',
  },
  {
    id: 'runner-lost', kind: 'infra', source: 'annotation',
    pattern: /The runner has received a shutdown signal|lost communication with the server|The operation was canceled because the runner/,
    evidence: 'v0.21.0 MSI rounds lost their hosted runner (docs/releases/recovery-acceptance.md)',
  },
  {
    id: 'hdiutil-busy', kind: 'infra', source: 'log',
    pattern: /hdiutil: (?:create|attach|detach) failed - Resource busy/,
    evidence: 'Native Package Certification 41676292135 osx-x64, 2026-11-03',
  },
  {
    id: 'apt-mirror-dns', kind: 'infra', source: 'log',
    pattern: /(?:Temporary failure resolving '|Unable to connect to )(?:[\w-]+\.)*(?:ubuntu\.com|microsoft\.com)\b/,
    evidence: 'Release Certification 43039101047 Docker Integration Tests (ODBC driver install), 2026-11-11; ' +
      'CI 46660748153 Docker Integration Tests (archive/security.ubuntu.com:80 refused), 2026-12-01',
  },
  {
    id: 'windows-payload-dependency', kind: 'dependent', source: 'log',
    pattern: /Shared Windows payload selection failed|Windows payload publication failed/,
    waitFor: { workflow: 'MSI In-Place Upgrade', job: 'Publish Windows payload' },
    evidence: 'Native Package Certification 41710853145 win-x64 after MSI payload checkout timeout, 2026-11-03',
  },
];

const limits = { infra: 3, flaky: 2, dependent: 3 };

// Returns the first matching signature for a failed job, or null for a real defect.
export function classifyFailure({ log = '', annotations = [] } = {}) {
  const annotationText = annotations.join('\n');
  // GitHub also writes step errors such as a checkout timeout as annotations, so a log signature
  // still matches when the log itself could not be read.
  return candidateFailureSignatures.find(signature =>
    signature.pattern.test(signature.source === 'annotation' ? annotationText : `${log}\n${annotationText}`)) ?? null;
}

// The highest run attempt at which a failure of this kind may still be rerun.
export function maxAttemptFor(signature) { return signature.maxAttempts ?? limits[signature.kind]; }
