import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'

import type { Me } from '@/lib/session'
import { owner, renderApp } from '@/test/render'

import type { CampaignDetail, DeployPreview } from './campaignApi'

const campaignId = '0193a1c2-0000-7000-8000-000000000050'
const playlistId = '0193a1c2-0000-7000-8000-000000000051'
const deviceA = '0193a1c2-0000-7000-8000-0000000000a1'
const deviceB = '0193a1c2-0000-7000-8000-0000000000a2'

const timestamp = '2026-11-01T08:00:00.000Z'

function campaign(overrides: Partial<CampaignDetail> = {}): CampaignDetail {
  return {
    id: campaignId,
    name: 'Reception',
    playlist: { id: playlistId, name: 'Lobby loop' },
    targets: [
      { id: deviceA, name: 'Entrance TV', location: 'Lobby', status: 'online' },
      { id: deviceB, name: 'Cafe TV', location: null, status: 'offline' },
    ],
    deployments: [],
    createdAt: timestamp,
    updatedAt: timestamp,
    ...overrides,
  }
}

function preview(overrides: Partial<DeployPreview> = {}): DeployPreview {
  return {
    playlist: { id: playlistId, name: 'Lobby loop', itemCount: 2, totalDurationSeconds: 35 },
    blocking: [],
    changes: [
      {
        device: { id: deviceA, name: 'Entrance TV', status: 'online' },
        currently: { campaign: 'Lunch', deploymentVersion: 2 },
        willPlay: { campaign: 'Reception', deploymentVersion: 5 },
        movesFromCampaign: { id: 'other', name: 'Lunch' },
        downloadBytesEstimate: 41_943_040,
        preparing: false,
      },
      {
        device: { id: deviceB, name: 'Cafe TV', status: 'offline' },
        currently: null,
        willPlay: { campaign: 'Reception', deploymentVersion: 5 },
        movesFromCampaign: null,
        downloadBytesEstimate: null,
        preparing: true,
      },
    ],
    skipped: [{ deviceId: 'gone', reason: 'device_revoked' }],
    ...overrides,
  }
}

type Handler = (request: Request) => Response | Promise<Response>

function json(body: unknown, status = 200, headers: Record<string, string> = {}) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json', ...headers } })
}

function problem(status: number, code: string, extra: object = {}) {
  return new Response(JSON.stringify({ status, code, traceId: 't', ...extra }), {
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

function callsTo(fetchMock: ReturnType<typeof stubApi>, method: string, path: string) {
  return fetchMock.mock.calls.map(([r]) => r).filter((r) => r.method === method && new URL(r.url).pathname === path)
}

const path = `/api/v1/campaigns/${campaignId}`
const emptyList = () => json({ items: [], nextCursor: null })

describe('campaign list', () => {
  it('shows cards and a table, and no create action to editors', async () => {
    stubApi(
      {
        'GET /api/v1/campaigns': () =>
          json({
            items: [
              {
                id: campaignId,
                name: 'Reception',
                playlist: { id: playlistId, name: 'Lobby loop' },
                targetCount: 2,
                latestDeployment: { id: 'd1', version: 3, itemCount: 2, totalBytes: 1, targetDeviceCount: 2, createdAt: timestamp },
                createdAt: timestamp,
                updatedAt: timestamp,
              },
            ],
            nextCursor: null,
          }),
      },
      { ...owner, role: 'editor' },
    )
    renderApp('/campaigns')

    const links = await screen.findAllByRole('link', { name: /Reception/ })
    expect(links).toHaveLength(2)
    expect(links[0]).toHaveAttribute('href', `/campaigns/${campaignId}`)
    expect(screen.getAllByText(/v3 · /).length).toBeGreaterThan(0)
    expect(screen.queryByRole('link', { name: 'New campaign' })).not.toBeInTheDocument()
  })

  it('offers to retry when the list cannot be loaded', async () => {
    stubApi({ 'GET /api/v1/campaigns': () => new Response(null, { status: 500 }) })
    renderApp('/campaigns')
    expect(await screen.findByText('The campaigns could not be loaded.')).toBeInTheDocument()
  })
})

describe('campaign detail', () => {
  it('hides write actions from viewers', async () => {
    stubApi({ [`GET ${path}`]: () => json(campaign(), 200, { ETag: '"1"' }) }, { ...owner, role: 'viewer' })
    renderApp(`/campaigns/${campaignId}`)

    expect(await screen.findByRole('heading', { level: 1, name: 'Reception' })).toBeInTheDocument()
    expect(screen.getByText('Entrance TV')).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'Deploy' })).not.toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'Edit' })).not.toBeInTheDocument()
  })

  it('says so when the campaign does not exist', async () => {
    stubApi({ [`GET ${path}`]: () => problem(404, 'not_found') })
    renderApp(`/campaigns/${campaignId}`)
    expect(await screen.findByRole('heading', { name: 'Campaign not found' })).toBeInTheDocument()
  })
})

describe('campaign form', () => {
  it('creates a campaign and shows which campaign a screen moves from', async () => {
    const created = campaign({ id: 'new-id', name: 'Lunch loop' })
    const fetchMock = stubApi({
      'GET /api/v1/playlists': () =>
        json({ items: [{ id: playlistId, name: 'Lobby loop', itemCount: 2, totalDurationSeconds: 35, createdAt: timestamp, updatedAt: timestamp }], nextCursor: null }),
      'GET /api/v1/devices': () =>
        json({
          items: [
            { id: deviceA, name: 'Entrance TV', location: 'Lobby', status: 'online' },
            { id: deviceB, name: 'Cafe TV', location: null, status: 'pending' },
          ],
          nextCursor: null,
        }),
      'GET /api/v1/campaigns': () =>
        json({
          items: [{ id: campaignId, name: 'Reception', playlist: { id: playlistId, name: 'Lobby loop' }, targetCount: 2, latestDeployment: null, createdAt: timestamp, updatedAt: timestamp }],
          nextCursor: null,
        }),
      [`GET ${path}`]: () => json(campaign(), 200, { ETag: '"1"' }),
      'POST /api/v1/campaigns': () => json(created, 201, { ETag: '"1"' }),
      'GET /api/v1/campaigns/new-id': () => json(created, 200, { ETag: '"1"' }),
    })
    renderApp('/campaigns/new')
    const user = userEvent.setup()

    await user.type(await screen.findByLabelText('Name'), 'Lunch loop')
    await screen.findByRole('option', { name: 'Lobby loop' })
    await user.selectOptions(screen.getByLabelText('Playlist'), 'Lobby loop')
    const screens = await screen.findByRole('list', { name: 'Screens' })
    await user.click(within(screens).getByRole('checkbox', { name: /Entrance TV/ }))
    expect(await within(screens).findByText('Moves from campaign Reception')).toBeInTheDocument()
    expect(within(screens).getByText('Not activated yet; a deploy skips it')).toBeInTheDocument()
    expect(screen.getByText('1 screen selected')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Create campaign' }))

    expect(await screen.findByRole('heading', { level: 1, name: 'Lunch loop' })).toBeInTheDocument()
    const [post] = callsTo(fetchMock, 'POST', '/api/v1/campaigns')
    expect(await post?.json()).toEqual({ name: 'Lunch loop', playlistId, deviceIds: [deviceA] })
  })

  it('asks for a name and a playlist before sending', async () => {
    const fetchMock = stubApi({ 'GET /api/v1/playlists': emptyList, 'GET /api/v1/devices': emptyList, 'GET /api/v1/campaigns': emptyList })
    renderApp('/campaigns/new')
    const user = userEvent.setup()

    await user.click(await screen.findByRole('button', { name: 'Create campaign' }))
    expect(screen.getByText('Enter a name.')).toBeInTheDocument()
    expect(screen.getByText('Choose a playlist.')).toBeInTheDocument()
    expect(callsTo(fetchMock, 'POST', '/api/v1/campaigns')).toHaveLength(0)
  })

  it('offers to load the latest version after a 412', async () => {
    stubApi({
      [`GET ${path}`]: () => json(campaign(), 200, { ETag: '"1"' }),
      [`PATCH ${path}`]: () => problem(412, 'precondition_failed'),
      'GET /api/v1/playlists': emptyList,
      'GET /api/v1/devices': emptyList,
      'GET /api/v1/campaigns': emptyList,
    })
    renderApp(`/campaigns/${campaignId}/edit`)
    const user = userEvent.setup()

    await user.type(await screen.findByLabelText('Name'), ' 2')
    await user.click(screen.getByRole('button', { name: 'Save' }))
    expect(await screen.findByText('Someone else changed this campaign while you were editing it.')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled()
  })

  it('is for administrators only', async () => {
    stubApi({}, { ...owner, role: 'editor' })
    renderApp('/campaigns/new')
    expect(await screen.findByRole('heading', { name: 'Administrators only' })).toBeInTheDocument()
  })
})

describe('deploy flow', () => {
  it('previews first, then deploys what it saw with If-Match', async () => {
    const fetchMock = stubApi({
      [`GET ${path}`]: () => json(campaign(), 200, { ETag: '"7"' }),
      [`POST ${path}/deploy-preview`]: () => json(preview()),
      [`POST ${path}/deploy`]: () =>
        json(
          { id: 'dep', version: 5, campaign: { id: campaignId, name: 'Reception' }, createdAt: timestamp, itemCount: 2, totalBytes: 1, assignedDeviceIds: [deviceA], preparingDeviceIds: [deviceB], skipped: [] },
          201,
          { ETag: '"8"', Location: '/api/v1/deployments/dep' },
        ),
    })
    renderApp(`/campaigns/${campaignId}/deploy`)
    const user = userEvent.setup()

    expect(await screen.findByRole('heading', { level: 2, name: '2 screens' })).toBeInTheDocument()
    expect(screen.getAllByText('Lunch v2').length).toBeGreaterThan(0)
    expect(screen.getAllByText('Reception v5').length).toBeGreaterThan(0)
    expect(screen.getAllByText('Preparing media').length).toBeGreaterThan(0)
    expect(screen.getAllByText('42 MB').length).toBeGreaterThan(0)
    expect(screen.getByText(/Skipped/)).toBeInTheDocument()
    expect(callsTo(fetchMock, 'POST', `${path}/deploy-preview`)[0]?.headers.get('If-Match')).toBe('"7"')
    expect(callsTo(fetchMock, 'POST', `${path}/deploy`)).toHaveLength(0)

    await user.click(screen.getByRole('button', { name: 'Deploy to 2 screens' }))

    expect(await screen.findByText(/Deployed as version 5\./)).toBeInTheDocument()
    expect(screen.getByText(/1 screen is waiting for media to be prepared/)).toBeInTheDocument()
    const [deploy] = callsTo(fetchMock, 'POST', `${path}/deploy`)
    expect(deploy?.headers.get('If-Match')).toBe('"7"')
    expect(await deploy?.json()).toEqual({ deviceIds: null })
  })

  it('lists what blocks a deploy, with links to fix it, and cannot confirm', async () => {
    const adId = '0193a1c2-0000-7000-8000-0000000000ad'
    stubApi({
      [`GET ${path}`]: () => json(campaign(), 200, { ETag: '"7"' }),
      [`POST ${path}/deploy-preview`]: () =>
        json(
          preview({
            changes: [],
            blocking: [
              { code: 'advertisement_disabled', advertisementId: adId, mediaAssetId: null },
              { code: 'no_devices', advertisementId: null, mediaAssetId: null },
            ],
          }),
        ),
    })
    renderApp(`/campaigns/${campaignId}/deploy`)

    expect(await screen.findByText('An advertisement in the playlist is disabled.')).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Open the advertisement' })).toHaveAttribute('href', `/advertisements/${adId}`)
    expect(screen.getByRole('link', { name: 'Choose screens' })).toHaveAttribute('href', `/campaigns/${campaignId}/edit`)
    expect(screen.getByRole('button', { name: /^Deploy to/ })).toBeDisabled()
  })

  it('shows the blockers of a 409 deploy_blocked and writes nothing', async () => {
    stubApi({
      [`GET ${path}`]: () => json(campaign(), 200, { ETag: '"7"' }),
      [`POST ${path}/deploy-preview`]: () => json(preview()),
      [`POST ${path}/deploy`]: () =>
        problem(409, 'deploy_blocked', { blocking: [{ code: 'advertisement_invalid', advertisementId: 'ad-1', mediaAssetId: null }] }),
    })
    renderApp(`/campaigns/${campaignId}/deploy`)
    const user = userEvent.setup()

    await user.click(await screen.findByRole('button', { name: 'Deploy to 2 screens' }))
    expect(await screen.findByText('An image advertisement has no duration.')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^Deploy to/ })).toBeDisabled()
  })

  it('reloads the campaign and previews again after a 412', async () => {
    let version = 7
    const fetchMock = stubApi({
      [`GET ${path}`]: () => json(campaign(), 200, { ETag: `"${version}"` }),
      [`POST ${path}/deploy-preview`]: (request) =>
        request.headers.get('If-Match') === '"7"' ? problem(412, 'precondition_failed') : json(preview()),
    })
    renderApp(`/campaigns/${campaignId}/deploy`)
    const user = userEvent.setup()

    expect(await screen.findByText('Someone changed this campaign after you opened this page.')).toBeInTheDocument()
    version = 8
    await user.click(screen.getByRole('button', { name: 'Load the latest version' }))
    expect(await screen.findByRole('heading', { level: 2, name: '2 screens' })).toBeInTheDocument()
    await waitFor(() =>
      expect(callsTo(fetchMock, 'POST', `${path}/deploy-preview`).some((r) => r.headers.get('If-Match') === '"8"')).toBe(true),
    )
  })

  it('is for administrators only, and says so for an unknown campaign', async () => {
    stubApi({}, { ...owner, role: 'viewer' })
    renderApp(`/campaigns/${campaignId}/deploy`)
    expect(await screen.findByRole('heading', { name: 'Administrators only' })).toBeInTheDocument()
  })

  it('says so when the campaign does not exist', async () => {
    stubApi({ [`GET ${path}`]: () => problem(404, 'not_found') })
    renderApp(`/campaigns/${campaignId}/deploy`)
    expect(await screen.findByRole('heading', { name: 'Campaign not found' })).toBeInTheDocument()
  })
})
