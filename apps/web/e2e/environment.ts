import { readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'

/**
 * The end-to-end environment (docs/infrastructure.md §11): the dev dependencies from
 * docker-compose.dev.yml, an API on its own port and database, and the SPA build behind
 * `vite preview`. Ports differ from `npm run dev` and `dotnet run`, so both can run alongside.
 */
export const repositoryRoot = fileURLToPath(new URL('../../..', import.meta.url))

export const apiUrl = 'http://localhost:5180'
export const appUrl = 'http://localhost:4173'

/** Recreated on every run by prepare.ts, so the bootstrap owner starts unbound. */
export const database = 'signora_e2e'

/** Same lookup as docker compose: the environment, then the repository's .env, then 5432. */
export const postgresPort = process.env.POSTGRES_PORT ?? dotEnv('POSTGRES_PORT') ?? '5432'

/** The dev passwords the database roles were created with (infrastructure/dev/secrets/). */
export function connectionString(user: 'signora_app' | 'signora_owner') {
  const secret = user === 'signora_app' ? 'postgres_app_password' : 'postgres_owner_password'
  const password = readFileSync(`${repositoryRoot}/infrastructure/dev/secrets/${secret}`, 'utf8').trim()
  return `Host=localhost;Port=${postgresPort};Database=${database};Username=${user};Password=${password}`
}

/** The organization and owner the API bootstraps; the owner binds to `subject` on first login. */
export const owner = { organization: 'E2E AB', email: 'owner@example.com', subject: 'e2e-owner' }

function dotEnv(key: string) {
  try {
    const line = readFileSync(`${repositoryRoot}/.env`, 'utf8')
      .split('\n')
      .find((l) => l.startsWith(`${key}=`))
    // Values may be quoted, as docker compose allows.
    return line?.slice(key.length + 1).trim().replace(/^(["'])(.*)\1$/, '$2') || undefined
  } catch {
    return undefined
  }
}
