import { keepPreviousData, useInfiniteQuery, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'

import { api, ApiError, type Schemas } from '@/api/client'
import type { paths } from '@/api/schema'

/** The media asset, as list items and detail (api-spec.md §4.3). */
export type MediaAsset = Schemas['MediaAssetDetail']
export type MediaKind = Schemas['MediaKind']
export type MediaStatus = Schemas['MediaAssetStatus']
export type UploadTarget = Schemas['UploadTarget']

/** List filters, as in the page URL. */
export interface MediaFilters {
  q: string
  kind: string
  status: string
}

/** The problem details of a rejected request (api-spec.md §5), with the fields this page reads. */
export interface Problem {
  code?: string
  detail?: string | null
  limit?: number
  errors?: Record<string, string[]>
}

/** A rejected request: the status and its problem details. */
export class MediaError extends ApiError {
  readonly problem: Problem

  constructor(status: number, problem: unknown) {
    super(status)
    this.problem = problem && typeof problem === 'object' ? (problem as Problem) : {}
  }
}

/** While an asset is processing, the dashboard polls it every 3 s (api-spec.md §4.3). */
export const pollInterval = 3_000

const listKey = ['media', 'list'] as const
const detailKey = (id: string) => ['media', 'detail', id] as const

/**
 * The redirects to a presigned thumbnail or preview. They are `src` attributes for `<img>` and
 * `<video>`, which the browser follows itself, so they are paths rather than client calls.
 */
const thumbnailPath = '/api/v1/media/{id}/thumbnail' satisfies keyof paths
const previewPath = '/api/v1/media/{id}/preview' satisfies keyof paths

export function thumbnailUrl(id: string) {
  return thumbnailPath.replace('{id}', encodeURIComponent(id))
}

export function previewUrl(id: string) {
  return previewPath.replace('{id}', encodeURIComponent(id))
}

/** `GET /api/v1/media`, newest first, a page at a time. Polls while any listed asset processes. */
export function useMediaList(filters: MediaFilters) {
  return useInfiniteQuery({
    queryKey: [...listKey, filters],
    initialPageParam: undefined as string | undefined,
    queryFn: async ({ pageParam }) => {
      const { data, response } = await api.GET('/api/v1/media', {
        params: {
          query: {
            q: filters.q.trim() || undefined,
            kind: filters.kind || undefined,
            status: filters.status || undefined,
            cursor: pageParam,
          },
        },
      })
      if (!data) throw new ApiError(response.status)
      return data
    },
    getNextPageParam: (page) => page.nextCursor ?? undefined,
    placeholderData: keepPreviousData,
    refetchInterval: (query) =>
      query.state.data?.pages.some((page) => page.items.some((a) => a.status === 'processing')) ? pollInterval : false,
  })
}

/**
 * Whether an asset is still changing on its own: its upload or processing is under way, or a
 * rotated rendition is being made (D26).
 */
export function isSettling(asset: MediaAsset) {
  return (
    asset.status === 'uploading' ||
    asset.status === 'processing' ||
    asset.rotations.some((r) => r.status === 'queued' || r.status === 'processing')
  )
}

/** `GET /api/v1/media/{id}` with its `ETag`, polled every 3 s while the asset is settling. */
export function useMediaAsset(id: string) {
  return useQuery({
    queryKey: detailKey(id),
    queryFn: async () => {
      const { data, response } = await api.GET('/api/v1/media/{id}', { params: { path: { id } } })
      if (!data) throw new ApiError(response.status)
      return { asset: data, etag: response.headers.get('ETag') }
    },
    refetchInterval: (query) => (query.state.data && isSettling(query.state.data.asset) ? pollInterval : false),
  })
}

/** `PATCH /api/v1/media/{id}` (Editor+) with `If-Match`, so a stale rename fails with `412`. */
export function useRenameMedia(id: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: async ({ name, etag }: { name: string; etag: string | null }) => {
      const { data, error, response } = await api.PATCH('/api/v1/media/{id}', {
        params: { path: { id } },
        body: { name },
        headers: etag ? { 'If-Match': etag } : {},
      })
      if (!data) throw new MediaError(response.status, error)
      return { asset: data, etag: response.headers.get('ETag') }
    },
    onSuccess: (result) => {
      queryClient.setQueryData(detailKey(id), result)
      return queryClient.invalidateQueries({ queryKey: listKey })
    },
    // A newer version exists: load it, with its ETag, so the next save can go through.
    onError: (error) => {
      if (error instanceof MediaError && error.status === 412) void queryClient.invalidateQueries({ queryKey: detailKey(id) })
    },
  })
}

/** `DELETE /api/v1/media/{id}` (Editor+): `409 in_use` while an advertisement or the fallback uses it. */
export function useDeleteMedia(id: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: () => deleteMedia(id),
    onSuccess: () => {
      queryClient.removeQueries({ queryKey: detailKey(id) })
      return queryClient.invalidateQueries({ queryKey: listKey })
    },
  })
}

export async function deleteMedia(id: string) {
  const { error, response } = await api.DELETE('/api/v1/media/{id}', { params: { path: { id } } })
  if (!response.ok) throw new MediaError(response.status, error)
}

/** `POST /api/v1/media/{id}/reprocess` (Editor+): runs the pipeline again. */
export function useReprocessMedia(id: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: async () => {
      const { data, error, response } = await api.POST('/api/v1/media/{id}/reprocess', { params: { path: { id } } })
      if (!data) throw new MediaError(response.status, error)
      return data
    },
    // Refetched for the ETag, which comes only with a GET; polling resumes from there.
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['media'] }),
  })
}

/** `POST /api/v1/media/uploads` (Editor+): the asset and a presigned PUT of its original. */
export async function startUpload(file: { name: string; mimeType: string; sizeBytes: number }) {
  const { data, error, response } = await api.POST('/api/v1/media/uploads', {
    body: { filename: file.name, mimeType: file.mimeType, sizeBytes: file.sizeBytes },
  })
  if (!data) throw new MediaError(response.status, error)
  return data
}

/** `POST /api/v1/media/{id}/complete`: the original is in storage; processing starts. */
export async function completeUpload(id: string) {
  const { data, error, response } = await api.POST('/api/v1/media/{id}/complete', { params: { path: { id } } })
  if (!data) throw new MediaError(response.status, error)
  return data
}

/** A PUT to storage that did not succeed: `aborted` when cancelled, else a failed or lost request. */
export class StorageUploadError extends Error {
  readonly aborted: boolean

  constructor(aborted: boolean) {
    super(aborted ? 'Upload cancelled' : 'Upload to storage failed')
    this.name = 'StorageUploadError'
    this.aborted = aborted
  }
}

/**
 * PUTs `file` straight to object storage with the presigned request (api-spec.md §4.3), never
 * through the API. `XMLHttpRequest` rather than fetch, for upload progress events.
 */
export function putToStorage(
  target: UploadTarget,
  file: Blob,
  { onProgress, signal }: { onProgress: (loaded: number, total: number) => void; signal: AbortSignal },
) {
  return new Promise<void>((resolve, reject) => {
    if (signal.aborted) {
      reject(new StorageUploadError(true))
      return
    }
    const xhr = new XMLHttpRequest()
    xhr.open(target.method, target.url)
    for (const [name, value] of Object.entries(target.headers)) xhr.setRequestHeader(name, value)
    xhr.upload.onprogress = (event) => onProgress(event.loaded, event.lengthComputable ? event.total : file.size)
    const abort = () => xhr.abort()
    // Removed when the request ends, so the signal does not keep a finished XHR alive.
    const settle = (error: StorageUploadError | null) => {
      signal.removeEventListener('abort', abort)
      if (error) reject(error)
      else resolve()
    }
    xhr.onload = () => settle(xhr.status >= 200 && xhr.status < 300 ? null : new StorageUploadError(false))
    xhr.onerror = () => settle(new StorageUploadError(false))
    xhr.onabort = () => settle(new StorageUploadError(true))
    signal.addEventListener('abort', abort, { once: true })
    xhr.send(file)
  })
}
