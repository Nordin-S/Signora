import { keepPreviousData, useInfiniteQuery, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'

import { api, ApiError, type Schemas } from '@/api/client'

/** The advertisement payloads (api-spec.md §4.4). */
export type AdvertisementListItem = Schemas['AdvertisementListItem']
export type AdvertisementDetail = Schemas['AdvertisementDetail']
export type AdvertisementMedia = Schemas['AdvertisementMedia']
export type AspectWarning = Schemas['AspectWarning']
export type MediaKind = Schemas['MediaKind']
export type Fit = Schemas['Fit']
export type Organization = Schemas['OrganizationResponse']

/** Every field an editor sets: create sends them all, and so does an update (PATCH accepts any). */
export interface AdvertisementSettings {
  name: string
  mediaAssetId: string
  /** Required for an image, `null` for a video (it plays to completion). */
  durationSeconds: number | null
  /** `null` inherits: the device default, then the organization's. */
  fit: Fit | null
  /** `#rrggbb`, or `null` to inherit the organization's. */
  backgroundColor: string | null
  enabled: boolean
}

/** List filters, as in the page URL. `enabled` is `''`, `'true'` or `'false'`. */
export interface AdvertisementFilters {
  q: string
  kind: string
  enabled: string
}

/** A rejected write: the status, the validation messages per field for a `400`, and the problem's `detail`. */
export class AdvertisementWriteError extends ApiError {
  readonly fieldErrors: Record<string, string[]>
  readonly detail: string | null

  constructor(status: number, error: unknown) {
    super(status)
    this.fieldErrors = fieldErrors(error)
    this.detail = problemDetail(error)
  }
}

const listKey = ['advertisements', 'list'] as const
const detailKey = (id: string) => ['advertisements', 'detail', id] as const

/** `GET /api/v1/advertisements`, sorted by name, a page at a time (cursor pagination, api-spec.md §2). */
export function useAdvertisementList(filters: AdvertisementFilters) {
  return useInfiniteQuery({
    queryKey: [...listKey, filters],
    initialPageParam: undefined as string | undefined,
    queryFn: async ({ pageParam }) => {
      const { data, response } = await api.GET('/api/v1/advertisements', {
        params: {
          query: {
            q: filters.q.trim() || undefined,
            kind: filters.kind || undefined,
            enabled: filters.enabled === '' ? undefined : filters.enabled === 'true',
            cursor: pageParam,
          },
        },
      })
      if (!data) throw new ApiError(response.status)
      return data
    },
    getNextPageParam: (page) => page.nextCursor ?? undefined,
    placeholderData: keepPreviousData,
  })
}

/**
 * `GET /api/v1/advertisements/{id}`, with its `ETag` for the `If-Match` of an update or delete.
 * The editor does not refetch on focus or reconnect; a newer version only matters on save (412).
 */
export function advertisementDetailQuery(id: string) {
  return {
    queryKey: detailKey(id),
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
    queryFn: async () => {
      const { data, response } = await api.GET('/api/v1/advertisements/{id}', { params: { path: { id } } })
      if (!data) throw new ApiError(response.status)
      return { advertisement: data, etag: response.headers.get('ETag') }
    },
  }
}

export function useAdvertisement(id: string) {
  return useQuery(advertisementDetailQuery(id))
}

/** `POST /api/v1/advertisements` (Editor+). The response is the detail, with its ETag. */
export function useCreateAdvertisement() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: async (settings: AdvertisementSettings) => {
      const { data, error, response } = await api.POST('/api/v1/advertisements', { body: settings })
      if (!data) throw new AdvertisementWriteError(response.status, error)
      return { advertisement: data, etag: response.headers.get('ETag') }
    },
    onSuccess: (result) => {
      queryClient.setQueryData(detailKey(result.advertisement.id), result)
      return queryClient.invalidateQueries({ queryKey: listKey })
    },
  })
}

/**
 * `PATCH /api/v1/advertisements/{id}` (Editor+) with `If-Match`, so a save over someone else's
 * newer change fails with `412` instead of overwriting it (api-spec.md §2).
 */
export function useUpdateAdvertisement(id: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: async ({ settings, etag }: { settings: AdvertisementSettings; etag: string | null }) => {
      const { data, error, response } = await api.PATCH('/api/v1/advertisements/{id}', {
        params: { path: { id } },
        body: settings,
        headers: etag ? { 'If-Match': etag } : {},
      })
      if (!data) throw new AdvertisementWriteError(response.status, error)
      return { advertisement: data, etag: response.headers.get('ETag') }
    },
    onSuccess: (result) => {
      queryClient.setQueryData(detailKey(id), result)
      return queryClient.invalidateQueries({ queryKey: listKey })
    },
  })
}

/** `DELETE /api/v1/advertisements/{id}` (Editor+). `409 in_use` while a playlist uses it (from M3). */
export function useDeleteAdvertisement(id: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: async ({ etag }: { etag: string | null }) => {
      const { error, response } = await api.DELETE('/api/v1/advertisements/{id}', {
        params: { path: { id } },
        headers: etag ? { 'If-Match': etag } : {},
      })
      if (!response.ok) throw new AdvertisementWriteError(response.status, error)
    },
    onSuccess: () => {
      queryClient.removeQueries({ queryKey: detailKey(id) })
      return queryClient.invalidateQueries({ queryKey: listKey })
    },
  })
}

/** `GET /api/v1/organization`: the defaults an advertisement inherits, for the preview. */
export function useOrganization() {
  return useQuery({
    queryKey: ['organization'],
    queryFn: async () => {
      const { data, response } = await api.GET('/api/v1/organization')
      if (!data) throw new ApiError(response.status)
      return data
    },
  })
}

/**
 * Ready media for the picker (api-spec.md §4.3: an advertisement needs a ready asset), newest
 * first, a page at a time.
 */
export function useReadyMedia(q: string, kind?: MediaKind) {
  return useInfiniteQuery({
    queryKey: ['media', 'list', { q, status: 'ready', kind }],
    initialPageParam: undefined as string | undefined,
    queryFn: async ({ pageParam }) => {
      const { data, response } = await api.GET('/api/v1/media', {
        params: { query: { q: q.trim() || undefined, kind, status: 'ready', cursor: pageParam } },
      })
      if (!data) throw new ApiError(response.status)
      return data
    },
    getNextPageParam: (page) => page.nextCursor ?? undefined,
    placeholderData: keepPreviousData,
  })
}

/** Same-origin paths the browser follows to a presigned GET (api-spec.md §4.3); not API calls of the client. */
export const mediaThumbnailUrl = (mediaId: string) => `/api/v1/media/${mediaId}/thumbnail`
export const mediaPreviewUrl = (mediaId: string) => `/api/v1/media/${mediaId}/preview`

function fieldErrors(error: unknown): Record<string, string[]> {
  if (error && typeof error === 'object' && 'errors' in error && error.errors && typeof error.errors === 'object') {
    return error.errors as Record<string, string[]>
  }
  return {}
}

function problemDetail(error: unknown): string | null {
  if (error && typeof error === 'object' && 'detail' in error && typeof error.detail === 'string') return error.detail
  return null
}
