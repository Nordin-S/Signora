import { type DragEvent, useEffect, useRef, useState } from 'react'
import { Link, useSearchParams } from 'react-router'

import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { NativeSelect, NativeSelectOption } from '@/components/ui/native-select'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { hasRole, useMe } from '@/lib/session'
import { cn } from '@/lib/utils'
import { StaleWarning } from '@/pages/devices/DeviceDetailPage'
import { formatDateTime } from '@/pages/devices/format'

import { formatDimensions, formatMediaDuration, formatSize, kindLabels, kinds, statuses, statusLabels } from './format'
import { MediaStatusBadge, MediaThumbnail } from './MediaParts'
import { type MediaAsset, useMediaList } from './mediaApi'
import { UploadButton, UploadPanel } from './UploadPanel'
import { holdDropGuard, useUploads } from './uploads'

const filterKeys = ['q', 'kind', 'status'] as const
type FilterKey = (typeof filterKeys)[number]

/**
 * The media library (product-spec §7.1, api-spec.md §4.3): uploads straight to storage, search and
 * kind/status filters kept in the URL, cards below `md` and a table from `md` up (§15.7).
 */
export function MediaListPage() {
  const { data: me } = useMe()
  const canEdit = me ? hasRole(me.role, 'editor') : false
  const { add } = useUploads()
  const [params, setParams] = useSearchParams()
  const filters = { q: params.get('q') ?? '', kind: params.get('kind') ?? '', status: params.get('status') ?? '' }
  const filtered = filterKeys.some((key) => filters[key] !== '')
  const list = useMediaList(filters)
  const assets = list.data?.pages.flatMap((page) => page.items) ?? []
  const [dragging, setDragging] = useState(false)
  // A file dropped beside the drop area must not replace the page (uploads.ts).
  useEffect(() => holdDropGuard(), [])

  function setFilter(key: FilterKey, value: string) {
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

  // Dropping files anywhere on the page uploads them (desktop); the button does the same everywhere.
  const dropHandlers = canEdit
    ? {
        onDragOver: (event: DragEvent) => {
          if (!event.dataTransfer.types.includes('Files')) return
          event.preventDefault()
          setDragging(true)
        },
        onDragLeave: (event: DragEvent) => {
          if (!event.currentTarget.contains(event.relatedTarget as Node | null)) setDragging(false)
        },
        onDrop: (event: DragEvent) => {
          event.preventDefault()
          setDragging(false)
          const files = [...event.dataTransfer.files]
          if (files.length > 0) add(files)
        },
      }
    : {}

  return (
    <section
      aria-labelledby="page-title"
      className={cn('rounded-lg', dragging && 'outline-2 outline-offset-8 outline-primary outline-dashed')}
      {...dropHandlers}
    >
      <div className="flex flex-wrap items-start justify-between gap-4">
        <div className="min-w-0">
          <h1 id="page-title" className="text-2xl font-semibold tracking-tight">
            Media Library
          </h1>
          <p className="mt-1 text-muted-foreground">
            Uploaded images and videos.{canEdit && <span className="hidden md:inline"> Drop files here to upload them.</span>}
          </p>
        </div>
        {canEdit && <UploadButton onFiles={add} />}
      </div>

      {canEdit && <UploadPanel />}

      <MediaFilterBar filters={filters} onChange={setFilter} />

      <div className="mt-6">
        {list.data && list.isError && <StaleWarning onRetry={() => void list.refetch()} />}
        {!list.data && !list.isError ? (
          <p role="status" className="text-muted-foreground">
            Loading media…
          </p>
        ) : !list.data ? (
          <div role="alert">
            <p>The media could not be loaded.</p>
            <Button variant="outline" className="mt-3 min-h-11 px-4" onClick={() => void list.refetch()}>
              Try again
            </Button>
          </div>
        ) : assets.length === 0 ? (
          filtered ? (
            <div>
              <p>No media match these filters.</p>
              <Button variant="outline" className="mt-3 min-h-11 px-4" onClick={() => setParams({}, { replace: true })}>
                Clear filters
              </Button>
            </div>
          ) : (
            <p>{canEdit ? 'No media yet. Upload an image or a video to start.' : 'No media yet.'}</p>
          )
        ) : (
          <>
            <MediaCards assets={assets} />
            <MediaTable assets={assets} />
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

function MediaFilterBar({
  filters,
  onChange,
}: {
  filters: Record<FilterKey, string>
  onChange: (key: FilterKey, value: string) => void
}) {
  const [q, setQ] = useDebouncedFilter(filters.q, (value) => onChange('q', value))
  const selectClass = 'w-full [&>select]:h-11 [&>select]:text-base md:[&>select]:text-sm'
  return (
    <search className="mt-6 grid gap-4 sm:grid-cols-3">
      <div className="grid gap-2">
        <Label htmlFor="media-search">Search</Label>
        <Input
          id="media-search"
          type="search"
          placeholder="Name"
          autoComplete="off"
          enterKeyHint="search"
          className="h-11 text-base md:text-sm"
          value={q}
          onChange={(e) => setQ(e.target.value)}
        />
      </div>
      <div className="grid gap-2">
        <Label htmlFor="media-kind">Kind</Label>
        <NativeSelect id="media-kind" className={selectClass} value={filters.kind} onChange={(e) => onChange('kind', e.target.value)}>
          <NativeSelectOption value="">All kinds</NativeSelectOption>
          {kinds.map((kind) => (
            <NativeSelectOption key={kind} value={kind}>
              {kindLabels[kind]}
            </NativeSelectOption>
          ))}
        </NativeSelect>
      </div>
      <div className="grid gap-2">
        <Label htmlFor="media-status">Status</Label>
        <NativeSelect
          id="media-status"
          className={selectClass}
          value={filters.status}
          onChange={(e) => onChange('status', e.target.value)}
        >
          <NativeSelectOption value="">All statuses</NativeSelectOption>
          {statuses.map((status) => (
            <NativeSelectOption key={status} value={status}>
              {statusLabels[status]}
            </NativeSelectOption>
          ))}
        </NativeSelect>
      </div>
    </search>
  )
}

/** Follows typing at once, reports to the URL after a pause; an outside change resets it. */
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

function summary(asset: MediaAsset) {
  return [kindLabels[asset.kind], formatSize(asset.sizeBytes), formatDimensions(asset), formatMediaDuration(asset.durationMs)]
    .filter(Boolean)
    .join(' · ')
}

function MediaCards({ assets }: { assets: MediaAsset[] }) {
  return (
    <ul className="grid gap-3 md:hidden">
      {assets.map((asset) => (
        <li key={asset.id}>
          <Link
            to={`/media/${asset.id}`}
            className="flex items-center gap-3 rounded-lg border bg-card p-3 transition-colors hover:bg-muted/50 focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
          >
            <MediaThumbnail asset={asset} className="size-16" />
            <span className="grid min-w-0 flex-1 gap-1">
              <span className="flex items-start justify-between gap-2">
                <span className="min-w-0 font-medium wrap-anywhere">{asset.name}</span>
                <MediaStatusBadge status={asset.status} />
              </span>
              <span className="text-sm text-muted-foreground">{summary(asset)}</span>
            </span>
          </Link>
        </li>
      ))}
    </ul>
  )
}

function MediaTable({ assets }: { assets: MediaAsset[] }) {
  return (
    <div className="hidden rounded-lg border md:block">
      <Table>
        <TableHeader>
          <TableRow>
            <TableHead className="w-20 px-4">
              <span className="sr-only">Thumbnail</span>
            </TableHead>
            <TableHead>Name</TableHead>
            <TableHead>Kind</TableHead>
            <TableHead>Status</TableHead>
            <TableHead>Size</TableHead>
            <TableHead>Dimensions</TableHead>
            <TableHead className="px-4">Uploaded</TableHead>
          </TableRow>
        </TableHeader>
        <TableBody>
          {assets.map((asset) => (
            <TableRow key={asset.id}>
              <TableCell className="px-4">
                <MediaThumbnail asset={asset} className="h-10 w-14" />
              </TableCell>
              <TableCell className="max-w-72 whitespace-normal">
                <Link
                  to={`/media/${asset.id}`}
                  className="inline-flex min-h-11 items-center font-medium wrap-anywhere underline-offset-4 hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
                >
                  {asset.name}
                </Link>
              </TableCell>
              <TableCell>{kindLabels[asset.kind]}</TableCell>
              <TableCell>
                <MediaStatusBadge status={asset.status} />
              </TableCell>
              <TableCell>{formatSize(asset.sizeBytes)}</TableCell>
              <TableCell>
                {[formatDimensions(asset), formatMediaDuration(asset.durationMs)].filter(Boolean).join(', ') || '—'}
              </TableCell>
              <TableCell className="px-4">{formatDateTime(asset.createdAt)}</TableCell>
            </TableRow>
          ))}
        </TableBody>
      </Table>
    </div>
  )
}
