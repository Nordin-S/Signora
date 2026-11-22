import { type InfiniteData, useQueryClient } from '@tanstack/react-query'
import { Rocket } from 'lucide-react'
import { useState } from 'react'
import { Link, useParams } from 'react-router'

import { ApiError } from '@/api/client'
import {
  AlertDialog,
  AlertDialogCancel,
  AlertDialogContent,
  AlertDialogDescription,
  AlertDialogFooter,
  AlertDialogHeader,
  AlertDialogTitle,
} from '@/components/ui/alert-dialog'
import { Button } from '@/components/ui/button'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { hasRole, useMe } from '@/lib/session'
import { StaleWarning } from '@/pages/devices/DeviceDetailPage'
import { BackLink } from '@/pages/devices/DeviceFormPage'
import { DeviceStatusBadge } from '@/pages/devices/DeviceStatusBadge'
import type { DeviceList } from '@/pages/devices/deviceApi'
import { formatDateTime } from '@/pages/devices/format'

import { CampaignError } from './campaignApi'
import { DevicePicker } from './DevicePicker'
import {
  type DeploymentDeviceRow,
  type DeploymentStatus,
  hasPending,
  type StoredDeployment,
  useDeployment,
  useRedeploy,
} from './deploymentApi'
import { DeploymentStatusBadge } from './DeploymentStatusBadge'
import { errorLabel, progressLabel, reportedLabel, screensLabel, sizeLabel, skippedLabels } from './format'

/** `/deployments/:id`: what each screen should play and what it reports (api-spec.md §4.6, sync-protocol.md §9). */
export function DeploymentPage() {
  const { id = '' } = useParams()
  const query = useDeployment(id)

  if (!query.data) {
    if (!query.isError) {
      return (
        <p role="status" className="text-muted-foreground">
          Loading deployment…
        </p>
      )
    }
    const notFound = query.error instanceof ApiError && query.error.status === 404
    return (
      <section aria-labelledby="page-title">
        <BackLink to="/campaigns" label="Campaigns" />
        <h1 id="page-title" className="mt-4 text-2xl font-semibold tracking-tight">
          {notFound ? 'Deployment not found' : 'The deployment could not be loaded'}
        </h1>
        {!notFound && (
          <Button variant="outline" className="mt-4 min-h-11 px-4" onClick={() => void query.refetch()}>
            Try again
          </Button>
        )}
      </section>
    )
  }

  // Keyed by id, so another deployment starts with a fresh redeploy form.
  return <DeploymentView key={id} id={id} stored={query.data} stale={query.isError} onRefresh={() => void query.refetch()} />
}

function DeploymentView({
  id,
  stored,
  stale,
  onRefresh,
}: {
  id: string
  stored: StoredDeployment
  stale: boolean
  onRefresh: () => void
}) {
  const { deployment } = stored
  const { campaign } = deployment
  const pending = hasPending(deployment)
  return (
    <section aria-labelledby="page-title">
      <BackLink to={`/campaigns/${campaign.id}`} label={campaign.name} />
      <h1 id="page-title" className="mt-4 text-2xl font-semibold tracking-tight wrap-anywhere">
        {campaign.name}, version {deployment.version}
      </h1>
      <p className="mt-1 text-muted-foreground">
        Deployed {formatDateTime(deployment.createdAt)}
        {deployment.createdBy ? ` by ${deployment.createdBy.email}` : ''} · {deployment.itemCount}{' '}
        {deployment.itemCount === 1 ? 'item' : 'items'} · {sizeLabel(deployment.totalBytes)}
      </p>

      {stale && <StaleWarning onRetry={onRefresh} />}
      {pending && (
        <p role="status" className="mt-4 text-sm text-muted-foreground">
          Some screens are still getting this version. This page updates by itself.
        </p>
      )}

      <Summary deployment={deployment} />
      <Screens rows={deployment.devices} />
      <Redeploy id={id} stored={stored} onRefresh={onRefresh} />
    </section>
  )
}

const summaryLabels: [keyof DeploymentStatus['summary'], string][] = [
  ['total', 'Screens'],
  ['active', 'Playing'],
  ['downloading', 'Downloading'],
  ['staged', 'Ready to switch'],
  ['pending', 'Waiting'],
  ['preparing', 'Preparing media'],
  ['preparingFailed', 'Preparing failed'],
  ['failed', 'Failed'],
  ['superseded', 'Replaced'],
]

function Summary({ deployment }: { deployment: DeploymentStatus }) {
  const { summary } = deployment
  // The total and every count that is not zero.
  const shown = summaryLabels.filter(([key]) => key === 'total' || summary[key] > 0)
  return (
    <section aria-labelledby="summary-title" className="mt-6">
      <h2 id="summary-title" className="sr-only">
        Summary
      </h2>
      <dl className="grid grid-cols-2 gap-2 sm:grid-cols-3 lg:grid-cols-5">
        {shown.map(([key, label]) => (
          <div key={key} className="rounded-lg border bg-card p-3">
            <dt className="text-sm text-muted-foreground">{label}</dt>
            <dd className="text-xl font-semibold">{summary[key]}</dd>
          </div>
        ))}
      </dl>
    </section>
  )
}

const reportsOf = (row: DeploymentDeviceRow) => reportedLabel(row.manifestHash, row.reportedManifestHash)
const errorOf = (row: DeploymentDeviceRow) => errorLabel(row.error)

/** The status of a row: a superseded one also says what it had reached. */
function RowStatus({ row }: { row: DeploymentDeviceRow }) {
  return (
    <span className="inline-flex flex-wrap items-center gap-1">
      <DeploymentStatusBadge status={row.status} />
      {row.status === 'superseded' && row.lastStatus && (
        <span className="text-xs text-muted-foreground">
          was <DeploymentStatusBadge status={row.lastStatus} className="align-middle" />
        </span>
      )}
    </span>
  )
}

function Screens({ rows }: { rows: DeploymentDeviceRow[] }) {
  return (
    <section aria-labelledby="screens-title" className="mt-8">
      <h2 id="screens-title" className="text-lg font-semibold">
        Screens
      </h2>
      {rows.length === 0 ? (
        <p className="mt-2 text-muted-foreground">No screen was assigned this version.</p>
      ) : (
        <>
          <ul className="mt-3 grid gap-3 md:hidden">
            {rows.map((r) => (
              <li key={r.device.id} className="rounded-lg border bg-card p-3 text-sm">
                <div className="flex items-start justify-between gap-3">
                  <Link
                    to={`/devices/${r.device.id}`}
                    className="inline-flex min-h-11 min-w-0 items-center font-medium underline underline-offset-4 wrap-anywhere"
                  >
                    {r.device.name}
                  </Link>
                  <DeviceStatusBadge status={r.device.status} className="mt-2.5" />
                </div>
                <dl className="mt-1 grid grid-cols-[auto_1fr] gap-x-3 gap-y-1">
                  <dt className="text-muted-foreground">Status</dt>
                  <dd>
                    <RowStatus row={r} />
                  </dd>
                  {progressLabel(r.progress) && (
                    <>
                      <dt className="text-muted-foreground">Progress</dt>
                      <dd className="wrap-anywhere">{progressLabel(r.progress)}</dd>
                    </>
                  )}
                  {reportsOf(r) && (
                    <>
                      <dt className="text-muted-foreground">Reports</dt>
                      <dd>{reportsOf(r)}</dd>
                    </>
                  )}
                  {errorOf(r) && (
                    <>
                      <dt className="text-muted-foreground">Error</dt>
                      <dd className="wrap-anywhere text-destructive">{errorOf(r)}</dd>
                    </>
                  )}
                </dl>
              </li>
            ))}
          </ul>
          <div className="mt-3 hidden rounded-lg border md:block">
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead className="px-4">Screen</TableHead>
                  <TableHead>Should play</TableHead>
                  <TableHead>Progress</TableHead>
                  <TableHead>Reports</TableHead>
                  <TableHead>Error</TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {rows.map((r) => (
                  <TableRow key={r.device.id}>
                    <TableCell className="max-w-64 px-4 whitespace-normal">
                      <Link to={`/devices/${r.device.id}`} className="mr-2 font-medium underline underline-offset-4 wrap-anywhere">
                        {r.device.name}
                      </Link>
                      <DeviceStatusBadge status={r.device.status} />
                    </TableCell>
                    <TableCell className="whitespace-normal">
                      <RowStatus row={r} />
                    </TableCell>
                    <TableCell className="whitespace-normal wrap-anywhere">{progressLabel(r.progress)}</TableCell>
                    <TableCell className="whitespace-normal">{reportsOf(r)}</TableCell>
                    <TableCell className="max-w-64 whitespace-normal wrap-anywhere text-destructive">{errorOf(r)}</TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </div>
        </>
      )}
    </section>
  )
}

/** Why a redeploy was refused, in words (api-spec.md §4.6). */
function redeployProblem(error: CampaignError | null) {
  if (!error) return 'The version could not be deployed again. Try again.'
  if (error.code === 'media_purged') {
    return 'A file of this version is no longer stored, so it cannot be deployed again. Deploy the campaign again to publish a new version.'
  }
  if (error.code === 'deploy_blocked') return 'No screen is left to deploy this version to.'
  if (error.status === 400) return error.detail ?? 'The chosen screens are not valid.'
  if (error.status === 403) return 'Only administrators and owners can deploy.'
  if (error.status === 404) return 'This deployment no longer exists.'
  if (error.status === 412) return 'Someone changed this campaign after you opened this page.'
  return 'The version could not be deployed again. Try again.'
}

/** Redeploy (rollback) to the deployment's screens or to chosen ones, after a confirmation. Admin+ only. */
function Redeploy({ id, stored, onRefresh }: { id: string; stored: StoredDeployment; onRefresh: () => void }) {
  const { data: me } = useMe()
  const redeploy = useRedeploy(id)
  const queryClient = useQueryClient()
  const [mode, setMode] = useState<'original' | 'chosen'>('original')
  const [chosen, setChosen] = useState<string[]>([])
  const [open, setOpen] = useState(false)
  const { deployment } = stored
  if (!me || !hasRole(me.role, 'administrator')) return null

  const count = mode === 'original' ? null : chosen.length
  const failure = redeploy.error instanceof CampaignError ? redeploy.error : null
  const changed = failure?.status === 412
  const skipped = redeploy.data?.result.skipped ?? []
  // Names from this deployment's rows and from the screens the picker loaded.
  const names = new Map(deployment.devices.map((d) => [d.device.id, d.device.name]))
  for (const [, data] of queryClient.getQueriesData<InfiniteData<DeviceList>>({ queryKey: ['devices', 'list'] })) {
    for (const item of data?.pages.flatMap((page) => page.items) ?? []) names.set(item.id, item.name)
  }

  function confirm() {
    redeploy.mutateAsync({ deviceIds: mode === 'original' ? null : chosen, etag: stored.etag }).then(
      () => setOpen(false),
      () => setOpen(false),
    )
  }

  return (
    <section aria-labelledby="redeploy-title" className="mt-8">
      <h2 id="redeploy-title" className="text-lg font-semibold">
        Deploy this version again
      </h2>
      <p className="mt-1 text-sm text-muted-foreground">
        Rolls the screens back to exactly this version, as it was published. Nothing else changes.
      </p>

      <fieldset className="mt-3 grid gap-2">
        <legend className="sr-only">Screens to deploy to</legend>
        <label className="flex min-h-11 cursor-pointer items-center gap-3 rounded-lg border bg-card p-3 has-[:checked]:border-primary has-[:focus-visible]:ring-2 has-[:focus-visible]:ring-ring">
          <input type="radio" name="redeploy-mode" className="size-5" checked={mode === 'original'} onChange={() => setMode('original')} />
          <span>Its own screens</span>
        </label>
        <label className="flex min-h-11 cursor-pointer items-center gap-3 rounded-lg border bg-card p-3 has-[:checked]:border-primary has-[:focus-visible]:ring-2 has-[:focus-visible]:ring-ring">
          <input type="radio" name="redeploy-mode" className="size-5" checked={mode === 'chosen'} onChange={() => setMode('chosen')} />
          <span>Choose screens</span>
        </label>
      </fieldset>
      {mode === 'chosen' && (
        <div className="mt-3">
          <DevicePicker campaignId={deployment.campaign.id} selected={chosen} onChange={setChosen} />
        </div>
      )}

      {redeploy.isSuccess && (
        <div role="status" className="mt-4 rounded-lg border border-emerald-300 p-3 text-sm dark:border-emerald-800">
          <p>Version {deployment.version} was assigned again.</p>
          {skipped.length > 0 && (
            <ul className="mt-1 list-disc pl-5 text-muted-foreground">
              {skipped.map((s) => (
                <li key={s.deviceId} className="wrap-anywhere">
                  {names.get(s.deviceId) ?? 'A screen'} was skipped: {skippedLabels[s.reason] ?? s.reason}
                </li>
              ))}
            </ul>
          )}
        </div>
      )}
      {redeploy.isError && (
        <div role="alert" className="mt-4 rounded-lg border border-destructive/40 p-4 text-sm">
          <p>{redeployProblem(failure)}</p>
          {changed && (
            <Button
              type="button"
              variant="outline"
              className="mt-3 min-h-11 w-full px-4 sm:w-auto"
              onClick={() => {
                redeploy.reset()
                onRefresh()
              }}
            >
              Load the latest version
            </Button>
          )}
        </div>
      )}

      <Button
        type="button"
        className="mt-4 min-h-11 w-full px-4 sm:w-auto"
        disabled={count === 0 || redeploy.isPending}
        onClick={() => {
          redeploy.reset()
          setOpen(true)
        }}
      >
        <Rocket aria-hidden />
        Deploy version {deployment.version} again
      </Button>

      <AlertDialog open={open} onOpenChange={setOpen}>
        <AlertDialogContent>
          <AlertDialogHeader>
            <AlertDialogTitle>Deploy version {deployment.version} again?</AlertDialogTitle>
            <AlertDialogDescription>
              {count === null ? 'Its own screens' : screensLabel(count)} will play version {deployment.version} of {deployment.campaign.name}, replacing what they should play now.
              {mode === 'chosen' && ' Screens in another campaign move to this one.'}
            </AlertDialogDescription>
          </AlertDialogHeader>
          <AlertDialogFooter>
            <AlertDialogCancel className="min-h-11 px-4">Cancel</AlertDialogCancel>
            <Button className="min-h-11 px-4" disabled={redeploy.isPending} onClick={confirm}>
              {redeploy.isPending ? 'Deploying…' : 'Deploy again'}
            </Button>
          </AlertDialogFooter>
        </AlertDialogContent>
      </AlertDialog>
    </section>
  )
}
