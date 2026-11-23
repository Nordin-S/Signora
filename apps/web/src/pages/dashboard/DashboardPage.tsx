import { Link } from 'react-router'

import { Button } from '@/components/ui/button'
import { screensLabel } from '@/pages/campaigns/format'
import { StaleWarning } from '@/pages/devices/DeviceDetailPage'
import { formatDateTime, formatLastSeen } from '@/pages/devices/format'

import { type Dashboard, type DashboardAlert, useDashboard } from './dashboardApi'

const tileClasses =
  'flex min-h-11 flex-col rounded-lg border bg-card p-3 transition-colors hover:bg-muted/50 focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none'

/** `/`: device counts, alerts and recent deployments (product-spec §6.2, api-spec.md §4.8). */
export function DashboardPage() {
  const query = useDashboard()

  return (
    <section aria-labelledby="page-title">
      <h1 id="page-title" className="text-2xl font-semibold tracking-tight">
        Dashboard
      </h1>
      <p className="mt-1 text-muted-foreground">Device health, alerts and recent deployments.</p>

      <div className="mt-6">
        {query.data && query.isError && <StaleWarning onRetry={() => void query.refetch()} />}
        {!query.data && !query.isError ? (
          <p role="status" className="text-muted-foreground">
            Loading the dashboard…
          </p>
        ) : !query.data ? (
          <div role="alert">
            <p>The dashboard could not be loaded.</p>
            <Button variant="outline" className="mt-3 min-h-11 px-4" onClick={() => void query.refetch()}>
              Try again
            </Button>
          </div>
        ) : (
          <>
            <Counts data={query.data} />
            <Alerts alerts={query.data.alerts} deviceCount={query.data.alertDeviceCount} />
            <RecentDeployments deployments={query.data.recentDeployments} />
          </>
        )}
      </div>
    </section>
  )
}

const deviceTiles: { key: keyof Dashboard['devices']; label: string; status: string | null }[] = [
  { key: 'total', label: 'Screens', status: null },
  { key: 'online', label: 'Online', status: 'online' },
  { key: 'degraded', label: 'Degraded', status: 'degraded' },
  { key: 'offline', label: 'Offline', status: 'offline' },
  { key: 'pending', label: 'Pending', status: 'pending' },
]

function Counts({ data }: { data: Dashboard }) {
  return (
    <section aria-labelledby="counts-title">
      <h2 id="counts-title" className="sr-only">
        Counts
      </h2>
      <ul className="grid grid-cols-2 gap-2 sm:grid-cols-3 lg:grid-cols-7">
        {deviceTiles.map(({ key, label, status }) => (
          <li key={key} className="contents">
            <Link to={status ? `/devices?status=${status}` : '/devices'} className={tileClasses}>
              <span className="text-sm text-muted-foreground">{label}</span>
              <span className="text-xl font-semibold">{data.devices[key]}</span>
            </Link>
          </li>
        ))}
        <li className="contents">
          <Link to="/campaigns" className={tileClasses}>
            <span className="text-sm text-muted-foreground">Active campaigns</span>
            <span className="text-xl font-semibold">{data.activeCampaigns}</span>
          </Link>
        </li>
        <li className="contents">
          <Link to="/media" className={tileClasses}>
            <span className="text-sm text-muted-foreground">Media files</span>
            <span className="text-xl font-semibold">{data.mediaAssets}</span>
          </Link>
        </li>
      </ul>
    </section>
  )
}

/** What an alert says. `code` is device-supplied: it is shown as text only. */
function alertText(alert: DashboardAlert) {
  switch (alert.type) {
    case 'device_offline':
      return alert.since ? `is offline, last seen ${formatLastSeen(alert.since)}` : 'is offline'
    case 'sync_failed':
      return alert.code ? `could not get its content (${alert.code})` : 'could not get its content'
    case 'display_disconnected':
      return 'reports that no display is connected'
  }
}

function Alerts({ alerts, deviceCount }: { alerts: DashboardAlert[]; deviceCount: number }) {
  const named = new Set(alerts.map((a) => a.deviceId)).size
  const more = deviceCount - named
  return (
    <section aria-labelledby="alerts-title" className="mt-8">
      <h2 id="alerts-title" className="text-lg font-semibold">
        Alerts
      </h2>
      {alerts.length === 0 ? (
        <p className="mt-2 text-muted-foreground">Nothing needs attention.</p>
      ) : (
        <ul className="mt-3 grid gap-2">
          {alerts.map((alert) => (
            <li key={`${alert.type}:${alert.deviceId}`}>
              <Link
                to={`/devices/${alert.deviceId}`}
                className="block min-h-11 rounded-lg border bg-card p-3 text-sm transition-colors hover:bg-muted/50 focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
              >
                <span className="font-medium wrap-anywhere">{alert.deviceName}</span>{' '}
                <span className="wrap-anywhere">{alertText(alert)}</span>
                {alert.type === 'sync_failed' && alert.since && (
                  <span className="block text-muted-foreground">Failed {formatLastSeen(alert.since)}</span>
                )}
              </Link>
            </li>
          ))}
        </ul>
      )}
      {more > 0 && (
        <Link to="/devices" className="mt-3 inline-flex min-h-11 items-center underline underline-offset-4">
          and {more} more {more === 1 ? 'device' : 'devices'} with alerts
        </Link>
      )}
    </section>
  )
}

function RecentDeployments({ deployments }: { deployments: Dashboard['recentDeployments'] }) {
  return (
    <section aria-labelledby="recent-title" className="mt-8">
      <h2 id="recent-title" className="text-lg font-semibold">
        Recent deployments
      </h2>
      {deployments.length === 0 ? (
        <p className="mt-2 text-muted-foreground">Nothing has been deployed yet.</p>
      ) : (
        <ul className="mt-3 grid gap-2">
          {deployments.map((d) => (
            <li key={d.id}>
              <Link
                to={`/deployments/${d.id}`}
                className="block min-h-11 rounded-lg border bg-card p-3 text-sm transition-colors hover:bg-muted/50 focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
              >
                <span className="font-medium wrap-anywhere">
                  {d.campaign.name}, version {d.version}
                </span>
                <span className="block text-muted-foreground">
                  {formatDateTime(d.createdAt)} · {screensLabel(d.summary.total)} · {d.summary.active} playing
                  {d.summary.failed + d.summary.preparingFailed > 0 && `, ${d.summary.failed + d.summary.preparingFailed} failed`}
                </span>
              </Link>
            </li>
          ))}
        </ul>
      )}
    </section>
  )
}
