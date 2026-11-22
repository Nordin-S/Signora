import { fireEvent, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'

import type { Schemas } from '@/api/client'
import type { Me } from '@/lib/session'
import { owner, renderApp } from '@/test/render'

import type { AdvertisementDetail, AdvertisementListItem } from './advertisementApi'

const adId = '0193a1c2-0000-7000-8000-000000000020'
const imageId = '0193a1c2-0000-7000-8000-000000000030'
const videoId = '0193a1c2-0000-7000-8000-000000000031'

function asset(overrides: Partial<Schemas['MediaAssetDetail']> = {}): Schemas['MediaAssetDetail'] {
  return {
    id: imageId,
    name: 'summer.jpg',
    kind: 'image',
    mimeType: 'image/jpeg',
    sizeBytes: 1_000_000,
    width: 1920,
    height: 1080,
    durationMs: null,
    status: 'ready',
    failure: null,
    renditions: [],
    rotations: [],
    usedBy: { advertisements: 0 },
    createdAt: '2026-11-01T08:00:00.000Z',
    processedAt: '2026-11-01T08:01:00.000Z',
    ...overrides,
  }
}

const video = asset({ id: videoId, name: 'promo.mp4', kind: 'video', mimeType: 'video/mp4', durationMs: 20_000 })

function detail(overrides: Partial<AdvertisementDetail> = {}): AdvertisementDetail {
  return {
    id: adId,
    name: 'Summer Promotion',
    media: { id: imageId, name: 'summer.jpg', kind: 'image', status: 'ready', width: 1920, height: 1080, durationMs: null },
    durationSeconds: 15,
    fit: 'contain',
    backgroundColor: '#112233',
    enabled: true,
    aspectWarnings: [],
    createdAt: '2026-11-01T08:00:00.000Z',
    updatedAt: '2026-11-01T08:00:00.000Z',
    ...overrides,
  }
}

function listItem(overrides: Partial<AdvertisementListItem> = {}): AdvertisementListItem {
  const { aspectWarnings: _, ...rest } = detail()
  return { ...rest, ...overrides }
}

const organization: Schemas['OrganizationResponse'] = {
  id: owner.organization.id,
  name: 'Example AB',
  defaultFit: 'cover',
  defaultBackgroundColor: '#000000',
  fallbackAssetId: null,
}

type Handler = (request: Request) => Response | Promise<Response>

function json(body: unknown, status = 200, headers: Record<string, string> = {}) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json', ...headers } })
}

/** Answers `/me`, `/organization` and the routes in `handlers` ("GET /api/v1/advertisements"); 404 otherwise. */
function stubApi(handlers: Record<string, Handler>, me: Me = owner) {
  const fetchMock = vi.fn(async (request: Request) => {
    const url = new URL(request.url)
    if (url.pathname === '/api/v1/me') return json(me)
    if (url.pathname === '/api/v1/organization' && !handlers['GET /api/v1/organization']) return json(organization)
    const handler = handlers[`${request.method} ${url.pathname}`]
    return handler ? handler(request) : new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

function callsTo(fetchMock: ReturnType<typeof stubApi>, method: string, path: string) {
  return fetchMock.mock.calls.map(([r]) => r).filter((r) => r.method === method && new URL(r.url).pathname === path)
}

const asRole = (role: Me['role']): Me => ({ ...owner, role })

describe('advertisement list', () => {
  it('shows each ad as a card and a table row, and sends the filters', async () => {
    const fetchMock = stubApi({ 'GET /api/v1/advertisements': () => json({ items: [listItem()], nextCursor: null }) })
    renderApp('/advertisements?q=summer&kind=image&enabled=true')

    // jsdom ignores media queries: both the phone cards and the desktop table are rendered.
    const links = await screen.findAllByRole('link', { name: /Summer Promotion/ })
    expect(links).toHaveLength(2)
    expect(links[0]).toHaveAttribute('href', `/advertisements/${adId}`)
    expect(screen.getByRole('table')).toBeInTheDocument()
    expect(screen.getAllByText(/15 s/)).not.toHaveLength(0)

    const url = new URL(callsTo(fetchMock, 'GET', '/api/v1/advertisements')[0].url)
    expect(url.searchParams.get('q')).toBe('summer')
    expect(url.searchParams.get('kind')).toBe('image')
    expect(url.searchParams.get('enabled')).toBe('true')
  })

  it('ignores filter values from the URL that the filters do not offer', async () => {
    const fetchMock = stubApi({ 'GET /api/v1/advertisements': () => json({ items: [listItem()], nextCursor: null }) })
    renderApp('/advertisements?kind=audio&enabled=maybe')

    await screen.findAllByRole('link', { name: /Summer Promotion/ })
    const url = new URL(callsTo(fetchMock, 'GET', '/api/v1/advertisements')[0].url)
    expect(url.searchParams.has('kind')).toBe(false)
    expect(url.searchParams.has('enabled')).toBe(false)
    expect(screen.getByLabelText('Media')).toHaveValue('')
    expect(screen.getByLabelText('State')).toHaveValue('')
  })

  it('offers no create action to viewers', async () => {
    stubApi({ 'GET /api/v1/advertisements': () => json({ items: [], nextCursor: null }) }, asRole('viewer'))
    renderApp('/advertisements')

    expect(await screen.findByText('No advertisements yet.')).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: /New advertisement/ })).not.toBeInTheDocument()
  })
})

describe('new advertisement', () => {
  it('picks ready media, previews it and creates the ad', async () => {
    const created = detail({ name: 'Autumn', durationSeconds: 20, fit: null, backgroundColor: null })
    const fetchMock = stubApi({
      'GET /api/v1/media': () => json({ items: [asset(), video], nextCursor: null }),
      'POST /api/v1/advertisements': () => json(created, 201, { ETag: '"7"' }),
      [`GET /api/v1/advertisements/${adId}`]: () => json(created, 200, { ETag: '"7"' }),
    })
    const router = renderApp('/advertisements/new')
    const user = userEvent.setup()

    await user.type(await screen.findByLabelText('Name'), 'Autumn')
    await user.click(screen.getByRole('button', { name: 'Choose media' }))
    const choices = await screen.findByRole('list', { name: 'Ready media' })
    expect(new URL(callsTo(fetchMock, 'GET', '/api/v1/media')[0].url).searchParams.get('status')).toBe('ready')
    await user.click(within(choices).getByRole('button', { name: /summer\.jpg/ }))

    // The preview shows the rendition through the preview endpoint, with the inherited defaults.
    const image = screen.getByRole('img', { name: 'Image preview' })
    expect(image).toHaveAttribute('src', `/api/v1/media/${imageId}/preview`)
    const frame = screen.getByTestId('screen')
    expect(frame).toHaveAttribute('data-fit', 'cover')
    expect(frame).toHaveStyle({ backgroundColor: '#000000' })

    await user.click(screen.getByRole('button', { name: 'portrait' }))
    expect(frame).toHaveAttribute('data-orientation', 'portrait')

    const duration = screen.getByLabelText('Duration (seconds)')
    expect(duration).toHaveValue(10)
    await user.clear(duration)
    await user.type(duration, '20')
    await user.click(screen.getByRole('button', { name: 'Create advertisement' }))

    await waitFor(() => expect(router.state.location.pathname).toBe(`/advertisements/${adId}`))
    const [request] = callsTo(fetchMock, 'POST', '/api/v1/advertisements')
    expect(await request.json()).toEqual({
      name: 'Autumn',
      mediaAssetId: imageId,
      durationSeconds: 20,
      fit: null,
      backgroundColor: null,
      enabled: true,
    })
    expect(await screen.findByText('Advertisement created.')).toBeInTheDocument()
    // Cleared from the history entry, so a reload or back/forward does not announce it again.
    await waitFor(() => expect(router.state.location.state).toBeNull())
    expect(router.state.location.pathname).toBe(`/advertisements/${adId}`)
    expect(screen.getByText('Advertisement created.')).toBeInTheDocument()
  })

  it('says when the organization defaults could not be loaded', async () => {
    stubApi({
      'GET /api/v1/organization': () => new Response(null, { status: 503 }),
      'GET /api/v1/media': () => json({ items: [asset()], nextCursor: null }),
    })
    renderApp('/advertisements/new')
    const user = userEvent.setup()

    expect(
      await screen.findByText('The organization defaults could not be loaded; the preview assumes Contain on black.'),
    ).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'Organization default (unknown)' })).toBeInTheDocument()

    // Not inheriting anything, the preview no longer depends on them.
    await user.selectOptions(screen.getByLabelText('Fit'), 'contain')
    await user.selectOptions(screen.getByLabelText('Background'), 'custom')
    expect(screen.queryByText(/organization defaults could not be loaded/)).not.toBeInTheDocument()
  })

  it('gives a newly picked asset its own thumbnail after one failed', async () => {
    stubApi({
      [`GET /api/v1/advertisements/${adId}`]: () => json(detail()),
      'GET /api/v1/media': () => json({ items: [asset({ id: videoId, name: 'other.jpg' })], nextCursor: null }),
    })
    const container = document.body
    renderApp(`/advertisements/${adId}`)
    const user = userEvent.setup()

    await screen.findByLabelText('Name')
    const first = container.querySelector(`img[src="/api/v1/media/${imageId}/thumbnail"]`)!
    fireEvent.error(first)
    expect(container.querySelector(`img[src="/api/v1/media/${imageId}/thumbnail"]`)).toBeNull()

    await user.click(screen.getByRole('button', { name: 'Change media' }))
    await user.click(await screen.findByRole('button', { name: /other\.jpg/ }))
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(container.querySelector(`img[src="/api/v1/media/${videoId}/thumbnail"]`)).not.toBeNull()
  })

  it('hides the duration for a video and sends none', async () => {
    const fetchMock = stubApi({
      'GET /api/v1/media': () => json({ items: [video], nextCursor: null }),
      'POST /api/v1/advertisements': () => json(detail(), 201),
    })
    renderApp('/advertisements/new')
    const user = userEvent.setup()

    await user.type(await screen.findByLabelText('Name'), 'Promo')
    await user.click(screen.getByRole('button', { name: 'Choose media' }))
    await user.click(await screen.findByRole('button', { name: /promo\.mp4/ }))

    expect(screen.queryByLabelText('Duration (seconds)')).not.toBeInTheDocument()
    expect(screen.getByText('Videos play to the end (0:20).')).toBeInTheDocument()
    expect(screen.getByLabelText('Video preview')).toHaveAttribute('src', `/api/v1/media/${videoId}/preview`)

    await user.selectOptions(screen.getByLabelText('Fit'), 'stretch')
    await user.selectOptions(screen.getByLabelText('Background'), 'custom')
    await user.click(screen.getByRole('button', { name: 'Create advertisement' }))

    await waitFor(() => expect(callsTo(fetchMock, 'POST', '/api/v1/advertisements')).toHaveLength(1))
    const body = await callsTo(fetchMock, 'POST', '/api/v1/advertisements')[0].json()
    expect(body).toMatchObject({ durationSeconds: null, fit: 'stretch', backgroundColor: '#000000' })
  })

  it('asks for media before sending anything', async () => {
    const fetchMock = stubApi({})
    renderApp('/advertisements/new')
    const user = userEvent.setup()

    await user.type(await screen.findByLabelText('Name'), 'Autumn')
    await user.click(screen.getByRole('button', { name: 'Create advertisement' }))

    expect(screen.getByText('Choose the media to show.')).toBeInTheDocument()
    expect(callsTo(fetchMock, 'POST', '/api/v1/advertisements')).toHaveLength(0)
  })

  it('shows the API validation messages at their fields', async () => {
    stubApi({
      'GET /api/v1/media': () => json({ items: [asset()], nextCursor: null }),
      'POST /api/v1/advertisements': () =>
        json({ status: 400, code: 'validation_failed', errors: { mediaAssetId: ['The media is not ready.'] } }, 400),
    })
    renderApp('/advertisements/new')
    const user = userEvent.setup()

    await user.type(await screen.findByLabelText('Name'), 'Autumn')
    await user.click(screen.getByRole('button', { name: 'Choose media' }))
    await user.click(await screen.findByRole('button', { name: /summer\.jpg/ }))
    await user.click(screen.getByRole('button', { name: 'Create advertisement' }))

    expect(await screen.findByText('The media is not ready.')).toBeInTheDocument()
  })

  it('is for editors only', async () => {
    stubApi({}, asRole('viewer'))
    renderApp('/advertisements/new')
    expect(await screen.findByRole('heading', { name: 'Editors only' })).toBeInTheDocument()
  })
})

describe('advertisement editor', () => {
  it('shows the aspect warnings and the saved settings', async () => {
    stubApi({
      [`GET /api/v1/advertisements/${adId}`]: () =>
        json(detail({ aspectWarnings: [{ deviceCount: 3, screen: '1080x1920 (portrait)', media: '1920x1080 (landscape)' }] })),
    })
    renderApp(`/advertisements/${adId}`)

    expect(await screen.findByText('3 screens are 1080x1920 (portrait); the media is 1920x1080 (landscape).')).toBeInTheDocument()
    expect(screen.getByLabelText('Name')).toHaveValue('Summer Promotion')
    expect(screen.getByLabelText('Fit')).toHaveValue('contain')
    expect(screen.getByLabelText('Background color')).toHaveValue('#112233')
    expect(screen.getByTestId('screen')).toHaveStyle({ backgroundColor: '#112233' })
  })

  it('saves with If-Match and stays on the page', async () => {
    const fetchMock = stubApi({
      [`GET /api/v1/advertisements/${adId}`]: () => json(detail(), 200, { ETag: '"5"' }),
      [`PATCH /api/v1/advertisements/${adId}`]: () => json(detail({ durationSeconds: 30, enabled: false }), 200, { ETag: '"6"' }),
    })
    renderApp(`/advertisements/${adId}`)
    const user = userEvent.setup()

    const duration = await screen.findByLabelText('Duration (seconds)')
    await user.clear(duration)
    await user.type(duration, '30')
    await user.click(screen.getByLabelText('Enabled'))
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(await screen.findByText('Saved.')).toBeInTheDocument()
    const [request] = callsTo(fetchMock, 'PATCH', `/api/v1/advertisements/${adId}`)
    expect(request.headers.get('If-Match')).toBe('"5"')
    expect(await request.json()).toMatchObject({ durationSeconds: 30, enabled: false, backgroundColor: '#112233' })

    // The next save sends the version this one produced.
    await user.click(screen.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(callsTo(fetchMock, 'PATCH', `/api/v1/advertisements/${adId}`)).toHaveLength(2))
    expect(callsTo(fetchMock, 'PATCH', `/api/v1/advertisements/${adId}`)[1].headers.get('If-Match')).toBe('"6"')
  })

  it('titles the page with the saved name', async () => {
    stubApi({
      [`GET /api/v1/advertisements/${adId}`]: () => json(detail(), 200, { ETag: '"5"' }),
      [`PATCH /api/v1/advertisements/${adId}`]: () => json(detail({ name: 'Winter Sale' }), 200, { ETag: '"6"' }),
    })
    renderApp(`/advertisements/${adId}`)
    const user = userEvent.setup()

    const name = await screen.findByLabelText('Name')
    await user.clear(name)
    await user.type(name, 'Winter Sale')
    expect(screen.getByRole('heading', { level: 1 })).toHaveTextContent('Edit Summer Promotion')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(await screen.findByRole('heading', { level: 1, name: 'Edit Winter Sale' })).toBeInTheDocument()
  })

  it('starts a fresh form for another advertisement, also a cached one', async () => {
    const otherId = '0193a1c2-0000-7000-8000-000000000021'
    stubApi({
      [`GET /api/v1/advertisements/${adId}`]: () => json(detail()),
      [`GET /api/v1/advertisements/${otherId}`]: () => json(detail({ id: otherId, name: 'Winter Sale', durationSeconds: 40 })),
    })
    const router = renderApp(`/advertisements/${adId}`)
    expect(await screen.findByLabelText('Name')).toHaveValue('Summer Promotion')

    await router.navigate(`/advertisements/${otherId}`)
    await waitFor(() => expect(screen.getByLabelText('Name')).toHaveValue('Winter Sale'))

    // Back to the first, now cached: its own values, not the other's.
    await router.navigate(`/advertisements/${adId}`)
    await waitFor(() => expect(screen.getByLabelText('Name')).toHaveValue('Summer Promotion'))
    expect(screen.getByLabelText('Duration (seconds)')).toHaveValue(15)
  })

  it('shows not found when the latest version is gone', async () => {
    let gets = 0
    stubApi({
      [`GET /api/v1/advertisements/${adId}`]: () =>
        ++gets === 1 ? json(detail(), 200, { ETag: '"5"' }) : json({ status: 404, code: 'not_found' }, 404),
      [`PATCH /api/v1/advertisements/${adId}`]: () => json({ status: 412, code: 'precondition_failed' }, 412),
    })
    renderApp(`/advertisements/${adId}`)
    const user = userEvent.setup()

    await user.click(await screen.findByRole('button', { name: 'Save' }))
    await user.click(await screen.findByRole('button', { name: 'Load the latest version' }))

    expect(await screen.findByRole('heading', { name: 'Advertisement not found' })).toBeInTheDocument()
  })

  it('explains a save over a newer version', async () => {
    stubApi({
      [`GET /api/v1/advertisements/${adId}`]: () => json(detail(), 200, { ETag: '"5"' }),
      [`PATCH /api/v1/advertisements/${adId}`]: () => json({ status: 412, code: 'precondition_failed' }, 412),
    })
    renderApp(`/advertisements/${adId}`)
    const user = userEvent.setup()

    await user.click(await screen.findByRole('button', { name: 'Save' }))
    expect(await screen.findByText('Someone else changed this advertisement while you were editing it.')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled()
  })

  it('shows the in_use message when a playlist blocks the delete', async () => {
    const fetchMock = stubApi({
      [`GET /api/v1/advertisements/${adId}`]: () => json(detail(), 200, { ETag: '"5"' }),
      [`DELETE /api/v1/advertisements/${adId}`]: () =>
        json({ status: 409, code: 'in_use', detail: 'Advertisement is used by 2 playlists.' }, 409),
    })
    renderApp(`/advertisements/${adId}`)
    const user = userEvent.setup()

    await user.click(await screen.findByRole('button', { name: 'Delete' }))
    await user.click(await screen.findByRole('button', { name: 'Delete advertisement' }))

    expect(
      await screen.findByText('Advertisement is used by 2 playlists. Remove it from its playlists first.'),
    ).toBeInTheDocument()
    expect(callsTo(fetchMock, 'DELETE', `/api/v1/advertisements/${adId}`)[0].headers.get('If-Match')).toBe('"5"')
  })

  it('deletes and returns to the list', async () => {
    stubApi({
      [`GET /api/v1/advertisements/${adId}`]: () => json(detail()),
      [`DELETE /api/v1/advertisements/${adId}`]: () => new Response(null, { status: 204 }),
      'GET /api/v1/advertisements': () => json({ items: [], nextCursor: null }),
    })
    const router = renderApp(`/advertisements/${adId}`)
    const user = userEvent.setup()

    await user.click(await screen.findByRole('button', { name: 'Delete' }))
    await user.click(await screen.findByRole('button', { name: 'Delete advertisement' }))

    await waitFor(() => expect(router.state.location.pathname).toBe('/advertisements'))
  })

  it('is read-only for viewers, with the preview', async () => {
    stubApi({ [`GET /api/v1/advertisements/${adId}`]: () => json(detail()) }, asRole('viewer'))
    renderApp(`/advertisements/${adId}`)

    expect(await screen.findByRole('heading', { level: 1, name: 'Summer Promotion' })).toBeInTheDocument()
    expect(screen.getByLabelText('Name')).toBeDisabled()
    expect(screen.queryByRole('button', { name: 'Save' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Delete' })).not.toBeInTheDocument()
    expect(screen.getByRole('img', { name: 'Image preview' })).toBeInTheDocument()
  })

  it('says when the ad does not exist', async () => {
    stubApi({})
    renderApp(`/advertisements/${adId}`)
    expect(await screen.findByRole('heading', { name: 'Advertisement not found' })).toBeInTheDocument()
  })
})
