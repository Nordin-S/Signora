import type { MediaAsset, MediaKind, MediaStatus } from './mediaApi'

export const kindLabels: Record<MediaKind, string> = { image: 'Image', video: 'Video' }
export const kinds = Object.keys(kindLabels) as MediaKind[]

export const statusLabels: Record<MediaStatus, string> = {
  uploading: 'Uploading',
  processing: 'Processing',
  ready: 'Ready',
  failed: 'Failed',
}
export const statuses = Object.keys(statusLabels) as MediaStatus[]

export const profileLabels: Record<string, string> = {
  h264_1080p30: 'H.264 1080p30',
  image_1080p: 'Image 1080p',
}

/** The originals the API accepts (database-schema.md §2.4), by extension. */
const typesByExtension: Record<string, string> = {
  jpg: 'image/jpeg',
  jpeg: 'image/jpeg',
  png: 'image/png',
  webp: 'image/webp',
  mp4: 'video/mp4',
  mov: 'video/quicktime',
}

/**
 * The file picker's `accept`: the types, and their extensions for the systems that match files
 * by name rather than by type.
 */
export const accept = [
  ...new Set(Object.values(typesByExtension)),
  ...Object.keys(typesByExtension).map((extension) => `.${extension}`),
].join(',')

/**
 * The MIME type to declare for a picked file: what the browser says, or, when it says nothing
 * (some browsers do for MOV), what the extension implies. The API decides whether it is allowed.
 */
export function mimeTypeOf(file: { name: string; type: string }) {
  if (file.type) return file.type
  const extension = file.name.split('.').pop()?.toLowerCase() ?? ''
  return typesByExtension[extension] ?? 'application/octet-stream'
}

const units = ['KB', 'MB', 'GB'] as const

/** "512 bytes", "1.4 MB", "2.0 GB" (decimal units, like the operating systems show them). */
export function formatSize(bytes: number) {
  if (bytes < 1000) return `${bytes} bytes`
  let value = bytes / 1000
  for (const unit of units) {
    // The unit is chosen after rounding, so 999 960 bytes reads "1.0 MB", not "1000 KB".
    const shown = value < 9.95 ? value.toFixed(1) : String(Math.round(value))
    if (Number(shown) < 1000 || unit === 'GB') return `${shown} ${unit}`
    value /= 1000
  }
  return `${bytes} bytes`
}

/** "0:20", "1:02:03". */
export function formatMediaDuration(ms: number | null) {
  if (ms == null) return null
  const total = Math.round(ms / 1000)
  const hours = Math.floor(total / 3600)
  const minutes = Math.floor((total % 3600) / 60)
  const seconds = String(total % 60).padStart(2, '0')
  return hours > 0 ? `${hours}:${String(minutes).padStart(2, '0')}:${seconds}` : `${minutes}:${seconds}`
}

/** Why processing failed: the worker's sentence for the dashboard, else its code. */
export function failureText(failure: MediaAsset['failure']) {
  if (!failure) return 'Processing failed.'
  return failure.message || `Processing failed (${failure.code}).`
}

export function formatDimensions(a: { width: number | null; height: number | null }) {
  return a.width != null && a.height != null ? `${a.width} × ${a.height}` : null
}
