import { formatBytes, formatDateTime } from '@/pages/devices/format'

import type { Blocker } from './campaignApi'

export const screensLabel = (count: number) => `${count} ${count === 1 ? 'screen' : 'screens'}`

/** "v3 · 12 Nov 2026, 10:00", or "Not deployed yet". */
export function latestLabel(deployment: { version: number; createdAt: string } | null) {
  return deployment ? `v${deployment.version} · ${formatDateTime(deployment.createdAt)}` : 'Not deployed yet'
}

export function sizeLabel(bytes: number) {
  return formatBytes(bytes) ?? '0 MB'
}

/** Why a device was left out of a deploy (api-spec.md §4.6). */
export const skippedLabels: Record<string, string> = {
  device_revoked: 'Revoked',
  device_not_activated: 'Not activated yet',
}

const blockerText: Record<string, string> = {
  playlist_empty: 'The playlist has no advertisements.',
  advertisement_disabled: 'An advertisement in the playlist is disabled.',
  media_not_ready: 'The media of an advertisement is not ready yet.',
  rendition_missing: 'The media of an advertisement has no playable file.',
  advertisement_invalid: 'An image advertisement has no duration.',
  no_devices: 'No screen is left to deploy to.',
}

export function blockerLabel(code: string) {
  return blockerText[code] ?? `The campaign cannot be deployed (${code}).`
}

/** Where a blocking reason is fixed: the advertisement, the media, the playlist or the campaign's screens. */
export function blockerFix(
  blocker: Blocker,
  campaign: { id: string; playlistId: string },
): { to: string; label: string } {
  switch (blocker.code) {
    case 'playlist_empty':
      return { to: `/playlists/${campaign.playlistId}`, label: 'Open the playlist' }
    case 'media_not_ready':
    case 'rendition_missing':
      return blocker.mediaAssetId
        ? { to: `/media/${blocker.mediaAssetId}`, label: 'Open the media' }
        : { to: `/playlists/${campaign.playlistId}`, label: 'Open the playlist' }
    case 'advertisement_disabled':
    case 'advertisement_invalid':
      return blocker.advertisementId
        ? { to: `/advertisements/${blocker.advertisementId}`, label: 'Open the advertisement' }
        : { to: `/playlists/${campaign.playlistId}`, label: 'Open the playlist' }
    default:
      return { to: `/campaigns/${campaign.id}/edit`, label: 'Choose screens' }
  }
}

/** `code: message`, or the code alone. The message is device-supplied: render it as text only. */
export function errorLabel(error: { code: string; message: string | null } | null) {
  if (!error) return null
  return error.message ? `${error.code}: ${error.message}` : error.code
}

/** Whether a screen plays the manifest in question; `null` hash means there is none to compare (still preparing). */
export function reportedLabel(manifestHash: string | null, reportedHash: string | null | undefined) {
  if (manifestHash === null) return null
  if (!reportedHash) return 'Nothing reported yet'
  return reportedHash === manifestHash ? 'Playing this version' : 'Playing another version'
}

/** "12 MB of 48 MB · 2 of 4 files", or null when nothing was reported. */
export function progressLabel(
  progress: { bytesDone: number | null; bytesTotal: number | null; filesDone: number | null; filesTotal: number | null } | null,
) {
  if (!progress) return null
  const parts: string[] = []
  if (progress.bytesDone != null && progress.bytesTotal != null) {
    parts.push(`${formatBytes(progress.bytesDone) ?? '0 MB'} of ${formatBytes(progress.bytesTotal) ?? '0 MB'}`)
  }
  if (progress.filesDone != null && progress.filesTotal != null) {
    parts.push(`${progress.filesDone} of ${progress.filesTotal} files`)
  }
  return parts.length > 0 ? parts.join(' · ') : null
}
