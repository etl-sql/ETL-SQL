import assert from 'node:assert/strict';
import { isExtent, isJobFile } from '../run-ha-soak-certification.mjs';

const run = `etlsql-job-run-${'0a'.repeat(16)}`;
const grant = '7f'.repeat(16);

// What a job spilled, in the shared parent and in the private run folder of a tenant's job.
for (const name of [`ETL-SQL-Spill/${grant}/t_0.tmp`, `${run}/${grant}/scratch/tenant-a/${grant}/${grant}_left_3.tmp`]) {
  assert.ok(isExtent(name), name);
  assert.ok(isJobFile(name), name);
}

// The rest of a run must be gone afterwards too, but it is not spilled data to measure or to damage.
for (const name of [`ETL-SQL-Spill/${grant}.owner`, `${run}/job.etlsql`, `${run}/run.owner`, `${run}/${grant}.owner`, `${run}/${grant}.claimed`]) {
  assert.ok(!isExtent(name), name);
  assert.ok(isJobFile(name), name);
}

// Files the certification or the system puts on the volume are neither.
for (const name of ['ballast', 'lost+found/x', 'etlsql-job-running/x', 'other/ETL-SQL-Spill/a/b']) {
  assert.ok(!isExtent(name), name);
  assert.ok(!isJobFile(name), name);
}

console.log('HA soak spill file checks passed.');
