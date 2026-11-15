import { useQuery } from '@tanstack/react-query'

/** The four roles, lowest first (api-spec.md §3.1). */
export type Role = 'viewer' | 'editor' | 'administrator' | 'owner'

export const roleLabels: Record<Role, string> = {
  viewer: 'Viewer',
  editor: 'Editor',
  administrator: 'Administrator',
  owner: 'Owner',
}

/** `GET /api/v1/me` (api-spec.md §4.1). The typed client (#11) replaces this hand-written shape. */
export interface Me {
  user: { id: string; email: string; displayName: string | null; isPlatformAdmin: boolean }
  organization: { id: string; name: string }
  role: Role
}

/** A non-2xx API response. `status` is what the query retry policy in main.tsx looks at. */
export class ApiError extends Error {
  readonly status: number

  constructor(status: number) {
    super(`API request failed with ${status}`)
    this.name = 'ApiError'
    this.status = status
  }
}

/** Also sets the `XSRF-TOKEN` cookie that unsafe requests and logout echo back. */
async function fetchMe(): Promise<Me> {
  const response = await fetch('/api/v1/me', { headers: { Accept: 'application/json' } })
  if (!response.ok) throw new ApiError(response.status)
  return (await response.json()) as Me
}

export function useMe() {
  return useQuery({ queryKey: ['me'], queryFn: fetchMe })
}

/** Where a signed-out request goes. Only a local path survives the API's returnUrl check. */
export function loginUrl(returnUrl: string) {
  return `/auth/login?returnUrl=${encodeURIComponent(returnUrl)}`
}

/** The antiforgery request token (api-spec.md §3), readable by design. */
export function xsrfToken() {
  const prefix = 'XSRF-TOKEN='
  const cookie = document.cookie.split('; ').find((c) => c.startsWith(prefix))
  return cookie ? decodeURIComponent(cookie.slice(prefix.length)) : ''
}

/** Full-page navigation, behind an object so tests can observe it (jsdom cannot navigate). */
export const browser = {
  navigate(url: string) {
    window.location.assign(url)
  },
}
