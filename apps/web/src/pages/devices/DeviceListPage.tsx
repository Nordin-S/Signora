import { Plus, QrCode } from 'lucide-react'
import { useEffect, useRef, useState } from 'react'
import { Link, useSearchParams } from 'react-router'

import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { NativeSelect, NativeSelectOption } from '@/components/ui/native-select'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { hasRole, useMe } from '@/lib/session'

import { type DeviceListItem, useDeviceList } from './deviceApi'
import { StaleWarning } from './DeviceDetailPage'
import { DeviceStatusBadge } from './DeviceStatusBadge'
import { DeviceSyncBadge } from './DeviceSyncBadge'
import { formatLastSeen, formatResolution, formatRotation, statuses, statusLabels } from './format'

const filterKeys = ['q', 'status', 'location'] as const

/**
 * The Devices page (product-spec §15.3 without groups, bulk actions and campaigns): search, status
 * and location filters kept in the URL, cards below `md` and a table from `md` up (§15.7).
 */
export function DeviceListPage() {
  const { data: me } = useMe()
  const canManage = me ? hasRole(me.role, 'administrator') : false
  const [params, setParams] = useSearchParams()
  const filters = { q: params.get('q') ?? '', status: params.get('status') ?? '', location: params.get('location') ?? '' }
  const filtered = filterKeys.some((key) => filters[key] !== '')
  const list = useDeviceList(filters)
  const devices = list.data?.pages.flatMap((page) => page.items) ?? []

  function setFilter(key: (typeof filterKeys)[number], value: string) {
    setParams(
      (prev) => {
        const next = new URLSearchParams(prev)
        if (value) next.set(key, value)
        else next.delete(key)
        return next
      },
      { replace: true },
    )
  }

  return (
    <section aria-labelledby="page-title">
      <div className="flex flex-wrap items-start justify-between gap-4">
        <div className="min-w-0">
          <h1 id="page-title" className="text-2xl font-semibold tracking-tight">
            Devices
          </h1>
          <p className="mt-1 text-muted-foreground">Screens, their status and what they are playing.</p>
        </div>
        {canManage && (
          <div className="flex flex-wrap gap-2">
            <Button asChild className="min-h-11 px-4">
              <Link to="/devices/claim">
                <QrCode aria-hidden />
                Claim device
              </Link>
            </Button>
            <Button asChild variant="outline" className="min-h-11 px-4">
              <Link to="/devices/new">
                <Plus aria-hidden />
                New device
              </Link>
            </Button>
          </div>
        )}
      </div>

      <DeviceFilterBar
        filters={filters}
        locations={[...new Set(devices.flatMap((d) => (d.location ? [d.location] : [])))].sort()}
        onChange={setFilter}
      />

      <div className="mt-6">
        {list.data && list.isError && <StaleWarning onRetry={() => void list.refetch()} />}
        {!list.data && !list.isError ? (
          <p role="status" className="text-muted-foreground">
            Loading devices…
          </p>
        ) : !list.data ? (
          <div role="alert">
            <p>The devices could not be loaded.</p>
            <Button variant="outline" className="mt-3 min-h-11 px-4" onClick={() => void list.refetch()}>
              Try again
            </Button>
          </div>
        ) : devices.length === 0 ? (
          <EmptyState filtered={filtered} canManage={canManage} onClear={() => setParams({}, { replace: true })} />
        ) : (
          <>
            <DeviceCards devices={devices} />
            <DeviceTable devices={devices} />
            {list.hasNextPage && (
              <Button
                variant="outline"
                className="mt-4 min-h-11 w-full px-4 sm:w-auto"
                disabled={list.isFetchingNextPage}
                onClick={() => void list.fetchNextPage()}
              >
                {list.isFetchingNextPage ? 'Loading…' : 'Load more'}
              </Button>
            )}
          </>
        )}
      </div>
    </section>
  )
}

function DeviceFilterBar({
  filters,
  locations,
  onChange,
}: {
  filters: Record<(typeof filterKeys)[number], string>
  locations: string[]
  onChange: (key: (typeof filterKeys)[number], value: string) => void
}) {
  const [q, setQ] = useDebouncedFilter(filters.q, (value) => onChange('q', value))
  const [location, setLocation] = useDebouncedFilter(filters.location, (value) => onChange('location', value))

  return (
    <search className="mt-6 grid gap-4 sm:grid-cols-3">
      <div className="grid gap-2">
        <Label htmlFor="device-search">Search</Label>
        <Input
          id="device-search"
          type="search"
          placeholder="Name or location"
          autoComplete="off"
          enterKeyHint="search"
          className="h-11 text-base md:text-sm"
          value={q}
          onChange={(e) => setQ(e.target.value)}
        />
      </div>
      <div className="grid gap-2">
        <Label htmlFor="device-status">Status</Label>
        <NativeSelect
          id="device-status"
          className="w-full [&>select]:h-11 [&>select]:text-base md:[&>select]:text-sm"
          value={filters.status}
          onChange={(e) => onChange('status', e.target.value)}
        >
          <NativeSelectOption value="">All but revoked</NativeSelectOption>
          {/* A list from the URL, such as `online,degraded`, has no single option of its own. */}
          {filters.status !== '' && !(statuses as string[]).includes(filters.status) && (
            <NativeSelectOption value={filters.status}>Several statuses</NativeSelectOption>
          )}
          {statuses.map((status) => (
            <NativeSelectOption key={status} value={status}>
              {statusLabels[status]}
            </NativeSelectOption>
          ))}
        </NativeSelect>
      </div>
      <div className="grid gap-2">
        <Label htmlFor="device-location">Location</Label>
        <Input
          id="device-location"
          list="device-locations"
          placeholder="Exact location"
          autoComplete="off"
          className="h-11 text-base md:text-sm"
          value={location}
          onChange={(e) => setLocation(e.target.value)}
        />
        <datalist id="device-locations">
          {locations.map((l) => (
            <option key={l} value={l} />
          ))}
        </datalist>
      </div>
    </search>
  )
}

/**
 * A text filter that follows typing at once but reports to the URL (and so the API) after a
 * pause. A change from outside, such as "Clear filters", resets what is typed.
 */
function useDebouncedFilter(current: string, commit: (value: string) => void) {
  const [value, setValue] = useState(current)
  const [seen, setSeen] = useState(current)
  if (seen !== current) {
    setSeen(current)
    setValue(current)
  }

  const commitRef = useRef(commit)
  useEffect(() => {
    commitRef.current = commit
  })

  useEffect(() => {
    if (value === current) return
    const timer = setTimeout(() => commitRef.current(value), 300)
    return () => clearTimeout(timer)
  }, [value, current])

  return [value, setValue] as const
}

/** A player update that was rolled back (sync-protocol.md §12); the detail page says which version and when. */
function UpdateFailedBadge({ device, className }: { device: DeviceListItem; className?: string }) {
  const failed = device.player?.updateState?.failedVersion
  if (!failed) return null
  return (
    <Badge variant="destructive" className={className}>
      Update failed
    </Badge>
  )
}

function lastSeen(device: DeviceListItem) {
  return formatLastSeen(device.lastSeenAt) ?? 'Not seen yet'
}

function DeviceCards({ devices }: { devices: DeviceListItem[] }) {
  return (
    <ul className="grid gap-3 md:hidden">
      {devices.map((device) => (
        <li key={device.id}>
          <Link
            to={`/devices/${device.id}`}
            className="block rounded-lg border bg-card p-4 transition-colors hover:bg-muted/50 focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
          >
            <span className="flex items-start justify-between gap-3">
              <span className="min-w-0 font-medium wrap-anywhere">{device.name}</span>
              <DeviceStatusBadge status={device.status} />
            </span>
            <span className="mt-1 block text-sm text-muted-foreground wrap-anywhere">
              {device.location ?? 'No location'}
            </span>
            <span className="mt-1 block text-sm text-muted-foreground">Last seen: {lastSeen(device)}</span>
            {(device.desired || device.hasPendingAssignment) && (
              <span className="mt-2 block text-sm">
                <DeviceSyncBadge device={device} />
              </span>
            )}
            <UpdateFailedBadge device={device} className="mt-2" />
          </Link>
        </li>
      ))}
    </ul>
  )
}

function DeviceTable({ devices }: { devices: DeviceListItem[] }) {
  return (
    <div className="hidden rounded-lg border md:block">
      <Table>
        <TableHeader>
          <TableRow>
            <TableHead className="px-4">Name</TableHead>
            <TableHead>Status</TableHead>
            <TableHead>Location</TableHead>
            <TableHead>Last seen</TableHead>
            <TableHead>Content</TableHead>
            <TableHead>Player</TableHead>
            <TableHead className="px-4">Display</TableHead>
          </TableRow>
        </TableHeader>
        <TableBody>
          {devices.map((device) => (
            <TableRow key={device.id}>
              <TableCell className="max-w-64 px-4 whitespace-normal">
                <Link
                  to={`/devices/${device.id}`}
                  className="inline-flex min-h-11 items-center font-medium wrap-anywhere underline-offset-4 hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
                >
                  {device.name}
                </Link>
              </TableCell>
              <TableCell>
                <DeviceStatusBadge status={device.status} />
              </TableCell>
              <TableCell className="max-w-56 whitespace-normal wrap-anywhere">{device.location ?? '—'}</TableCell>
              <TableCell>{lastSeen(device)}</TableCell>
              <TableCell className="whitespace-normal">
                <DeviceSyncBadge device={device} empty="—" />
              </TableCell>
              <TableCell className="whitespace-normal">
                {device.player?.version ?? '—'}
                <UpdateFailedBadge device={device} className="ml-2" />
              </TableCell>
              <TableCell className="px-4">
                {formatResolution(device.display.effective)}, {formatRotation(device.display.rotation)}
              </TableCell>
            </TableRow>
          ))}
        </TableBody>
      </Table>
    </div>
  )
}

function EmptyState({ filtered, canManage, onClear }: { filtered: boolean; canManage: boolean; onClear: () => void }) {
  if (filtered) {
    return (
      <div>
        <p>No devices match these filters.</p>
        <Button variant="outline" className="mt-3 min-h-11 px-4" onClick={onClear}>
          Clear filters
        </Button>
      </div>
    )
  }
  return (
    <div>
      <p>No devices yet.</p>
      {canManage && (
        <Button asChild variant="outline" className="mt-3 min-h-11 px-4">
          <Link to="/devices/new">Create the first device</Link>
        </Button>
      )}
    </div>
  )
}
