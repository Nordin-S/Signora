import { execFileSync } from 'node:child_process'
import { readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'

/**
 * The end-to-end environment (docs/infrastructure.md §11): the dev dependencies from
 * docker-compose.dev.yml, and an API on its own port and database that serves the SPA build, as
 * in production (blueprint D2), so the tests run under its security headers and CSP. The port
 * differs from `npm run dev` and `dotnet run`, so both can run alongside.
 */
export const repositoryRoot = fileURLToPath(new URL('../../..', import.meta.url))

/**
 * Where the shared dev stack lives: the main checkout, also when this runs in a git worktree
 * (CLAUDE.md → Parallel agents). Compose resolves its bind mounts and `.env` from here, so every
 * worktree drives the same containers instead of recreating them with its own paths.
 * `SIGNORA_DEV_STACK_ROOT` names it where this checkout is not a worktree of it: the self-hosted
 * CI runner's checkout (#173).
 */
export const devStackRoot = process.env.SIGNORA_DEV_STACK_ROOT ?? mainCheckout() ?? repositoryRoot

/**
 * `docker compose` on the main checkout's compose file, even from a worktree: the same paths, so
 * the shared stack (project signora-dev) is reused rather than recreated.
 */
export const compose = ['compose', '--project-directory', devStackRoot, '-f', `${devStackRoot}/docker-compose.dev.yml`]

/** The API, serving both the SPA and `/api`, `/auth`. */
export const appUrl = 'http://localhost:5180'

/** Recreated on every run by prepare.ts, so the bootstrap owner starts unbound. */
export const database = 'signora_e2e'

/** Same lookup as docker compose: the environment, then the main checkout's .env, then 5432. */
export const postgresPort = process.env.POSTGRES_PORT ?? dotEnv('POSTGRES_PORT') ?? '5432'

/** The dev passwords the database roles were created with (infrastructure/dev/secrets/). */
export function connectionString(user: 'signora_app' | 'signora_owner') {
  const secret = user === 'signora_app' ? 'postgres_app_password' : 'postgres_owner_password'
  const password = readFileSync(`${devStackRoot}/infrastructure/dev/secrets/${secret}`, 'utf8').trim()
  return `Host=localhost;Port=${postgresPort};Database=${database};Username=${user};Password=${password}`
}

/** The organization and owner the API bootstraps; the owner binds to `subject` on first login. */
export const owner = { organization: 'E2E AB', email: 'owner@example.com', subject: 'e2e-owner' }

function dotEnv(key: string) {
  try {
    const line = readFileSync(`${devStackRoot}/.env`, 'utf8')
      .split('\n')
      .find((l) => l.startsWith(`${key}=`))
    // Values may be quoted, as docker compose allows.
    return line?.slice(key.length + 1).trim().replace(/^(["'])(.*)\1$/, '$2') || undefined
  } catch {
    return undefined
  }
}

/** The first `git worktree list` entry is the main checkout. */
function mainCheckout() {
  try {
    const first = execFileSync('git', ['worktree', 'list', '--porcelain'], { cwd: repositoryRoot, encoding: 'utf8' })
      .split('\n')[0]
    return first.startsWith('worktree ') ? first.slice('worktree '.length) : undefined
  } catch {
    return undefined
  }
}
