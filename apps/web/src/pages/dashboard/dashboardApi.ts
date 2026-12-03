import { useQuery } from '@tanstack/react-query'

import { api, ApiError, type Schemas } from '@/api/client'

/** The dashboard payload (api-spec.md §4.8). */
export type Dashboard = Schemas['DashboardResponse']
export type DashboardAlert = Schemas['DashboardAlert']

/** How often the dashboard asks again: devices check in every 30 s, so a faster poll shows nothing new. */
export const dashboardInterval = 30_000

/** `GET /api/v1/dashboard`, refetched while the page is open. */
export function useDashboard() {
  return useQuery({
    queryKey: ['dashboard'],
    refetchInterval: dashboardInterval,
    queryFn: async () => {
      const { data, response } = await api.GET('/api/v1/dashboard')
      if (!data) throw new ApiError(response.status)
      return data
    },
  })
}
