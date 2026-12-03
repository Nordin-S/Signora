import { screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'

import { owner, renderApp } from '@/test/render'

import type { Dashboard } from './dashboardApi'

const deploymentId = '0193a1c2-0000-7000-8000-000000000060'
const deviceId = '0193a1c2-0000-7000-8000-000000000010'
const counts = { total: 3, preparing: 0, preparingFailed: 0, pending: 0, downloading: 0, staged: 0, active: 2, failed: 1, superseded: 0 }

function dashboard(overrides: Partial<Dashboard> = {}): Dashboard {
  return {
    devices: { total: 4, online: 2, offline: 1, degraded: 1, pending: 0 },
    activeCampaigns: 2,
    mediaAssets: 7,
    recentDeployments: [
      { id: deploymentId, campaign: { id: 'c', name: 'Reception' }, version: 3, createdAt: '2026-11-01T08:00:00.000Z', summary: counts },
    ],
    alertDeviceCount: 2,
    alerts: [
      { type: 'device_offline', deviceId, deviceName: 'Lobby', code: null, since: '2026-11-01T08:00:00.000Z' },
      { type: 'sync_failed', deviceId: 'b', deviceName: 'Cafe', code: 'insufficient_storage', since: null },
    ],
    ...overrides,
  }
}

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
}

function stubApi(handler: () => Response) {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (request: Request) => {
      const url = new URL(request.url)
      if (url.pathname === '/api/v1/me') return json(owner)
      return url.pathname === '/api/v1/dashboard' ? handler() : new Response(null, { status: 404 })
    }),
  )
}

describe('dashboard', () => {
  it('shows the counts, the alerts and the recent deployments with links', async () => {
    stubApi(() => json(dashboard()))
    renderApp('/')

    await screen.findByRole('heading', { level: 1, name: 'Dashboard' })
    const offline = await screen.findByRole('link', { name: /Offline/ })
    expect(offline).toHaveAttribute('href', '/devices?status=offline')
    expect(within(offline).getByText('1')).toBeInTheDocument()
    expect(screen.getByRole('link', { name: /Active campaigns/ })).toHaveTextContent('2')
    expect(screen.getByRole('link', { name: /Media files/ })).toHaveTextContent('7')

    const lobby = screen.getByRole('link', { name: /Lobby is offline/ })
    expect(lobby).toHaveAttribute('href', `/devices/${deviceId}`)
    expect(screen.getByRole('link', { name: /Cafe could not get its content \(insufficient_storage\)/ })).toBeInTheDocument()

    const recent = screen.getByRole('link', { name: /Reception, version 3/ })
    expect(recent).toHaveAttribute('href', `/deployments/${deploymentId}`)
    expect(recent).toHaveTextContent('3 screens · 2 playing, 1 failed')
    expect(screen.queryByRole('link', { name: /more devices? with alerts/ })).not.toBeInTheDocument()
  })

  it('says how many more devices have alerts than are named', async () => {
    stubApi(() => json(dashboard({ alertDeviceCount: 102 })))
    renderApp('/')

    expect(await screen.findByRole('link', { name: 'and 100 more devices with alerts' })).toHaveAttribute('href', '/devices')
  })

  it('says so when nothing needs attention and nothing was deployed', async () => {
    stubApi(() => json(dashboard({ alerts: [], recentDeployments: [] })))
    renderApp('/')

    expect(await screen.findByText('Nothing needs attention.')).toBeInTheDocument()
    expect(screen.getByText('Nothing has been deployed yet.')).toBeInTheDocument()
  })

  it('renders device-supplied text as text, never as markup', async () => {
    const markup = '<img src=x onerror="alert(1)">'
    stubApi(() =>
      json(
        dashboard({
          alerts: [{ type: 'sync_failed', deviceId, deviceName: markup, code: markup, since: null }],
        }),
      ),
    )
    renderApp('/')

    expect(await screen.findByRole('link', { name: new RegExp('onerror', 'u') })).toBeInTheDocument()
    expect(document.querySelector('img[src="x"]')).toBeNull()
  })

  it('offers a retry when the dashboard cannot be loaded', async () => {
    let calls = 0
    stubApi(() => (++calls === 1 ? new Response(null, { status: 503 }) : json(dashboard())))
    renderApp('/')

    await userEvent.click(await screen.findByRole('button', { name: 'Try again' }))

    expect(await screen.findByRole('link', { name: /Lobby is offline/ })).toBeInTheDocument()
  })
})
