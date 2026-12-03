import { screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'

import type { Me } from '@/lib/session'
import { owner, renderApp } from '@/test/render'

import { type DeploymentStatus, hasPending } from './deploymentApi'

const deploymentId = '0193a1c2-0000-7000-8000-000000000060'
const campaignId = '0193a1c2-0000-7000-8000-000000000050'
const deviceA = '0193a1c2-0000-7000-8000-0000000000a1'
const deviceB = '0193a1c2-0000-7000-8000-0000000000a2'
const hash = 'sha256:aaaa'
const timestamp = '2026-11-01T08:00:00.000Z'

const counts = { total: 2, preparing: 0, preparingFailed: 0, pending: 0, downloading: 0, staged: 0, active: 2, failed: 0, superseded: 0 }

function deployment(overrides: Partial<DeploymentStatus> = {}): DeploymentStatus {
  return {
    id: deploymentId,
    version: 3,
    campaign: { id: campaignId, name: 'Reception' },
    createdAt: timestamp,
    createdBy: { id: 'u', email: 'olga@example.com' },
    itemCount: 2,
    totalBytes: 48_000_000,
    summary: counts,
    devices: [
      {
        device: { id: deviceA, name: 'Entrance TV', status: 'online' },
        manifestHash: hash,
        status: 'active',
        lastStatus: null,
        progress: null,
        error: null,
        reportedManifestHash: hash,
        activatedAt: timestamp,
      },
      {
        device: { id: deviceB, name: 'Cafe TV', status: 'offline' },
        manifestHash: hash,
        status: 'failed',
        lastStatus: null,
        progress: { bytesDone: 12_000_000, bytesTotal: 48_000_000, filesDone: 2, filesTotal: 4 },
        error: { code: 'insufficient_storage', message: 'Disk is full' },
        reportedManifestHash: 'sha256:old',
        activatedAt: null,
      },
    ],
    ...overrides,
  }
}

type Handler = (request: Request) => Response | Promise<Response>

function json(body: unknown, status = 200, headers: Record<string, string> = {}) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json', ...headers } })
}

function problem(status: number, code: string) {
  return new Response(JSON.stringify({ status, code, traceId: 't' }), {
    status,
    headers: { 'Content-Type': 'application/problem+json' },
  })
}

function stubApi(handlers: Record<string, Handler>, me: Me = owner) {
  const fetchMock = vi.fn(async (request: Request) => {
    const url = new URL(request.url)
    if (url.pathname === '/api/v1/me') return json(me)
    const handler = handlers[`${request.method} ${url.pathname}`]
    return handler ? handler(request) : new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const path = `/api/v1/deployments/${deploymentId}`

describe('hasPending', () => {
  it('is true only while an online screen is on its way', () => {
    const base = deployment()
    const row = (status: string, device: string) => ({ ...base.devices[0]!, status: status as never, device: { ...base.devices[0]!.device, status: device as never } })
    expect(hasPending(deployment({ devices: [row('active', 'online')] }))).toBe(false)
    expect(hasPending(deployment({ devices: [row('downloading', 'online')] }))).toBe(true)
    expect(hasPending(deployment({ devices: [row('preparing', 'degraded')] }))).toBe(true)
    expect(hasPending(deployment({ devices: [row('downloading', 'offline')] }))).toBe(false)
    expect(hasPending(deployment({ devices: [row('failed', 'online')] }))).toBe(false)
  })
})

describe('deployment page', () => {
  it('shows the summary and, per screen, what it should play, its progress and error', async () => {
    stubApi({ [`GET ${path}`]: () => json(deployment(), 200, { ETag: '"7"' }) })
    renderApp(`/deployments/${deploymentId}`)

    expect(await screen.findByRole('heading', { level: 1, name: 'Reception, version 3' })).toBeInTheDocument()
    const summary = screen.getByRole('region', { name: 'Summary' })
    expect(within(summary).getByText('Screens').nextSibling).toHaveTextContent('2')
    expect(screen.getAllByText('Entrance TV').length).toBeGreaterThan(0)
    expect(screen.getAllByText('Playing this version').length).toBeGreaterThan(0)
    expect(screen.getAllByText('Playing another version').length).toBeGreaterThan(0)
    expect(screen.getAllByText('12 MB of 48 MB · 2 of 4 files').length).toBeGreaterThan(0)
    expect(screen.getAllByText('insufficient_storage: Disk is full').length).toBeGreaterThan(0)
  })

  it('shows "Preparing media" and renders an unknown status as it is', async () => {
    const base = deployment()
    stubApi({
      [`GET ${path}`]: () =>
        json(
          deployment({
            summary: { ...counts, preparing: 1, active: 0, total: 2 },
            devices: [
              { ...base.devices[0]!, status: 'preparing', manifestHash: null, reportedManifestHash: null },
              { ...base.devices[1]!, status: 'mystery' as never, error: null, progress: null },
            ],
          }),
        ),
    })
    renderApp(`/deployments/${deploymentId}`)

    expect((await screen.findAllByText('Preparing media')).length).toBeGreaterThan(0)
    expect(screen.getAllByText('mystery').length).toBeGreaterThan(0)
    expect(screen.getByText(/This page updates by itself/)).toBeInTheDocument()
  })

  it('says so when the deployment does not exist', async () => {
    stubApi({ [`GET ${path}`]: () => problem(404, 'not_found') })
    renderApp(`/deployments/${deploymentId}`)
    expect(await screen.findByRole('heading', { name: 'Deployment not found' })).toBeInTheDocument()
  })

  it('offers to retry when it cannot be loaded', async () => {
    stubApi({ [`GET ${path}`]: () => new Response(null, { status: 500 }) })
    renderApp(`/deployments/${deploymentId}`)
    expect(await screen.findByRole('button', { name: 'Try again' })).toBeInTheDocument()
  })

  it('hides redeploy from editors', async () => {
    stubApi({ [`GET ${path}`]: () => json(deployment(), 200, { ETag: '"7"' }) }, { ...owner, role: 'editor' })
    renderApp(`/deployments/${deploymentId}`)
    await screen.findByRole('heading', { level: 1, name: 'Reception, version 3' })
    expect(screen.queryByRole('button', { name: /again/ })).not.toBeInTheDocument()
  })
})

describe('redeploy', () => {
  it('confirms, sends If-Match with the campaign ETag and shows the skipped screens', async () => {
    const fetchMock = stubApi({
      [`GET ${path}`]: () => json(deployment(), 200, { ETag: '"7"' }),
      [`POST ${path}/redeploy`]: () =>
        json({ ...deployment(), skipped: [{ deviceId: deviceB, reason: 'device_revoked' }] }, 201, { ETag: '"8"' }),
    })
    renderApp(`/deployments/${deploymentId}`)
    const user = userEvent.setup()

    await user.click(await screen.findByRole('button', { name: 'Deploy version 3 again' }))
    const dialog = await screen.findByRole('alertdialog')
    expect(fetchMock.mock.calls.filter(([r]) => r.method === 'POST')).toHaveLength(0)
    await user.click(within(dialog).getByRole('button', { name: 'Deploy again' }))

    expect(await screen.findByText('Version 3 was assigned again.')).toBeInTheDocument()
    expect(screen.getByText('Cafe TV was skipped: Revoked')).toBeInTheDocument()
    const post = fetchMock.mock.calls.map(([r]) => r).find((r) => r.method === 'POST')!
    expect(post.headers.get('If-Match')).toBe('"7"')
    expect(await post.json()).toEqual({ deviceIds: null })
  })

  it('says clearly when a file was purged', async () => {
    stubApi({
      [`GET ${path}`]: () => json(deployment(), 200, { ETag: '"7"' }),
      [`POST ${path}/redeploy`]: () => problem(409, 'media_purged'),
    })
    renderApp(`/deployments/${deploymentId}`)
    const user = userEvent.setup()

    await user.click(await screen.findByRole('button', { name: 'Deploy version 3 again' }))
    await user.click(within(await screen.findByRole('alertdialog')).getByRole('button', { name: 'Deploy again' }))

    expect(await screen.findByText(/A file of this version is no longer stored/)).toBeInTheDocument()
  })

  it('offers the latest version after a 412', async () => {
    stubApi({
      [`GET ${path}`]: () => json(deployment(), 200, { ETag: '"7"' }),
      [`POST ${path}/redeploy`]: () => problem(412, 'precondition_failed'),
    })
    renderApp(`/deployments/${deploymentId}`)
    const user = userEvent.setup()

    await user.click(await screen.findByRole('button', { name: 'Deploy version 3 again' }))
    await user.click(within(await screen.findByRole('alertdialog')).getByRole('button', { name: 'Deploy again' }))

    expect(await screen.findByText('Someone changed this campaign after you opened this page.')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Load the latest version' })).toBeInTheDocument()
  })
})
