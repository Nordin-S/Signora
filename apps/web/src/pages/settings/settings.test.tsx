import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'

import type { Schemas } from '@/api/client'
import type { Me } from '@/lib/session'
import { owner, renderApp } from '@/test/render'

const imageId = '0193a1c2-0000-7000-8000-000000000030'

const organization: Schemas['OrganizationResponse'] = {
  id: owner.organization.id,
  name: 'Example AB',
  defaultFit: 'contain',
  defaultBackgroundColor: '#000000',
  fallbackAssetId: null,
}

const image: Schemas['MediaAssetDetail'] = {
  id: imageId,
  name: 'holding.jpg',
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
}

type Handler = (request: Request) => Response | Promise<Response>

function json(body: unknown, status = 200, headers: Record<string, string> = {}) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json', ...headers } })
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

/** A PATCH handler that echoes the body back and keeps what it received. */
function patchHandler() {
  const bodies: Record<string, unknown>[] = []
  const handler: Handler = async (request) => {
    const body = (await request.json()) as Record<string, unknown>
    bodies.push(body)
    return json({ ...organization, ...body }, 200, { ETag: '"8"' })
  }
  return { bodies, handler }
}

const getOrganization = (body = organization) => () => json(body, 200, { ETag: '"7"' })

describe('settings', () => {
  it('lets the owner change the settings and sends If-Match', async () => {
    const user = userEvent.setup()
    const patch = patchHandler()
    const fetchMock = stubApi({ 'GET /api/v1/organization': getOrganization(), 'PATCH /api/v1/organization': patch.handler })
    renderApp('/settings')

    const name = await screen.findByLabelText('Name')
    await user.clear(name)
    await user.type(name, 'Renamed AB')
    await user.selectOptions(screen.getByLabelText('Default fit'), 'cover')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(await screen.findByText('Saved.')).toBeInTheDocument()
    const request = fetchMock.mock.calls.map(([r]) => r).find((r) => r.method === 'PATCH')!
    expect(request.headers.get('If-Match')).toBe('"7"')
    expect(patch.bodies[0]).toEqual({
      name: 'Renamed AB',
      defaultFit: 'cover',
      defaultBackgroundColor: '#000000',
      fallbackAssetId: null,
    })
  })

  it('picks an image as the fallback and can remove it', async () => {
    const user = userEvent.setup()
    const patch = patchHandler()
    const fetchMock = stubApi({
      'GET /api/v1/organization': getOrganization(),
      'GET /api/v1/media': () => json({ items: [image], nextCursor: null }),
      'PATCH /api/v1/organization': patch.handler,
    })
    renderApp('/settings')

    await user.click(await screen.findByRole('button', { name: 'Choose image' }))
    await user.click(await screen.findByRole('button', { name: /holding\.jpg/ }))

    const media = fetchMock.mock.calls.map(([r]) => new URL(r.url)).find((u) => u.pathname === '/api/v1/media')!
    expect(media.searchParams.get('kind')).toBe('image')
    expect(screen.getByRole('button', { name: 'Change image' })).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Save' }))
    await screen.findByText('Saved.')
    expect(patch.bodies.at(-1)?.fallbackAssetId).toBe(imageId)

    await user.click(screen.getByRole('button', { name: 'Remove fallback' }))
    expect(screen.getByText('No fallback image.')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(patch.bodies).toHaveLength(2))
    expect(patch.bodies[1].fallbackAssetId).toBeNull()
  })

  it('shows the saved fallback by name', async () => {
    stubApi({
      'GET /api/v1/organization': getOrganization({ ...organization, fallbackAssetId: imageId }),
      [`GET /api/v1/media/${imageId}`]: () => json(image),
    })
    renderApp('/settings')

    expect(await screen.findByText('holding.jpg')).toBeInTheDocument()
  })

  it('shows API messages next to the fallback', async () => {
    const user = userEvent.setup()
    stubApi({
      'GET /api/v1/organization': getOrganization(),
      'PATCH /api/v1/organization': () =>
        json({ status: 400, code: 'validation_failed', errors: { fallbackAssetId: ['The media is not ready.'] } }, 400),
    })
    renderApp('/settings')

    await user.click(await screen.findByRole('button', { name: 'Save' }))

    expect(await screen.findByText('The media is not ready.')).toBeInTheDocument()
  })

  it('offers to load the latest version after a 412', async () => {
    const user = userEvent.setup()
    stubApi({
      'GET /api/v1/organization': getOrganization(),
      'PATCH /api/v1/organization': () => json({ status: 412, code: 'precondition_failed' }, 412),
    })
    renderApp('/settings')

    await user.click(await screen.findByRole('button', { name: 'Save' }))

    expect(await screen.findByText(/Someone else changed the settings/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled()
    expect(screen.getByRole('button', { name: 'Load the latest version' })).toBeInTheDocument()
  })

  it('is read-only for an administrator', async () => {
    stubApi({ 'GET /api/v1/organization': getOrganization() }, { ...owner, role: 'administrator' })
    renderApp('/settings')

    expect(await screen.findByLabelText('Name')).toBeDisabled()
    expect(screen.getByLabelText('Name')).toHaveValue('Example AB')
    expect(screen.queryByRole('button', { name: 'Save' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Choose image' })).not.toBeInTheDocument()
  })

  it('clears "Saved." on the next edit', async () => {
    const user = userEvent.setup()
    const patch = patchHandler()
    stubApi({ 'GET /api/v1/organization': getOrganization(), 'PATCH /api/v1/organization': patch.handler })
    renderApp('/settings')

    await user.click(await screen.findByRole('button', { name: 'Save' }))
    await screen.findByText('Saved.')
    await user.type(screen.getByLabelText('Name'), 'x')

    expect(screen.queryByText('Saved.')).not.toBeInTheDocument()
  })

  it('offers a retry when the settings cannot be loaded', async () => {
    stubApi({ 'GET /api/v1/organization': () => new Response(null, { status: 500 }) })
    renderApp('/settings')

    expect(await screen.findByRole('heading', { name: 'The settings could not be loaded' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Try again' })).toBeInTheDocument()
  })
})
