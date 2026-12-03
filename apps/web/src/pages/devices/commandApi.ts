import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'

import { api, ApiError, type Schemas } from '@/api/client'
import { pollInterval } from '@/pages/media/mediaApi'

import type { DeviceStatus } from './deviceApi'

/** A device command as listed (api-spec.md §4.2, D17). */
export type DeviceCommand = Schemas['DeviceCommandView']
export type CommandStatus = Schemas['DeviceCommandStatus']
export type LogUpload = Schemas['LogUploadView']

/** `sinceHours` of a log request: an integer from 1 to 168, default 24 (api-spec.md §4.2). */
export const sinceHoursRange = { min: 1, max: 168, default: 24 } as const

/** A command the device has not answered yet; the page polls while one exists. */
export const isOpen = (status: CommandStatus) => status === 'pending' || status === 'delivered'

const commandsKey = (id: string) => ['devices', 'commands', id] as const
const uploadsKey = (id: string) => ['devices', 'log-uploads', id] as const

/** Poll fast for two minutes after the newest open command was issued, then at the check-in interval. */
const freshFor = 120_000
const slowPollInterval = 30_000

/**
 * `GET /api/v1/devices/{id}/commands`: the last 50, newest first. Polls while a command is open
 * and the device can answer it: every 3 s for the first two minutes after the newest open command
 * was issued, then every 30 s. An offline device (or a lost command) is not polled for 24 hours.
 */
export function useDeviceCommands(id: string, deviceStatus: DeviceStatus) {
  return useQuery({
    queryKey: commandsKey(id),
    refetchInterval: (query) => {
      if (deviceStatus === 'offline' || deviceStatus === 'revoked' || deviceStatus === 'pending') return false
      const open = query.state.data?.find((c) => isOpen(c.status))
      if (!open) return false
      return Date.now() - Date.parse(open.createdAt) < freshFor ? pollInterval : slowPollInterval
    },
    queryFn: async () => {
      const { data, response } = await api.GET('/api/v1/devices/{id}/commands', { params: { path: { id } } })
      if (!data) throw new ApiError(response.status)
      return data.items
    },
  })
}

/**
 * `GET /api/v1/devices/{id}/log-uploads` (Admin+): the bundles still on offer (30 days). Keyed by
 * the logIds of the succeeded commands, so a new bundle brings a refetch even when another leaves
 * the 50-command window; it also refetches on window focus, so an expired bundle's link goes.
 */
export function useLogUploads(id: string, enabled: boolean, commands: DeviceCommand[] | undefined) {
  const logIds = (commands ?? [])
    .map((c) => (c.status === 'succeeded' ? readResult(c.result).logId : null))
    .filter((logId) => logId !== null)
    .sort()
    .join(',')
  return useQuery({
    queryKey: [...uploadsKey(id), logIds],
    enabled,
    staleTime: 0,
    refetchOnWindowFocus: true,
    queryFn: async () => {
      const { data, response } = await api.GET('/api/v1/devices/{id}/log-uploads', { params: { path: { id } } })
      if (!data) throw new ApiError(response.status)
      return data.items
    },
  })
}

/** A rejected command POST: the status and the API's stable error code. */
export class CommandError extends ApiError {
  readonly code: string | null

  constructor(status: number, code: string | null) {
    super(status)
    this.code = code
  }
}

/** `POST /api/v1/devices/{id}/commands` (Admin+); refetches the list so the new command shows. */
export function useIssueCommand(id: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: async (body: Schemas['CreateCommandRequest']) => {
      const { data, error, response } = await api.POST('/api/v1/devices/{id}/commands', {
        params: { path: { id } },
        body,
      })
      if (!data) {
        const code = error && typeof error === 'object' && 'code' in error ? String(error.code) : null
        throw new CommandError(response.status, code)
      }
      return data
    },
    onSettled: (_data, error) => {
      // A 409 means the device changed under the page: refetch it, so the buttons go.
      if (error instanceof CommandError && error.status === 409) {
        void queryClient.invalidateQueries({ queryKey: ['devices', 'detail', id] })
      }
      return queryClient.invalidateQueries({ queryKey: commandsKey(id) })
    },
  })
}

/** The device's `result` of an answered command: only `error` and `logId` are read, as text. */
export function readResult(result: unknown): { error: string | null; logId: string | null } {
  const object = result && typeof result === 'object' ? (result as Record<string, unknown>) : {}
  return {
    error: typeof object.error === 'string' ? object.error : null,
    logId: typeof object.logId === 'string' ? object.logId : null,
  }
}

const errorTexts: Record<string, string> = {
  upload_missing: 'The device reported success but no log bundle arrived.',
  too_large: 'The log bundle was too large to upload.',
  unsupported_command: 'The player does not support this command.',
}

/** A readable sentence for a known error code of the device; anything else as the device sent it. */
export function errorText(error: string) {
  return errorTexts[error] ?? error
}

/** `payload.sinceHours` of an `upload_logs` command, or null. */
export function readSinceHours(payload: unknown): number | null {
  const value = payload && typeof payload === 'object' ? (payload as Record<string, unknown>).sinceHours : null
  return typeof value === 'number' ? value : null
}
