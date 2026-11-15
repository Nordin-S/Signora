Dev-only passwords for the PostgreSQL roles in `docker-compose.dev.yml`. They are committed
on purpose: the containers bind to 127.0.0.1 and hold only local test data. Never reuse them.
Production secrets live in the git-ignored `./secrets/` of the deploy directory
(docs/infrastructure.md §3).
