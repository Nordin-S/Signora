import { screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'

import { captureClaimCode, storedClaimCode } from '@/lib/claimCode'
import { browser, type Me } from '@/lib/session'
import { owner, renderApp, stubMe } from '@/test/render'

import type { DeviceDetail } from './deviceApi'

const id = '0193a1c2-0000-7000-8000-000000000010'
const pendingId = '0193a1c2-0000-7000-8000-000000000011'

function detail(overrides: Partial<DeviceDetail> = {}): DeviceDetail {
  return {
    id,
    name: 'Entrance TV',
    location: 'Stockholm Office',
    status: 'online',
    lastSeenAt: new Date().toISOString(),
    activatedAt: '2026-11-01T08:12:00.000Z',
    revokedAt: null,
    display: {
      rotation: 0,
      resolutionOverride: null,
      defaultFit: null,
      effective: { width: 1920, height: 1080 },
      detected: null,
    },
    reported: null,
    health: null,
    player: null,
    inventory: null,
    campaign: null,
    desired: null,
    pendingAssignment: null,
    createdAt: '2026-11-01T08:00:00.000Z',
    ...overrides,
  }
}

type Handler = (request: Request) => Response | Promise<Response>

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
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

/** What captureClaimCode stores, `ageMs` ago. */
function storeCode(code: string, ageMs = 0) {
  sessionStorage.setItem('signora.claimCode', JSON.stringify({ code, savedAt: Date.now() - ageMs }))
}

const noClaimableDevices = { 'GET /api/v1/devices': () => json({ items: [], nextCursor: null }) }

afterEach(() => {
  sessionStorage.clear()
  history.replaceState(null, '', '/')
})

describe('the code from a QR link (D24, PAIR-10)', () => {
  it('moves #code= into sessionStorage and removes it from the URL', () => {
    history.replaceState(null, '', '/devices/claim#code=7kq3-m9xd')

    captureClaimCode()

    expect(location.pathname).toBe('/devices/claim')
    expect(location.hash).toBe('')
    expect(location.href).not.toContain('7kq3')
    expect(storedClaimCode()).toBe('7kq3-m9xd')
  })

  it('also takes the code from the claim path with a trailing slash or other letter case', () => {
    for (const path of ['/devices/claim/', '/Devices/Claim']) {
      sessionStorage.clear()
      history.replaceState(null, '', `${path}#code=7KQ3M9XD`)

      captureClaimCode()

      expect(location.hash).toBe('')
      expect(storedClaimCode()).toBe('7KQ3M9XD')
    }
  })

  it('drops a stored code older than a pairing code lives (15 minutes)', () => {
    storeCode('7KQ3M9XD', 15 * 60 * 1000 + 1)

    expect(storedClaimCode()).toBe('')
    expect(sessionStorage.getItem('signora.claimCode')).toBeNull()
  })

  it('drops a stored code when the app shows another page', async () => {
    storeCode('7KQ3M9XD')
    stubApi(noClaimableDevices)

    renderApp('/devices')

    expect(await screen.findByRole('heading', { level: 1, name: 'Devices' })).toBeInTheDocument()
    expect(sessionStorage.getItem('signora.claimCode')).toBeNull()
  })

  it('leaves other pages alone', () => {
    history.replaceState(null, '', '/devices#code=7KQ3M9XD')

    captureClaimCode()

    expect(location.hash).toBe('#code=7KQ3M9XD')
    expect(storedClaimCode()).toBe('')
  })

  it('keeps the code out of the login redirect when signed out', async () => {
    history.replaceState(null, '', '/devices/claim#code=7KQ3M9XD')
    captureClaimCode()
    stubMe(null, 401)
    const navigate = vi.spyOn(browser, 'navigate').mockImplementation(() => {})

    renderApp(location.pathname + location.search + location.hash)

    await vi.waitFor(() => expect(navigate).toHaveBeenCalledWith('/auth/login?returnUrl=%2Fdevices%2Fclaim'))
    expect(storedClaimCode()).toBe('7KQ3M9XD')
  })

  it('loses rather than leaks a code the capture missed', async () => {
    stubMe(null, 401)
    const navigate = vi.spyOn(browser, 'navigate').mockImplementation(() => {})

    renderApp('/devices/claim/#code=7KQ3M9XD')

    await vi.waitFor(() => expect(navigate).toHaveBeenCalled())
    expect(navigate.mock.calls[0]![0]).not.toContain('7KQ3M9XD')
  })

  it('pre-fills the form after login and then clears the stored code', async () => {
    storeCode('7KQ3M9XD')
    stubApi(noClaimableDevices)

    renderApp('/devices/claim')

    // As the screen shows it, so the two can be compared at a glance.
    expect(await screen.findByLabelText('Pairing code')).toHaveValue('7KQ3-M9XD')
    expect(screen.getByText('From the QR code. Check that it matches the code on the screen.')).toBeInTheDocument()
    expect(storedClaimCode()).toBe('')
  })
})

describe('claim page', () => {
  it('claims into a new device, with the typed code in the screen\'s format, and opens it', async () => {
    let body: unknown
    stubApi({
      ...noClaimableDevices,
      'POST /api/v1/devices/claim': async (request) => {
        body = await request.json()
        return json(detail(), 201)
      },
    })
    const router = renderApp('/devices/claim')

    await userEvent.type(await screen.findByLabelText('Pairing code'), '7kq3 m9xd')
    expect(screen.getByLabelText('Pairing code')).toHaveValue('7KQ3-M9XD')
    await userEvent.type(screen.getByLabelText('Name'), 'Entrance TV')
    await userEvent.type(screen.getByLabelText('Location'), 'Stockholm Office')
    await userEvent.selectOptions(screen.getByLabelText('Rotation'), '90')
    await userEvent.click(screen.getByRole('button', { name: 'Claim device' }))

    await vi.waitFor(() => expect(router.state.location.pathname).toBe(`/devices/${id}`))
    expect(body).toEqual({
      code: '7KQ3-M9XD',
      deviceId: null,
      name: 'Entrance TV',
      location: 'Stockholm Office',
      rotation: 90,
      resolutionOverride: null,
      defaultFit: null,
    })
  })

  it('claims into an existing pending device', async () => {
    let body: unknown
    let query = ''
    stubApi({
      'GET /api/v1/devices': (request) => {
        query = new URL(request.url).search
        return json({ items: [detail({ id: pendingId, name: 'Lobby TV', status: 'pending' })], nextCursor: null })
      },
      'POST /api/v1/devices/claim': async (request) => {
        body = await request.json()
        return json(detail({ id: pendingId, name: 'Lobby TV' }), 201)
      },
    })
    const router = renderApp('/devices/claim')

    await userEvent.type(await screen.findByLabelText('Pairing code'), '7KQ3-M9XD')
    await userEvent.click(screen.getByLabelText('An existing pending or revoked device'))
    await userEvent.selectOptions(await screen.findByLabelText('Device'), pendingId)
    await userEvent.click(screen.getByRole('button', { name: 'Claim device' }))

    await vi.waitFor(() => expect(router.state.location.pathname).toBe(`/devices/${pendingId}`))
    expect(new URLSearchParams(query).getAll('status')).toEqual(['pending', 'revoked'])
    expect(body).toMatchObject({ code: '7KQ3-M9XD', deviceId: pendingId, name: null, location: null, rotation: null })
  })

  it('shows one message for every unusable code (PAIR-1)', async () => {
    stubApi({
      ...noClaimableDevices,
      'POST /api/v1/devices/claim': () => json({ status: 404, code: 'pairing_code_invalid' }, 404),
    })
    renderApp('/devices/claim')

    await userEvent.type(await screen.findByLabelText('Pairing code'), 'AAAA-AAAA')
    await userEvent.type(screen.getByLabelText('Name'), 'Entrance TV')
    await userEvent.click(screen.getByRole('button', { name: 'Claim device' }))

    expect(await screen.findByRole('alert')).toHaveTextContent(
      'This code is not valid. Check it against the screen: a code works once and expires after 15 minutes.',
    )
  })

  it.each([
    [409, 'This device is already paired with a screen.'],
    [429, 'Too many claim attempts.'],
  ])('explains a %i', async (status, message) => {
    stubApi({ ...noClaimableDevices, 'POST /api/v1/devices/claim': () => new Response(null, { status }) })
    renderApp('/devices/claim')

    await userEvent.type(await screen.findByLabelText('Pairing code'), '7KQ3M9XD')
    await userEvent.type(screen.getByLabelText('Name'), 'Entrance TV')
    await userEvent.click(screen.getByRole('button', { name: 'Claim device' }))

    expect(await screen.findByRole('alert')).toHaveTextContent(message)
  })

  it('marks a select with an error as invalid, pointing at the message', async () => {
    stubApi({
      ...noClaimableDevices,
      'POST /api/v1/devices/claim': () => json({ errors: { rotation: ['Must be 0, 90, 180 or 270.'] } }, 400),
    })
    renderApp('/devices/claim')

    await userEvent.type(await screen.findByLabelText('Pairing code'), '7KQ3M9XD')
    await userEvent.type(screen.getByLabelText('Name'), 'Entrance TV')
    await userEvent.click(screen.getByRole('button', { name: 'Claim device' }))

    const rotation = screen.getByLabelText('Rotation')
    await vi.waitFor(() => expect(rotation).toHaveAttribute('aria-invalid', 'true'))
    expect(rotation).toHaveAccessibleDescription('Must be 0, 90, 180 or 270.')
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it('says so in the alert when the error is on a field this mode hides', async () => {
    stubApi({
      'GET /api/v1/devices': () =>
        json({ items: [detail({ id: pendingId, name: 'Lobby TV', status: 'pending' })], nextCursor: null }),
      'POST /api/v1/devices/claim': () => json({ errors: { name: ['Required.'] } }, 400),
    })
    renderApp('/devices/claim')

    await userEvent.type(await screen.findByLabelText('Pairing code'), '7KQ3M9XD')
    await userEvent.click(screen.getByLabelText('An existing pending or revoked device'))
    await userEvent.selectOptions(await screen.findByLabelText('Device'), pendingId)
    await userEvent.click(screen.getByRole('button', { name: 'Claim device' }))

    expect(await screen.findByRole('alert')).toHaveTextContent('The device could not be claimed.')
  })

  it('says when the list of existing devices is incomplete', async () => {
    stubApi({
      'GET /api/v1/devices': () =>
        json({ items: [detail({ id: pendingId, name: 'Lobby TV', status: 'pending' })], nextCursor: 'next' }),
    })
    renderApp('/devices/claim')

    await userEvent.click(await screen.findByLabelText('An existing pending or revoked device'))

    expect(await screen.findByLabelText('Device')).toHaveAccessibleDescription(
      'It keeps its name and settings. Only the first 200 pending or revoked devices, by name, are listed.',
    )
  })

  it('is for administrators only, and does not keep the code for later', async () => {
    storeCode('7KQ3M9XD')
    stubApi(noClaimableDevices, { ...owner, role: 'editor' })
    renderApp('/devices/claim')

    expect(await screen.findByRole('heading', { level: 1, name: 'Administrators only' })).toBeInTheDocument()
    expect(screen.queryByLabelText('Pairing code')).not.toBeInTheDocument()
    expect(storedClaimCode()).toBe('')
  })

  it('is linked from the device list for administrators', async () => {
    stubApi(noClaimableDevices)
    renderApp('/devices')

    expect(await screen.findByRole('link', { name: 'Claim device' })).toHaveAttribute('href', '/devices/claim')
  })
})

describe('revoke', () => {
  it('revokes after a confirmation', async () => {
    let revoked = false
    stubApi({
      [`GET /api/v1/devices/${id}`]: () =>
        json(revoked ? detail({ status: 'revoked', revokedAt: new Date().toISOString() }) : detail()),
      [`POST /api/v1/devices/${id}/revoke`]: () => {
        revoked = true
        return json(detail({ status: 'revoked', revokedAt: new Date().toISOString() }))
      },
    })
    renderApp(`/devices/${id}`)

    await userEvent.click(await screen.findByRole('button', { name: 'Revoke' }))
    const dialog = await screen.findByRole('alertdialog', { name: 'Revoke Entrance TV?' })
    expect(revoked).toBe(false)
    await userEvent.click(within(dialog).getByRole('button', { name: 'Revoke device' }))

    await vi.waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    expect(revoked).toBe(true)
    // The Revoke button is gone, so focus goes to the heading, and the result is announced.
    expect(screen.getByRole('heading', { level: 1, name: 'Entrance TV' })).toHaveFocus()
    expect(screen.getByRole('status')).toHaveTextContent('Entrance TV is revoked.')
    expect(await screen.findByText('Revoked', { selector: 'dt' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Revoke' })).not.toBeInTheDocument()
  })

  it('words the confirmation for a device that was never paired', async () => {
    stubApi({ [`GET /api/v1/devices/${id}`]: () => json(detail({ status: 'pending', activatedAt: null, lastSeenAt: null })) })
    renderApp(`/devices/${id}`)

    await userEvent.click(await screen.findByRole('button', { name: 'Revoke' }))

    expect(await screen.findByRole('alertdialog')).toHaveTextContent('No screen was ever paired with this device.')
  })

  it('changes nothing when cancelled', async () => {
    const fetchMock = stubApi({ [`GET /api/v1/devices/${id}`]: () => json(detail()) })
    renderApp(`/devices/${id}`)

    await userEvent.click(await screen.findByRole('button', { name: 'Revoke' }))
    await userEvent.click(within(await screen.findByRole('alertdialog')).getByRole('button', { name: 'Cancel' }))

    expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument()
    expect(fetchMock.mock.calls.some(([request]) => request.method === 'POST')).toBe(false)
  })

  it('keeps the dialog open with a message when the revoke fails', async () => {
    stubApi({
      [`GET /api/v1/devices/${id}`]: () => json(detail()),
      [`POST /api/v1/devices/${id}/revoke`]: () => new Response(null, { status: 503 }),
    })
    renderApp(`/devices/${id}`)

    await userEvent.click(await screen.findByRole('button', { name: 'Revoke' }))
    const dialog = await screen.findByRole('alertdialog')
    await userEvent.click(within(dialog).getByRole('button', { name: 'Revoke device' }))

    expect(await within(dialog).findByRole('alert')).toHaveTextContent('The device could not be revoked.')
  })

  it('is not offered to an editor', async () => {
    stubApi({ [`GET /api/v1/devices/${id}`]: () => json(detail()) }, { ...owner, role: 'editor' })
    renderApp(`/devices/${id}`)

    expect(await screen.findByRole('heading', { level: 1, name: 'Entrance TV' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Revoke' })).not.toBeInTheDocument()
  })
})
