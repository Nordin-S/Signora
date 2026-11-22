import { Rocket } from 'lucide-react'
import { Link, useNavigate, useParams } from 'react-router'

import { ApiError } from '@/api/client'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { StaleWarning } from '@/pages/devices/DeviceDetailPage'
import { AdminOnly, BackLink } from '@/pages/devices/DeviceFormPage'
import { DeviceStatusBadge } from '@/pages/devices/DeviceStatusBadge'
import { formatBytes } from '@/pages/devices/format'
import { formatTotal } from '@/pages/playlists/editorState'

import {
  type Blocker,
  CampaignError,
  type DeployPreview,
  type DeviceChange,
  useCampaign,
  useDeploy,
  useDeployPreview,
} from './campaignApi'
import { blockerFix, blockerLabel, screensLabel, skippedLabels } from './format'

/**
 * `/campaigns/:id/deploy` (Admin+): the preview of what a deploy changes, then the confirmation
 * (product-spec §9). Preview and deploy carry the campaign's ETag: a campaign (name,
 * playlist or screens) edited meanwhile is a `412`, and the page reloads it and previews again.
 * The ETag does not cover edits inside the playlist, so the deploy uses the playlist as it is
 * when confirmed, which can differ from the preview.
 */
export function CampaignDeployPage() {
  const { id = '' } = useParams()
  return (
    <AdminOnly backTo={`/campaigns/${id}`} backLabel="Campaign">
      <DeployFlow id={id} />
    </AdminOnly>
  )
}

function DeployFlow({ id }: { id: string }) {
  const navigate = useNavigate()
  // No refetch on focus: the preview is of the version the page loaded, and a newer one shows as 412.
  const campaign = useCampaign(id, { live: false })
  const etag = campaign.data?.etag ?? null
  const preview = useDeployPreview(id, etag, !!campaign.data)
  const deploy = useDeploy(id)

  if (!campaign.data) {
    if (!campaign.isError) {
      return (
        <p role="status" className="text-muted-foreground">
          Loading campaign…
        </p>
      )
    }
    return <LoadFailure notFound={campaign.error instanceof ApiError && campaign.error.status === 404} onRetry={() => void campaign.refetch()} />
  }

  const { campaign: detail } = campaign.data
  const failure = preview.error instanceof CampaignError ? preview.error : null
  const deployFailure = deploy.error instanceof CampaignError ? deploy.error : null
  const changed = failure?.status === 412 || deployFailure?.status === 412
  const gone = failure?.status === 404 || deployFailure?.status === 404
  const names = new Map(detail.targets.map((t) => [t.id, t.name]))
  const blocking = deployFailure?.code === 'deploy_blocked' ? deployFailure.blocking : (preview.data?.blocking ?? [])
  const changes = preview.data?.changes ?? []
  const fixTarget = { id: detail.id, playlistId: detail.playlist.id }

  async function reload() {
    deploy.reset()
    const result = await campaign.refetch()
    // A new ETag is a new preview key and fetches on its own; the same one previews again.
    if (result.data?.etag === etag) await preview.refetch()
  }

  function confirm() {
    deploy.mutateAsync(etag).then(
      (result) =>
        navigate(`/campaigns/${id}`, {
          state: { deployed: { version: result.version, preparing: result.preparingDeviceIds.length, skipped: result.skipped.length } },
        }),
      () => {},
    )
  }

  return (
    <section aria-labelledby="page-title">
      <BackLink to={`/campaigns/${id}`} label={detail.name} />
      <h1 id="page-title" className="mt-4 text-2xl font-semibold tracking-tight wrap-anywhere">
        Deploy {detail.name}
      </h1>
      <p className="mt-1 text-muted-foreground">Review what changes on screen. Nothing changes until you confirm.</p>

      {campaign.isError && <StaleWarning onRetry={() => void campaign.refetch()} />}

      {changed ? (
        <div role="alert" className="mt-6 rounded-lg border border-destructive/40 p-4 text-sm">
          <p>Someone changed this campaign after you opened this page.</p>
          <p className="mt-1 text-muted-foreground">Nothing was deployed. Load the latest version to review it again.</p>
          <Button type="button" variant="outline" className="mt-3 min-h-11 w-full px-4 sm:w-auto" onClick={() => void reload()}>
            Load the latest version
          </Button>
        </div>
      ) : gone ? (
        <div role="alert" className="mt-6">
          <p>This campaign no longer exists.</p>
          <Button asChild variant="outline" className="mt-3 min-h-11 px-4">
            <Link to="/campaigns">Back to campaigns</Link>
          </Button>
        </div>
      ) : preview.isPending ? (
        <p role="status" className="mt-6 text-muted-foreground">
          Preparing the preview…
        </p>
      ) : failure ? (
        <div role="alert" className="mt-6">
          <p>{failure.status === 400 ? (failure.detail ?? 'The screens of this campaign are not valid. Edit the campaign.') : 'The preview could not be loaded.'}</p>
          <Button type="button" variant="outline" className="mt-3 min-h-11 px-4" onClick={() => void preview.refetch()}>
            Try again
          </Button>
        </div>
      ) : preview.isError || !preview.data ? (
        <div role="alert" className="mt-6">
          <p>The preview could not be loaded.</p>
          <Button type="button" variant="outline" className="mt-3 min-h-11 px-4" onClick={() => void preview.refetch()}>
            Try again
          </Button>
        </div>
      ) : (
        <>
          <PlaylistSummary playlist={preview.data.playlist} />
          {blocking.length > 0 ? (
            <Blocking blocking={blocking} campaign={fixTarget} />
          ) : (
            <Changes changes={changes} />
          )}
          <Skipped skipped={preview.data.skipped} names={names} />
          {deployFailure && !changed && !gone && deployFailure.code !== 'deploy_blocked' && (
            <div role="alert" className="mt-6 rounded-lg border border-destructive/40 p-4 text-sm">
              {deployFailure.status === 400 ? (
                <p>{deployFailure.detail ?? 'The screens of this campaign are not valid. Edit the campaign.'}</p>
              ) : (
                <p>The campaign could not be deployed. Try again.</p>
              )}
            </div>
          )}
          {deploy.isError && !deployFailure && (
            <div role="alert" className="mt-6 rounded-lg border border-destructive/40 p-4 text-sm">
              <p>The campaign could not be deployed. Try again.</p>
            </div>
          )}
          <div className="mt-6 flex flex-col-reverse gap-3 sm:flex-row">
            <Button asChild variant="outline" className="min-h-11 px-4">
              <Link to={`/campaigns/${id}`}>Cancel</Link>
            </Button>
            <Button
              type="button"
              className="min-h-11 px-4"
              disabled={blocking.length > 0 || changes.length === 0 || deploy.isPending}
              onClick={confirm}
            >
              <Rocket aria-hidden />
              {deploy.isPending ? 'Deploying…' : `Deploy to ${screensLabel(changes.length)}`}
            </Button>
          </div>
        </>
      )}
    </section>
  )
}

function LoadFailure({ notFound, onRetry }: { notFound: boolean; onRetry: () => void }) {
  return (
    <section aria-labelledby="page-title">
      <BackLink to="/campaigns" label="Campaigns" />
      <h1 id="page-title" className="mt-4 text-2xl font-semibold tracking-tight">
        {notFound ? 'Campaign not found' : 'The campaign could not be loaded'}
      </h1>
      {!notFound && (
        <Button variant="outline" className="mt-4 min-h-11 px-4" onClick={onRetry}>
          Try again
        </Button>
      )}
    </section>
  )
}

function PlaylistSummary({ playlist }: { playlist: DeployPreview['playlist'] }) {
  return (
    <p className="mt-6 text-sm">
      <span className="font-medium wrap-anywhere">{playlist.name}</span>
      <span className="text-muted-foreground">
        {' '}
        · {playlist.itemCount} {playlist.itemCount === 1 ? 'item' : 'items'} · {formatTotal(playlist.totalDurationSeconds)} loop
      </span>
    </p>
  )
}

function Blocking({ blocking, campaign }: { blocking: Blocker[]; campaign: { id: string; playlistId: string } }) {
  return (
    <div role="alert" className="mt-4 rounded-lg border border-destructive/40 p-4 text-sm">
      <h2 className="font-medium">This campaign cannot be deployed yet</h2>
      <ul className="mt-2 grid gap-3">
        {blocking.map((b, index) => {
          const fix = blockerFix(b, campaign)
          return (
            <li key={`${b.code}:${b.advertisementId ?? ''}:${b.mediaAssetId ?? ''}:${index}`} className="grid gap-1">
              <span>{blockerLabel(b.code)}</span>
              <Link to={fix.to} className="inline-flex min-h-11 items-center font-medium underline underline-offset-4">
                {fix.label}
              </Link>
            </li>
          )
        })}
      </ul>
    </div>
  )
}

function currentlyLabel(change: DeviceChange) {
  return change.currently ? `${change.currently.campaign} v${change.currently.deploymentVersion}` : 'Nothing'
}

function willPlayLabel(change: DeviceChange) {
  return `${change.willPlay.campaign} v${change.willPlay.deploymentVersion}`
}

function downloadLabel(change: DeviceChange) {
  return change.preparing ? null : (formatBytes(change.downloadBytesEstimate) ?? '0 MB')
}

function Changes({ changes }: { changes: DeviceChange[] }) {
  if (changes.length === 0) return null
  return (
    <section aria-labelledby="changes-title" className="mt-4">
      <h2 id="changes-title" className="text-lg font-semibold">
        {screensLabel(changes.length)}
      </h2>
      <ul className="mt-3 grid gap-3 md:hidden">
        {changes.map((c) => (
          <li key={c.device.id} className="rounded-lg border bg-card p-3 text-sm">
            <div className="flex items-start justify-between gap-3">
              <span className="font-medium wrap-anywhere">{c.device.name}</span>
              <DeviceStatusBadge status={c.device.status} />
            </div>
            <dl className="mt-2 grid grid-cols-[auto_1fr] gap-x-3 gap-y-1">
              <dt className="text-muted-foreground">Now</dt>
              <dd className="wrap-anywhere">{currentlyLabel(c)}</dd>
              <dt className="text-muted-foreground">Will play</dt>
              <dd className="wrap-anywhere">{willPlayLabel(c)}</dd>
              {c.movesFromCampaign && (
                <>
                  <dt className="text-muted-foreground">Moves from</dt>
                  <dd className="wrap-anywhere">{c.movesFromCampaign.name}</dd>
                </>
              )}
              <dt className="text-muted-foreground">Download</dt>
              <dd>{c.preparing ? <PreparingBadge /> : downloadLabel(c)}</dd>
            </dl>
          </li>
        ))}
      </ul>
      <div className="mt-3 hidden rounded-lg border md:block">
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead className="px-4">Screen</TableHead>
              <TableHead>Now</TableHead>
              <TableHead>Will play</TableHead>
              <TableHead>Moves from</TableHead>
              <TableHead>Download</TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {changes.map((c) => (
              <TableRow key={c.device.id}>
                <TableCell className="max-w-64 px-4 whitespace-normal">
                  <span className="mr-2 font-medium wrap-anywhere">{c.device.name}</span>
                  <DeviceStatusBadge status={c.device.status} />
                </TableCell>
                <TableCell className="whitespace-normal wrap-anywhere">{currentlyLabel(c)}</TableCell>
                <TableCell className="whitespace-normal wrap-anywhere">{willPlayLabel(c)}</TableCell>
                <TableCell className="whitespace-normal wrap-anywhere">{c.movesFromCampaign?.name ?? ''}</TableCell>
                <TableCell>{c.preparing ? <PreparingBadge /> : downloadLabel(c)}</TableCell>
              </TableRow>
            ))}
          </TableBody>
        </Table>
      </div>
    </section>
  )
}

/** Rotated renditions are made first (D26); the screen starts downloading when they exist. */
function PreparingBadge() {
  return <Badge variant="outline">Preparing media</Badge>
}

function Skipped({ skipped, names }: { skipped: DeployPreview['skipped']; names: Map<string, string> }) {
  if (skipped.length === 0) return null
  return (
    <section aria-labelledby="skipped-title" className="mt-6 text-sm">
      <h2 id="skipped-title" className="font-medium">
        Skipped
      </h2>
      <ul className="mt-1 list-disc pl-5 text-muted-foreground">
        {skipped.map((s) => (
          <li key={s.deviceId} className="wrap-anywhere">
            {names.get(s.deviceId) ?? s.deviceId}: {skippedLabels[s.reason] ?? s.reason}
          </li>
        ))}
      </ul>
    </section>
  )
}
