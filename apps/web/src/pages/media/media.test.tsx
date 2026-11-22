import { act, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import type { Me } from '@/lib/session'
import { owner, renderApp } from '@/test/render'

import { accept, formatSize } from './format'
import type { MediaAsset } from './mediaApi'
import { holdDropGuard, resetUploads } from './uploads'

const id = '0193a1c2-0000-7000-8000-000000000020'

function asset(overrides: Partial<MediaAsset> = {}): MediaAsset {
  return {
    id,
    name: 'summer.png',
    kind: 'image',
    mimeType: 'image/png',
    sizeBytes: 1_400_000,
    width: 1920,
    height: 1080,
    durationMs: null,
    status: 'ready',
    failure: null,
    renditions: [
      {
        profile: 'image_1080p',
        checksum: `sha256:${'a'.repeat(64)}`,
        sizeBytes: 800_000,
        mimeType: 'image/jpeg',
        width: 1920,
        height: 1080,
        durationMs: null,
      },
    ],
    rotations: [],
    usedBy: { advertisements: 0 },
    createdAt: '2026-11-20T10:00:00.000Z',
    processedAt: '2026-11-20T10:00:05.000Z',
    ...overrides,
  }
}

type Handler = (request: Request) => Response | Promise<Response>

function json(body: unknown, status = 200, headers: Record<string, string> = {}) {
  const type = status >= 400 ? 'application/problem+json' : 'application/json'
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': type, ...headers } })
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

const asRole = (role: Me['role']): Me => ({ ...owner, role })

/** A stand-in for the browser's XHR, which the upload uses for progress (jsdom cannot reach storage). */
class FakeXhr {
  static instances: FakeXhr[] = []
  method = ''
  url = ''
  headers: Record<string, string> = {}
  body: unknown = null
  status = 0
  aborted = false
  upload: { onprogress: ((event: ProgressEvent) => void) | null } = { onprogress: null }
  onload: (() => void) | null = null
  onerror: (() => void) | null = null
  onabort: (() => void) | null = null

  constructor() {
    FakeXhr.instances.push(this)
  }

  open(method: string, url: string) {
    this.method = method
    this.url = url
  }

  setRequestHeader(name: string, value: string) {
    this.headers[name] = value
  }

  send(body: unknown) {
    this.body = body
  }

  abort() {
    this.aborted = true
    this.onabort?.()
  }

  progress(loaded: number, total: number) {
    this.upload.onprogress?.({ loaded, total, lengthComputable: true } as ProgressEvent)
  }

  finish(status = 200) {
    this.status = status
    this.onload?.()
  }
}

const target = {
  method: 'PUT',
  url: 'http://localhost:9000/signora-media/originals/org/0193?X-Amz-Signature=x',
  headers: { 'Content-Type': 'image/png' },
  expiresAt: '2026-11-20T11:00:00.000Z',
}

beforeEach(() => {
  FakeXhr.instances = []
  vi.stubGlobal('XMLHttpRequest', FakeXhr)
})

afterEach(() => resetUploads())

async function pick(name: string, type: string, size = 2_000) {
  const input = await screen.findByLabelText('Upload media')
  await userEvent.upload(input, new File([new Uint8Array(size)], name, { type }), { applyAccept: false })
}

describe('media library', () => {
  it('shows each asset as a card and a table row, with its thumbnail and status', async () => {
    stubApi({ 'GET /api/v1/media': () => json({ items: [asset()], nextCursor: null }) })
    renderApp('/media')

    const links = await screen.findAllByRole('link', { name: /summer\.png/ })
    expect(links).toHaveLength(2)
    expect(links[0]).toHaveAttribute('href', `/media/${id}`)
    expect(screen.getByRole('table')).toBeInTheDocument()
    expect(screen.getAllByText('Ready')).not.toHaveLength(0)
    const thumbnails = document.querySelectorAll(`img[src="/api/v1/media/${id}/thumbnail"]`)
    expect(thumbnails).toHaveLength(2)
  })

  it('sends search, kind and status to the API', async () => {
    const fetchMock = stubApi({ 'GET /api/v1/media': () => json({ items: [], nextCursor: null }) })
    renderApp('/media?q=sum&kind=video&status=failed')

    expect(await screen.findByText('No media match these filters.')).toBeInTheDocument()
    const url = new URL(fetchMock.mock.calls.map(([r]) => r.url).find((u) => u.includes('/api/v1/media'))!)
    expect(url.searchParams.get('q')).toBe('sum')
    expect(url.searchParams.get('kind')).toBe('video')
    expect(url.searchParams.get('status')).toBe('failed')
    expect(screen.getByLabelText('Kind')).toHaveValue('video')
    expect(screen.getByLabelText('Status')).toHaveValue('failed')
  })

  it('offers no upload to a Viewer', async () => {
    stubApi({ 'GET /api/v1/media': () => json({ items: [asset()], nextCursor: null }) }, asRole('viewer'))
    renderApp('/media')

    await screen.findAllByRole('link', { name: /summer\.png/ })
    expect(screen.queryByLabelText('Upload media')).not.toBeInTheDocument()
  })
})

describe('uploads', () => {
  it('starts, PUTs straight to storage with progress, completes and follows processing', async () => {
    let polls = 0
    const fetchMock = stubApi({
      'GET /api/v1/media': () => json({ items: [], nextCursor: null }),
      'POST /api/v1/media/uploads': () => json({ asset: asset({ status: 'uploading', renditions: [] }), upload: target }, 201),
      [`POST /api/v1/media/${id}/complete`]: () => json(asset({ status: 'processing', renditions: [] })),
      [`GET /api/v1/media/${id}`]: () => json(++polls === 1 ? asset({ status: 'processing', renditions: [] }) : asset()),
    })
    renderApp('/media')
    await screen.findByText('No media yet. Upload an image or a video to start.')

    await pick('summer.png', 'image/png')

    const start = fetchMock.mock.calls.map(([r]) => r).find((r) => r.url.endsWith('/api/v1/media/uploads'))!
    expect(await start.clone().json()).toEqual({ filename: 'summer.png', mimeType: 'image/png', sizeBytes: 2_000 })
    await waitFor(() => expect(FakeXhr.instances).toHaveLength(1))
    const xhr = FakeXhr.instances[0]
    expect(xhr.method).toBe('PUT')
    expect(xhr.url).toBe(target.url)
    expect(xhr.headers).toEqual({ 'Content-Type': 'image/png' })

    act(() => xhr.progress(1_000, 2_000))
    expect(screen.getByRole('progressbar', { name: 'Uploading summer.png' })).toHaveAttribute('aria-valuenow', '50')
    expect(screen.getByText(`50 % of ${formatSize(2_000)}`)).toBeInTheDocument()

    act(() => xhr.finish())
    const row = screen.getByRole('listitem', { name: 'summer.png' })
    expect(await within(row).findByText('Processing')).toBeInTheDocument()
    expect(fetchMock.mock.calls.some(([r]) => r.url.endsWith(`/api/v1/media/${id}/complete`))).toBe(true)

    // Polled every 3 s while processing (api-spec.md §4.3).
    expect(await within(row).findByText('Ready', {}, { timeout: 5_000 })).toBeInTheDocument()
    expect(within(row).getByRole('link', { name: 'View asset' })).toHaveAttribute('href', `/media/${id}`)
  }, 10_000)

  it('explains an unsupported file type', async () => {
    stubApi({
      'GET /api/v1/media': () => json({ items: [], nextCursor: null }),
      'POST /api/v1/media/uploads': () => json({ code: 'unsupported_media_type', status: 400, traceId: 't' }, 400),
    })
    renderApp('/media')
    await pick('notes.pdf', 'application/pdf')

    expect(await screen.findByRole('alert')).toHaveTextContent(
      'This file type is not supported. Upload a JPEG, PNG or WebP image, or an MP4 or MOV video.',
    )
    expect(FakeXhr.instances).toHaveLength(0)
  })

  it('names the size limit of a file that is too large', async () => {
    stubApi({
      'GET /api/v1/media': () => json({ items: [], nextCursor: null }),
      'POST /api/v1/media/uploads': () =>
        json({ code: 'file_too_large', status: 400, traceId: 't', limit: 2_147_483_648 }, 400),
    })
    renderApp('/media')
    await pick('huge.mp4', 'video/mp4')

    expect(await screen.findByRole('alert')).toHaveTextContent('The file is larger than the upload limit of 2.1 GB.')
  })

  it('declares a MOV the browser gives no type for by its extension', async () => {
    const fetchMock = stubApi({
      'GET /api/v1/media': () => json({ items: [], nextCursor: null }),
      'POST /api/v1/media/uploads': () => json({ code: 'unsupported_media_type', status: 400, traceId: 't' }, 400),
    })
    renderApp('/media')
    await pick('clip.MOV', '')

    await screen.findByRole('alert')
    const start = fetchMock.mock.calls.map(([r]) => r).find((r) => r.url.endsWith('/api/v1/media/uploads'))!
    expect((await start.clone().json()).mimeType).toBe('video/quicktime')
  })

  it('cancels a running upload and removes its unfinished asset', async () => {
    const fetchMock = stubApi({
      'GET /api/v1/media': () => json({ items: [], nextCursor: null }),
      'POST /api/v1/media/uploads': () => json({ asset: asset({ status: 'uploading', renditions: [] }), upload: target }, 201),
      [`DELETE /api/v1/media/${id}`]: () => new Response(null, { status: 204 }),
    })
    renderApp('/media')
    await pick('summer.png', 'image/png')
    await waitFor(() => expect(FakeXhr.instances).toHaveLength(1))

    await userEvent.click(await screen.findByRole('button', { name: 'Cancel upload of summer.png' }))

    expect(FakeXhr.instances[0].aborted).toBe(true)
    expect(screen.queryByRole('listitem', { name: 'summer.png' })).not.toBeInTheDocument()
    await waitFor(() =>
      expect(fetchMock.mock.calls.some(([r]) => r.method === 'DELETE' && r.url.endsWith(`/api/v1/media/${id}`))).toBe(true),
    )
  })

  it('reports a failed PUT and starts again on request', async () => {
    stubApi({
      'GET /api/v1/media': () => json({ items: [], nextCursor: null }),
      'POST /api/v1/media/uploads': () => json({ asset: asset({ status: 'uploading', renditions: [] }), upload: target }, 201),
      [`DELETE /api/v1/media/${id}`]: () => new Response(null, { status: 204 }),
    })
    renderApp('/media')
    await pick('summer.png', 'image/png')
    await waitFor(() => expect(FakeXhr.instances).toHaveLength(1))

    act(() => FakeXhr.instances[0].finish(403))
    expect(await screen.findByRole('alert')).toHaveTextContent('The upload failed. Check the connection and try again.')

    await userEvent.click(screen.getByRole('button', { name: 'Try again' }))
    await waitFor(() => expect(FakeXhr.instances).toHaveLength(2))
  })
})

describe('media detail', () => {
  it('previews the rendition and lists metadata and renditions', async () => {
    stubApi({ [`GET /api/v1/media/${id}`]: () => json(asset()) })
    renderApp(`/media/${id}`)

    expect(await screen.findByRole('heading', { level: 1, name: 'summer.png' })).toBeInTheDocument()
    expect(screen.getByRole('img', { name: 'Preview of summer.png' })).toHaveAttribute('src', `/api/v1/media/${id}/preview`)
    const renditions = screen.getByRole('region', { name: 'Renditions' })
    expect(within(renditions).getByText('Image 1080p')).toBeInTheDocument()
    expect(within(renditions).getByText(`sha256:${'a'.repeat(64)}`)).toBeInTheDocument()
    expect(within(screen.getByRole('region', { name: 'Details' })).getByText('1920 × 1080')).toBeInTheDocument()
  })

  it('plays a video rendition in a video element', async () => {
    stubApi({
      [`GET /api/v1/media/${id}`]: () =>
        json(
          asset({
            name: 'clip.mp4',
            kind: 'video',
            mimeType: 'video/mp4',
            durationMs: 20_000,
            renditions: [{ ...asset().renditions[0], profile: 'h264_1080p30', mimeType: 'video/mp4', durationMs: 20_000 }],
          }),
        ),
    })
    renderApp(`/media/${id}`)

    await screen.findByRole('heading', { level: 1, name: 'clip.mp4' })
    expect(document.querySelector('video')).toHaveAttribute('src', `/api/v1/media/${id}/preview`)
    expect(within(screen.getByRole('region', { name: 'Details' })).getByText('0:20')).toBeInTheDocument()
  })

  it('shows why processing failed and processes again', async () => {
    const fetchMock = stubApi({
      [`GET /api/v1/media/${id}`]: () =>
        json(asset({ status: 'failed', renditions: [], failure: { code: 'unsupported_codec', message: 'The video codec is not supported.' } })),
      [`POST /api/v1/media/${id}/reprocess`]: () => json(asset({ status: 'processing', renditions: [] })),
    })
    renderApp(`/media/${id}`)

    expect(await screen.findByText('The video codec is not supported.')).toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'Process again' }))
    await waitFor(() => expect(fetchMock.mock.calls.some(([r]) => r.url.endsWith('/reprocess'))).toBe(true))
  })

  it('renames with If-Match', async () => {
    const fetchMock = stubApi({
      [`GET /api/v1/media/${id}`]: () => json(asset(), 200, { ETag: '"7"' }),
      [`PATCH /api/v1/media/${id}`]: async (request) => json(asset({ name: (await request.json()).name }), 200, { ETag: '"8"' }),
      'GET /api/v1/media': () => json({ items: [], nextCursor: null }),
    })
    renderApp(`/media/${id}`)

    const field = await screen.findByLabelText('Name')
    await userEvent.clear(field)
    await userEvent.type(field, 'Summer sale')
    await userEvent.click(screen.getByRole('button', { name: 'Rename' }))

    expect(await screen.findByRole('heading', { level: 1, name: 'Summer sale' })).toBeInTheDocument()
    const patch = fetchMock.mock.calls.map(([r]) => r).find((r) => r.method === 'PATCH')!
    expect(patch.headers.get('If-Match')).toBe('"7"')
  })

  it('explains why an asset in use cannot be deleted', async () => {
    stubApi({
      [`GET /api/v1/media/${id}`]: () => json(asset({ usedBy: { advertisements: 1 } })),
      [`DELETE /api/v1/media/${id}`]: () =>
        json(
          {
            code: 'in_use',
            status: 409,
            traceId: 't',
            detail: 'The asset is used by 1 advertisement.',
            references: [{ type: 'advertisement', id: '0193' }],
          },
          409,
        ),
    })
    renderApp(`/media/${id}`)

    await userEvent.click(await screen.findByRole('button', { name: 'Delete' }))
    await userEvent.click(screen.getByRole('button', { name: 'Delete media' }))

    expect(await screen.findByRole('alert')).toHaveTextContent(
      'The asset is used by 1 advertisement. Remove it from there first, then delete it.',
    )
    expect(screen.getByRole('button', { name: 'Delete media' })).toBeDisabled()
  })

  it('deletes and returns to the library', async () => {
    stubApi({
      [`GET /api/v1/media/${id}`]: () => json(asset()),
      [`DELETE /api/v1/media/${id}`]: () => new Response(null, { status: 204 }),
      'GET /api/v1/media': () => json({ items: [], nextCursor: null }),
    })
    const router = renderApp(`/media/${id}`)

    await userEvent.click(await screen.findByRole('button', { name: 'Delete' }))
    await userEvent.click(screen.getByRole('button', { name: 'Delete media' }))

    await waitFor(() => expect(router.state.location.pathname).toBe('/media'))
  })

  it('is read-only for a Viewer', async () => {
    stubApi({ [`GET /api/v1/media/${id}`]: () => json(asset({ status: 'failed', renditions: [] })) }, asRole('viewer'))
    renderApp(`/media/${id}`)

    await screen.findByRole('heading', { level: 1, name: 'summer.png' })
    expect(screen.queryByLabelText('Name')).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Delete' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Process again' })).not.toBeInTheDocument()
  })
})

/** A file drag event, as the browser sends it to the window. */
function fileDrag(type: 'dragover' | 'drop') {
  const event = new Event(type, { bubbles: true, cancelable: true })
  Object.defineProperty(event, 'dataTransfer', { value: { types: ['Files'], files: [] } })
  return event
}

describe('formatting and picking', () => {
  it('picks the size unit after rounding', () => {
    expect(formatSize(999)).toBe('999 bytes')
    expect(formatSize(1_000)).toBe('1.0 KB')
    expect(formatSize(999_499)).toBe('999 KB')
    expect(formatSize(999_960)).toBe('1.0 MB')
    expect(formatSize(9_960_000)).toBe('10 MB')
    expect(formatSize(2_147_483_648)).toBe('2.1 GB')
  })

  it('accepts the allowed types by type and by extension', () => {
    const entries = accept.split(',')
    for (const entry of ['image/jpeg', 'image/png', 'image/webp', 'video/mp4', 'video/quicktime']) {
      expect(entries).toContain(entry)
    }
    for (const entry of ['.jpg', '.jpeg', '.png', '.webp', '.mp4', '.mov']) expect(entries).toContain(entry)
    expect(entries).not.toContain('.m4v')
  })

  it('keeps a stray file drop from replacing the page while a guard is held', () => {
    const release = holdDropGuard()
    const held = fileDrag('drop')
    window.dispatchEvent(held)
    expect(held.defaultPrevented).toBe(true)

    release()
    const free = fileDrag('drop')
    window.dispatchEvent(free)
    expect(free.defaultPrevented).toBe(false)
  })
})

describe('uploads after completing', () => {
  const handlers = (detail: () => Response) => ({
    'GET /api/v1/media': () => json({ items: [], nextCursor: null }),
    'POST /api/v1/media/uploads': () => json({ asset: asset({ status: 'uploading', renditions: [] }), upload: target }, 201),
    [`POST /api/v1/media/${id}/complete`]: () => json(asset({ status: 'processing', renditions: [] })),
    [`GET /api/v1/media/${id}`]: detail,
  })

  async function uploadOne() {
    await pick('summer.png', 'image/png')
    await waitFor(() => expect(FakeXhr.instances).toHaveLength(1))
    act(() => FakeXhr.instances[0].finish())
    return screen.getByRole('listitem', { name: 'summer.png' })
  }

  it('holds the drop guard while an upload runs, even after leaving the media page', async () => {
    stubApi(handlers(() => json(asset())))
    const router = renderApp('/media')
    await pick('summer.png', 'image/png')
    await waitFor(() => expect(FakeXhr.instances).toHaveLength(1))

    await act(() => router.navigate('/devices'))
    const running = fileDrag('dragover')
    window.dispatchEvent(running)
    expect(running.defaultPrevented).toBe(true)

    act(() => FakeXhr.instances[0].finish())
    await waitFor(() => {
      const done = fileDrag('dragover')
      window.dispatchEvent(done)
      expect(done.defaultPrevented).toBe(false)
    })
  })

  it('says so when the uploaded asset was deleted', async () => {
    stubApi(handlers(() => json({ code: 'not_found', status: 404, traceId: 't' }, 404)))
    renderApp('/media')
    const row = await uploadOne()

    expect(await within(row).findByText('Uploaded, then deleted.')).toBeInTheDocument()
    expect(within(row).getByRole('button', { name: 'Dismiss summer.png' })).toBeInTheDocument()
  })

  it('offers to check again when the status cannot be loaded', async () => {
    let calls = 0
    stubApi(handlers(() => (++calls === 1 ? new Response(null, { status: 503 }) : json(asset()))))
    renderApp('/media')
    const row = await uploadOne()

    expect(await within(row).findByRole('alert')).toHaveTextContent('Uploaded, but its processing status could not be loaded.')
    await userEvent.click(within(row).getByRole('button', { name: 'Check again' }))
    expect(await within(row).findByText('Ready')).toBeInTheDocument()
  })

  it('drops the upload of an asset deleted on its detail page', async () => {
    stubApi({
      ...handlers(() => json(asset())),
      [`DELETE /api/v1/media/${id}`]: () => new Response(null, { status: 204 }),
    })
    const router = renderApp('/media')
    const row = await uploadOne()
    await userEvent.click(await within(row).findByRole('link', { name: 'View asset' }))

    await userEvent.click(await screen.findByRole('button', { name: 'Delete' }))
    await userEvent.click(screen.getByRole('button', { name: 'Delete media' }))

    await waitFor(() => expect(router.state.location.pathname).toBe('/media'))
    expect(screen.queryByRole('region', { name: 'Uploads' })).not.toBeInTheDocument()
  })
})

describe('media detail, changing underneath', () => {
  it('keeps a renamed draft after a 412 and saves it on the newer version', async () => {
    let version = 7
    let name = 'summer.png'
    const fetchMock = stubApi({
      [`GET /api/v1/media/${id}`]: () => json(asset({ name }), 200, { ETag: `"${version}"` }),
      [`PATCH /api/v1/media/${id}`]: async (request) => {
        if (request.headers.get('If-Match') === '"7"') {
          // Someone else renamed it first.
          name = 'Other name'
          version = 8
          return json({ code: 'precondition_failed', status: 412, traceId: 't' }, 412)
        }
        name = (await request.json()).name
        return json(asset({ name }), 200, { ETag: '"9"' })
      },
      'GET /api/v1/media': () => json({ items: [], nextCursor: null }),
    })
    renderApp(`/media/${id}`)

    const field = await screen.findByLabelText('Name')
    await userEvent.clear(field)
    await userEvent.type(field, 'Summer sale')
    await userEvent.click(screen.getByRole('button', { name: 'Rename' }))

    expect(await screen.findByRole('alert')).toHaveTextContent('Someone else changed this asset in the meantime.')
    expect(await screen.findByRole('heading', { level: 1, name: 'Other name' })).toBeInTheDocument()
    expect(field).toHaveValue('Summer sale')
    expect(screen.getByRole('button', { name: 'Rename' })).toBeEnabled()

    await userEvent.click(screen.getByRole('button', { name: 'Rename' }))
    expect(await screen.findByRole('heading', { level: 1, name: 'Summer sale' })).toBeInTheDocument()
    const patches = fetchMock.mock.calls.map(([r]) => r).filter((r) => r.method === 'PATCH')
    expect(patches.map((r) => r.headers.get('If-Match'))).toEqual(['"7"', '"8"'])
  })

  it('polls an asset that is still uploading until it is ready', async () => {
    let calls = 0
    stubApi({
      [`GET /api/v1/media/${id}`]: () =>
        json(++calls === 1 ? asset({ status: 'uploading', renditions: [], processedAt: null }) : asset()),
    })
    renderApp(`/media/${id}`)

    expect(await screen.findByText('Uploading')).toBeInTheDocument()
    expect(await screen.findByRole('img', { name: 'Preview of summer.png' }, { timeout: 5_000 })).toBeInTheDocument()
  }, 10_000)
})
