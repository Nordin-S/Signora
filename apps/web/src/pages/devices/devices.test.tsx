import { screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'

import type { Me } from '@/lib/session'
import { owner, renderApp } from '@/test/render'

import type { DeviceDetail, DeviceListItem } from './deviceApi'

const id = '0193a1c2-0000-7000-8000-000000000010'

function listItem(overrides: Partial<DeviceListItem> = {}): DeviceListItem {
  return {
    id,
    name: 'Entrance TV',
    location: 'Stockholm Office',
    status: 'online',
    lastSeenAt: new Date().toISOString(),
    activatedAt: '2026-11-01T08:12:00.000Z',
    revokedAt: null,
    display: { rotation: 0, resolutionOverride: null, defaultFit: null, effective: { width: 1920, height: 1080 } },
    reported: null,
    health: null,
    player: { version: '1.0.0', updateState: null },
    desired: null,
    hasPendingAssignment: false,
    createdAt: '2026-11-01T08:00:00.000Z',
    ...overrides,
  }
}

function detail(overrides: Partial<DeviceDetail> = {}): DeviceDetail {
  return {
    ...listItem(),
    display: { ...listItem().display, detected: null },
    reported: null,
    health: null,
    player: null,
    inventory: null,
    campaign: null,
    desired: null,
    pendingAssignment: null,
    ...overrides,
  }
}

type Handler = (request: Request) => Response | Promise<Response>

function json(body: unknown, status = 200, headers: Record<string, string> = {}) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json', ...headers } })
}

/** Answers `/api/v1/me` as `me` and the routes in `handlers` ("GET /api/v1/devices"); 404 otherwise. */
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

/** What TanStack Query treats as the window regaining focus (it listens for visibilitychange). */
function refocus() {
  window.dispatchEvent(new Event('visibilitychange'))
}

const asRole = (role: Me['role']): Me => ({ ...owner, role })

describe('device list', () => {
  it('shows each device as a card and a table row, with its status', async () => {
    stubApi({ 'GET /api/v1/devices': () => json({ items: [listItem()], nextCursor: null }) })
    renderApp('/devices')

    // jsdom ignores media queries: both the phone cards and the desktop table are rendered.
    const links = await screen.findAllByRole('link', { name: /Entrance TV/ })
    expect(links).toHaveLength(2)
    expect(links[0]).toHaveAttribute('href', `/devices/${id}`)
    expect(screen.getByRole('table')).toBeInTheDocument()
    expect(screen.getAllByText('Online')).not.toHaveLength(0)
  })

  it('flags a device whose player update failed', async () => {
    const failed = { pendingVersion: null, failedVersion: '1.2.0', failedAt: '2026-12-01T09:00:00.000Z' }
    stubApi({
      'GET /api/v1/devices': () =>
        json({
          items: [
            listItem({ id: 'a', name: 'Failing TV', player: { version: '1.1.0', updateState: failed } }),
            listItem({ id: 'b', name: 'Fine TV' }),
          ],
          nextCursor: null,
        }),
    })
    renderApp('/devices')

    await screen.findAllByRole('link', { name: /Failing TV/ })
    // A card and a table row.
    expect(screen.getAllByText('Update failed')).toHaveLength(2)
  })

  it('says whether a device with a deployment is in sync', async () => {
    const desired = (status: 'active' | 'downloading'): NonNullable<DeviceListItem['desired']> => ({
      deploymentId: 'd',
      deploymentVersion: 2,
      campaign: { id: 'c', name: 'Reception' },
      playlist: null,
      manifestHash: 'sha256:aa',
      assignedAt: '2026-11-01T08:00:00.000Z',
      status,
      error: null,
    })
    const reported = (inSync: boolean | null): NonNullable<DeviceListItem['reported']> => ({
      playerStatus: 'playing',
      deploymentId: null,
      manifestHash: null,
      inSync,
      lastSyncAt: null,
      clockSynced: true,
    })
    stubApi({
      'GET /api/v1/devices': () =>
        json({
          items: [
            listItem({ id: 'a', name: 'Synced TV', desired: desired('active'), reported: reported(true) }),
            listItem({ id: 'b', name: 'Behind TV', desired: desired('downloading'), reported: reported(false) }),
            listItem({ id: 'c', name: 'Empty TV' }),
            listItem({ id: 'd', name: 'Waiting TV', desired: desired('active'), reported: reported(true), hasPendingAssignment: true }),
          ],
          nextCursor: null,
        }),
    })
    renderApp('/devices')

    await screen.findAllByRole('link', { name: /Synced TV/ })
    // Cards and table rows both render under jsdom.
    expect(screen.getAllByText('In sync')).toHaveLength(2)
    expect(screen.getAllByText('Preparing new content')).toHaveLength(2)
    expect(screen.getAllByText('Out of sync')).toHaveLength(2)
    expect(screen.getAllByText('Downloading')).toHaveLength(2)
  })

  it('sends the filters from the URL to the API', async () => {
    const fetchMock = stubApi({ 'GET /api/v1/devices': () => json({ items: [], nextCursor: null }) })
    renderApp('/devices?q=entr&status=offline&location=Stockholm%20Office')

    expect(await screen.findByText('No devices match these filters.')).toBeInTheDocument()
    const url = new URL(fetchMock.mock.calls.map(([r]) => r.url).find((u) => u.includes('/api/v1/devices'))!)
    expect(url.searchParams.get('q')).toBe('entr')
    expect(url.searchParams.getAll('status')).toEqual(['offline'])
    expect(url.searchParams.get('location')).toBe('Stockholm Office')
    expect(screen.getByLabelText('Status')).toHaveValue('offline')
  })

  it('shows a status list from the URL as several statuses', async () => {
    stubApi({ 'GET /api/v1/devices': () => json({ items: [listItem()], nextCursor: null }) })
    renderApp('/devices?status=online,degraded')

    await screen.findAllByRole('link', { name: /Entrance TV/ })
    const select = screen.getByLabelText('Status')
    expect(select).toHaveValue('online,degraded')
    expect(within(select).getByRole('option', { selected: true })).toHaveTextContent('Several statuses')
  })

  it('keeps the loaded list when a refresh fails', async () => {
    let calls = 0
    stubApi({
      'GET /api/v1/devices': () => (++calls === 1 ? json({ items: [listItem()], nextCursor: null }) : new Response(null, { status: 503 })),
    })
    renderApp('/devices')
    await screen.findAllByRole('link', { name: /Entrance TV/ })

    refocus()

    expect(await screen.findByText('Could not refresh. This may be out of date.')).toBeInTheDocument()
    expect(screen.getAllByRole('link', { name: /Entrance TV/ })).toHaveLength(2)
  })

  it('changes the status filter', async () => {
    const fetchMock = stubApi({ 'GET /api/v1/devices': () => json({ items: [listItem()], nextCursor: null }) })
    const router = renderApp('/devices')
    await screen.findAllByRole('link', { name: /Entrance TV/ })

    await userEvent.selectOptions(screen.getByLabelText('Status'), 'revoked')

    expect(router.state.location.search).toBe('?status=revoked')
    await vi.waitFor(() =>
      expect(fetchMock.mock.calls.some(([r]) => new URL(r.url).searchParams.get('status') === 'revoked')).toBe(true),
    )
  })

  it('loads the next page with the cursor', async () => {
    const fetchMock = stubApi({
      'GET /api/v1/devices': (request) =>
        new URL(request.url).searchParams.get('cursor') === 'c2'
          ? json({ items: [listItem({ id: `${id.slice(0, -1)}1`, name: 'Second TV' })], nextCursor: null })
          : json({ items: [listItem()], nextCursor: 'c2' }),
    })
    renderApp('/devices')

    await userEvent.click(await screen.findByRole('button', { name: 'Load more' }))

    expect(await screen.findAllByRole('link', { name: /Second TV/ })).toHaveLength(2)
    expect(screen.queryByRole('button', { name: 'Load more' })).not.toBeInTheDocument()
    expect(fetchMock.mock.calls.some(([r]) => new URL(r.url).searchParams.get('cursor') === 'c2')).toBe(true)
  })

  it.each(['viewer', 'editor'] as const)('offers no create action to a %s', async (role) => {
    stubApi({ 'GET /api/v1/devices': () => json({ items: [listItem()], nextCursor: null }) }, asRole(role))
    renderApp('/devices')
    await screen.findAllByRole('link', { name: /Entrance TV/ })

    expect(screen.queryByRole('link', { name: 'New device' })).not.toBeInTheDocument()
  })

  it('offers the create action to an administrator', async () => {
    stubApi({ 'GET /api/v1/devices': () => json({ items: [listItem()], nextCursor: null }) }, asRole('administrator'))
    renderApp('/devices')

    expect(await screen.findByRole('link', { name: 'New device' })).toHaveAttribute('href', '/devices/new')
  })
})

describe('device detail', () => {
  it('says a device that never checked in is not seen yet', async () => {
    stubApi({ [`GET /api/v1/devices/${id}`]: () => json(detail({ status: 'pending', lastSeenAt: null, activatedAt: null })) })
    renderApp(`/devices/${id}`)

    expect(await screen.findByRole('heading', { level: 1, name: 'Entrance TV' })).toBeInTheDocument()
    expect(screen.getByText('Not seen yet')).toBeInTheDocument()
    expect(screen.queryByRole('heading', { name: 'Health' })).not.toBeInTheDocument()
    expect(screen.queryByRole('heading', { name: 'Inventory' })).not.toBeInTheDocument()
  })

  it('says a device revoked before pairing was never paired', async () => {
    stubApi({
      [`GET /api/v1/devices/${id}`]: () =>
        json(detail({ status: 'revoked', lastSeenAt: null, activatedAt: null, revokedAt: '2026-11-02T08:00:00.000Z' })),
    })
    renderApp(`/devices/${id}`)

    expect(await screen.findByText(/has not been paired with a screen yet/)).toBeInTheDocument()
  })

  it('keeps the loaded device when a refresh fails', async () => {
    let calls = 0
    stubApi({
      [`GET /api/v1/devices/${id}`]: () => (++calls === 1 ? json(detail()) : new Response(null, { status: 503 })),
    })
    renderApp(`/devices/${id}`)
    await screen.findByRole('heading', { level: 1, name: 'Entrance TV' })

    refocus()

    expect(await screen.findByText('Could not refresh. This may be out of date.')).toBeInTheDocument()
    expect(screen.getByRole('heading', { level: 1, name: 'Entrance TV' })).toBeInTheDocument()
  })

  it('renders device-supplied text as text, never as markup (DEV-3)', async () => {
    const markup = '<img src=x onerror="alert(1)">'
    stubApi({
      [`GET /api/v1/devices/${id}`]: () =>
        json(
          detail({
            reported: { playerStatus: 'playing', deploymentId: null, manifestHash: null, inSync: null, lastSyncAt: null, clockSynced: true },
            health: {
              cpuPercent: 15,
              memoryPercent: 42,
              cpuTempC: 61.5,
              throttled: false,
              diskFreeBytes: 12e9,
              diskTotalBytes: 27e9,
              uptimeSeconds: 86_400,
            },
            player: { version: `1.0.0${markup}`, updateState: null },
            inventory: {
              model: `<b>Pi</b>`,
              serial: null,
              os: null,
              kernel: null,
              rendererVersion: null,
              mpvVersion: null,
              network: [{ name: 'wlan0', mac: null, ipv4: null, wifiSsid: markup, signalDbm: -50 }],
              edid: { manufacturer: markup, model: null, serial: null, preferredMode: null },
              modes: null,
            },
          }),
        ),
    })
    renderApp(`/devices/${id}`)

    const inventory = await screen.findByRole('region', { name: 'Inventory' })
    expect(within(inventory).getByText('<b>Pi</b>')).toBeInTheDocument()
    expect(within(inventory).getByText(new RegExp(`Wi-Fi “${markup.replace(/[()]/g, '\\$&')}”`))).toBeInTheDocument()
    expect(within(inventory).getByText(markup)).toBeInTheDocument()
    expect(screen.getByText(`1.0.0${markup}`)).toBeInTheDocument()
    expect(document.querySelector('main img, main b')).toBeNull()
    expect(screen.getByRole('region', { name: 'Health' })).toHaveTextContent('12.0 GB free of 27.0 GB')
  })

  it.each(['viewer', 'editor'] as const)('offers no edit action to a %s', async (role) => {
    stubApi({ [`GET /api/v1/devices/${id}`]: () => json(detail()) }, asRole(role))
    renderApp(`/devices/${id}`)
    await screen.findByRole('heading', { level: 1, name: 'Entrance TV' })

    expect(screen.queryByRole('link', { name: 'Edit' })).not.toBeInTheDocument()
  })

  it('shows not found for an unknown device', async () => {
    stubApi({})
    renderApp(`/devices/${id}`)

    expect(await screen.findByRole('heading', { level: 1, name: 'Device not found' })).toBeInTheDocument()
  })
})

describe('create and edit', () => {
  it('creates a pending device and opens it', async () => {
    let body: unknown
    stubApi({
      'POST /api/v1/devices': async (request) => {
        body = await request.json()
        return json(detail({ status: 'pending', name: 'Lobby TV', location: null }), 201)
      },
      [`GET /api/v1/devices/${id}`]: () => json(detail({ status: 'pending', name: 'Lobby TV', location: null })),
    })
    const router = renderApp('/devices/new')

    await userEvent.type(await screen.findByLabelText('Name'), '  Lobby TV ')
    await userEvent.selectOptions(screen.getByLabelText('Rotation'), '90')
    await userEvent.selectOptions(screen.getByLabelText('Default fit'), 'cover')
    await userEvent.click(screen.getByRole('button', { name: 'Create device' }))

    await vi.waitFor(() => expect(router.state.location.pathname).toBe(`/devices/${id}`))
    expect(body).toEqual({ name: 'Lobby TV', location: null, rotation: 90, defaultFit: 'cover', resolutionOverride: null })
  })

  it('shows the API validation messages by field', async () => {
    stubApi({
      'POST /api/v1/devices': () =>
        json({ status: 400, code: 'validation_failed', traceId: 't', errors: { name: ['Required, at most 100 characters.'] } }, 400),
    })
    renderApp('/devices/new')

    await userEvent.type(await screen.findByLabelText('Name'), 'x')
    await userEvent.click(screen.getByRole('button', { name: 'Create device' }))

    expect(await screen.findByText('Required, at most 100 characters.')).toBeInTheDocument()
    expect(screen.getByLabelText('Name')).toHaveAttribute('aria-invalid', 'true')
  })

  it('says so when a save fails with a 400 that names no field on the form', async () => {
    stubApi({
      'POST /api/v1/devices': () => json({ status: 400, code: 'antiforgery_failed', traceId: 't' }, 400),
    })
    renderApp('/devices/new')

    await userEvent.type(await screen.findByLabelText('Name'), 'Lobby TV')
    await userEvent.click(screen.getByRole('button', { name: 'Create device' }))

    expect(await screen.findByRole('alert')).toHaveTextContent('The device could not be saved.')
  })

  it('keeps what is typed in the edit form when the window regains focus', async () => {
    const fetchMock = stubApi({ [`GET /api/v1/devices/${id}`]: () => json(detail(), 200, { ETag: '"41"' }) })
    renderApp(`/devices/${id}/edit`)
    const input = await screen.findByLabelText('Name')
    await userEvent.clear(input)
    await userEvent.type(input, 'Half typed')
    const gets = () => fetchMock.mock.calls.filter(([r]) => r.url.includes(`/api/v1/devices/${id}`)).length
    const before = gets()

    refocus()
    await new Promise((resolve) => setTimeout(resolve, 50))

    expect(gets()).toBe(before)
    expect(screen.getByLabelText('Name')).toHaveValue('Half typed')
  })

  it('saves an edit with If-Match and returns to the device', async () => {
    let ifMatch: string | null = null
    let body: unknown
    let name = 'Entrance TV'
    stubApi({
      [`GET /api/v1/devices/${id}`]: () => json(detail({ name }), 200, { ETag: 'W/"41"' }),
      [`PATCH /api/v1/devices/${id}`]: async (request) => {
        ifMatch = request.headers.get('If-Match')
        body = await request.json()
        name = 'Exit TV'
        return json(detail({ name }), 200, { ETag: '"42"' })
      },
    })
    const router = renderApp(`/devices/${id}/edit`)

    const input = await screen.findByLabelText('Name')
    await userEvent.clear(input)
    await userEvent.type(input, 'Exit TV')
    await userEvent.click(screen.getByRole('button', { name: 'Save' }))

    await vi.waitFor(() => expect(router.state.location.pathname).toBe(`/devices/${id}`))
    expect(ifMatch).toBe('W/"41"')
    expect(body).toEqual({ name: 'Exit TV', location: 'Stockholm Office', rotation: 0, defaultFit: null })
    expect(await screen.findByRole('heading', { level: 1, name: 'Exit TV' })).toBeInTheDocument()
  })

  it('reports a concurrent change (412) and loads the latest version', async () => {
    let version = 41
    stubApi({
      [`GET /api/v1/devices/${id}`]: () =>
        json(detail({ name: version === 41 ? 'Entrance TV' : 'Renamed TV' }), 200, { ETag: `"${version}"` }),
      [`PATCH /api/v1/devices/${id}`]: () => {
        version = 42
        return json({ status: 412, code: 'precondition_failed', traceId: 't' }, 412)
      },
    })
    renderApp(`/devices/${id}/edit`)

    await userEvent.click(await screen.findByRole('button', { name: 'Save' }))
    expect(await screen.findByText('Someone else changed this device while you were editing it.')).toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'Load the latest version' }))

    expect(await screen.findByDisplayValue('Renamed TV')).toBeInTheDocument()
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it.each(['viewer', 'editor'] as const)('keeps a %s out of the create form', async (role) => {
    stubApi({}, asRole(role))
    renderApp('/devices/new')

    expect(await screen.findByRole('heading', { level: 1, name: 'Administrators only' })).toBeInTheDocument()
    expect(screen.queryByLabelText('Name')).not.toBeInTheDocument()
  })
})
