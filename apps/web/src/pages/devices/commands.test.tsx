import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'

import type { Me } from '@/lib/session'
import { owner, renderApp } from '@/test/render'

import type { DeviceCommand } from './commandApi'
import type { DeviceDetail } from './deviceApi'

const id = '0193a1c2-0000-7000-8000-000000000010'
const logId = '0193a1c2-0000-7000-8000-0000000000aa'

function device(overrides: Partial<DeviceDetail> = {}): DeviceDetail {
  return {
    id,
    name: 'Entrance TV',
    location: null,
    status: 'online',
    lastSeenAt: new Date().toISOString(),
    activatedAt: '2026-11-01T08:12:00.000Z',
    revokedAt: null,
    display: { rotation: 0, resolutionOverride: null, defaultFit: null, effective: null, detected: null },
    reported: null,
    health: null,
    player: null,
    inventory: null,
    campaign: null,
    desired: null,
    pendingAssignment: null,
    hasPendingAssignment: false,
    createdAt: '2026-11-01T08:00:00.000Z',
    ...overrides,
  } as DeviceDetail
}

function command(overrides: Partial<DeviceCommand> = {}): DeviceCommand {
  return {
    id: '0193a1c2-0000-7000-8000-000000000101',
    type: 'reboot',
    payload: {},
    status: 'succeeded',
    result: {},
    createdAt: '2026-12-01T09:00:00.000Z',
    createdBy: null,
    expiresAt: '2026-12-02T09:00:00.000Z',
    deliveredAt: '2026-12-01T09:00:30.000Z',
    completedAt: '2026-12-01T09:01:00.000Z',
    ...overrides,
  }
}

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

interface Stub {
  commands: DeviceCommand[]
  posted: unknown[]
  commandPosts: Response | null
}

function stubApi({ me = owner, dev = device(), commands = [] as DeviceCommand[], post = null as Response | null } = {}) {
  const stub: Stub = { commands, posted: [], commandPosts: post }
  const fetchMock = vi.fn(async (request: Request) => {
    const { pathname } = new URL(request.url)
    if (pathname === '/api/v1/me') return json(me)
    if (pathname === `/api/v1/devices/${id}`) return json(dev, 200)
    if (pathname === `/api/v1/devices/${id}/commands`) {
      if (request.method === 'POST') {
        stub.posted.push(await request.json())
        if (stub.commandPosts) return stub.commandPosts
        const created = command({ status: 'pending', result: null, completedAt: null, deliveredAt: null })
        stub.commands = [created, ...stub.commands]
        return json(created, 201)
      }
      return json({ items: stub.commands })
    }
    if (pathname === `/api/v1/devices/${id}/log-uploads`) {
      return json({ items: [{ id: logId, commandId: null, sizeBytes: 3_000_000, createdAt: '2026-12-01T09:01:00.000Z' }] })
    }
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return stub
}

const asRole = (role: Me['role']): Me => ({ ...owner, role })

describe('device commands', () => {
  it('lists commands with status and times, the error as plain text, and a download for a log bundle', async () => {
    const markup = '<img src=x onerror="document.title=1"> https://evil.example'
    stubApi({
      commands: [
        command({ id: 'a', type: 'upload_logs', payload: { sinceHours: 6 }, result: { logId } }),
        command({ id: 'b', status: 'failed', result: { error: markup } }),
        command({ id: 'c', status: 'pending', result: null, completedAt: null }),
      ],
    })
    renderApp(`/devices/${id}`)

    const list = await screen.findByRole('list', { name: 'Recent commands' })
    expect(await within(list).findByText('Request logs, last 6 h')).toBeInTheDocument()
    expect(within(list).getByText('Failed')).toBeInTheDocument()
    expect(within(list).getByText('Pending')).toBeInTheDocument()
    expect(within(list).getByText(`Error: ${markup}`)).toBeInTheDocument()
    expect(list.querySelector('img, a[href*="evil"]')).toBeNull()
    expect(await within(list).findByRole('link', { name: /Download logs/ })).toHaveAttribute(
      'href',
      `/api/v1/devices/${id}/log-uploads/${logId}/download`,
    )
  })

  it('reboots after a confirmation and shows the new pending command', async () => {
    const stub = stubApi()
    renderApp(`/devices/${id}`)

    await screen.findByText('No commands have been sent to this device.')
    await userEvent.click(screen.getByRole('button', { name: 'Reboot' }))
    expect(stub.posted).toHaveLength(0)
    await userEvent.click(await screen.findByRole('button', { name: 'Reboot device' }))

    await waitFor(() => expect(stub.posted).toEqual([{ type: 'reboot', payload: null }]))
    const list = await screen.findByRole('list', { name: 'Recent commands' })
    expect(within(list).getByText('Pending')).toBeInTheDocument()
  })

  it('requests logs with the chosen hours, and refuses a value out of range', async () => {
    const stub = stubApi()
    renderApp(`/devices/${id}`)

    await userEvent.click(await screen.findByRole('button', { name: 'Request logs' }))
    const hours = await screen.findByLabelText(/Hours of logs/)
    expect(hours).toHaveValue(24)
    await userEvent.clear(hours)
    await userEvent.type(hours, '169')
    expect(screen.getByText(/Enter a whole number from 1 to 168/)).toBeInTheDocument()
    expect(hours).toBeInvalid()
    const submit = within(screen.getByRole('alertdialog')).getByRole('button', { name: 'Request logs' })
    expect(submit).toBeDisabled()

    await userEvent.clear(hours)
    await userEvent.type(hours, '48')
    await userEvent.click(submit)
    await waitFor(() => expect(stub.posted).toEqual([{ type: 'upload_logs', payload: { sinceHours: 48 } }]))
  })

  it('says so when the device has too many open commands', async () => {
    stubApi({ post: json({ code: 'too_many_commands', status: 409 }, 409) })
    renderApp(`/devices/${id}`)

    await userEvent.click(await screen.findByRole('button', { name: 'Reboot' }))
    await userEvent.click(await screen.findByRole('button', { name: 'Reboot device' }))
    expect(await screen.findByText(/already has 5 open commands/)).toBeInTheDocument()
  })

  it.each(['viewer', 'editor'] as const)('hides the actions from a %s but still lists commands', async (role) => {
    stubApi({ me: asRole(role), commands: [command()] })
    renderApp(`/devices/${id}`)

    await screen.findByRole('list', { name: 'Recent commands' })
    expect(screen.queryByRole('button', { name: 'Reboot' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Request logs' })).not.toBeInTheDocument()
  })

  it('hides the actions for a revoked device', async () => {
    stubApi({ dev: device({ status: 'revoked', revokedAt: '2026-12-01T10:00:00.000Z' }), commands: [command()] })
    renderApp(`/devices/${id}`)

    await screen.findByRole('list', { name: 'Recent commands' })
    expect(screen.queryByRole('button', { name: 'Reboot' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Request logs' })).not.toBeInTheDocument()
  })

  const commandListCalls = () =>
    vi.mocked(fetch).mock.calls.filter(([r]) => {
      const request = r as Request
      return request.method === 'GET' && new URL(request.url).pathname.endsWith('/commands')
    }).length
  const open = (createdAt: string) => command({ status: 'pending', result: null, completedAt: null, createdAt })

  it('polls every 3 s while a fresh command is open and stops once none is', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    try {
      const stub = stubApi({ commands: [open(new Date().toISOString())] })
      renderApp(`/devices/${id}`)
      const list = await screen.findByRole('list', { name: 'Recent commands' })
      expect(within(list).getByText('Pending')).toBeInTheDocument()

      stub.commands = [command()]
      await vi.advanceTimersByTimeAsync(3_500)
      expect(await within(list).findByText('Succeeded')).toBeInTheDocument()
      const before = commandListCalls()
      await vi.advanceTimersByTimeAsync(60_000)
      expect(commandListCalls()).toBe(before)
    } finally {
      vi.useRealTimers()
    }
  })

  it('slows to the check-in interval once the open command is over two minutes old', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    try {
      stubApi({ commands: [open(new Date(Date.now() - 5 * 60_000).toISOString())] })
      renderApp(`/devices/${id}`)
      await screen.findByRole('list', { name: 'Recent commands' })
      const before = commandListCalls()
      await vi.advanceTimersByTimeAsync(20_000)
      expect(commandListCalls()).toBe(before)
      await vi.advanceTimersByTimeAsync(11_000)
      expect(commandListCalls()).toBe(before + 1)
    } finally {
      vi.useRealTimers()
    }
  })

  it('does not poll an offline device', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    try {
      stubApi({ dev: device({ status: 'offline' }), commands: [open(new Date().toISOString())] })
      renderApp(`/devices/${id}`)
      await screen.findByRole('list', { name: 'Recent commands' })
      const before = commandListCalls()
      await vi.advanceTimersByTimeAsync(60_000)
      expect(commandListCalls()).toBe(before)
    } finally {
      vi.useRealTimers()
    }
  })

  it('words known device errors and shows unknown ones as sent', async () => {
    stubApi({
      commands: [
        command({ id: 'a', status: 'failed', result: { error: 'upload_missing' } }),
        command({ id: 'b', status: 'failed', result: { error: 'boom' } }),
      ],
    })
    renderApp(`/devices/${id}`)
    expect(await screen.findByText(/no log bundle arrived/)).toBeInTheDocument()
    expect(screen.getByText('Error: boom')).toBeInTheDocument()
  })
})
