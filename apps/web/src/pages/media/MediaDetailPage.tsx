import { ChevronLeft, RefreshCw, Trash2 } from 'lucide-react'
import { type FormEvent, type ReactNode, useState } from 'react'
import { Link, useNavigate, useParams } from 'react-router'

import { ApiError } from '@/api/client'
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
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { hasRole, useMe } from '@/lib/session'
import { StaleWarning } from '@/pages/devices/DeviceDetailPage'
import { formatDateTime } from '@/pages/devices/format'

import {
  failureText,
  formatDimensions,
  formatMediaDuration,
  formatSize,
  kindLabels,
  profileLabels,
} from './format'
import { MediaStatusBadge } from './MediaParts'
import {
  type MediaAsset,
  MediaError,
  previewUrl,
  useDeleteMedia,
  useMediaAsset,
  useRenameMedia,
  useReprocessMedia,
} from './mediaApi'
import { forgetUploadsOf } from './uploads'

const rotationStatusLabels = { queued: 'Queued', processing: 'Processing', ready: 'Ready', failed: 'Failed' } as const

/** One asset (api-spec.md §4.3 detail): preview, metadata, renditions, and Editor actions. */
export function MediaDetailPage() {
  const { id = '' } = useParams()
  const query = useMediaAsset(id)
  const { data: me } = useMe()
  const canEdit = me ? hasRole(me.role, 'editor') : false

  if (!query.data && !query.isError) {
    return (
      <p role="status" className="text-muted-foreground">
        Loading media…
      </p>
    )
  }

  if (!query.data) {
    const notFound = query.error instanceof ApiError && query.error.status === 404
    return (
      <section aria-labelledby="page-title">
        <BackLink />
        <h1 id="page-title" className="mt-4 text-2xl font-semibold tracking-tight">
          {notFound ? 'Media not found' : 'The media could not be loaded'}
        </h1>
        {!notFound && (
          <Button variant="outline" className="mt-4 min-h-11 px-4" onClick={() => void query.refetch()}>
            Try again
          </Button>
        )}
      </section>
    )
  }

  const { asset, etag } = query.data

  return (
    <section aria-labelledby="page-title">
      <BackLink />
      <div className="mt-4 flex flex-wrap items-start justify-between gap-4">
        <div className="flex min-w-0 flex-wrap items-center gap-x-3 gap-y-1">
          <h1 id="page-title" tabIndex={-1} className="text-2xl font-semibold tracking-tight wrap-anywhere outline-none">
            {asset.name}
          </h1>
          <MediaStatusBadge status={asset.status} />
        </div>
        {canEdit && (
          <div className="flex flex-wrap gap-2">
            {asset.status === 'failed' && <ReprocessButton asset={asset} />}
            <DeleteButton asset={asset} />
          </div>
        )}
      </div>

      {query.isError && <StaleWarning onRetry={() => void query.refetch()} />}

      {asset.status === 'failed' && (
        <div role="alert" className="mt-4 rounded-lg border border-destructive/40 p-4 text-sm">
          <p className="font-medium">Processing failed</p>
          <p className="mt-1 wrap-anywhere">{failureText(asset.failure)}</p>
        </div>
      )}

      <div className="mt-6 grid gap-4 lg:grid-cols-2">
        <Preview asset={asset} />

        <div className="grid min-w-0 content-start gap-4">
          {canEdit && <RenameForm asset={asset} etag={etag} />}

          <DetailCard title="Details">
            <Field label="Kind" value={kindLabels[asset.kind]} />
            <Field label="Type" value={asset.mimeType} />
            <Field label="Size" value={formatSize(asset.sizeBytes)} />
            <Field label="Dimensions" value={formatDimensions(asset)} />
            {asset.kind === 'video' && <Field label="Duration" value={formatMediaDuration(asset.durationMs)} />}
            <Field label="Used by" value={usedBy(asset.usedBy.advertisements)} />
            <Field label="Uploaded" value={formatDateTime(asset.createdAt)} />
            <Field label="Processed" value={formatDateTime(asset.processedAt)} />
            <Field label="Asset ID" value={<span className="font-mono text-xs">{asset.id}</span>} />
          </DetailCard>

          <DetailCard title="Renditions">
            {asset.renditions.length === 0 ? (
              <p className="text-sm text-muted-foreground sm:col-span-2">
                {asset.status === 'processing' ? 'Being created…' : 'None yet.'}
              </p>
            ) : (
              asset.renditions.map((r) => (
                <Field
                  key={r.profile}
                  label={profileLabels[r.profile] ?? r.profile}
                  value={
                    <>
                      {[r.mimeType, `${r.width} × ${r.height}`, formatMediaDuration(r.durationMs), formatSize(r.sizeBytes)]
                        .filter(Boolean)
                        .join(' · ')}
                      <span className="mt-0.5 block font-mono text-xs break-all text-muted-foreground">{r.checksum}</span>
                    </>
                  }
                />
              ))
            )}
            {asset.rotations.map((r) => (
              <Field key={r.rotation} label={`Rotated ${r.rotation}°`} value={rotationStatusLabels[r.status]} />
            ))}
          </DetailCard>
        </div>
      </div>
    </section>
  )
}

function usedBy(advertisements: number) {
  if (advertisements === 0) return 'No advertisements'
  return advertisements === 1 ? '1 advertisement' : `${advertisements} advertisements`
}

function BackLink() {
  return (
    <Link
      to="/media"
      className="-ml-2 inline-flex min-h-11 items-center gap-1 rounded-md px-2 text-sm font-medium text-muted-foreground hover:text-foreground focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
    >
      <ChevronLeft aria-hidden className="size-4" />
      Media Library
    </Link>
  )
}

/** The rendition, as the screens get it, sized to the viewport (product-spec §15.7). */
function Preview({ asset }: { asset: MediaAsset }) {
  const hasRendition = asset.renditions.length > 0
  return (
    <section aria-labelledby="media-preview" className="min-w-0 rounded-lg border bg-card p-4">
      <h2 id="media-preview" className="text-base font-semibold">
        Preview
      </h2>
      <div className="mt-3 flex min-h-40 items-center justify-center overflow-hidden rounded-md bg-muted">
        {!hasRendition ? (
          <p className="p-4 text-center text-sm text-muted-foreground">
            {asset.status === 'processing' || asset.status === 'uploading'
              ? 'The preview appears once processing is done.'
              : 'No preview available.'}
          </p>
        ) : asset.kind === 'video' ? (
          // oxlint-disable-next-line jsx-a11y/media-has-caption -- advertisements have no spoken content to caption
          <video src={previewUrl(asset.id)} controls preload="metadata" playsInline className="max-h-[70vh] w-full" />
        ) : (
          <img src={previewUrl(asset.id)} alt={`Preview of ${asset.name}`} className="max-h-[70vh] w-full object-contain" />
        )}
      </div>
    </section>
  )
}

function RenameForm({ asset, etag }: { asset: MediaAsset; etag: string | null }) {
  const rename = useRenameMedia(asset.id)
  const [name, setName] = useState(asset.name)
  // A new name from the server (saved here, or someone else's) replaces the field, unless the
  // field holds an unsaved draft: after a 412 the draft stays, to be saved on the newer version.
  const [seen, setSeen] = useState(asset.name)
  if (seen !== asset.name) {
    setSeen(asset.name)
    if (name.trim() === seen || name.trim() === asset.name) setName(asset.name)
  }
  const error = rename.error instanceof MediaError ? rename.error : null

  function submit(event: FormEvent) {
    event.preventDefault()
    rename.mutate({ name, etag })
  }

  const message =
    error?.status === 412
      ? 'Someone else changed this asset in the meantime. Your name is kept: select Rename to save it.'
      : error?.problem.errors?.name?.[0] ?? (rename.isError ? 'The name could not be saved. Try again.' : null)

  return (
    <form onSubmit={submit} className="rounded-lg border bg-card p-4">
      <Label htmlFor="media-name" className="text-base font-semibold">
        Name
      </Label>
      <div className="mt-3 flex flex-col gap-2 sm:flex-row">
        <Input
          id="media-name"
          required
          autoComplete="off"
          className="h-11 text-base md:text-sm"
          value={name}
          aria-invalid={message ? true : undefined}
          aria-describedby={message ? 'media-name-error' : undefined}
          onChange={(e) => {
            setName(e.target.value)
            if (rename.isSuccess || rename.isError) rename.reset()
          }}
        />
        <Button
          type="submit"
          className="min-h-11 px-4"
          disabled={rename.isPending || name.trim() === '' || name.trim() === asset.name}
        >
          {rename.isPending ? 'Saving…' : 'Rename'}
        </Button>
      </div>
      {message && (
        <p id="media-name-error" role="alert" className="mt-2 text-sm text-destructive">
          {message}
        </p>
      )}
      <p role="status" className="sr-only">
        {rename.isSuccess ? 'Name saved.' : ''}
      </p>
    </form>
  )
}

function ReprocessButton({ asset }: { asset: MediaAsset }) {
  const reprocess = useReprocessMedia(asset.id)
  return (
    <>
      <Button variant="outline" className="min-h-11 px-4" disabled={reprocess.isPending} onClick={() => reprocess.mutate()}>
        <RefreshCw aria-hidden />
        {reprocess.isPending ? 'Starting…' : 'Process again'}
      </Button>
      {reprocess.isError && (
        <p role="alert" className="basis-full text-sm text-destructive">
          Processing could not be started. Try again.
        </p>
      )}
    </>
  )
}

/** Delete after a confirmation; the API refuses while something uses the asset (`409 in_use`). */
function DeleteButton({ asset }: { asset: MediaAsset }) {
  const remove = useDeleteMedia(asset.id)
  const navigate = useNavigate()
  const [open, setOpen] = useState(false)
  const error = remove.error instanceof MediaError ? remove.error : null
  const inUse = error?.problem.code === 'in_use'

  return (
    <AlertDialog
      open={open}
      onOpenChange={(next) => {
        setOpen(next)
        if (!next) remove.reset()
      }}
    >
      <AlertDialogTrigger asChild>
        <Button variant="destructive" className="min-h-11 px-4">
          <Trash2 aria-hidden />
          Delete
        </Button>
      </AlertDialogTrigger>
      <AlertDialogContent>
        <AlertDialogHeader>
          <AlertDialogTitle className="wrap-anywhere">Delete {asset.name}?</AlertDialogTitle>
          <AlertDialogDescription>
            It disappears from the library. Screens already playing it keep it until their deployment changes.
          </AlertDialogDescription>
        </AlertDialogHeader>
        {remove.isError && (
          <p role="alert" className="text-sm text-destructive wrap-anywhere">
            {inUse
              ? `${error.problem.detail ?? 'The asset is in use.'} Remove it from there first, then delete it.`
              : 'The asset could not be deleted. Try again.'}
          </p>
        )}
        <AlertDialogFooter>
          <AlertDialogCancel className="min-h-11 px-4">Cancel</AlertDialogCancel>
          <Button
            variant="destructive"
            className="min-h-11 px-4"
            disabled={remove.isPending || inUse}
            onClick={() =>
              remove.mutateAsync().then(() => {
                forgetUploadsOf(asset.id)
                navigate('/media', { replace: true })
              }, () => {})
            }
          >
            {remove.isPending ? 'Deleting…' : 'Delete media'}
          </Button>
        </AlertDialogFooter>
      </AlertDialogContent>
    </AlertDialog>
  )
}

function DetailCard({ title, children }: { title: string; children: ReactNode }) {
  const id = `media-${title.toLowerCase()}`
  return (
    <section aria-labelledby={id} className="min-w-0 rounded-lg border bg-card p-4">
      <h2 id={id} className="text-base font-semibold">
        {title}
      </h2>
      <dl className="mt-3 grid gap-x-4 gap-y-2 text-sm sm:grid-cols-[minmax(0,9rem)_minmax(0,1fr)]">{children}</dl>
    </section>
  )
}

function Field({ label, value }: { label: string; value: ReactNode }) {
  return (
    <div className="grid gap-0.5 sm:col-span-2 sm:grid-cols-subgrid">
      <dt className="text-muted-foreground">{label}</dt>
      <dd className="wrap-anywhere">{value === null || value === undefined || value === '' ? '—' : value}</dd>
    </div>
  )
}
