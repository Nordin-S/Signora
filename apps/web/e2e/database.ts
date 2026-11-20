import { execFileSync } from 'node:child_process'

import { compose, database, owner } from './environment.ts'

/**
 * Runs SQL in the end-to-end database as the superuser, for state the API cannot create yet:
 * what a device reports at check-in, and members other than the bootstrap owner. The database is
 * recreated on every run (prepare.ts), never the shared dev database.
 */
export function sql(statements: string) {
  return execFileSync(
    'docker',
    [...compose, 'exec', '-T', 'postgres', 'psql', '-U', 'postgres', '-d', database, '-v', 'ON_ERROR_STOP=1', '-qAt'],
    { input: statements, encoding: 'utf8' },
  ).trim()
}

/** A SQL string literal. */
export function literal(value: string) {
  return `'${value.replaceAll("'", "''")}'`
}

const organization = `(SELECT id FROM organization WHERE name = ${literal(owner.organization)})`

export type SeededStatus = 'pending' | 'online' | 'offline' | 'degraded' | 'revoked'

export interface SeededDevice {
  name: string
  location: string
  status: SeededStatus
  /** Reported at "check-in": an inventory, as the agent sends it. */
  inventory?: object
}

/**
 * Inserts a device in the bootstrap organization, with the `device_state` that makes its derived
 * status `status` (database-schema.md §5). Returns its id.
 */
export function seedDevice({ name, location, status, inventory }: SeededDevice) {
  const activated = status === 'pending' ? 'NULL' : "now() - interval '1 day'"
  const revoked = status === 'revoked' ? 'now()' : 'NULL'
  const id = sql(`
    INSERT INTO device (organization_id, name, location, activated_at, revoked_at)
    VALUES (${organization}, ${literal(name)}, ${literal(location)}, ${activated}, ${revoked})
    RETURNING id;`)
  if (status === 'pending') return id

  const lastSeen = status === 'offline' ? "now() - interval '1 hour'" : 'now()'
  const playerStatus = status === 'degraded' ? 'error' : 'playing'
  sql(`
    INSERT INTO device_state (
      device_id, organization_id, last_seen_at, player_version, uptime_seconds, clock_synced, player_status,
      last_sync_at, cpu_percent, memory_percent, cpu_temp_c, throttled_flags, disk_free_bytes, disk_total_bytes,
      display_connected, display_width, display_height, display_refresh_hz, inventory, inventory_at)
    VALUES (
      ${literal(id)}, ${organization}, ${lastSeen}, '1.0.0', 86400, true, ${literal(playerStatus)},
      now(), 15, 42, 61.5, 0, 12000000000, 27000000000,
      true, 3840, 2160, 30, ${inventory ? `${literal(JSON.stringify(inventory))}::jsonb` : 'NULL'}, now());`)
  return id
}

/** A member of the bootstrap organization, who binds to `subject` on first login. */
export function seedMember(email: string, role: 'viewer' | 'editor' | 'administrator') {
  sql(`
    INSERT INTO app_user (email, display_name) VALUES (${literal(email)}, 'E2E Member')
    ON CONFLICT (lower(email)) DO NOTHING;
    INSERT INTO membership (organization_id, user_id, role)
    SELECT ${organization}, id, ${literal(role)} FROM app_user WHERE lower(email) = lower(${literal(email)})
    ON CONFLICT (organization_id, user_id) DO NOTHING;`)
}
