import { Upload as UploadIcon } from 'lucide-react'
import { useEffect, useId, useRef, useState } from 'react'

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
import { Badge } from '@/components/ui/badge'
import { Button, buttonVariants } from '@/components/ui/button'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { cn } from '@/lib/utils'
import { formatDateTime } from '@/pages/devices/format'
import { formatSize } from '@/pages/media/format'
import { putToStorage, StorageUploadError } from '@/pages/media/mediaApi'

import {
  createRelease,
  type PlayerRelease,
  type ReleaseManifest,
  ReleaseError,
  type ReleaseStatus,
  useRefreshReleases,
  useDeleteRelease,
  usePublishRelease,
  useReleaseList,
  verifyFiles,
} from './releaseApi'

const statusLabels: Record<ReleaseStatus, string> = {
  uploaded: 'Not published',
  current: 'Current',
  retired: 'Retired',
}

const statusClasses: Record<ReleaseStatus, string> = {
  uploaded: 'bg-amber-100 text-amber-900 dark:bg-amber-950 dark:text-amber-200',
  current: 'bg-emerald-100 text-emerald-900 dark:bg-emerald-950 dark:text-emerald-200',
  retired: 'bg-muted text-muted-foreground',
}

/**
 * The System page (api-spec.md §4.7), for platform admins: the player releases, and adding one
 * that was built and signed offline (D28). The API answers 403 to anyone else, which is the state
 * shown here; the navigation hides the entry as a convenience only.
 */
export function SystemPage() {
  const list = useReleaseList()
  const releases = list.data?.pages.flatMap((page) => page.items) ?? []
  const [uploadingVersion, setUploadingVersion] = useState<string | null>(null)
  // A refused delete: its row may change under the person (published meanwhile), so the notice lives here.
  const [notice, setNotice] = useState<string | null>(null)
  const forbidden = list.error instanceof ApiError && list.error.status === 403

  return (
    <section aria-labelledby="page-title">
      <h1 id="page-title" className="text-2xl font-semibold tracking-tight">
        System
      </h1>
      <p className="mt-1 text-muted-foreground">Player releases. The current one is what every device updates to.</p>

      {forbidden ? (
        <div role="alert" className="mt-6 rounded-lg border p-4">
          <p className="font-medium">You do not have access to this page.</p>
          <p className="mt-1 text-sm text-muted-foreground">Only platform administrators manage player releases.</p>
        </div>
      ) : (
        <>
          <AddRelease onUploading={setUploadingVersion} existing={releases} />
          <div className="mt-8">
            <h2 className="text-lg font-semibold">Releases</h2>
            {notice && (
              <div role="alert" className="mt-3 flex flex-wrap items-center justify-between gap-2 rounded-lg border border-destructive p-3 text-sm text-destructive">
                <p>{notice}</p>
                <Button variant="outline" className="min-h-11 px-4" onClick={() => setNotice(null)}>
                  Dismiss
                </Button>
              </div>
            )}
            <div className="mt-3">
              {list.data && list.isError && (
                <div role="alert" className="mb-4 flex flex-wrap items-center justify-between gap-2 rounded-lg border border-amber-300 p-3 text-sm dark:border-amber-800">
                  <p>Could not refresh. This may be out of date.</p>
                  <Button variant="outline" className="min-h-11 px-4" onClick={() => void list.refetch()}>
                    Try again
                  </Button>
                </div>
              )}
              {!list.data && !list.isError ? (
                <p role="status" className="text-muted-foreground">
                  Loading releases…
                </p>
              ) : !list.data ? (
                <div role="alert">
                  <p>The releases could not be loaded.</p>
                  <Button variant="outline" className="mt-3 min-h-11 px-4" onClick={() => void list.refetch()}>
                    Try again
                  </Button>
                </div>
              ) : releases.length === 0 ? (
                <p>No releases yet.</p>
              ) : (
                <>
                  <ReleaseCards releases={releases} uploadingVersion={uploadingVersion} onDeleteRefused={setNotice} />
                  <ReleaseTable releases={releases} uploadingVersion={uploadingVersion} onDeleteRefused={setNotice} />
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
          </div>
        </>
      )}
    </section>
  )
}

function StatusBadge({ status }: { status: ReleaseStatus }) {
  return <Badge className={statusClasses[status]}>{statusLabels[status]}</Badge>
}

type ReleaseListProps = { releases: PlayerRelease[]; uploadingVersion: string | null; onDeleteRefused: (message: string) => void }

function ReleaseCards({ releases, uploadingVersion, onDeleteRefused }: ReleaseListProps) {
  return (
    <ul className="grid gap-3 md:hidden">
      {releases.map((release) => (
        <li key={release.id} aria-label={`Release ${release.version}`} className="rounded-lg border bg-card p-4">
          <div className="flex items-start justify-between gap-3">
            <span className="min-w-0 font-medium wrap-anywhere">{release.version}</span>
            <StatusBadge status={release.status} />
          </div>
          <p className="mt-1 text-sm text-muted-foreground">
            {formatSize(release.sizeBytes)} · {release.publishedAt ? `Published ${formatDateTime(release.publishedAt)}` : 'Not published'}
          </p>
          {release.notes && <p className="mt-2 text-sm whitespace-pre-line wrap-anywhere">{release.notes}</p>}
          <div className="mt-3 grid gap-2">
            <PublishAction release={release} uploading={release.version === uploadingVersion} className="w-full" />
            <DeleteAction release={release} uploading={release.version === uploadingVersion} onRefused={onDeleteRefused} className="w-full" />
          </div>
        </li>
      ))}
    </ul>
  )
}

function ReleaseTable({ releases, uploadingVersion, onDeleteRefused }: ReleaseListProps) {
  return (
    <div className="hidden rounded-lg border md:block">
      <Table>
        <TableHeader>
          <TableRow>
            <TableHead className="px-4">Version</TableHead>
            <TableHead>Status</TableHead>
            <TableHead>Size</TableHead>
            <TableHead>Published</TableHead>
            <TableHead>Notes</TableHead>
            <TableHead className="px-4">
              <span className="sr-only">Actions</span>
            </TableHead>
          </TableRow>
        </TableHeader>
        <TableBody>
          {releases.map((release) => (
            <TableRow key={release.id}>
              <TableCell className="px-4 font-medium">{release.version}</TableCell>
              <TableCell>
                <StatusBadge status={release.status} />
              </TableCell>
              <TableCell>{formatSize(release.sizeBytes)}</TableCell>
              <TableCell>{formatDateTime(release.publishedAt) ?? '—'}</TableCell>
              <TableCell className="max-w-72 whitespace-pre-line wrap-anywhere">{release.notes ?? '—'}</TableCell>
              <TableCell className="px-4 text-right">
                <div className="flex justify-end gap-2">
                  <PublishAction release={release} uploading={release.version === uploadingVersion} />
                  <DeleteAction release={release} uploading={release.version === uploadingVersion} onRefused={onDeleteRefused} />
                </div>
              </TableCell>
            </TableRow>
          ))}
        </TableBody>
      </Table>
    </div>
  )
}

/** Publish (or publish again, which is a rollback) after an in-page confirmation. */
function PublishAction({ release, uploading, className }: { release: PlayerRelease; uploading: boolean; className?: string }) {
  const publish = usePublishRelease()
  const [open, setOpen] = useState(false)
  if (release.status === 'current') return null
  const rollback = release.status === 'retired'
  const failure = publish.error instanceof ReleaseError ? publish.error : null

  return (
    <AlertDialog
      open={open}
      onOpenChange={(next) => {
        setOpen(next)
        if (!next) publish.reset()
      }}
    >
      <AlertDialogTrigger asChild>
        <Button
          type="button"
          variant="outline"
          disabled={uploading}
          className={cn('min-h-11 px-4', className)}
          aria-label={`${rollback ? 'Roll back to' : 'Publish'} ${release.version}`}
        >
          {rollback ? 'Roll back' : 'Publish'}
        </Button>
      </AlertDialogTrigger>
      <AlertDialogContent>
        <AlertDialogHeader>
          <AlertDialogTitle className="wrap-anywhere">
            {rollback ? 'Roll back to' : 'Publish'} {release.version}?
          </AlertDialogTitle>
          <AlertDialogDescription>
            It becomes the current release. Every device on another player version updates to it at its next
            check-in{rollback ? ', also devices that run a newer one' : ''}.
          </AlertDialogDescription>
        </AlertDialogHeader>
        {publish.isError && (
          <p role="alert" className="text-sm text-destructive">
            {publishErrorText(publish.error, failure)}
          </p>
        )}
        <AlertDialogFooter>
          <AlertDialogCancel className="min-h-11 px-4">Cancel</AlertDialogCancel>
          <Button
            className="min-h-11 px-4"
            disabled={publish.isPending}
            onClick={() => publish.mutate(release.id, { onSuccess: () => setOpen(false) })}
          >
            {publish.isPending ? 'Publishing…' : rollback ? 'Roll back' : 'Publish release'}
          </Button>
        </AlertDialogFooter>
      </AlertDialogContent>
    </AlertDialog>
  )
}

/**
 * Delete a release that was never published, after an in-page confirmation. This is also the way
 * out of an upload that failed: the page cannot tell afterwards whether the bundle arrived, and
 * publishing a release without one is refused by the API (409), so the release is deleted and added again.
 */
function DeleteAction({
  release,
  uploading,
  onRefused,
  className,
}: {
  release: PlayerRelease
  uploading: boolean
  onRefused: (message: string) => void
  className?: string
}) {
  const remove = useDeleteRelease()
  const [open, setOpen] = useState(false)
  if (release.status !== 'uploaded') return null

  return (
    <AlertDialog
      open={open}
      onOpenChange={(next) => {
        setOpen(next)
        if (!next) remove.reset()
      }}
    >
      <AlertDialogTrigger asChild>
        <Button
          type="button"
          variant="outline"
          disabled={uploading}
          className={cn('min-h-11 px-4', className)}
          aria-label={`Delete ${release.version}`}
        >
          Delete
        </Button>
      </AlertDialogTrigger>
      <AlertDialogContent>
        <AlertDialogHeader>
          <AlertDialogTitle className="wrap-anywhere">Delete {release.version}?</AlertDialogTitle>
          <AlertDialogDescription>
            The release was never published. It is removed with its bundle, and the version can be added again.
          </AlertDialogDescription>
        </AlertDialogHeader>
        {remove.isError && (
          <p role="alert" className="text-sm text-destructive">
            {deleteErrorText(remove.error)}
          </p>
        )}
        <AlertDialogFooter>
          <AlertDialogCancel className="min-h-11 px-4">Cancel</AlertDialogCancel>
          <Button
            variant="destructive"
            className="min-h-11 px-4"
            disabled={remove.isPending}
            onClick={async () => {
              try {
                await remove.mutateAsync(release.id)
                setOpen(false)
              } catch (error) {
                // Published meanwhile: the list reloads and this row stops offering Delete, which
                // unmounts the dialog, so the reason is shown on the page.
                if (error instanceof ReleaseError && error.problem.code === 'not_deletable') {
                  setOpen(false)
                  onRefused(`Version ${release.version} was published meanwhile, so it was not deleted.`)
                }
              }
            }}
          >
            {remove.isPending ? 'Deleting…' : 'Delete release'}
          </Button>
        </AlertDialogFooter>
      </AlertDialogContent>
    </AlertDialog>
  )
}

function deleteErrorText(error: unknown) {
  if (error instanceof ReleaseError) {
    if (error.status === 403) return 'Only platform administrators can delete releases.'
    if (error.problem.code === 'storage_unavailable') return 'The file storage did not answer, so the release was not deleted. Try again in a moment.'
  }
  return error instanceof ApiError ? 'The release could not be deleted. Try again.' : 'The release could not be deleted. Check the connection and try again.'
}

function publishErrorText(error: unknown, failure: ReleaseError | null) {
  switch (failure?.problem.code) {
    case 'upload_incomplete':
      return 'The bundle is not in storage completely, so it cannot be published. Delete this release and add it again.'
    case 'already_current':
      return 'This release is already the current one.'
    case 'storage_unavailable':
      return 'The file storage did not answer, so the bundle could not be checked. Nothing was changed: try again in a moment.'
  }
  if (failure?.status === 404) return 'This release no longer exists.'
  if (failure?.status === 403) return 'Only platform administrators can publish releases.'
  return error instanceof ApiError ? 'The release could not be published. Try again.' : 'The release could not be published. Check the connection and try again.'
}

type Check =
  | { state: 'checking' }
  | { state: 'ok'; manifest: ReleaseManifest }
  | { state: 'mismatch'; message: string }

type Transfer =
  | { state: 'idle' }
  | { state: 'starting' }
  | { state: 'uploading'; loaded: number; total: number }
  | { state: 'done'; version: string }
  | { state: 'error'; message: string }

/**
 * "Add release": pick `release.json` and the bundle, check the bundle against it in the browser,
 * then record the release, PUT the bundle to storage (never through the API) and leave publishing
 * to the list. Nothing is sent while the files do not match.
 */
function AddRelease({ onUploading, existing }: { onUploading: (version: string | null) => void; existing: PlayerRelease[] }) {
  const manifestId = useId()
  const bundleId = useId()
  const refresh = useRefreshReleases()
  const [manifestFile, setManifestFile] = useState<File | null>(null)
  const [bundleFile, setBundleFile] = useState<File | null>(null)
  const [check, setCheck] = useState<Check | null>(null)
  const [transfer, setTransfer] = useState<Transfer>({ state: 'idle' })
  const [formKey, setFormKey] = useState(0)
  const controller = useRef<AbortController | null>(null)
  const checkRun = useRef(0)

  // Leaving the page ends a running upload; the recorded release stays unpublished.
  useEffect(() => () => controller.current?.abort(), [])

  async function pick(manifest: File | null, bundle: File | null) {
    setManifestFile(manifest)
    setBundleFile(bundle)
    setTransfer({ state: 'idle' })
    const run = ++checkRun.current
    if (!manifest || !bundle) {
      setCheck(null)
      return
    }
    setCheck({ state: 'checking' })
    let result
    try {
      result = await verifyFiles(manifest, bundle)
    } catch {
      result = 'The files could not be read.'
    }
    if (run !== checkRun.current) return
    setCheck(typeof result === 'string' ? { state: 'mismatch', message: result } : { state: 'ok', manifest: result })
  }

  async function upload(manifest: ReleaseManifest, bundle: File) {
    const abort = new AbortController()
    controller.current = abort
    setTransfer({ state: 'starting' })
    let recorded = false
    try {
      const created = await createRelease(manifest, abort.signal)
      recorded = true
      onUploading(manifest.version)
      setTransfer({ state: 'uploading', loaded: 0, total: bundle.size })
      await putToStorage(created.upload, bundle, {
        signal: abort.signal,
        onProgress: (loaded, total) => setTransfer({ state: 'uploading', loaded, total }),
      })
      setTransfer({ state: 'done', version: manifest.version })
      setManifestFile(null)
      setBundleFile(null)
      setCheck(null)
      // New inputs: a file input cannot be cleared by React otherwise.
      setFormKey((k) => k + 1)
    } catch (error) {
      setTransfer({ state: 'error', message: uploadErrorText(error, manifest.version, recorded) })
    } finally {
      controller.current = null
      onUploading(null)
      void refresh()
    }
  }

  const busy = transfer.state === 'starting' || transfer.state === 'uploading'
  const taken = check?.state === 'ok' ? existing.find((r) => r.version === check.manifest.version) : undefined
  const ready = check?.state === 'ok' && bundleFile !== null && !taken

  return (
    <section aria-labelledby="add-release-title" className="mt-6 rounded-lg border bg-card p-4">
      <h2 id="add-release-title" className="text-lg font-semibold">
        Add release
      </h2>
      <p className="mt-1 text-sm text-muted-foreground">
        Pick the <code>release.json</code> and the <code>.tar.zst</code> bundle the release machine built. They are
        checked here before anything is sent.
      </p>

      <div key={formKey} className="mt-4 grid gap-4 sm:grid-cols-2">
        <FilePicker
          id={manifestId}
          label="release.json"
          accept=".json,application/json"
          file={manifestFile}
          disabled={busy}
          onPick={(file) => void pick(file, bundleFile)}
        />
        <FilePicker
          id={bundleId}
          label="Bundle (.tar.zst)"
          accept=".zst,.tar.zst,application/zstd"
          file={bundleFile}
          disabled={busy}
          onPick={(file) => void pick(manifestFile, file)}
        />
      </div>

      {check?.state === 'checking' && (
        <p role="status" className="mt-4 text-sm text-muted-foreground">
          Checking the bundle…
        </p>
      )}
      {check?.state === 'mismatch' && (
        <p role="alert" className="mt-4 text-sm text-destructive">
          {check.message}
        </p>
      )}
      {check?.state === 'ok' && (
        <div role="status" className="mt-4 text-sm">
          <p>
            Version <span className="font-medium wrap-anywhere">{check.manifest.version}</span>, {formatSize(check.manifest.sizeBytes)}: the bundle matches release.json.
          </p>
          {check.manifest.notes && <p className="mt-1 whitespace-pre-line text-muted-foreground wrap-anywhere">{check.manifest.notes}</p>}
        </div>
      )}

      {/* After a failed upload the release is recorded and the files stay picked: that row is not news. */}
      {taken && transfer.state !== 'error' && (
        <p role="alert" className="mt-4 text-sm text-destructive">
          {taken.status === 'uploaded'
            ? `Version ${taken.version} already exists. Delete it in the list if it was never published, then add it again.`
            : `Version ${taken.version} is already published. Build the release under a new version.`}
        </p>
      )}

      {transfer.state === 'uploading' && <Progress loaded={transfer.loaded} total={transfer.total} />}
      {transfer.state === 'starting' && (
        <p role="status" className="mt-4 text-sm text-muted-foreground">
          Starting…
        </p>
      )}
      {transfer.state === 'done' && (
        <p role="status" className="mt-4 text-sm">
          Version {transfer.version} is uploaded. Publish it from the list below to make it current.
        </p>
      )}
      {transfer.state === 'error' && (
        <p role="alert" className="mt-4 text-sm text-destructive">
          {transfer.message}
        </p>
      )}

      <div className="mt-4 flex flex-wrap gap-2">
        <Button
          className="min-h-11 px-4"
          disabled={!ready || busy}
          onClick={() => check?.state === 'ok' && bundleFile && void upload(check.manifest, bundleFile)}
        >
          <UploadIcon aria-hidden />
          Upload release
        </Button>
        {busy && (
          <Button variant="outline" className="min-h-11 px-4" onClick={() => controller.current?.abort()}>
            Cancel
          </Button>
        )}
      </div>
    </section>
  )
}

function FilePicker({
  id,
  label,
  accept,
  file,
  disabled,
  onPick,
}: {
  id: string
  label: string
  accept: string
  file: File | null
  disabled: boolean
  onPick: (file: File | null) => void
}) {
  return (
    <div className="grid min-w-0 gap-2">
      <label htmlFor={id} className="text-sm font-medium">
        {label}
      </label>
      <input
        id={id}
        type="file"
        accept={accept}
        disabled={disabled}
        className={cn(
          buttonVariants({ variant: 'outline' }),
          'h-auto min-h-11 w-full cursor-pointer px-3 py-2 text-base file:mr-3 file:font-medium md:text-sm',
        )}
        onChange={(event) => onPick(event.target.files?.[0] ?? null)}
      />
      {file && <p className="truncate text-sm text-muted-foreground">{file.name}</p>}
    </div>
  )
}

function Progress({ loaded, total }: { loaded: number; total: number }) {
  const percent = total > 0 ? Math.floor((loaded / total) * 100) : 0
  return (
    <div className="mt-4 grid gap-1">
      <div
        role="progressbar"
        aria-label="Uploading the bundle"
        aria-valuemin={0}
        aria-valuemax={100}
        aria-valuenow={percent}
        className="h-2 overflow-hidden rounded-full bg-muted"
      >
        <div className="h-full bg-primary transition-[width]" style={{ width: `${percent}%` }} />
      </div>
      <p className="text-sm text-muted-foreground">
        {percent} % of {formatSize(total)}
      </p>
    </div>
  )
}

/**
 * What the person reads when adding fails. Once the release is recorded, a failed or cancelled
 * PUT leaves it unpublished in the list, where it can be deleted and added again.
 */
function uploadErrorText(error: unknown, version: string, recorded: boolean) {
  if (!recorded && error instanceof DOMException && error.name === 'AbortError') {
    return `Cancelled. If version ${version} shows in the list as not published, delete it there before adding it again.`
  }
  if (error instanceof StorageUploadError) {
    return error.aborted
      ? `Cancelled. Version ${version} is recorded but not published. Delete it in the list, then add it again.`
      : `The upload to storage failed. Version ${version} is recorded but not published. Delete it in the list, then add it again.`
  }
  if (error instanceof ReleaseError) {
    if (error.problem.code === 'version_exists') return `Version ${version} already exists. Delete it in the list if it was never published, or build the release under a new version.`
    if (error.status === 403) return 'Only platform administrators can add releases.'
    if (error.status === 400) {
      const fields = Object.entries(error.problem.errors ?? {}).map(([field, messages]) => `${field}: ${messages.join(' ')}`)
      return `release.json was rejected${fields.length > 0 ? `. ${fields.join(' ')}` : '.'}`
    }
  }
  return recorded
    ? `The upload failed. Version ${version} is recorded but not published. Delete it in the list, then add it again.`
    : 'The release could not be added. Check the connection and try again.'
}
