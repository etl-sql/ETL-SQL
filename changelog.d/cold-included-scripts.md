### Internal

- A job that runs in its own worker can include other scripts with `RUN SCRIPT`. The scripts are read once when the job starts, and the worker runs exactly those texts. It refuses any other script. These workers are not active yet.
