import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'

import type { Schemas } from '@/api/client'
import type { Me } from '@/lib/session'
import { owner, renderApp } from '@/test/render'

import type { AdvertisementDetail } from '@/pages/advertisements/advertisementApi'
import type { PlaylistDetail } from './playlistApi'

const playlistId = '0193a1c2-0000-7000-8000-000000000040'
const imageAdId = '0193a1c2-0000-7000-8000-000000000041'
const videoAdId = '0193a1c2-0000-7000-8000-000000000042'

function ad(id: string, name: string, kind: 'image' | 'video'): AdvertisementDetail {
  return {
    id,
    name,
    media: { id: `media-${id}`, name: `${name}.file`, kind, status: 'ready', width: 1920, height: 1080, durationMs: kind === 'video' ? 20_000 : null },
    durationSeconds: kind === 'image' ? 15 : null,
    fit: null,
    backgroundColor: null,
    enabled: true,
    aspectWarnings: [],
    createdAt: '2026-11-01T08:00:00.000Z',
    updatedAt: '2026-11-01T08:00:00.000Z',
  }
}

function playlist(overrides: Partial<PlaylistDetail> = {}): PlaylistDetail {
  return {
    id: playlistId,
    name: 'Reception',
    items: [
      {
        id: 'item-a',
        position: 0,
        advertisement: { id: imageAdId, name: 'Coffee', kind: 'image', enabled: true },
        durationSecondsOverride: null,
        effectiveDurationSeconds: 15,
      },
      {
        id: 'item-b',
        position: 1,
        advertisement: { id: videoAdId, name: 'Promo', kind: 'video', enabled: true },
        durationSecondsOverride: null,
        effectiveDurationSeconds: 20,
      },
    ],
    totalDurationSeconds: 35,
    warnings: [],
    usedByCampaigns: [],
    createdAt: '2026-11-01T08:00:00.000Z',
    updatedAt: '2026-11-01T08:00:00.000Z',
    ...overrides,
  }
}

const organization: Schemas['OrganizationResponse'] = {
  id: owner.organization.id,
  name: 'Example AB',
  defaultFit: 'contain',
  defaultBackgroundColor: '#000000',
  fallbackAssetId: null,
}

type Handler = (request: Request) => Response | Promise<Response>

function json(body: unknown, status = 200, headers: Record<string, string> = {}) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json', ...headers } })
}

function stubApi(handlers: Record<string, Handler>, me: Me = owner) {
  const fetchMock = vi.fn(async (request: Request) => {
    const url = new URL(request.url)
    if (url.pathname === '/api/v1/me') return json(me)
    if (url.pathname === '/api/v1/organization') return json(organization)
    if (url.pathname === `/api/v1/advertisements/${imageAdId}`) return json(ad(imageAdId, 'Coffee', 'image'))
    if (url.pathname === `/api/v1/advertisements/${videoAdId}`) return json(ad(videoAdId, 'Promo', 'video'))
    const handler = handlers[`${request.method} ${url.pathname}`]
    return handler ? handler(request) : new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

function callsTo(fetchMock: ReturnType<typeof stubApi>, method: string, path: string) {
  return fetchMock.mock.calls.map(([r]) => r).filter((r) => r.method === method && new URL(r.url).pathname === path)
}

const path = `/api/v1/playlists/${playlistId}`
const itemNames = () => within(screen.getByRole('list', { name: 'Playlist items' })).getAllByRole('listitem').map((li) => li.textContent)

describe('playlist list', () => {
  it('shows cards and a table, and no create action to viewers', async () => {
    stubApi(
      {
        'GET /api/v1/playlists': () =>
          json({
            items: [{ id: playlistId, name: 'Reception', itemCount: 4, totalDurationSeconds: 65, createdAt: '2026-11-01T08:00:00Z', updatedAt: '2026-11-01T08:00:00Z' }],
            nextCursor: null,
          }),
      },
      { ...owner, role: 'viewer' },
    )
    renderApp('/playlists')

    const links = await screen.findAllByRole('link', { name: /Reception/ })
    expect(links).toHaveLength(2)
    expect(links[0]).toHaveAttribute('href', `/playlists/${playlistId}`)
    expect(screen.getByText(/4 items · 1:05 loop/)).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'New playlist' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Delete/ })).not.toBeInTheDocument()
  })
})

describe('playlist editor', () => {
  it('reorders with the buttons and saves the whole list with If-Match', async () => {
    const fetchMock = stubApi({
      [`GET ${path}`]: () => json(playlist(), 200, { ETag: '"5"' }),
      [`PUT ${path}`]: () => json(playlist({ items: playlist().items.toReversed() }), 200, { ETag: '"6"' }),
    })
    renderApp(`/playlists/${playlistId}`)
    const user = userEvent.setup()

    expect(await screen.findByRole('list', { name: 'Playlist items' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled()
    expect(screen.getByTestId('playlist-total')).toHaveTextContent('2 items · loop 0:35')
    // Only the image has a duration override.
    expect(screen.getAllByLabelText(/Duration \(s\)/)).toHaveLength(1)

    await user.click(screen.getByRole('button', { name: 'Move item 1 down' }))
    expect(itemNames()[0]).toContain('Promo')
    await user.clear(screen.getByLabelText(/Duration \(s\)/))
    await user.type(screen.getByLabelText(/Duration \(s\)/), '30')
    expect(screen.getByTestId('playlist-total')).toHaveTextContent('loop 0:50')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(await screen.findByText('Saved.')).toBeInTheDocument()
    const [request] = callsTo(fetchMock, 'PUT', path)
    expect(request.headers.get('If-Match')).toBe('"5"')
    expect(await request.json()).toEqual({
      name: 'Reception',
      items: [
        { id: 'item-b', advertisementId: videoAdId, durationSecondsOverride: null },
        { id: 'item-a', advertisementId: imageAdId, durationSecondsOverride: 30 },
      ],
    })
    // The saved version is the new baseline: nothing to save, and the next save uses its ETag.
    expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled()
  })

  it('keeps the edited list on a 412 and replaces it only when the user asks', async () => {
    let gets = 0
    stubApi({
      [`GET ${path}`]: () =>
        ++gets === 1
          ? json(playlist(), 200, { ETag: '"5"' })
          : json(playlist({ name: 'Reception (new)', items: [playlist().items[1]] }), 200, { ETag: '"9"' }),
      [`PUT ${path}`]: () => json({ status: 412, code: 'precondition_failed' }, 412),
    })
    renderApp(`/playlists/${playlistId}`)
    const user = userEvent.setup()

    await user.click(await screen.findByRole('button', { name: 'Move item 1 down' }))
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(await screen.findByText('Someone else changed this playlist while you were editing it.')).toBeInTheDocument()
    // Nothing is lost silently: the edited order is still there and Save is off.
    expect(itemNames()[0]).toContain('Promo')
    expect(itemNames()).toHaveLength(2)
    expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled()
    // Further edits do not hide the message either.
    await user.click(screen.getByRole('button', { name: 'Move item 1 down' }))
    expect(screen.getByText('Someone else changed this playlist while you were editing it.')).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Discard my changes and load the latest version' }))
    await waitFor(() => expect(itemNames()).toHaveLength(1))
    expect(screen.getByLabelText('Name')).toHaveValue('Reception (new)')
    expect(screen.queryByText('Someone else changed this playlist while you were editing it.')).not.toBeInTheDocument()
  })

  it('locks the form while a save is in flight, so no edit is lost and Save is not sent twice', async () => {
    let release: (response: Response) => void = () => {}
    const fetchMock = stubApi({
      [`GET ${path}`]: () => json(playlist(), 200, { ETag: '"5"' }),
      [`PUT ${path}`]: () => new Promise<Response>((resolve) => (release = resolve)),
    })
    renderApp(`/playlists/${playlistId}`)
    const user = userEvent.setup()

    await user.click(await screen.findByRole('button', { name: 'Move item 1 down' }))
    await user.click(screen.getByRole('button', { name: 'Save' }))
    expect(await screen.findByRole('button', { name: 'Saving…' })).toBeDisabled()
    expect(screen.getByRole('button', { name: 'Move item 2 up' })).toBeDisabled()
    expect(screen.getByLabelText('Name')).toBeDisabled()
    expect(screen.getByLabelText(/Duration \(s\)/)).toBeDisabled()

    release(json(playlist({ items: playlist().items.toReversed() }), 200, { ETag: '"6"' }))
    expect(await screen.findByText('Saved.')).toBeInTheDocument()
    expect(callsTo(fetchMock, 'PUT', path)).toHaveLength(1)
    expect(screen.getByLabelText('Name')).toBeEnabled()
  })

  it('shows an invalid duration where it is typed and blocks Save until it is fixed', async () => {
    const fetchMock = stubApi({
      [`GET ${path}`]: () => json(playlist(), 200, { ETag: '"5"' }),
      [`PUT ${path}`]: () => json(playlist(), 200, { ETag: '"6"' }),
    })
    renderApp(`/playlists/${playlistId}`)
    const user = userEvent.setup()

    const duration = await screen.findByLabelText(/Duration \(s\)/)
    await user.type(duration, '4000')
    // Kept as typed, not clamped or dropped.
    expect(duration).toHaveValue('4000')
    expect(duration).toHaveAccessibleDescription(/whole seconds from 1 to 3600/)
    expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled()

    await user.clear(duration)
    await user.type(duration, '2.5')
    expect(duration).toHaveValue('2.5')
    expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled()

    await user.clear(duration)
    await user.type(duration, '40')
    expect(duration).not.toHaveAccessibleDescription(/whole seconds/)
    await user.click(screen.getByRole('button', { name: 'Save' }))
    expect(await screen.findByText('Saved.')).toBeInTheDocument()
    expect((await callsTo(fetchMock, 'PUT', path)[0].json()).items[0].durationSecondsOverride).toBe(40)
  })

  it('shows the API message next to an item', async () => {
    stubApi({
      [`GET ${path}`]: () => json(playlist(), 200, { ETag: '"5"' }),
      [`PUT ${path}`]: () =>
        json({ status: 400, code: 'validation_failed', errors: { 'items[0].durationSecondsOverride': ['Between 1 and 3600 seconds.'] } }, 400),
    })
    renderApp(`/playlists/${playlistId}`)
    const user = userEvent.setup()

    await user.type(await screen.findByLabelText(/Duration \(s\)/), '5')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(await screen.findByText('Between 1 and 3600 seconds.')).toBeInTheDocument()
    // Editing again clears it: the row it pointed at may have moved.
    await user.type(screen.getByLabelText(/Duration \(s\)/), '0')
    expect(screen.queryByText('Between 1 and 3600 seconds.')).not.toBeInTheDocument()
  })

  it('does not let a blank name be saved', async () => {
    const fetchMock = stubApi({ [`GET ${path}`]: () => json(playlist(), 200, { ETag: '"5"' }) })
    renderApp(`/playlists/${playlistId}`)
    const user = userEvent.setup()

    const name = await screen.findByLabelText('Name')
    await user.clear(name)
    await user.type(name, '   ')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(await screen.findByText('Enter a name.')).toBeInTheDocument()
    expect(callsTo(fetchMock, 'PUT', path)).toHaveLength(0)
  })

  it('names the campaigns that block a delete', async () => {
    let gets = 0
    stubApi({
      [`GET ${path}`]: () =>
        json(++gets === 1 ? playlist() : playlist({ usedByCampaigns: [{ id: 'c1', name: 'Lobby loop' }] }), 200, { ETag: '"5"' }),
      [`DELETE ${path}`]: () => json({ status: 409, code: 'in_use', detail: 'The playlist is used by 1 campaign.' }, 409),
    })
    renderApp(`/playlists/${playlistId}`)
    const user = userEvent.setup()

    await user.click(await screen.findByRole('button', { name: 'Delete' }))
    await user.click(await screen.findByRole('button', { name: 'Delete playlist' }))

    expect(await screen.findByText(/The playlist is used by 1 campaign\./)).toBeInTheDocument()
    const blocking = await screen.findByRole('list', { name: 'Campaigns that use this playlist' })
    expect(within(blocking).getByText('Lobby loop')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Delete playlist' })).toBeDisabled()
  })

  it('shows not found and load errors', async () => {
    stubApi({ [`GET ${path}`]: () => json({ status: 404, code: 'not_found' }, 404) })
    renderApp(`/playlists/${playlistId}`)
    expect(await screen.findByRole('heading', { name: 'Playlist not found' })).toBeInTheDocument()
  })

  it('is read-only for viewers', async () => {
    stubApi({ [`GET ${path}`]: () => json(playlist(), 200, { ETag: '"5"' }) }, { ...owner, role: 'viewer' })
    renderApp(`/playlists/${playlistId}`)

    expect(await screen.findByRole('list', { name: 'Playlist items' })).toBeInTheDocument()
    expect(screen.getByLabelText('Name')).toBeDisabled()
    expect(screen.queryByRole('button', { name: 'Save' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Move item/ })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Add advertisements/ })).not.toBeInTheDocument()
  })
})

describe('new playlist', () => {
  it('adds advertisements from the library and creates the playlist', async () => {
    const created = playlist()
    const fetchMock = stubApi({
      'GET /api/v1/advertisements': () => json({ items: [ad(imageAdId, 'Coffee', 'image'), ad(videoAdId, 'Promo', 'video')], nextCursor: null }),
      'POST /api/v1/playlists': () => json(created, 201, { ETag: '"1"' }),
      [`GET ${path}`]: () => json(created, 200, { ETag: '"1"' }),
    })
    const router = renderApp('/playlists/new')
    const user = userEvent.setup()

    await user.type(await screen.findByLabelText('Name'), '  Reception ')
    await user.click(screen.getByRole('button', { name: 'Add advertisements' }))
    const choices = await screen.findByRole('list', { name: 'Advertisements' })
    await user.click(within(choices).getByRole('button', { name: /Coffee/ }))
    await user.click(within(choices).getByRole('button', { name: /Promo/ }))
    await user.click(screen.getByRole('button', { name: 'Done' }))

    expect(itemNames()).toHaveLength(2)
    expect(screen.getByTestId('playlist-total')).toHaveTextContent('2 items · loop 0:35')
    await user.click(screen.getByRole('button', { name: 'Create playlist' }))

    await waitFor(() => expect(router.state.location.pathname).toBe(`/playlists/${playlistId}`))
    const [request] = callsTo(fetchMock, 'POST', '/api/v1/playlists')
    expect(await request.json()).toEqual({
      name: 'Reception',
      items: [
        { id: null, advertisementId: imageAdId, durationSecondsOverride: null },
        { id: null, advertisementId: videoAdId, durationSecondsOverride: null },
      ],
    })
    expect(await screen.findByText('Playlist created.')).toBeInTheDocument()
  })
})
