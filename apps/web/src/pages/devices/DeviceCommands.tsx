import { Download, FileText, Power } from 'lucide-react'
import { useState } from 'react'

import type { Schemas } from '@/api/client'
import {
  AlertDialog,
  AlertDialogCancel,
  AlertDialogContent,
  AlertDialogDescription,
  AlertDialogFooter,
  AlertDialogHeader,
  AlertDialogTitle,
  AlertDialogTrigger,
} from '@/components/ui/alert-dialog'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { formatBytes, formatDateTime } from './format'
import { hasRole, useMe } from '@/lib/session'

import {
  type CommandStatus,
  CommandError,
  type DeviceCommand,
  errorText,
  readResult,
  readSinceHours,
  sinceHoursRange,
  useDeviceCommands,
  useIssueCommand,
  useLogUploads,
} from './commandApi'
import type { DeviceDetail } from './deviceApi'

const statusLabels: Record<CommandStatus, string> = {
  pending: 'Pending',
  delivered: 'Delivered',
  succeeded: 'Succeeded',
  failed: 'Failed',
  expired: 'Expired',
}

const statusStyles: Record<CommandStatus, string> = {
  pending: 'bg-sky-100 text-sky-900 dark:bg-sky-950 dark:text-sky-200',
  delivered: 'bg-sky-100 text-sky-900 dark:bg-sky-950 dark:text-sky-200',
  succeeded: 'bg-emerald-100 text-emerald-900 dark:bg-emerald-950 dark:text-emerald-200',
  failed: 'bg-red-100 text-red-900 dark:bg-red-950 dark:text-red-200',
  expired: 'bg-muted text-muted-foreground',
}

/**
 * Commands to the screen and their outcome (D17, api-spec.md §4.2). Administrators issue them
 * (never on a revoked or unpaired device); every role sees the list. Everything the device
 * answered, the error text above all, is only ever rendered as React text (security.md DEV-3).
 */
export function DeviceCommands({ device }: { device: DeviceDetail }) {
  const { data: me } = useMe()
  const admin = !!me && hasRole(me.role, 'administrator')
  const canIssue = admin && device.status !== 'revoked' && device.activatedAt !== null
  const commands = useDeviceCommands(device.id, device.status)
  const uploads = useLogUploads(device.id, admin, commands.data)

  return (
    <section aria-labelledby="device-commands" className="mt-4 min-w-0 rounded-lg border bg-card p-4">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h2 id="device-commands" className="text-base font-semibold">
          Commands
        </h2>
        {canIssue && (
          <div className="flex flex-wrap gap-2">
            <RebootButton device={device} />
            <RequestLogsButton device={device} />
          </div>
        )}
      </div>

      {commands.isError && !commands.data && (
        <div role="alert" className="mt-3 flex flex-wrap items-center gap-2 text-sm">
          <p>The commands could not be loaded.</p>
          <Button variant="outline" className="min-h-11 px-4" onClick={() => void commands.refetch()}>
            Try again
          </Button>
        </div>
      )}
      {!commands.data && !commands.isError && (
        <p role="status" className="mt-3 text-sm text-muted-foreground">
          Loading commands…
        </p>
      )}
      {commands.data && commands.data.length === 0 && (
        <p className="mt-3 text-sm text-muted-foreground">No commands have been sent to this device.</p>
      )}
      {commands.data && commands.data.length > 0 && (
        <ul aria-label="Recent commands" className="mt-3 grid gap-2 md:grid-cols-2">
          {commands.data.map((command) => (
            <CommandItem
              key={command.id}
              command={command}
              deviceId={device.id}
              upload={admin ? uploads.data?.find((u) => u.id === readResult(command.result).logId) : undefined}
            />
          ))}
        </ul>
      )}
    </section>
  )
}

function CommandItem({
  command,
  deviceId,
  upload,
}: {
  command: DeviceCommand
  deviceId: string
  upload: Schemas['LogUploadView'] | undefined
}) {
  const { error, logId } = readResult(command.result)
  const hours = readSinceHours(command.payload)
  const title =
    command.type === 'reboot' ? 'Reboot' : `Request logs${hours !== null ? `, last ${hours} h` : ''}`
  return (
    <li className="min-w-0 rounded-md border p-3 text-sm">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <span className="font-medium">{title}</span>
        <Badge className={statusStyles[command.status]}>{statusLabels[command.status]}</Badge>
      </div>
      <p className="mt-1 text-muted-foreground">Issued {formatDateTime(command.createdAt)}</p>
      {command.completedAt && <p className="text-muted-foreground">Answered {formatDateTime(command.completedAt)}</p>}
      {command.status === 'expired' && (
        <p className="text-muted-foreground">Expired {formatDateTime(command.expiresAt)}</p>
      )}
      {error && <p className="mt-1 whitespace-pre-wrap text-destructive wrap-anywhere">Error: {errorText(error)}</p>}
      {upload && logId && (
        <Button asChild variant="outline" className="mt-2 min-h-11 px-4">
          {/* A plain navigation: the API redirects to a short-lived URL, which is never stored. */}
          <a href={`/api/v1/devices/${deviceId}/log-uploads/${logId}/download`}>
            <Download aria-hidden />
            Download logs ({formatBytes(upload.sizeBytes)})
          </a>
        </Button>
      )}
    </li>
  )
}

function problemText(error: unknown) {
  if (error instanceof CommandError && error.status === 409) {
    return error.code === 'too_many_commands'
      ? 'This device already has 5 open commands. Wait for them to finish or expire.'
      : 'This device can no longer take commands.'
  }
  return 'The command could not be sent. Try again.'
}

function RebootButton({ device }: { device: DeviceDetail }) {
  const issue = useIssueCommand(device.id)
  const [open, setOpen] = useState(false)
  return (
    <AlertDialog
      open={open}
      onOpenChange={(next) => {
        setOpen(next)
        if (!next) issue.reset()
      }}
    >
      <AlertDialogTrigger asChild>
        <Button variant="outline" className="min-h-11 px-4">
          <Power aria-hidden />
          Reboot
        </Button>
      </AlertDialogTrigger>
      <AlertDialogContent>
        <AlertDialogHeader>
          <AlertDialogTitle className="wrap-anywhere">Reboot {device.name}?</AlertDialogTitle>
          <AlertDialogDescription>
            The screen restarts at its next check-in, within about a minute, and goes dark for a short while. It keeps
            playing its content afterwards.
          </AlertDialogDescription>
        </AlertDialogHeader>
        {issue.isError && (
          <p role="alert" className="text-sm text-destructive">
            {problemText(issue.error)}
          </p>
        )}
        <AlertDialogFooter>
          <AlertDialogCancel className="min-h-11 px-4">Cancel</AlertDialogCancel>
          <Button
            className="min-h-11 px-4"
            disabled={issue.isPending}
            onClick={() => issue.mutateAsync({ type: 'reboot', payload: null }).then(() => setOpen(false), () => {})}
          >
            {issue.isPending ? 'Sending…' : 'Reboot device'}
          </Button>
        </AlertDialogFooter>
      </AlertDialogContent>
    </AlertDialog>
  )
}

function RequestLogsButton({ device }: { device: DeviceDetail }) {
  const issue = useIssueCommand(device.id)
  const [open, setOpen] = useState(false)
  const [hours, setHours] = useState(String(sinceHoursRange.default))
  const value = Number(hours)
  const valid = /^\d+$/.test(hours) && value >= sinceHoursRange.min && value <= sinceHoursRange.max
  return (
    <AlertDialog
      open={open}
      onOpenChange={(next) => {
        setOpen(next)
        if (!next) {
          issue.reset()
          setHours(String(sinceHoursRange.default))
        }
      }}
    >
      <AlertDialogTrigger asChild>
        <Button variant="outline" className="min-h-11 px-4">
          <FileText aria-hidden />
          Request logs
        </Button>
      </AlertDialogTrigger>
      <AlertDialogContent>
        <form
          className="grid gap-4"
          onSubmit={(event) => {
            event.preventDefault()
            if (!valid || issue.isPending) return
            issue
              .mutateAsync({ type: 'upload_logs', payload: { sinceHours: value } })
              .then(() => setOpen(false), () => {})
          }}
        >
          <AlertDialogHeader>
            <AlertDialogTitle className="wrap-anywhere">Request logs from {device.name}?</AlertDialogTitle>
            <AlertDialogDescription>
              The screen uploads its recent logs at its next check-in. They can hold personal data, such as network
              addresses, and are kept for 30 days.
            </AlertDialogDescription>
          </AlertDialogHeader>
          <div className="grid gap-1.5">
            <Label htmlFor="since-hours">Hours of logs ({sinceHoursRange.min} to {sinceHoursRange.max})</Label>
            <Input
              id="since-hours"
              type="number"
              inputMode="numeric"
              min={sinceHoursRange.min}
              max={sinceHoursRange.max}
              step={1}
              className="min-h-11"
              value={hours}
              aria-invalid={!valid}
              aria-describedby={valid ? undefined : 'since-hours-error'}
              onChange={(event) => setHours(event.target.value)}
            />
            {!valid && (
              <p id="since-hours-error" className="text-sm text-destructive">
                Enter a whole number from {sinceHoursRange.min} to {sinceHoursRange.max}.
              </p>
            )}
          </div>
          {issue.isError && (
            <p role="alert" className="text-sm text-destructive">
              {problemText(issue.error)}
            </p>
          )}
          <AlertDialogFooter>
            <AlertDialogCancel className="min-h-11 px-4">Cancel</AlertDialogCancel>
            <Button type="submit" className="min-h-11 px-4" disabled={!valid || issue.isPending}>
              {issue.isPending ? 'Sending…' : 'Request logs'}
            </Button>
          </AlertDialogFooter>
        </form>
      </AlertDialogContent>
    </AlertDialog>
  )
}
