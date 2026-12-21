### Internal

- Hosted workers look up shared connections and secrets through their parent, and read no connection catalog or secret store of their own. The parent applies each entry's access list for the identity the run was admitted for, and checks again for every secret. Workers started by the current release still use the host's configured providers.
