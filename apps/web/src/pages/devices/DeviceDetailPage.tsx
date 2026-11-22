import { Ban, ChevronLeft, Pencil } from 'lucide-react'
import { type ReactNode, useState } from 'react'
import { Link, useParams } from 'react-router'

import { ApiError, type Schemas } from '@/api/client'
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
import { Button } from '@/components/ui/button'
import { hasRole, useMe } from '@/lib/session'
import { DeploymentStatusBadge } from '@/pages/campaigns/DeploymentStatusBadge'
import { progressLabel } from '@/pages/campaigns/format'

import { type DeviceDetail, useDevice, useRevokeDevice } from './deviceApi'
import { DeviceStatusBadge } from './DeviceStatusBadge'
import {
  fitLabels,
  formatBytes,
  formatDateTime,
  formatDuration,
  formatLastSeen,
  formatPercent,
  formatResolution,
  formatRotation,
  formatYesNo,
} from './format'

const playerStatusLabels: Record<NonNullable<Schemas['PlayerStatus']>, string> = {
  pairing: 'Showing a pairing code',
  idle: 'Idle',
  playing: 'Playing',
  fallback: 'Fallback screen',
  error: 'Error',
}

/**
 * One device (api-spec.md §4.2 detail). Everything under Player, Health and Inventory is
 * device-supplied (security.md DEV-3): it is only ever rendered as React text, never as HTML.
 */
export function DeviceDetailPage() {
  const { id = '' } = useParams()
  const query = useDevice(id)

  if (!query.data && !query.isError) {
    return (
      <p role="status" className="text-muted-foreground">
        Loading device…
      </p>
    )
  }

  // A failed background refetch keeps what was loaded; only a first load that fails ends here.
  if (!query.data) {
    const notFound = query.error instanceof ApiError && query.error.status === 404
    return (
      <section aria-labelledby="page-title">
        <BackLink />
        <h1 id="page-title" className="mt-4 text-2xl font-semibold tracking-tight">
          {notFound ? 'Device not found' : 'The device could not be loaded'}
        </h1>
        {!notFound && (
          <Button variant="outline" className="mt-4 min-h-11 px-4" onClick={() => void query.refetch()}>
            Try again
          </Button>
        )}
      </section>
    )
  }

  const device = query.data.device
  // `reported`, `health` and `player` all come from the device's first check-in.
  const seen = device.reported !== null || device.health !== null || device.player !== null

  return (
    <section aria-labelledby="page-title">
      <BackLink />
      <div className="mt-4 flex flex-wrap items-start justify-between gap-4">
        <div className="min-w-0">
          <div className="flex flex-wrap items-center gap-x-3 gap-y-1">
            <h1 id="page-title" tabIndex={-1} className="text-2xl font-semibold tracking-tight wrap-anywhere outline-none">
              {device.name}
            </h1>
            <DeviceStatusBadge status={device.status} />
          </div>
          <p className="mt-1 text-muted-foreground wrap-anywhere">{device.location ?? 'No location'}</p>
        </div>
        <DeviceActions device={device} />
      </div>

      {query.isError && <StaleWarning onRetry={() => void query.refetch()} />}

      {!seen && <NotSeenYet device={device} />}

      <div className="mt-6 grid gap-4 lg:grid-cols-2">
        <DetailCard title="Status">
          <Field label="Status" value={<DeviceStatusBadge status={device.status} />} />
          <Field label="Last seen" value={lastSeen(device.lastSeenAt)} />
          <Field label="Activated" value={formatDateTime(device.activatedAt) ?? 'Not paired yet'} />
          {device.revokedAt && <Field label="Revoked" value={formatDateTime(device.revokedAt)} />}
          <Field label="Created" value={formatDateTime(device.createdAt)} />
          <Field label="Device ID" value={<span className="font-mono text-xs">{device.id}</span>} />
        </DetailCard>

        <DisplayCard device={device} />

        <ContentCard device={device} />

        {seen && <PlayerCard device={device} />}
        {seen && <HealthCard health={device.health} />}
        {seen && <InventoryCard inventory={device.inventory} />}
      </div>
    </section>
  )
}

function BackLink() {
  return (
    <Link
      to="/devices"
      className="-ml-2 inline-flex min-h-11 items-center gap-1 rounded-md px-2 text-sm font-medium text-muted-foreground hover:text-foreground focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
    >
      <ChevronLeft aria-hidden className="size-4" />
      Devices
    </Link>
  )
}

/** Administrator actions on this device. Viewers and Editors get none (api-spec.md §3.1). */
function DeviceActions({ device }: { device: DeviceDetail }) {
  const { data: me } = useMe()
  if (!me || !hasRole(me.role, 'administrator')) return null
  return (
    <div className="flex flex-wrap gap-2">
      <Button asChild variant="outline" className="min-h-11 px-4">
        <Link to={`/devices/${device.id}/edit`}>
          <Pencil aria-hidden />
          Edit
        </Link>
      </Button>
      <RevokeButton device={device} />
    </div>
  )
}

/**
 * Revoke after a confirmation (api-spec.md §4.2): the screen's credential stops working at once.
 * Stays mounted after the revoke, to announce it and to put focus on the page heading, since the
 * button that opened the dialog is gone by then.
 */
function RevokeButton({ device }: { device: DeviceDetail }) {
  const revoke = useRevokeDevice(device.id)
  const [open, setOpen] = useState(false)
  const revoked = device.status === 'revoked'
  return (
    <>
      <span role="status" className="sr-only">
        {revoke.isSuccess ? `${device.name} is revoked.` : ''}
      </span>
      {/* Kept while open, so it closes normally after the refetch shows the device revoked. */}
      {(!revoked || open) && (
        <AlertDialog
          open={open}
          onOpenChange={(next) => {
            setOpen(next)
            if (!next) revoke.reset()
          }}
        >
          {!revoked && (
            <AlertDialogTrigger asChild>
              <Button variant="destructive" className="min-h-11 px-4">
                <Ban aria-hidden />
                Revoke
              </Button>
            </AlertDialogTrigger>
          )}
          <AlertDialogContent
            onCloseAutoFocus={(event) => {
              if (!revoke.isSuccess) return
              event.preventDefault()
              document.getElementById('page-title')?.focus()
            }}
          >
            <AlertDialogHeader>
              <AlertDialogTitle className="wrap-anywhere">Revoke {device.name}?</AlertDialogTitle>
              <AlertDialogDescription>
                {device.activatedAt !== null
                  ? 'The screen loses access at its next request, clears its content and shows a new pairing code. To use it again, claim it into this device.'
                  : 'No screen was ever paired with this device. Revoking retires it; a screen can still be claimed into it later.'}
              </AlertDialogDescription>
            </AlertDialogHeader>
            {revoke.isError && (
              <p role="alert" className="text-sm text-destructive">
                The device could not be revoked. Try again.
              </p>
            )}
            <AlertDialogFooter>
              <AlertDialogCancel className="min-h-11 px-4">Cancel</AlertDialogCancel>
              <Button
                variant="destructive"
                className="min-h-11 px-4"
                disabled={revoke.isPending || revoke.isSuccess}
                onClick={() => revoke.mutateAsync().then(() => setOpen(false), () => {})}
              >
                {revoke.isPending ? 'Revoking…' : 'Revoke device'}
              </Button>
            </AlertDialogFooter>
          </AlertDialogContent>
        </AlertDialog>
      )}
    </>
  )
}

function NotSeenYet({ device }: { device: DeviceDetail }) {
  return (
    <div role="note" className="mt-6 rounded-lg border border-dashed p-4">
      <p className="font-medium">Not seen yet</p>
      <p className="mt-1 text-sm text-muted-foreground">
        {device.activatedAt === null
          ? 'This device has not been paired with a screen yet. '
          : 'This device has not checked in since it was paired. '}
        Player, health and inventory appear after its first check-in.
      </p>
    </div>
  )
}

/** Shown over cached data when refreshing it failed. */
export function StaleWarning({ onRetry }: { onRetry: () => void }) {
  return (
    <div role="alert" className="my-4 flex flex-wrap items-center justify-between gap-2 rounded-lg border border-amber-300 p-3 text-sm dark:border-amber-800">
      <p>Could not refresh. This may be out of date.</p>
      <Button variant="outline" className="min-h-11 px-4" onClick={onRetry}>
        Try again
      </Button>
    </div>
  )
}

function DisplayCard({ device }: { device: DeviceDetail }) {
  const { display } = device
  const detected = display.detected
  return (
    <DetailCard title="Display">
      <Field label="Rotation" value={formatRotation(display.rotation)} />
      <Field
        label="Default fit"
        value={display.defaultFit ? fitLabels[display.defaultFit] : 'Organization default'}
      />
      <Field label="Resolution override" value={formatResolution(display.resolutionOverride) ?? 'None'} />
      <Field label="Effective resolution" value={formatResolution(display.effective)} />
      {detected && (
        <>
          <Field label="Screen connected" value={formatYesNo(detected.connected)} />
          <Field
            label="Detected mode"
            value={
              formatResolution(detected) &&
              `${formatResolution(detected)}${detected.refreshHz != null ? ` @ ${detected.refreshHz} Hz` : ''}`
            }
          />
        </>
      )}
    </DetailCard>
  )
}

/**
 * What the device should play (`desired`) and whether it reports playing it (principle 7,
 * api-spec.md §4.2). `desired` and `pendingAssignment` come from the server; `reported` and the
 * error text come from the device and are rendered as plain text.
 */
function ContentCard({ device }: { device: DeviceDetail }) {
  const { desired, pendingAssignment: waiting, reported } = device
  const progress = desired ? progressLabel(desired.progress) : null
  const inSync = desired && reported?.manifestHash ? reported.manifestHash === desired.manifestHash : null
  return (
    <DetailCard title="Content">
      {!desired && !waiting && <p className="text-sm text-muted-foreground sm:col-span-2">Nothing is assigned to this screen yet.</p>}
      {desired && (
        <>
          <Field
            label="Should play"
            value={
              <Link to={`/deployments/${desired.deploymentId}`} className="font-medium underline underline-offset-4">
                {desired.campaign.name}, version {desired.deploymentVersion}
              </Link>
            }
          />
          <Field label="Campaign" value={<Link to={`/campaigns/${desired.campaign.id}`} className="underline underline-offset-4">{desired.campaign.name}</Link>} />
          <Field
            label="Playlist"
            value={
              desired.playlist ? (
                <Link to={`/playlists/${desired.playlist.id}`} className="underline underline-offset-4">
                  {desired.playlist.name}
                </Link>
              ) : null
            }
          />
          <Field label="Assigned" value={formatDateTime(desired.assignedAt)} />
          <Field label="Status" value={<DeploymentStatusBadge status={desired.status} />} />
          {progress && <Field label="Progress" value={progress} />}
          {desired.error && (
            <Field
              label="Error"
              value={<span className="text-destructive">{desired.error.message ? `${desired.error.code}: ${desired.error.message}` : desired.error.code}</span>}
            />
          )}
          <Field
            label="Reports"
            value={inSync === null ? 'Nothing reported yet' : inSync ? 'Playing this version' : 'Playing another version'}
          />
        </>
      )}
      {waiting && (
        <>
          <Field
            label="Next"
            value={
              <Link to={`/deployments/${waiting.deploymentId}`} className="font-medium underline underline-offset-4">
                Version {waiting.deploymentVersion}
              </Link>
            }
          />
          <Field
            label="Next status"
            value={<DeploymentStatusBadge status={waiting.status === 'failed' ? 'preparing_failed' : waiting.status} />}
          />
          {waiting.error && (
            <Field
              label="Next error"
              value={<span className="text-destructive">{waiting.error.message ? `${waiting.error.code}: ${waiting.error.message}` : waiting.error.code}</span>}
            />
          )}
        </>
      )}
    </DetailCard>
  )
}

function PlayerCard({ device }: { device: DeviceDetail }) {
  const { reported, player } = device
  const update = player?.updateState
  return (
    <DetailCard title="Player">
      <Field label="Version" value={player?.version} />
      <Field
        label="Player status"
        value={reported?.playerStatus ? playerStatusLabels[reported.playerStatus] : null}
      />
      <Field label="Last sync" value={formatDateTime(reported?.lastSyncAt ?? null) ?? 'Never'} />
      <Field label="Clock synchronized" value={formatYesNo(reported?.clockSynced ?? null)} />
      {update?.pendingVersion && <Field label="Update pending" value={update.pendingVersion} />}
      {update?.failedVersion && (
        <Field
          label="Update failed"
          value={`${update.failedVersion}${update.failedAt ? `, ${formatDateTime(update.failedAt)}` : ''}`}
        />
      )}
    </DetailCard>
  )
}

function HealthCard({ health }: { health: DeviceDetail['health'] }) {
  if (!health) return null
  const disk =
    health.diskFreeBytes != null && health.diskTotalBytes != null
      ? `${formatBytes(health.diskFreeBytes)} free of ${formatBytes(health.diskTotalBytes)}`
      : formatBytes(health.diskFreeBytes)
  return (
    <DetailCard title="Health">
      <Field label="CPU" value={formatPercent(health.cpuPercent)} />
      <Field label="Memory" value={formatPercent(health.memoryPercent)} />
      <Field label="CPU temperature" value={health.cpuTempC == null ? null : `${health.cpuTempC.toFixed(1)} °C`} />
      <Field label="Throttled" value={formatYesNo(health.throttled)} />
      <Field label="Storage" value={disk} />
      <Field label="Uptime" value={formatDuration(health.uptimeSeconds)} />
    </DetailCard>
  )
}

function InventoryCard({ inventory }: { inventory: DeviceDetail['inventory'] }) {
  if (!inventory) {
    return (
      <DetailCard title="Inventory">
        <p className="text-sm text-muted-foreground">No inventory reported yet.</p>
      </DetailCard>
    )
  }
  const edid = inventory.edid
  return (
    <DetailCard title="Inventory">
      <Field label="Model" value={inventory.model} />
      <Field label="Serial" value={inventory.serial} />
      <Field label="Operating system" value={inventory.os} />
      <Field label="Kernel" value={inventory.kernel} />
      <Field label="Renderer" value={inventory.rendererVersion} />
      <Field label="mpv" value={inventory.mpvVersion} />
      {edid && (
        <Field
          label="Screen (EDID)"
          value={[edid.manufacturer, edid.model, edid.serial && `serial ${edid.serial}`, edid.preferredMode]
            .filter(Boolean)
            .join(' · ')}
        />
      )}
      {inventory.modes && inventory.modes.length > 0 && <Field label="Modes" value={inventory.modes.join(', ')} />}
      {inventory.network?.map((nic, index) => (
        <Field
          key={`${nic.name ?? ''}-${index}`}
          label={`Network${nic.name ? ` ${nic.name}` : ''}`}
          value={[
            nic.ipv4?.join(', '),
            nic.mac,
            nic.wifiSsid && `Wi-Fi “${nic.wifiSsid}”`,
            nic.signalDbm != null && `${nic.signalDbm} dBm`,
          ]
            .filter(Boolean)
            .join(' · ')}
        />
      ))}
    </DetailCard>
  )
}

function lastSeen(iso: string | null) {
  const relative = formatLastSeen(iso)
  return relative ? `${relative} (${formatDateTime(iso)})` : 'Never'
}

function DetailCard({ title, children }: { title: string; children: ReactNode }) {
  const id = `device-${title.toLowerCase()}`
  return (
    <section aria-labelledby={id} className="min-w-0 rounded-lg border bg-card p-4">
      <h2 id={id} className="text-base font-semibold">
        {title}
      </h2>
      <dl className="mt-3 grid gap-x-4 gap-y-2 text-sm sm:grid-cols-[minmax(0,10rem)_minmax(0,1fr)]">{children}</dl>
    </section>
  )
}

/** A label and its value; device-supplied strings arrive here as plain text children. */
function Field({ label, value }: { label: string; value: ReactNode }) {
  return (
    <div className="grid gap-0.5 sm:col-span-2 sm:grid-cols-subgrid">
      <dt className="text-muted-foreground">{label}</dt>
      <dd className="wrap-anywhere">{value === null || value === undefined || value === '' ? '—' : value}</dd>
    </div>
  )
}
