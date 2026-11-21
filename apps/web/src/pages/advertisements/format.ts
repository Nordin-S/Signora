import { fitLabels } from '@/pages/devices/format'

import type { AdvertisementMedia, Fit, MediaKind } from './advertisementApi'

export const kindLabels: Record<MediaKind, string> = { image: 'Image', video: 'Video' }

/** Image ads default to 10 seconds in the editor (database-schema.md §2.5). */
export const defaultImageSeconds = 10

export const maxDurationSeconds = 3600

/** "0:20", "1:05:00". */
export function formatClock(ms: number) {
  const total = Math.round(ms / 1000)
  const h = Math.floor(total / 3600)
  const m = Math.floor((total % 3600) / 60)
  const s = String(total % 60).padStart(2, '0')
  return h > 0 ? `${h}:${String(m).padStart(2, '0')}:${s}` : `${m}:${s}`
}

/** How long the ad plays: its duration for an image, the video's own length otherwise (MVP). */
export function formatPlayback(durationSeconds: number | null, media: Pick<AdvertisementMedia, 'kind' | 'durationMs'>) {
  if (media.kind === 'image') return durationSeconds == null ? '—' : `${durationSeconds} s`
  return media.durationMs == null ? 'Plays to the end' : `Plays to the end (${formatClock(media.durationMs)})`
}

export function formatFit(fit: Fit | null) {
  return fit ? fitLabels[fit] : 'Inherited'
}

export function formatSize(width: number | null, height: number | null) {
  return width != null && height != null ? `${width} × ${height}` : null
}
