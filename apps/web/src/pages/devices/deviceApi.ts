import { keepPreviousData, useInfiniteQuery, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'

import { api, ApiError, type Schemas } from '@/api/client'
import { pollInterval } from '@/pages/media/mediaApi'

/** The device list and detail payloads (api-spec.md §4.2). */
export type DeviceListItem = Schemas['DeviceListItem']
export type DeviceDetail = Schemas['DeviceDetail']
export type DeviceList = Schemas['DeviceList']
export type DeviceStatus = Schemas['DeviceStatus']
export type Fit = Schemas['Fit']

/** The fields an administrator sets on a device here: create and PATCH (api-spec.md §4.2). */
export interface DeviceSettings {
  name: string
  location: string | null
  rotation: number
  defaultFit: Fit | null
}

/** List filters, as in the page URL: `q` and `location` as typed, `status` comma-separated. */
export interface DeviceFilters {
  q: string
  status: string
  location: string
}

/** A rejected write: the status, and the validation messages per field for a `400`. */
export class DeviceWriteError extends ApiError {
  readonly fieldErrors: Record<string, string[]>

  constructor(status: number, fieldErrors: Record<string, string[]> = {}) {
    super(status)
    this.fieldErrors = fieldErrors
  }
}

const listKey = ['devices', 'list'] as const
const detailKey = (id: string) => ['devices', 'detail', id] as const

/** `GET /api/v1/devices`, sorted by name, a page at a time (cursor pagination, api-spec.md §2). */
export function useDeviceList(filters: DeviceFilters) {
  return useInfiniteQuery({
    queryKey: [...listKey, filters],
    initialPageParam: undefined as string | undefined,
    queryFn: async ({ pageParam }) => {
      const status = filters.status.split(',').filter(Boolean)
      const { data, response } = await api.GET('/api/v1/devices', {
        params: {
          query: {
            q: filters.q.trim() || undefined,
            status: status.length > 0 ? status : undefined,
            location: filters.location.trim() || undefined,
            cursor: pageParam,
          },
        },
      })
      if (!data) throw new ApiError(response.status)
      return data
    },
    getNextPageParam: (page) => page.nextCursor ?? undefined,
    // While a new filter loads, the old results stay on screen instead of a loading state.
    placeholderData: keepPreviousData,
  })
}

/**
 * `GET /api/v1/devices/{id}`, with its `ETag` for the `If-Match` of an update. `live: false`
 * skips the refetch on window focus and reconnect (the edit form).
 */
export function useDevice(id: string, { live = true } = {}) {
  return useQuery({
    queryKey: detailKey(id),
    refetchOnWindowFocus: live,
    refetchOnReconnect: live,
    // The detail page follows a deployment on its way to the screen; the edit form does not poll.
    refetchInterval: (query) => {
      const device = query.state.data?.device
      const moving =
        device?.pendingAssignment?.status === 'preparing' ||
        (device?.desired != null && ['pending', 'downloading', 'staged'].includes(device.desired.status))
      // An offline device is not polled: it may never check in.
      return live && moving && device?.status !== 'offline' ? pollInterval : false
    },
    queryFn: async () => {
      const { data, response } = await api.GET('/api/v1/devices/{id}', { params: { path: { id } } })
      if (!data) throw new ApiError(response.status)
      return { device: data, etag: response.headers.get('ETag') }
    },
  })
}

/** `POST /api/v1/devices`: a pending device (Admin+). */
export function useCreateDevice() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: async (settings: DeviceSettings) => {
      const { data, error, response } = await api.POST('/api/v1/devices', {
        body: { ...settings, resolutionOverride: null },
      })
      if (!data) throw new DeviceWriteError(response.status, fieldErrors(error))
      return data
    },
    onSuccess: () => queryClient.invalidateQueries({ queryKey: listKey }),
  })
}

/**
 * `PATCH /api/v1/devices/{id}` (Admin+) with `If-Match`, so an edit made on a stale copy fails
 * with `412` instead of overwriting someone else's change (api-spec.md §2).
 */
export function useUpdateDevice(id: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: async ({ settings, etag }: { settings: DeviceSettings; etag: string | null }) => {
      const { data, error, response } = await api.PATCH('/api/v1/devices/{id}', {
        params: { path: { id } },
        body: settings,
        headers: etag ? { 'If-Match': etag } : {},
      })
      if (!data) throw new DeviceWriteError(response.status, fieldErrors(error))
      return { device: data, etag: response.headers.get('ETag') }
    },
    onSuccess: (result) => {
      queryClient.setQueryData(detailKey(id), result)
      return queryClient.invalidateQueries({ queryKey: listKey })
    },
  })
}

/** Devices a screen can be claimed into: pending ones, and revoked ones to re-pair (api-spec.md §4.2). */
export function useClaimableDevices() {
  return useQuery({
    queryKey: [...listKey, 'claimable'],
    queryFn: async () => {
      const { data, response } = await api.GET('/api/v1/devices', {
        params: { query: { status: ['pending', 'revoked'], limit: 200 } },
      })
      if (!data) throw new ApiError(response.status)
      // With a nextCursor, more exist than are listed; the page says so.
      return data
    },
  })
}

/** What a claim sends besides the code: an existing device, or the settings of a new one. */
export type ClaimTarget = { deviceId: string } | { name: string; location: string | null; rotation: number }

/**
 * `POST /api/v1/devices/claim` (Admin+, api-spec.md §4.2). The code goes as typed: the API ignores
 * case, dashes and spaces. Every unusable code is one `404` (security.md PAIR-1).
 */
export function useClaimDevice() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: async ({ code, target }: { code: string; target: ClaimTarget }) => {
      const body =
        'deviceId' in target
          ? { code, deviceId: target.deviceId, name: null, location: null, rotation: null }
          : { code, deviceId: null, ...target }
      const { data, error, response } = await api.POST('/api/v1/devices/claim', {
        body: { ...body, resolutionOverride: null, defaultFit: null },
      })
      if (!data) throw new DeviceWriteError(response.status, fieldErrors(error))
      return data
    },
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['devices'] }),
  })
}

/** `POST /api/v1/devices/{id}/revoke` (Admin+). Revoking a revoked device is a no-op `200`. */
export function useRevokeDevice(id: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: async () => {
      const { data, response } = await api.POST('/api/v1/devices/{id}/revoke', { params: { path: { id } } })
      if (!data) throw new ApiError(response.status)
      return data
    },
    // Refetched rather than set from the response: the detail's ETag (for an edit's If-Match)
    // comes only with a GET. The mutation settles once the refetch has.
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['devices'] }),
  })
}

function fieldErrors(error: unknown): Record<string, string[]> {
  if (error && typeof error === 'object' && 'errors' in error && error.errors && typeof error.errors === 'object') {
    return error.errors as Record<string, string[]>
  }
  return {}
}
