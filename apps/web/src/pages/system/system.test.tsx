import { act, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { beforeEach, describe, expect, it, vi } from 'vitest'

import type { Me } from '@/lib/session'
import { owner, renderApp } from '@/test/render'

import type { PlayerRelease } from './releaseApi'

const admin: Me = { ...owner, user: { ...owner.user, isPlatformAdmin: true } }

function release(overrides: Partial<PlayerRelease> = {}): PlayerRelease {
  return {
    id: '0193a1c2-0000-7000-8000-000000000050',
    version: '1.1.0',
    sha256: 'a'.repeat(64),
    sizeBytes: 60_000_000,
    signature: 'A'.repeat(86) + '==',
    signingKeyId: 'release-2026',
    status: 'uploaded',
    notes: null,
    createdAt: '2026-12-01T10:00:00.000Z',
    publishedAt: null,
    ...overrides,
  }
}

type Handler = (request: Request) => Response | Promise<Response>

function json(body: unknown, status = 200) {
  const type = status >= 400 ? 'application/problem+json' : 'application/json'
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': type } })
}

function stubApi(handlers: Record<string, Handler>, me: Me = admin) {
  const fetchMock = vi.fn(async (request: Request) => {
    const url = new URL(request.url)
    if (url.pathname === '/api/v1/me') return json(me)
    const handler = handlers[`${request.method} ${url.pathname}`]
    return handler ? handler(request) : new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

class FakeXhr {
  static instances: FakeXhr[] = []
  method = ''
  url = ''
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

  setRequestHeader() {}

  send() {}

  abort() {
    this.aborted = true
    this.onabort?.()
  }

  finish(status = 200) {
    this.status = status
    this.onload?.()
  }
}

beforeEach(() => {
  FakeXhr.instances = []
  vi.stubGlobal('XMLHttpRequest', FakeXhr)
})

const bundleBytes = new TextEncoder().encode('pretend this is a tar.zst')
const bundleSha = '22854d844a48361b701b02aee63443529d135711dadb2c76beec29adb5dc97c0' // sha256sum of the text above

function manifestFor(overrides: Record<string, unknown> = {}) {
  return {
    version: '1.2.0',
    sha256: bundleSha,
    sizeBytes: bundleBytes.length,
    signature: 'B'.repeat(86) + '==',
    signingKeyId: 'release-2026',
    notes: 'Fixes the clock.',
    ...overrides,
  }
}

/** Pick both files; a stub `arrayBuffer` keeps the test independent of jsdom's File support. */
async function pickFiles(manifest: object, bytes: Uint8Array = bundleBytes) {
  const manifestFile = new File([JSON.stringify(manifest)], 'release.json', { type: 'application/json' })
  const bundle = new File([bytes as BlobPart], 'signora-player-1.2.0-linux-aarch64.tar.zst')
  Object.defineProperty(bundle, 'arrayBuffer', { value: async () => bytes.slice().buffer })
  Object.defineProperty(manifestFile, 'text', { value: async () => JSON.stringify(manifest) })
  await userEvent.upload(await screen.findByLabelText('release.json'), manifestFile, { applyAccept: false })
  await userEvent.upload(screen.getByLabelText('Bundle (.tar.zst)'), bundle, { applyAccept: false })
}

describe('System page', () => {
  it('lists releases as cards and a table, notes as text', async () => {
    const markup = '<img src=x onerror="alert(1)">'
    stubApi({
      'GET /api/v1/system/player-releases': () =>
        json({
          items: [
            release({ id: 'a', version: '1.1.0', status: 'current', publishedAt: '2026-12-01T11:00:00.000Z', notes: markup }),
            release({ id: 'b', version: '1.0.0', status: 'retired' }),
          ],
          nextCursor: null,
        }),
    })
    renderApp('/system')

    expect(await screen.findByRole('table')).toBeInTheDocument()
    expect(screen.getByRole('listitem', { name: 'Release 1.1.0' })).toBeInTheDocument()
    expect(screen.getAllByText('Current')).not.toHaveLength(0)
    expect(screen.getAllByText(markup)).not.toHaveLength(0)
    expect(document.querySelector('main img')).toBeNull()
    // Only a release that is not current can be published.
    expect(screen.queryByRole('button', { name: 'Publish 1.1.0' })).not.toBeInTheDocument()
    expect(screen.getAllByRole('button', { name: 'Roll back to 1.0.0' })).not.toHaveLength(0)
  })

  it('shows the 403 state to someone who is not a platform admin', async () => {
    stubApi(
      { 'GET /api/v1/system/player-releases': () => json({ status: 403, code: 'forbidden' }, 403) },
      owner,
    )
    renderApp('/system')

    expect(await screen.findByText('You do not have access to this page.')).toBeInTheDocument()
    expect(screen.queryByText('Add release')).not.toBeInTheDocument()
  })

  it('refuses a bundle that does not match release.json, before anything is sent', async () => {
    const fetchMock = stubApi({ 'GET /api/v1/system/player-releases': () => json({ items: [], nextCursor: null }) })
    renderApp('/system')

    await pickFiles(manifestFor({ sha256: 'f'.repeat(64) }))

    expect(await screen.findByRole('alert')).toHaveTextContent('does not match the SHA-256')
    expect(screen.getByRole('button', { name: 'Upload release' })).toBeDisabled()
    await pickFiles(manifestFor({ sizeBytes: 5 }))
    await waitFor(() => expect(screen.getByRole('alert')).toHaveTextContent('release.json says 5'))
    expect(fetchMock.mock.calls.some(([r]) => r.method === 'POST')).toBe(false)
    expect(FakeXhr.instances).toHaveLength(0)
  })

  it('uploads to storage with progress, then publishes after a confirmation', async () => {
    const created = release({ id: 'new', version: '1.2.0' })
    let listed = [] as PlayerRelease[]
    let body: unknown
    stubApi({
      'GET /api/v1/system/player-releases': () => json({ items: listed, nextCursor: null }),
      'POST /api/v1/system/player-releases': async (request) => {
        body = await request.json()
        listed = [created]
        return json(
          { release: created, upload: { method: 'PUT', url: 'http://localhost:9000/b/k?sig=x', headers: { 'Content-Type': 'application/zstd' }, expiresAt: '2026-12-01T12:00:00.000Z' } },
          201,
        )
      },
      'POST /api/v1/system/player-releases/new/publish': () => {
        listed = [{ ...created, status: 'current', publishedAt: '2026-12-01T10:05:00.000Z' }]
        return json(listed[0])
      },
    })
    renderApp('/system')

    await pickFiles(manifestFor())
    expect(await screen.findByText(/the bundle matches release\.json/)).toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'Upload release' }))

    await waitFor(() => expect(FakeXhr.instances).toHaveLength(1))
    expect(body).toEqual(manifestFor())
    expect(FakeXhr.instances[0].url).toBe('http://localhost:9000/b/k?sig=x')
    act(() => FakeXhr.instances[0].upload.onprogress?.({ loaded: 10, total: bundleBytes.length, lengthComputable: true } as ProgressEvent))
    expect(await screen.findByRole('progressbar')).toBeInTheDocument()
    act(() => FakeXhr.instances[0].finish())
    expect(await screen.findByText(/Version 1\.2\.0 is uploaded/)).toBeInTheDocument()

    // The list shows it as not published; publishing asks first.
    await userEvent.click((await screen.findAllByRole('button', { name: 'Publish 1.2.0' }))[0])
    const dialog = await screen.findByRole('alertdialog')
    await userEvent.click(within(dialog).getByRole('button', { name: 'Publish release' }))
    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    expect(screen.queryByRole('button', { name: 'Publish 1.2.0' })).not.toBeInTheDocument()
    expect(screen.getAllByText('Current')).not.toHaveLength(0)
  })

  it('says so when the PUT fails: the release stays unpublished', async () => {
    stubApi({
      'GET /api/v1/system/player-releases': () => json({ items: [], nextCursor: null }),
      'POST /api/v1/system/player-releases': () =>
        json({ release: release({ id: 'new', version: '1.2.0' }), upload: { method: 'PUT', url: 'http://localhost:9000/b/k', headers: {}, expiresAt: '2026-12-01T12:00:00.000Z' } }, 201),
    })
    renderApp('/system')

    await pickFiles(manifestFor())
    await screen.findByText(/the bundle matches release\.json/)
    await userEvent.click(screen.getByRole('button', { name: 'Upload release' }))
    await waitFor(() => expect(FakeXhr.instances).toHaveLength(1))
    act(() => FakeXhr.instances[0].finish(403))

    expect(await screen.findByRole('alert')).toHaveTextContent('recorded but not published')
  })

  it('shows only the transfer error after a failed PUT, and the warning again once files are picked anew (#216)', async () => {
    let listed = [] as PlayerRelease[]
    stubApi({
      'GET /api/v1/system/player-releases': () => json({ items: listed, nextCursor: null }),
      'POST /api/v1/system/player-releases': () => {
        listed = [release({ id: 'new', version: '1.2.0' })]
        return json({ release: listed[0], upload: { method: 'PUT', url: 'http://localhost:9000/b/k', headers: {}, expiresAt: '2026-12-01T12:00:00.000Z' } }, 201)
      },
    })
    renderApp('/system')

    await pickFiles(manifestFor())
    await screen.findByText(/the bundle matches release\.json/)
    await userEvent.click(screen.getByRole('button', { name: 'Upload release' }))
    await waitFor(() => expect(FakeXhr.instances).toHaveLength(1))
    act(() => FakeXhr.instances[0].finish(403))

    expect(await screen.findByText(/recorded but not published/)).toBeInTheDocument()
    await screen.findAllByRole('button', { name: 'Delete 1.2.0' }) // the list has refreshed
    expect(screen.queryByText(/already exists/)).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Upload release' })).toBeDisabled()

    await pickFiles(manifestFor())
    expect(await screen.findByText(/Version 1\.2\.0 already exists/)).toBeInTheDocument()
  })

  it('deletes an unpublished release after a confirmation, and offers no delete for a published one', async () => {
    let listed = [release({ id: 'u', version: '1.3.0' }), release({ id: 'c', version: '1.2.0', status: 'current' }), release({ id: 'r', version: '1.1.0', status: 'retired' })]
    stubApi({
      'GET /api/v1/system/player-releases': () => json({ items: listed, nextCursor: null }),
      'DELETE /api/v1/system/player-releases/u': () => {
        listed = listed.slice(1)
        return new Response(null, { status: 204 })
      },
    })
    renderApp('/system')

    expect(await screen.findAllByRole('button', { name: 'Delete 1.3.0' })).not.toHaveLength(0)
    expect(screen.queryByRole('button', { name: 'Delete 1.2.0' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Delete 1.1.0' })).not.toBeInTheDocument()
    await userEvent.click(screen.getAllByRole('button', { name: 'Delete 1.3.0' })[0])
    await userEvent.click(within(await screen.findByRole('alertdialog')).getByRole('button', { name: 'Delete release' }))

    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    await waitFor(() => expect(screen.queryByRole('button', { name: 'Delete 1.3.0' })).not.toBeInTheDocument())
  })

  it('tells the user to try again when the storage did not answer to a delete', async () => {
    stubApi({
      'GET /api/v1/system/player-releases': () => json({ items: [release({ id: 'u', version: '1.3.0' })], nextCursor: null }),
      'DELETE /api/v1/system/player-releases/u': () => json({ status: 503, code: 'storage_unavailable' }, 503),
    })
    renderApp('/system')

    await userEvent.click((await screen.findAllByRole('button', { name: 'Delete 1.3.0' }))[0])
    await userEvent.click(within(await screen.findByRole('alertdialog')).getByRole('button', { name: 'Delete release' }))
    expect(await screen.findByText(/file storage did not answer, so the release was not deleted/)).toBeInTheDocument()
  })

  it('names the problem when deleting is refused', async () => {
    let listed = [release({ id: 'u', version: '1.3.0' })]
    stubApi({
      'GET /api/v1/system/player-releases': () => json({ items: listed, nextCursor: null }),
      'DELETE /api/v1/system/player-releases/u': () => {
        listed = [{ ...listed[0], status: 'current', publishedAt: '2026-12-01T11:00:00.000Z' }]
        return json({ status: 409, code: 'not_deletable' }, 409)
      },
    })
    renderApp('/system')

    await userEvent.click((await screen.findAllByRole('button', { name: 'Delete 1.3.0' }))[0])
    await userEvent.click(within(await screen.findByRole('alertdialog')).getByRole('button', { name: 'Delete release' }))
    expect(await screen.findByText(/was published meanwhile/)).toBeInTheDocument()
    await waitFor(() => expect(screen.queryByRole('button', { name: 'Delete 1.3.0' })).not.toBeInTheDocument())
    expect(screen.getByText(/was published meanwhile/)).toBeInTheDocument()
  })

  it('says why Upload is disabled when release.json names a version that exists', async () => {
    stubApi({ 'GET /api/v1/system/player-releases': () => json({ items: [release({ id: 'u', version: '1.2.0' })], nextCursor: null }) })
    renderApp('/system')

    await pickFiles(manifestFor())

    expect(await screen.findByText(/Version 1\.2\.0 already exists\. Delete it in the list/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Upload release' })).toBeDisabled()
  })

  it('names the problem when publishing is refused', async () => {
    stubApi({
      'GET /api/v1/system/player-releases': () => json({ items: [release()], nextCursor: null }),
      'POST /api/v1/system/player-releases/0193a1c2-0000-7000-8000-000000000050/publish': () =>
        json({ status: 409, code: 'upload_incomplete' }, 409),
    })
    renderApp('/system')

    await userEvent.click((await screen.findAllByRole('button', { name: 'Publish 1.1.0' }))[0])
    await userEvent.click(within(await screen.findByRole('alertdialog')).getByRole('button', { name: 'Publish release' }))
    expect(await screen.findByText(/not in storage completely/)).toBeInTheDocument()
  })

  it('tells the user to try again when the file storage did not answer', async () => {
    stubApi({
      'GET /api/v1/system/player-releases': () => json({ items: [release()], nextCursor: null }),
      'POST /api/v1/system/player-releases/0193a1c2-0000-7000-8000-000000000050/publish': () =>
        json({ status: 503, code: 'storage_unavailable' }, 503),
    })
    renderApp('/system')

    await userEvent.click((await screen.findAllByRole('button', { name: 'Publish 1.1.0' }))[0])
    await userEvent.click(within(await screen.findByRole('alertdialog')).getByRole('button', { name: 'Publish release' }))
    expect(await screen.findByText(/file storage did not answer/)).toBeInTheDocument()
  })

  it('cancels a running upload when the page is left', async () => {
    stubApi({
      'GET /api/v1/system/player-releases': () => json({ items: [], nextCursor: null }),
      'POST /api/v1/system/player-releases': () =>
        json({ release: release({ id: 'new', version: '1.2.0' }), upload: { method: 'PUT', url: 'http://localhost:9000/b/k', headers: {}, expiresAt: '2026-12-01T12:00:00.000Z' } }, 201),
    })
    const router = renderApp('/system')

    await pickFiles(manifestFor())
    await screen.findByText(/the bundle matches release\.json/)
    await userEvent.click(screen.getByRole('button', { name: 'Upload release' }))
    await waitFor(() => expect(FakeXhr.instances).toHaveLength(1))
    await act(() => router.navigate('/devices'))

    expect(FakeXhr.instances[0].aborted).toBe(true)
  })
})
