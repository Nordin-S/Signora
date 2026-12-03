import { keepPreviousData, useInfiniteQuery, useMutation, useQueries, useQuery, useQueryClient } from '@tanstack/react-query'

import { api, ApiError, type Schemas } from '@/api/client'
import { advertisementDetailQuery } from '@/pages/advertisements/advertisementApi'

/** The playlist payloads (api-spec.md §4.5). */
export type PlaylistListItem = Schemas['PlaylistListItem']
export type PlaylistDetail = Schemas['PlaylistDetail']
export type PlaylistItemDetail = Schemas['PlaylistItemDetail']
export type PlaylistRequest = Schemas['PlaylistRequest']

/** A playlist with the ETag it came with, for the `If-Match` of the next save. */
export interface StoredPlaylist {
  playlist: PlaylistDetail
  etag: string | null
}

/** A rejected write: the status, the `400` messages per field (`items[0].durationSecondsOverride`) and the problem's `detail`. */
export class PlaylistWriteError extends ApiError {
  readonly fieldErrors: Record<string, string[]>
  readonly detail: string | null

  constructor(status: number, error: unknown) {
    super(status)
    this.fieldErrors = fieldErrors(error)
    this.detail = problemDetail(error)
  }
}

const listKey = ['playlists', 'list'] as const
const detailKey = (id: string) => ['playlists', 'detail', id] as const

/** `GET /api/v1/playlists`, sorted by name, a page at a time (cursor pagination, api-spec.md §2). */
export function usePlaylistList() {
  return useInfiniteQuery({
    queryKey: listKey,
    initialPageParam: undefined as string | undefined,
    queryFn: async ({ pageParam }) => {
      const { data, response } = await api.GET('/api/v1/playlists', { params: { query: { cursor: pageParam } } })
      if (!data) throw new ApiError(response.status)
      return data
    },
    getNextPageParam: (page) => page.nextCursor ?? undefined,
    placeholderData: keepPreviousData,
  })
}

/**
 * `GET /api/v1/playlists/{id}` with its `ETag`. The editor does not refetch on focus or
 * reconnect: a newer version only matters on save (`412`), and a refetch must not replace what
 * the user is editing.
 */
export function usePlaylist(id: string, enabled = true) {
  return useQuery({
    queryKey: detailKey(id),
    enabled,
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
    queryFn: async (): Promise<StoredPlaylist> => {
      const { data, response } = await api.GET('/api/v1/playlists/{id}', { params: { path: { id } } })
      if (!data) throw new ApiError(response.status)
      return { playlist: data, etag: response.headers.get('ETag') }
    },
  })
}

/** `POST /api/v1/playlists` (Editor+); the response is the detail with its ETag. */
export function useCreatePlaylist() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: async (body: PlaylistRequest): Promise<StoredPlaylist> => {
      const { data, error, response } = await api.POST('/api/v1/playlists', { body })
      if (!data) throw new PlaylistWriteError(response.status, error)
      return { playlist: data, etag: response.headers.get('ETag') }
    },
    onSuccess: (result) => {
      queryClient.setQueryData(detailKey(result.playlist.id), result)
      return queryClient.invalidateQueries({ queryKey: listKey })
    },
  })
}

/**
 * `PUT /api/v1/playlists/{id}` (Editor+): the whole name and item list, with `If-Match`. A save
 * over someone else's newer version fails with `412`; without the header it would be `428`.
 */
export function useSavePlaylist(id: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: async ({ body, etag }: { body: PlaylistRequest; etag: string | null }): Promise<StoredPlaylist> => {
      const { data, error, response } = await api.PUT('/api/v1/playlists/{id}', {
        params: { path: { id } },
        body,
        headers: etag ? { 'If-Match': etag } : {},
      })
      if (!data) throw new PlaylistWriteError(response.status, error)
      return { playlist: data, etag: response.headers.get('ETag') }
    },
    onSuccess: (result) => {
      queryClient.setQueryData(detailKey(id), result)
      return queryClient.invalidateQueries({ queryKey: listKey })
    },
  })
}

/** `DELETE /api/v1/playlists/{id}` (Editor+). `409 in_use` while a campaign uses it. */
export function useDeletePlaylist(id: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: async () => {
      const { error, response } = await api.DELETE('/api/v1/playlists/{id}', { params: { path: { id } } })
      if (!response.ok) throw new PlaylistWriteError(response.status, error)
    },
    onSuccess: () => {
      // Marked stale, not removed: the page showing it is about to navigate away, and removing it
      // first would flash a loading or not-found state.
      void queryClient.invalidateQueries({ queryKey: detailKey(id), refetchType: 'none' })
      return queryClient.invalidateQueries({ queryKey: listKey })
    },
  })
}

/**
 * The advertisements behind a playlist's items, for what an item does not carry: the media (for
 * the preview), the default duration, the display settings and the current name and state. One
 * query per distinct advertisement, shared with the advertisement editor's cache.
 */
export function useAdvertisementDetails(ids: string[]) {
  return useQueries({ queries: ids.map((id) => advertisementDetailQuery(id)) })
}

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
