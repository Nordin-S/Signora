import { type QueryClient, useQueryClient } from '@tanstack/react-query'
import { useSyncExternalStore } from 'react'

import { formatSize, mimeTypeOf } from './format'
import { completeUpload, deleteMedia, MediaError, putToStorage, startUpload, StorageUploadError } from './mediaApi'

/**
 * One file on its way into the library (api-spec.md §4.3): `starting` (create the asset),
 * `uploading` (PUT to storage), `completing`, then `uploaded`, after which the asset itself says
 * whether processing is done. `error` keeps what went wrong; a cancelled upload is dropped.
 */
export interface Upload {
  key: string
  name: string
  sizeBytes: number
  phase: 'starting' | 'uploading' | 'completing' | 'uploaded' | 'error'
  loaded: number
  assetId: string | null
  error: string | null
}

interface Entry {
  upload: Upload
  file: File
  controller: AbortController
}

/**
 * Uploads live outside React, so they keep going (and keep their progress) while the user moves
 * around the dashboard. They end with the page, like the XHRs that carry them.
 */
let entries: Entry[] = []
let snapshot: Upload[] = []
const listeners = new Set<() => void>()
let nextKey = 0

function publish() {
  snapshot = entries.map((e) => e.upload)
  guardWhileRunning()
  for (const listener of listeners) listener()
}

/**
 * A file dropped where nothing takes it makes the browser open it in place of the dashboard, which
 * would end every running upload. While a guard is held, such drops do nothing.
 */
let guards = 0

function ignoreFileDrop(event: DragEvent) {
  if (event.dataTransfer?.types.includes('Files')) event.preventDefault()
}

export function holdDropGuard() {
  if (guards++ === 0) {
    window.addEventListener('dragover', ignoreFileDrop)
    window.addEventListener('drop', ignoreFileDrop)
  }
  let held = true
  return () => {
    if (!held) return
    held = false
    if (--guards === 0) {
      window.removeEventListener('dragover', ignoreFileDrop)
      window.removeEventListener('drop', ignoreFileDrop)
    }
  }
}

let releaseRunningGuard: (() => void) | null = null

/** Uploads outlive the media page, so the guard is held whenever one is still running. */
function guardWhileRunning() {
  const running = entries.some((e) => e.upload.phase !== 'uploaded' && e.upload.phase !== 'error')
  if (running && !releaseRunningGuard) releaseRunningGuard = holdDropGuard()
  if (!running && releaseRunningGuard) {
    releaseRunningGuard()
    releaseRunningGuard = null
  }
}

function update(key: string, change: Partial<Upload>) {
  entries = entries.map((e) => (e.upload.key === key ? { ...e, upload: { ...e.upload, ...change } } : e))
  publish()
}

function find(key: string) {
  return entries.find((e) => e.upload.key === key)
}

function subscribe(listener: () => void) {
  listeners.add(listener)
  return () => listeners.delete(listener)
}

async function run(entry: Entry, queryClient: QueryClient) {
  const { key } = entry.upload
  const { signal } = entry.controller
  let assetId: string | null = null
  try {
    const started = await startUpload({ name: entry.file.name, mimeType: mimeTypeOf(entry.file), sizeBytes: entry.file.size })
    assetId = started.asset.id
    if (signal.aborted) throw new StorageUploadError(true)
    update(key, { phase: 'uploading', assetId })
    void queryClient.invalidateQueries({ queryKey: ['media', 'list'] })

    await putToStorage(started.upload, entry.file, {
      signal,
      onProgress: (loaded) => {
        if (find(key)) update(key, { loaded })
      },
    })
    update(key, { phase: 'completing', loaded: entry.file.size })
    await completeUpload(assetId)
    update(key, { phase: 'uploaded' })
    // An open detail page of this asset polls again now that it is processing.
    void queryClient.invalidateQueries({ queryKey: ['media', 'detail', assetId] })
  } catch (error) {
    if (error instanceof StorageUploadError && error.aborted) {
      // Nothing worth keeping: the asset never got its file. Left alone, it would be purged after 24 h.
      if (assetId) void deleteMedia(assetId).catch(() => {})
    } else if (find(key)) {
      update(key, { phase: 'error', error: uploadErrorMessage(error) })
    }
  } finally {
    void queryClient.invalidateQueries({ queryKey: ['media', 'list'] })
  }
}

/** What the person sees when an upload fails, from the problem code (api-spec.md §4.3, §5). */
export function uploadErrorMessage(error: unknown) {
  if (error instanceof StorageUploadError) return 'The upload failed. Check the connection and try again.'
  if (!(error instanceof MediaError)) return 'The upload failed. Try again.'
  const { code, limit, errors } = error.problem
  switch (code) {
    case 'unsupported_media_type':
      return 'This file type is not supported. Upload a JPEG, PNG or WebP image, or an MP4 or MOV video.'
    case 'file_too_large':
      return limit ? `The file is larger than the upload limit of ${formatSize(limit)}.` : 'The file is too large.'
    case 'upload_incomplete':
      return 'The file did not arrive complete. Try again.'
    case 'storage_unavailable':
      return 'The file storage did not answer. Try again in a moment.'
    case 'forbidden':
      return 'Your role cannot upload media.'
    case 'validation_failed':
      if (errors?.sizeBytes) return 'The file is empty.'
      return errors?.filename?.[0] ? `The file name is not accepted: ${errors.filename[0]}` : 'The upload was rejected.'
    default:
      return 'The upload failed. Try again.'
  }
}

/** The uploads of this page session, and what can be done with them. */
export function useUploads() {
  const queryClient = useQueryClient()
  const uploads = useSyncExternalStore(subscribe, () => snapshot)

  function add(files: Iterable<File>) {
    const added: Entry[] = []
    for (const file of files) {
      added.push({
        file,
        controller: new AbortController(),
        upload: {
          key: `upload-${++nextKey}`,
          name: file.name,
          sizeBytes: file.size,
          phase: 'starting',
          loaded: 0,
          assetId: null,
          error: null,
        },
      })
    }
    // Newest first, like the library.
    entries = [...added.reverse(), ...entries]
    publish()
    for (const entry of added) void run(entry, queryClient)
  }

  /** Stops an upload that is still running and forgets it. */
  function cancel(key: string) {
    const entry = find(key)
    if (!entry) return
    entry.controller.abort()
    dismiss(key)
  }

  /** Forgets a finished or failed upload. */
  function dismiss(key: string) {
    entries = entries.filter((e) => e.upload.key !== key)
    publish()
  }

  /** Starts a failed upload again from the beginning, as a new asset. */
  function retry(key: string) {
    const entry = find(key)
    if (!entry) return
    if (entry.upload.assetId) void deleteMedia(entry.upload.assetId).catch(() => {})
    dismiss(key)
    add([entry.file])
  }

  return { uploads, add, cancel, dismiss, retry }
}

/** Forgets the uploads of an asset that was deleted. */
export function forgetUploadsOf(assetId: string) {
  for (const entry of entries) if (entry.upload.assetId === assetId) entry.controller.abort()
  entries = entries.filter((e) => e.upload.assetId !== assetId)
  publish()
}

/** For tests: forget every upload. */
export function resetUploads() {
  for (const entry of entries) entry.controller.abort()
  entries = []
  publish()
}
