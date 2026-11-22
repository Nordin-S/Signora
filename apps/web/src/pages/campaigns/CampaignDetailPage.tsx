import { Pencil, Rocket } from 'lucide-react'
import { useEffect, useState } from 'react'
import { Link, useLocation, useNavigate, useParams } from 'react-router'

import { ApiError } from '@/api/client'
import { Button } from '@/components/ui/button'
import { hasRole, useMe } from '@/lib/session'
import { StaleWarning } from '@/pages/devices/DeviceDetailPage'
import { BackLink } from '@/pages/devices/DeviceFormPage'
import { DeviceStatusBadge } from '@/pages/devices/DeviceStatusBadge'
import { formatDateTime } from '@/pages/devices/format'

import { type CampaignDetail, useCampaign } from './campaignApi'
import { screensLabel, sizeLabel } from './format'

/** What the deploy page leaves in the history entry for the message here. */
interface DeployedState {
  deployed?: { version: number; preparing: number; skipped: number }
}

/** `/campaigns/:id`: the playlist, the screens and the deployment history (api-spec.md §4.6). */
export function CampaignDetailPage() {
  const { id = '' } = useParams()
  const query = useCampaign(id)
  const { data: me } = useMe()
  const navigate = useNavigate()
  const location = useLocation()
  // Read once and cleared from the history entry, so a reload does not announce the deploy again.
  const [deployed] = useState(() => (location.state as DeployedState | null)?.deployed ?? null)
  useEffect(() => {
    if ((location.state as DeployedState | null)?.deployed) void navigate(location.pathname, { replace: true, state: null })
  }, [location.state, location.pathname, navigate])

  if (!query.data) {
    if (!query.isError) {
      return (
        <p role="status" className="text-muted-foreground">
          Loading campaign…
        </p>
      )
    }
    const notFound = query.error instanceof ApiError && query.error.status === 404
    return (
      <section aria-labelledby="page-title">
        <BackLink to="/campaigns" label="Campaigns" />
        <h1 id="page-title" className="mt-4 text-2xl font-semibold tracking-tight">
          {notFound ? 'Campaign not found' : 'The campaign could not be loaded'}
        </h1>
        {!notFound && (
          <Button variant="outline" className="mt-4 min-h-11 px-4" onClick={() => void query.refetch()}>
            Try again
          </Button>
        )}
      </section>
    )
  }

  const { campaign } = query.data
  const canWrite = me ? hasRole(me.role, 'administrator') : false

  return (
    <section aria-labelledby="page-title">
      <BackLink to="/campaigns" label="Campaigns" />
      <div className="mt-4 flex flex-wrap items-start justify-between gap-4">
        <div className="min-w-0">
          <h1 id="page-title" className="text-2xl font-semibold tracking-tight wrap-anywhere">
            {campaign.name}
          </h1>
          <p className="mt-1 text-muted-foreground">
            Plays{' '}
            <Link to={`/playlists/${campaign.playlist.id}`} className="font-medium text-foreground underline underline-offset-4 wrap-anywhere">
              {campaign.playlist.name}
            </Link>{' '}
            on {screensLabel(campaign.targets.length)}.
          </p>
        </div>
        {canWrite && (
          <div className="flex w-full flex-col gap-3 sm:w-auto sm:flex-row">
            <Button asChild variant="outline" className="min-h-11 px-4">
              <Link to={`/campaigns/${campaign.id}/edit`}>
                <Pencil aria-hidden />
                Edit
              </Link>
            </Button>
            <Button asChild className="min-h-11 px-4">
              <Link to={`/campaigns/${campaign.id}/deploy`}>
                <Rocket aria-hidden />
                Deploy
              </Link>
            </Button>
          </div>
        )}
      </div>

      {deployed && (
        <p role="status" className="mt-4 rounded-lg border border-emerald-300 p-3 text-sm dark:border-emerald-800">
          Deployed as version {deployed.version}.
          {deployed.preparing > 0 &&
            ` ${deployed.preparing} ${deployed.preparing === 1 ? 'screen is' : 'screens are'} waiting for media to be prepared.`}
          {deployed.skipped > 0 && ` ${deployed.skipped} ${deployed.skipped === 1 ? 'screen was' : 'screens were'} skipped.`}
        </p>
      )}
      {query.isError && <StaleWarning onRetry={() => void query.refetch()} />}
      {me && !canWrite && <p className="mt-2 text-sm text-muted-foreground">Only administrators and owners can change or deploy campaigns.</p>}

      <Targets campaign={campaign} />
      <History campaign={campaign} />
    </section>
  )
}

function Targets({ campaign }: { campaign: CampaignDetail }) {
  return (
    <section aria-labelledby="targets-title" className="mt-8">
      <h2 id="targets-title" className="text-lg font-semibold">
        Screens
      </h2>
      {campaign.targets.length === 0 ? (
        <p className="mt-2 text-muted-foreground">No screens yet. Edit the campaign to choose some.</p>
      ) : (
        <ul className="mt-3 grid gap-2 md:grid-cols-2">
          {campaign.targets.map((d) => (
            <li key={d.id}>
              <Link
                to={`/devices/${d.id}`}
                className="flex min-h-11 items-center justify-between gap-3 rounded-lg border bg-card p-3 focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
              >
                <span className="min-w-0">
                  <span className="block font-medium wrap-anywhere">{d.name}</span>
                  {d.location && <span className="block text-sm wrap-anywhere text-muted-foreground">{d.location}</span>}
                </span>
                <DeviceStatusBadge status={d.status} />
              </Link>
            </li>
          ))}
        </ul>
      )}
    </section>
  )
}

function History({ campaign }: { campaign: CampaignDetail }) {
  return (
    <section aria-labelledby="history-title" className="mt-8">
      <h2 id="history-title" className="text-lg font-semibold">
        Deployments
      </h2>
      {campaign.deployments.length === 0 ? (
        <p className="mt-2 text-muted-foreground">Not deployed yet. Nothing is on screen until you deploy.</p>
      ) : (
        <ul className="mt-3 grid gap-2">
          {campaign.deployments.map((d) => (
            <li key={d.id}>
              <Link
                to={`/deployments/${d.id}`}
                className="block min-h-11 rounded-lg border bg-card p-3 text-sm focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
              >
                <span className="font-medium">Version {d.version}</span>
                <span className="text-muted-foreground">
                  {' '}
                  · {formatDateTime(d.createdAt)} · {d.itemCount} {d.itemCount === 1 ? 'item' : 'items'} · {sizeLabel(d.totalBytes)} ·{' '}
                  {screensLabel(d.targetDeviceCount)}
                </span>
                <span className="mt-1 block font-medium underline underline-offset-4">Status and redeploy</span>
              </Link>
            </li>
          ))}
        </ul>
      )}
    </section>
  )
}
