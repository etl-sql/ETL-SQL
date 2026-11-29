### Security

- **The root `docker-compose.yml` no longer ships secrets.** It hard-coded the Orchestrator API
  key, the Portal sign-in token secret, the dataset encryption key and the first admin's password,
  so anyone who copied it to a server, as the installation guide describes, ran with keys published
  in this repository; the known token secret let anyone forge a Portal sign-in. Compose now reads
  `ORCH_API_KEY`, `PORTAL_JWT_SECRET`, `PORTAL_DATASET_KEY` and `PORTAL_ADMIN_PASSWORD` from the
  environment or a `.env` file beside it and refuses to start without them, and the first admin
  must change that password at first sign-in. The installation guide gives a `.env` recipe.
  An existing deployment of this file that keeps its uploaded datasets must set
  `PORTAL_DATASET_KEY` to the old key, `c29tZS1zZWN1cmUtYmFzZTY0LWF0LXJlc3Qta2V5LTMyLWJ5dGVzLSE=`,
  and then rotate it; signed-in users will need to sign in again.
