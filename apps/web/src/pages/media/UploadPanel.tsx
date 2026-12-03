import { useQueryClient } from '@tanstack/react-query'
import { Upload as UploadIcon, X } from 'lucide-react'
import { useEffect, useId } from 'react'
import { Link } from 'react-router'

import { ApiError } from '@/api/client'
import { Button, buttonVariants } from '@/components/ui/button'
import { cn } from '@/lib/utils'

import { accept, failureText, formatSize } from './format'
import { MediaStatusBadge } from './MediaParts'
import { useMediaAsset } from './mediaApi'
import { type Upload, useUploads } from './uploads'

/**
 * The file picker (camera roll on phones: `accept` lists images and videos, no `capture`, so the
 * phone offers the library as well as the camera), styled as a button. The input stays in the
 * accessibility tree, so the label names it and keyboard focus reaches it.
 */
export function UploadButton({ onFiles }: { onFiles: (files: File[]) => void }) {
  const id = useId()
  return (
    <label
      htmlFor={id}
      className={cn(
        buttonVariants(),
        'relative min-h-11 cursor-pointer px-4 focus-within:ring-3 focus-within:ring-ring/50',
      )}
    >
      <UploadIcon aria-hidden />
      Upload media
      <input
        id={id}
        type="file"
        multiple
        accept={accept}
        className="sr-only"
        onChange={(event) => {
          const files = [...(event.target.files ?? [])]
          // Cleared, so picking the same file again starts another upload.
          event.target.value = ''
          if (files.length > 0) onFiles(files)
        }}
      />
    </label>
  )
}

/** The uploads of this session: progress, cancel, errors, and processing until ready or failed. */
export function UploadPanel() {
  const { uploads, cancel, dismiss, retry } = useUploads()
  if (uploads.length === 0) return null
  return (
    <section aria-labelledby="uploads-title" className="mt-6 rounded-lg border bg-card p-4">
      <h2 id="uploads-title" className="text-base font-semibold">
        Uploads
      </h2>
      <ul className="mt-3 grid gap-3">
        {uploads.map((upload) => (
          <li key={upload.key} aria-label={upload.name} className="grid gap-2 border-t pt-3 first:border-t-0 first:pt-0">
            <div className="flex items-start justify-between gap-3">
              <div className="min-w-0">
                <p className="font-medium wrap-anywhere">{upload.name}</p>
                <p className="text-sm text-muted-foreground">{formatSize(upload.sizeBytes)}</p>
              </div>
              <UploadAction upload={upload} onCancel={cancel} onDismiss={dismiss} />
            </div>
            <UploadProgress upload={upload} onRetry={retry} />
          </li>
        ))}
      </ul>
    </section>
  )
}

function UploadAction({
  upload,
  onCancel,
  onDismiss,
}: {
  upload: Upload
  onCancel: (key: string) => void
  onDismiss: (key: string) => void
}) {
  const running = upload.phase === 'starting' || upload.phase === 'uploading'
  if (upload.phase === 'completing') return null
  return (
    <Button
      variant="ghost"
      className="min-h-11 shrink-0 px-3"
      onClick={() => (running ? onCancel(upload.key) : onDismiss(upload.key))}
      aria-label={running ? `Cancel upload of ${upload.name}` : `Dismiss ${upload.name}`}
    >
      <X aria-hidden />
      {running ? 'Cancel' : 'Dismiss'}
    </Button>
  )
}

function UploadProgress({ upload, onRetry }: { upload: Upload; onRetry: (key: string) => void }) {
  switch (upload.phase) {
    case 'starting':
      return <p className="text-sm text-muted-foreground">Starting…</p>
    case 'uploading': {
      const percent = upload.sizeBytes > 0 ? Math.floor((upload.loaded / upload.sizeBytes) * 100) : 0
      return (
        <div className="grid gap-1">
          <div
            role="progressbar"
            aria-label={`Uploading ${upload.name}`}
            aria-valuemin={0}
            aria-valuemax={100}
            aria-valuenow={percent}
            className="h-2 overflow-hidden rounded-full bg-muted"
          >
            <div className="h-full bg-primary transition-[width]" style={{ width: `${percent}%` }} />
          </div>
          <p className="text-sm text-muted-foreground">
            {percent} % of {formatSize(upload.sizeBytes)}
          </p>
        </div>
      )
    }
    case 'completing':
      return <p className="text-sm text-muted-foreground">Finishing upload…</p>
    case 'uploaded':
      return <UploadedAsset id={upload.assetId!} />
    case 'error':
      return (
        <div className="grid gap-2">
          <p role="alert" className="text-sm text-destructive">
            {upload.error}
          </p>
          <Button variant="outline" className="min-h-11 w-fit px-4" onClick={() => onRetry(upload.key)}>
            Try again
          </Button>
        </div>
      )
  }
}

/** After the upload: the asset, polled every 3 s while it processes (api-spec.md §4.3). */
function UploadedAsset({ id }: { id: string }) {
  const queryClient = useQueryClient()
  const query = useMediaAsset(id)
  const asset = query.data?.asset
  const status = asset?.status

  // Once processing ends, the library shows the new status and thumbnail.
  useEffect(() => {
    if (status === 'ready' || status === 'failed') void queryClient.invalidateQueries({ queryKey: ['media', 'list'] })
  }, [status, queryClient])

  // Deleted since, here or elsewhere: whatever was loaded before no longer counts.
  if (query.error instanceof ApiError && query.error.status === 404) {
    return <p className="text-sm text-muted-foreground">Uploaded, then deleted.</p>
  }
  if (!asset) {
    if (query.isError) {
      return (
        <div className="grid gap-2">
          <p role="alert" className="text-sm text-destructive">
            Uploaded, but its processing status could not be loaded.
          </p>
          <Button variant="outline" className="min-h-11 w-fit px-4" onClick={() => void query.refetch()}>
            Check again
          </Button>
        </div>
      )
    }
    return <p className="text-sm text-muted-foreground">Uploaded. Processing…</p>
  }
  return (
    <div role="status" className="flex flex-wrap items-center gap-x-3 gap-y-1 text-sm">
      <MediaStatusBadge status={asset.status} />
      {asset.status === 'processing' && <span className="text-muted-foreground">Converting for the screens…</span>}
      {asset.status === 'failed' && <span className="text-destructive wrap-anywhere">{failureText(asset.failure)}</span>}
      <Link
        to={`/media/${asset.id}`}
        className="inline-flex min-h-11 items-center font-medium underline-offset-4 hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
      >
        View {asset.status === 'failed' ? 'details' : 'asset'}
      </Link>
    </div>
  )
}
