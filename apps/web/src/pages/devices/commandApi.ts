import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'

import { api, ApiError, type Schemas } from '@/api/client'
import { pollInterval } from '@/pages/media/mediaApi'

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

/** `GET /api/v1/devices/{id}/commands`: the last 50, newest first. Polls while any is open. */
export function useDeviceCommands(id: string) {
  return useQuery({
    queryKey: commandsKey(id),
    refetchInterval: (query) => (query.state.data?.some((c) => isOpen(c.status)) ? pollInterval : false),
    queryFn: async () => {
      const { data, response } = await api.GET('/api/v1/devices/{id}/commands', { params: { path: { id } } })
      if (!data) throw new ApiError(response.status)
      return data.items
    },
  })
}

/**
 * `GET /api/v1/devices/{id}/log-uploads` (Admin+): the bundles still on offer (30 days). Keyed by
 * the commands' latest state, so a command that just succeeded brings its bundle in.
 */
export function useLogUploads(id: string, enabled: boolean, commands: DeviceCommand[] | undefined) {
  const finished = commands?.filter((c) => c.status === 'succeeded' && c.type === 'upload_logs').length ?? 0
  return useQuery({
    queryKey: [...uploadsKey(id), finished],
    enabled,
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
    onSettled: () => queryClient.invalidateQueries({ queryKey: commandsKey(id) }),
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

/** `payload.sinceHours` of an `upload_logs` command, or null. */
export function readSinceHours(payload: unknown): number | null {
  const value = payload && typeof payload === 'object' ? (payload as Record<string, unknown>).sinceHours : null
  return typeof value === 'number' ? value : null
}
