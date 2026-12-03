import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { render } from '@testing-library/react'
import { createMemoryRouter, RouterProvider } from 'react-router'
import { vi } from 'vitest'

import { routes } from '@/app/routes'
import type { Me } from '@/lib/session'

export const owner: Me = {
  user: { id: '0193a000-0000-7000-8000-000000000001', email: 'olga@example.com', displayName: 'Olga Owner', isPlatformAdmin: false },
  organization: { id: '0193a000-0000-7000-8000-000000000002', name: 'Example AB' },
  role: 'owner',
}

const emptyDashboard = {
  devices: { total: 0, online: 0, offline: 0, degraded: 0, pending: 0 },
  activeCampaigns: 0,
  mediaAssets: 0,
  recentDeployments: [],
  alerts: [],
  alertDeviceCount: 0,
}

/**
 * `GET /api/v1/me` answers with `me`, or with `status` when it is not 200. The home page, which
 * every test that opens `/` shows, gets an empty dashboard.
 */
export function stubMe(me: Me | null = owner, status = me ? 200 : 401) {
  const fetchMock = vi.fn(async (request: Request) => {
    const body = new URL(request.url).pathname === '/api/v1/dashboard' ? emptyDashboard : me
    return body && status === 200
      ? new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
      : new Response(null, { status })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

/** The app's routes at `path`, signed in as `owner` unless the test stubbed /me itself. */
export function renderApp(path: string) {
  if (!vi.isMockFunction(globalThis.fetch)) stubMe()
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const router = createMemoryRouter(routes, { initialEntries: [path] })
  render(
    <QueryClientProvider client={queryClient}>
      <RouterProvider router={router} />
    </QueryClientProvider>,
  )
  return router
}
