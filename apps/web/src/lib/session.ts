import { useQuery } from '@tanstack/react-query'

import { api, ApiError, type Schemas } from '@/api/client'

/** The four roles, lowest first (api-spec.md §3.1). */
export type Role = Schemas['Role']

export const roleLabels: Record<Role, string> = {
  viewer: 'Viewer',
  editor: 'Editor',
  administrator: 'Administrator',
  owner: 'Owner',
}

const roleRank: Record<Role, number> = { viewer: 0, editor: 1, administrator: 2, owner: 3 }

/** Roles are cumulative (api-spec.md §3.1): true when `role` is `min` or above. */
export function hasRole(role: Role, min: Role) {
  return roleRank[role] >= roleRank[min]
}

/** `GET /api/v1/me` (api-spec.md §4.1). */
export type Me = Schemas['MeResponse']

/** Also sets the `XSRF-TOKEN` cookie that unsafe requests and logout echo back. */
async function fetchMe(): Promise<Me> {
  const { data, response } = await api.GET('/api/v1/me')
  if (!data) throw new ApiError(response.status)
  return data
}

export function useMe() {
  return useQuery({ queryKey: ['me'], queryFn: fetchMe })
}

/** Where a signed-out request goes. Only a local path survives the API's returnUrl check. */
export function loginUrl(returnUrl: string, prompt?: 'select_account') {
  return `/auth/login?returnUrl=${encodeURIComponent(returnUrl)}${prompt ? `&prompt=${prompt}` : ''}`
}

/** Full-page navigation, behind an object so tests can observe it (jsdom cannot navigate). */
export const browser = {
  navigate(url: string) {
    window.location.assign(url)
  },
}
