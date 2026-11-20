/**
 * Run before `playwright test` (npm run e2e): starts the dev dependencies, recreates the
 * end-to-end database, migrated as signora_owner like production (CLAUDE.md → Database), and
 * builds the SPA the API serves (playwright.config.ts).
 */
import { execFileSync } from 'node:child_process'

import { join } from 'node:path'

import { connectionString, database, devStackRoot, repositoryRoot } from './environment.ts'

function run(command: string, args: string[], cwd = repositoryRoot) {
  console.log(`$ ${command} ${args.join(' ')}`)
  execFileSync(command, args, { cwd, stdio: 'inherit' })
}

// The main checkout's compose files, even from a worktree: the same paths, so the shared stack
// (project signora-dev) is reused rather than recreated.
const compose = ['compose', '--project-directory', devStackRoot, '-f', join(devStackRoot, 'docker-compose.dev.yml')]
run('docker', [...compose, 'up', '-d', '--wait'])
// s3-init is a one-shot in the `init` profile (docker-compose.dev.yml): idempotent, so run it every time.
run('docker', [...compose, 'run', '--rm', '-T', 's3-init'])
run('docker', [
  ...compose, 'exec', '-T', 'postgres', 'psql', '-U', 'postgres', '-v', 'ON_ERROR_STOP=1',
  '-c', `DROP DATABASE IF EXISTS ${database} WITH (FORCE)`,
  '-c', `CREATE DATABASE ${database} OWNER signora_owner`,
])
run('dotnet', ['tool', 'restore'])
// Against the committed lock files, like CI's .NET job: `dotnet ef` and the API's `dotnet run
// --no-restore` (playwright.config.ts) build without restoring.
run('dotnet', ['restore', '--locked-mode'])
run('dotnet', ['ef', 'database', 'update', '--project', 'packages/shared/Signora.Core', '--connection', connectionString('signora_owner')])
// Into apps/web/dist, the API's web root in playwright.config.ts.
run('npx', ['vite', 'build'], join(repositoryRoot, 'apps/web'))
