/**
 * Run before `playwright test` (npm run e2e): starts the dev dependencies and recreates the
 * end-to-end database, migrated as signora_owner like production (CLAUDE.md → Database).
 */
import { execFileSync } from 'node:child_process'

import { connectionString, database, repositoryRoot } from './environment.ts'

function run(command: string, args: string[]) {
  console.log(`$ ${command} ${args.join(' ')}`)
  execFileSync(command, args, { cwd: repositoryRoot, stdio: 'inherit' })
}

const compose = ['compose', '-f', 'docker-compose.dev.yml']
run('docker', [...compose, 'up', '-d', '--wait'])
run('docker', [
  ...compose, 'exec', '-T', 'postgres', 'psql', '-U', 'postgres', '-v', 'ON_ERROR_STOP=1',
  '-c', `DROP DATABASE IF EXISTS ${database} WITH (FORCE)`,
  '-c', `CREATE DATABASE ${database} OWNER signora_owner`,
])
run('dotnet', ['tool', 'restore'])
// `dotnet ef` builds Signora.Core but does not restore it (a fresh clone, CI).
run('dotnet', ['restore', 'packages/shared/Signora.Core', '--locked-mode'])
run('dotnet', ['ef', 'database', 'update', '--project', 'packages/shared/Signora.Core', '--connection', connectionString('signora_owner')])
