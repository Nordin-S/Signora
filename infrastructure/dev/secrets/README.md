Dev-only passwords for the PostgreSQL roles in `docker-compose.dev.yml`, and the dev Garage
secret key (`storage_secret_key`, read by the apps through `Storage__SecretAccessKeyFile`; it
must match `S3_SECRET_ACCESS_KEY` in `.env.example`). They are committed on purpose: the containers bind to 127.0.0.1 and hold only local test data. Never reuse them.
Production secrets live in the git-ignored `./secrets/` of the deploy directory
(docs/infrastructure.md §3).
