import { Film, ImageIcon } from 'lucide-react'
import { useEffect, useState } from 'react'

import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Sheet, SheetContent, SheetDescription, SheetHeader, SheetTitle, SheetTrigger } from '@/components/ui/sheet'

import { type AdvertisementMedia, mediaThumbnailUrl, useReadyMedia } from './advertisementApi'
import { formatClock, formatSize, kindLabels } from './format'

/**
 * Picks the ad's media from the library's ready assets (api-spec.md §4.3, §4.4). Deliberately
 * minimal and separate from the Media Library pages: uploads happen there.
 */
export function MediaPicker({
  value,
  onChange,
  disabled,
  invalid,
  describedBy,
  kind,
  id = 'ad-media',
  triggerLabel,
  hideSummary,
}: {
  value: AdvertisementMedia | null
  onChange: (media: AdvertisementMedia) => void
  /** Offers only this kind (the organization's fallback is an image). */
  kind?: AdvertisementMedia['kind']
  /** The id of the trigger button, for a label to point at. */
  id?: string
  /** Replaces "Choose media" / "Change media" on the button. */
  triggerLabel?: string
  /** The caller shows the chosen media itself. */
  hideSummary?: boolean
  disabled?: boolean
  invalid?: boolean
  describedBy?: string
}) {
  const [open, setOpen] = useState(false)
  return (
    <div className="grid gap-3">
      {hideSummary ? null : value ? (
        <MediaSummary media={value} />
      ) : (
        <p className="text-sm text-muted-foreground">No media chosen.</p>
      )}
      {!disabled && (
        <Sheet open={open} onOpenChange={setOpen}>
          <SheetTrigger asChild>
            <Button
              id={id}
              type="button"
              variant="outline"
              className="min-h-11 w-full px-4 sm:w-fit"
              aria-invalid={invalid ? true : undefined}
              aria-describedby={describedBy}
            >
              {triggerLabel ?? (value ? 'Change media' : 'Choose media')}
            </Button>
          </SheetTrigger>
          <SheetContent className="w-full overflow-y-auto sm:max-w-md">
            <SheetHeader>
              <SheetTitle>Choose media</SheetTitle>
              <SheetDescription>
                {kind === 'image' ? 'Ready images from the media library.' : 'Ready images and videos from the media library.'}
              </SheetDescription>
            </SheetHeader>
            {open && (
              <MediaChoices
                kind={kind}
                onPick={(media) => {
                  onChange(media)
                  setOpen(false)
                }}
              />
            )}
          </SheetContent>
        </Sheet>
      )}
    </div>
  )
}

function MediaChoices({ onPick, kind }: { onPick: (media: AdvertisementMedia) => void; kind?: AdvertisementMedia['kind'] }) {
  const [typed, setTyped] = useState('')
  const [q, setQ] = useState('')
  // The search goes to the API after a pause in typing.
  useEffect(() => {
    const timer = setTimeout(() => setQ(typed), 300)
    return () => clearTimeout(timer)
  }, [typed])
  const list = useReadyMedia(q, kind)
  const items = list.data?.pages.flatMap((page) => page.items) ?? []

  return (
    <div className="grid gap-4 px-4 pb-6">
      <search className="grid gap-2">
        <Label htmlFor="media-search">Search media</Label>
        <Input
          id="media-search"
          type="search"
          autoComplete="off"
          enterKeyHint="search"
          className="h-11 text-base md:text-sm"
          value={typed}
          onChange={(e) => setTyped(e.target.value)}
        />
      </search>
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
      ) : items.length === 0 ? (
        <p>{q.trim() ? 'No ready media matches.' : 'No ready media yet. Upload images and videos in the media library.'}</p>
      ) : (
        <>
          <ul className="grid gap-2" aria-label="Ready media">
            {items.map((m) => (
              <li key={m.id}>
                <button
                  type="button"
                  className="flex min-h-11 w-full items-center gap-3 rounded-lg border p-2 text-left hover:bg-muted/50 focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
                  onClick={() =>
                    onPick({
                      id: m.id,
                      name: m.name,
                      kind: m.kind,
                      status: m.status,
                      width: m.width,
                      height: m.height,
                      durationMs: m.durationMs,
                    })
                  }
                >
                  <Thumbnail mediaId={m.id} kind={m.kind} />
                  <span className="min-w-0">
                    <span className="block font-medium wrap-anywhere">{m.name}</span>
                    <span className="block text-sm text-muted-foreground">{describe(m)}</span>
                  </span>
                </button>
              </li>
            ))}
          </ul>
          {list.hasNextPage && (
            <Button
              variant="outline"
              className="min-h-11 w-full px-4"
              disabled={list.isFetchingNextPage}
              onClick={() => void list.fetchNextPage()}
            >
              {list.isFetchingNextPage ? 'Loading…' : 'Load more'}
            </Button>
          )}
        </>
      )}
    </div>
  )
}

export function MediaSummary({ media }: { media: AdvertisementMedia }) {
  return (
    <div className="flex items-center gap-3 rounded-lg border p-2">
      <Thumbnail mediaId={media.id} kind={media.kind} />
      <span className="min-w-0">
        <span className="block font-medium wrap-anywhere">{media.name}</span>
        <span className="block text-sm text-muted-foreground">{describe(media)}</span>
      </span>
    </div>
  )
}

function describe(media: Pick<AdvertisementMedia, 'kind' | 'width' | 'height' | 'durationMs'>) {
  return [kindLabels[media.kind], formatSize(media.width, media.height), media.durationMs != null ? formatClock(media.durationMs) : null]
    .filter(Boolean)
    .join(' · ')
}

/** The library thumbnail, or the kind's icon while there is none (the endpoint is 404 then). */
export function Thumbnail({ mediaId, kind, className }: { mediaId: string; kind: AdvertisementMedia['kind']; className?: string }) {
  // Per asset, so another asset shown in the same place gets its own attempt.
  const [failedId, setFailedId] = useState<string | null>(null)
  const failed = failedId === mediaId
  const Icon = kind === 'video' ? Film : ImageIcon
  return (
    <span className={className ?? 'grid size-16 shrink-0 place-items-center overflow-hidden rounded-md bg-muted'}>
      {failed ? (
        <Icon aria-hidden className="size-6 text-muted-foreground" />
      ) : (
        <img
          src={mediaThumbnailUrl(mediaId)}
          alt=""
          loading="lazy"
          className="h-full w-full object-cover"
          onError={() => setFailedId(mediaId)}
        />
      )}
    </span>
  )
}
