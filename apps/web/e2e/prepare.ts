/**
 * Run before `playwright test` (npm run e2e): starts the dev dependencies, recreates the
 * end-to-end database, migrated as signora_owner like production (CLAUDE.md → Database), and
 * builds the SPA the API serves (playwright.config.ts).
 */
import { execFileSync } from 'node:child_process'

import { join } from 'node:path'

import { compose, connectionString, database, repositoryRoot } from './environment.ts'

function run(command: string, args: string[], cwd = repositoryRoot) {
  console.log(`$ ${command} ${args.join(' ')}`)
  execFileSync(command, args, { cwd, stdio: 'inherit' })
}

run('docker', [...compose, 'up', '-d', '--wait'])
// s3-init is a one-shot in the `init` profile (docker-compose.dev.yml): idempotent, so run it every time.
run('docker', [...compose, 'run', '--rm', '-T', 's3-init'])
run('docker', [
  ...compose, 'exec', '-T', 'postgres', 'psql', '-U', 'postgres', '-v', 'ON_ERROR_STOP=1',
  '-c', `DROP DATABASE IF EXISTS ${database} WITH (FORCE)`,
  '-c', `CREATE DATABASE ${database} OWNER signora_owner`,
])
// As infrastructure/database/init/01-roles.sh does for the signora database: Hangfire (API and
// worker) installs its tables into a schema signora_app owns.
run('docker', [
  ...compose, 'exec', '-T', 'postgres', 'psql', '-U', 'postgres', '-v', 'ON_ERROR_STOP=1', '-d', database,
  '-c', 'CREATE SCHEMA hangfire AUTHORIZATION signora_app',
])
run('dotnet', ['tool', 'restore'])
// Against the committed lock files, like CI's .NET job: `dotnet ef` and the API's `dotnet run
// --no-restore` (playwright.config.ts) build without restoring.
run('dotnet', ['restore', '--locked-mode'])
run('dotnet', ['ef', 'database', 'update', '--project', 'packages/shared/Signora.Core', '--connection', connectionString('signora_owner')])
// Into apps/web/dist, the API's web root in playwright.config.ts.
run('npx', ['vite', 'build'], join(repositoryRoot, 'apps/web'))
