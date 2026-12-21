### Internal

- A run in a hosted worker needs an identity: the job's owner, or whoever submitted the revision. A job without an owner will be refused there instead of running with the rights of whoever starts it. `Execution:OwnerlessJobIdentity` names a limited service principal for hosts that have no owners. Jobs started by the current release are not affected.
- The parent can now start a job in a hosted worker from its stored script, for one decided identity, and account for the worker afterwards. Nothing uses this path yet.
- An operator with the right permission will be able to list held jobs, record how a held run ended, vouch that its worker is gone, and release the job. Nothing offers this yet.
