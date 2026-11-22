import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'

import { api, ApiError, type Schemas } from '@/api/client'
import { pollInterval } from '@/pages/media/mediaApi'

import { CampaignError } from './campaignApi'

/** The deployment status and redeploy payloads (api-spec.md §4.6). */
export type DeploymentStatus = Schemas['DeploymentStatus']
export type DeploymentDeviceRow = Schemas['DeploymentDeviceRow']
export type DeploymentDeviceStatus = Schemas['DeploymentDeviceStatus']
export type RedeployResult = Schemas['RedeployResult']

/** A deployment with the ETag of its campaign, which is what a redeploy checks `If-Match` against. */
export interface StoredDeployment {
  deployment: DeploymentStatus
  etag: string | null
}

const detailKey = (id: string) => ['deployments', 'detail', id] as const

const onTheWay: string[] = ['preparing', 'pending', 'downloading', 'staged']

/**
 * Whether some screen is still on its way: preparing, waiting, downloading or staged. A screen
 * that is offline is not counted, so a dead one does not keep the page polling; it shows when
 * the page is refetched (focus, reconnect).
 */
export function hasPending(deployment: DeploymentStatus) {
  return deployment.devices.some((d) => onTheWay.includes(d.status) && d.device.status !== 'offline' && d.device.status !== 'revoked')
}

/** `GET /api/v1/deployments/{id}`, polled every 3 s only while a screen is still pending. */
export function useDeployment(id: string) {
  return useQuery({
    queryKey: detailKey(id),
    queryFn: async (): Promise<StoredDeployment> => {
      const { data, response } = await api.GET('/api/v1/deployments/{id}', { params: { path: { id } } })
      if (!data) throw new ApiError(response.status)
      return { deployment: data, etag: response.headers.get('ETag') }
    },
    refetchInterval: (query) => (query.state.data && hasPending(query.state.data.deployment) ? pollInterval : false),
  })
}

/**
 * `POST /api/v1/deployments/{id}/redeploy` (Admin+): assigns this version again. `deviceIds: null`
 * is the deployment's own screens. Sent with the campaign's ETag; a campaign changed since the
 * page loaded is a `412`.
 */
export function useRedeploy(id: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: async ({
      deviceIds,
      etag,
    }: {
      deviceIds: string[] | null
      etag: string | null
    }): Promise<{ result: RedeployResult; etag: string | null }> => {
      const { data, error, response } = await api.POST('/api/v1/deployments/{id}/redeploy', {
        params: { path: { id } },
        body: { deviceIds },
        headers: etag ? { 'If-Match': etag } : {},
      })
      if (!data) throw new CampaignError(response.status, error)
      return { result: data, etag: response.headers.get('ETag') }
    },
    onSuccess: ({ result, etag }) => {
      queryClient.setQueryData<StoredDeployment>(detailKey(id), { deployment: result, etag })
      // Devices move between campaigns and get a new desired state.
      return Promise.all([
        queryClient.invalidateQueries({ queryKey: ['campaigns'] }),
        // Other deployments of the campaign carry its ETag, which has changed.
        queryClient.invalidateQueries({ queryKey: ['deployments'] }),
        queryClient.invalidateQueries({ queryKey: ['devices'] }),
      ])
    },
  })
}
