import type { DeviceStatus, Fit } from './deviceApi'

export const statusLabels: Record<DeviceStatus, string> = {
  pending: 'Pending',
  online: 'Online',
  offline: 'Offline',
  degraded: 'Degraded',
  revoked: 'Revoked',
}

export const statuses = Object.keys(statusLabels) as DeviceStatus[]

export const fitLabels: Record<Fit, string> = {
  contain: 'Contain',
  cover: 'Cover',
  stretch: 'Stretch',
  native: 'Native',
}

export const fits = Object.keys(fitLabels) as Fit[]

export const rotations = [0, 90, 180, 270] as const

export function formatRotation(degrees: number) {
  return `${degrees}°`
}

export function formatResolution(r: { width: number | null; height: number | null } | null | undefined) {
  return r?.width != null && r.height != null ? `${r.width} × ${r.height}` : null
}

const relative = new Intl.RelativeTimeFormat(undefined, { numeric: 'auto' })
const units: [Intl.RelativeTimeFormatUnit, number][] = [
  ['day', 86_400],
  ['hour', 3_600],
  ['minute', 60],
]

/** "2 minutes ago", "now"; null when the device was never seen. */
export function formatLastSeen(iso: string | null, now = Date.now()) {
  if (!iso) return null
  const seconds = Math.round((Date.parse(iso) - now) / 1000)
  for (const [unit, size] of units) {
    if (Math.abs(seconds) >= size) return relative.format(Math.trunc(seconds / size), unit)
  }
  return relative.format(0, 'second')
}

const dateTime = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' })

export function formatDateTime(iso: string | null) {
  return iso ? dateTime.format(new Date(iso)) : null
}

export function formatBytes(bytes: number | null) {
  if (bytes == null) return null
  const gb = bytes / 1e9
  return gb >= 1 ? `${gb.toFixed(1)} GB` : `${(bytes / 1e6).toFixed(0)} MB`
}

export function formatDuration(seconds: number | null) {
  if (seconds == null) return null
  const days = Math.floor(seconds / 86_400)
  const hours = Math.floor((seconds % 86_400) / 3_600)
  const minutes = Math.floor((seconds % 3_600) / 60)
  if (days > 0) return `${days} d ${hours} h`
  if (hours > 0) return `${hours} h ${minutes} min`
  return `${minutes} min`
}

export function formatPercent(value: number | null) {
  return value == null ? null : `${Math.round(value)} %`
}

export function formatYesNo(value: boolean | null) {
  return value == null ? null : value ? 'Yes' : 'No'
}
