import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'

import { api, ApiError, type Schemas } from '@/api/client'

/** `GET /api/v1/organization` (api-spec.md §4.1). */
export type Organization = Schemas['OrganizationResponse']
export type Fit = Schemas['Fit']

/** Every field the form sets; PATCH takes any subset, and a form sends them all. */
export interface OrganizationSettings {
  name: string
  defaultFit: Fit
  /** `#rrggbb`. */
  defaultBackgroundColor: string
  /** A ready image of the library, or `null` for black. */
  fallbackAssetId: string | null
}

/** A rejected write: the status and the validation messages per field for a `400`. */
export class SettingsWriteError extends ApiError {
  readonly fieldErrors: Record<string, string[]>

  constructor(status: number, error: unknown) {
    super(status)
    this.fieldErrors =
      error && typeof error === 'object' && 'errors' in error && error.errors && typeof error.errors === 'object'
        ? (error.errors as Record<string, string[]>)
        : {}
  }
}

const settingsKey = ['organization', 'settings'] as const

/**
 * The organization with its `ETag` for the `If-Match` of a save. The form does not refetch on focus
 * or reconnect: a newer version only matters on save (412).
 */
export function useOrganizationSettings() {
  return useQuery({
    queryKey: settingsKey,
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
    queryFn: async () => {
      const { data, response } = await api.GET('/api/v1/organization')
      if (!data) throw new ApiError(response.status)
      return { organization: data, etag: response.headers.get('ETag') }
    },
  })
}

/** `PATCH /api/v1/organization` (Owner) with `If-Match`. */
export function useUpdateOrganization() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: async ({ settings, etag }: { settings: OrganizationSettings; etag: string | null }) => {
      const { data, error, response } = await api.PATCH('/api/v1/organization', {
        body: settings,
        headers: etag ? { 'If-Match': etag } : {},
      })
      if (!data) throw new SettingsWriteError(response.status, error)
      return { organization: data, etag: response.headers.get('ETag') }
    },
    onSuccess: (result) => {
      queryClient.setQueryData(settingsKey, result)
      // The defaults an advertisement's preview inherits.
      return queryClient.invalidateQueries({ queryKey: ['organization'], refetchType: 'inactive' })
    },
  })
}

/** The fallback's name for display; `404` once it is gone. */
export function useFallbackAsset(id: string | null) {
  return useQuery({
    queryKey: ['organization', 'fallback', id],
    enabled: id !== null,
    queryFn: async () => {
      const { data, response } = await api.GET('/api/v1/media/{id}', { params: { path: { id: id! } } })
      if (!data) throw new ApiError(response.status)
      return data
    },
  })
}
