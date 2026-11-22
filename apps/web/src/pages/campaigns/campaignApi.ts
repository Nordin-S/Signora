import { keepPreviousData, useInfiniteQuery, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'

import { api, ApiError, type Schemas } from '@/api/client'

/** The campaign and deploy payloads (api-spec.md §4.6). */
export type CampaignListItem = Schemas['CampaignListItem']
export type CampaignDetail = Schemas['CampaignDetail']
export type DeployPreview = Schemas['DeployPreview']
export type DeviceChange = Schemas['DeviceChange']
export type DeployResult = Schemas['DeployResult']
export type SkippedDevice = Schemas['SkippedDevice']

/** A blocking reason; `code` stays a string in the contract (api-spec.md §4.6 lists the values). */
export type Blocker = Schemas['DeployBlocker']

/** A campaign with the ETag it came with, for the `If-Match` of the next write or deploy. */
export interface StoredCampaign {
  campaign: CampaignDetail
  etag: string | null
}

export interface CampaignRequest {
  name: string
  playlistId: string
  deviceIds: string[]
}

/** A rejected write or deploy: the status, the `400` messages per field, the problem's `detail` and `code`, and `blocking` of a `409 deploy_blocked`. */
export class CampaignError extends ApiError {
  readonly fieldErrors: Record<string, string[]>
  readonly detail: string | null
  readonly code: string | null
  readonly blocking: Blocker[]

  constructor(status: number, error: unknown) {
    super(status)
    const problem = (error && typeof error === 'object' ? error : {}) as Record<string, unknown>
    this.fieldErrors =
      problem.errors && typeof problem.errors === 'object' ? (problem.errors as Record<string, string[]>) : {}
    this.detail = typeof problem.detail === 'string' ? problem.detail : null
    this.code = typeof problem.code === 'string' ? problem.code : null
    this.blocking = Array.isArray(problem.blocking)
      ? (problem.blocking as Partial<Blocker>[]).map((b) => ({
          code: String(b.code ?? ''),
          advertisementId: b.advertisementId ?? null,
          mediaAssetId: b.mediaAssetId ?? null,
        }))
      : []
  }
}

const listKey = ['campaigns', 'list'] as const
const detailKey = (id: string) => ['campaigns', 'detail', id] as const

/** `GET /api/v1/campaigns`, sorted by name, a page at a time. */
export function useCampaignList() {
  return useInfiniteQuery({
    queryKey: listKey,
    initialPageParam: undefined as string | undefined,
    queryFn: async ({ pageParam }) => {
      const { data, response } = await api.GET('/api/v1/campaigns', { params: { query: { cursor: pageParam } } })
      if (!data) throw new ApiError(response.status)
      return data
    },
    getNextPageParam: (page) => page.nextCursor ?? undefined,
    placeholderData: keepPreviousData,
  })
}

/** `GET /api/v1/campaigns/{id}` with its `ETag`. `live: false` skips refetching on focus (forms, the deploy flow). */
export function campaignDetailQuery(id: string, live = true) {
  return {
    queryKey: detailKey(id),
    refetchOnWindowFocus: live,
    refetchOnReconnect: live,
    queryFn: async (): Promise<StoredCampaign> => {
      const { data, response } = await api.GET('/api/v1/campaigns/{id}', { params: { path: { id } } })
      if (!data) throw new ApiError(response.status)
      return { campaign: data, etag: response.headers.get('ETag') }
    },
  }
}

export function useCampaign(id: string, { live = true, enabled = true } = {}) {
  return useQuery({ ...campaignDetailQuery(id, live), enabled })
}

/** `POST /api/v1/campaigns` (Admin+). Devices named here move out of their other campaigns (D10). */
export function useCreateCampaign() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: async (body: CampaignRequest): Promise<StoredCampaign> => {
      const { data, error, response } = await api.POST('/api/v1/campaigns', { body })
      if (!data) throw new CampaignError(response.status, error)
      return { campaign: data, etag: response.headers.get('ETag') }
    },
    onSuccess: (result) => {
      queryClient.setQueryData(detailKey(result.campaign.id), result)
      // Other campaigns may have lost devices.
      return queryClient.invalidateQueries({ queryKey: ['campaigns'] })
    },
  })
}

/** `PATCH /api/v1/campaigns/{id}` (Admin+) with `If-Match`; `deviceIds` replaces the audience. Changes nothing on screen. */
export function useUpdateCampaign(id: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: async ({ body, etag }: { body: CampaignRequest; etag: string | null }): Promise<StoredCampaign> => {
      const { data, error, response } = await api.PATCH('/api/v1/campaigns/{id}', {
        params: { path: { id } },
        body,
        headers: etag ? { 'If-Match': etag } : {},
      })
      if (!data) throw new CampaignError(response.status, error)
      return { campaign: data, etag: response.headers.get('ETag') }
    },
    onSuccess: (result) => {
      queryClient.setQueryData(detailKey(id), result)
      return queryClient.invalidateQueries({ queryKey: ['campaigns'] })
    },
  })
}

/**
 * `POST /api/v1/campaigns/{id}/deploy-preview` (Admin+): what a deploy of the campaign's current
 * targets would change. Sent with the campaign's `etag`, so a campaign that changed since the
 * page loaded is a `412` and not a preview of something else. Never kept: it must reflect the
 * playlist as it is when the page is opened.
 */
export function useDeployPreview(id: string, etag: string | null, enabled: boolean) {
  return useQuery({
    queryKey: ['campaigns', 'preview', id, etag],
    enabled,
    gcTime: 0,
    staleTime: 0,
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
    // A failed preview is shown as it is; a retry would only repeat a 4xx.
    retry: false,
    queryFn: async (): Promise<DeployPreview> => {
      const { data, error, response } = await api.POST('/api/v1/campaigns/{id}/deploy-preview', {
        params: { path: { id } },
        body: { deviceIds: null },
        headers: etag ? { 'If-Match': etag } : {},
      })
      if (!data) throw new CampaignError(response.status, error)
      return data
    },
  })
}

/** `POST /api/v1/campaigns/{id}/deploy` (Admin+): with the same `If-Match` as the preview (it guards the campaign row, not the playlist's content). */
export function useDeploy(id: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: async (etag: string | null): Promise<DeployResult> => {
      const { data, error, response } = await api.POST('/api/v1/campaigns/{id}/deploy', {
        params: { path: { id } },
        body: { deviceIds: null },
        headers: etag ? { 'If-Match': etag } : {},
      })
      if (!data) throw new CampaignError(response.status, error)
      return data
    },
    // A deploy moves devices between campaigns and sets what they should play.
    onSuccess: () =>
      Promise.all([
        queryClient.invalidateQueries({ queryKey: listKey }),
        // Not refetched here: that would change the open preview's key before the page navigates away.
        queryClient.invalidateQueries({ queryKey: ['campaigns', 'detail'], refetchType: 'none' }),
        queryClient.invalidateQueries({ queryKey: ['devices'] }),
        // Deployment pages carry the campaign's ETag, which a deploy may change.
        queryClient.invalidateQueries({ queryKey: ['deployments'] }),
      ]),
  })
}
