import { Plus } from 'lucide-react'
import { useEffect, useState } from 'react'

import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Sheet, SheetContent, SheetDescription, SheetHeader, SheetTitle, SheetTrigger } from '@/components/ui/sheet'
import { type AdvertisementListItem, useAdvertisementList } from '@/pages/advertisements/advertisementApi'
import { formatPlayback, kindLabels } from '@/pages/advertisements/format'
import { Thumbnail } from '@/pages/advertisements/MediaPicker'

/**
 * Adds advertisements from the library. The sheet stays open so several can be added in a row;
 * the same advertisement may be added again (it can appear more than once in a playlist).
 */
export function AdvertisementPicker({ onAdd }: { onAdd: (ad: AdvertisementListItem) => void }) {
  const [open, setOpen] = useState(false)
  return (
    <Sheet open={open} onOpenChange={setOpen}>
      <SheetTrigger asChild>
        <Button type="button" className="min-h-11 w-full px-4 sm:w-fit">
          <Plus aria-hidden />
          Add advertisements
        </Button>
      </SheetTrigger>
      <SheetContent className="w-full overflow-y-auto sm:max-w-md">
        <SheetHeader>
          <SheetTitle>Add advertisements</SheetTitle>
          <SheetDescription>Choose from your advertisements; each choice is added to the end of the playlist.</SheetDescription>
        </SheetHeader>
        {open && <Choices onAdd={onAdd} onDone={() => setOpen(false)} />}
      </SheetContent>
    </Sheet>
  )
}

function Choices({ onAdd, onDone }: { onAdd: (ad: AdvertisementListItem) => void; onDone: () => void }) {
  const [typed, setTyped] = useState('')
  const [q, setQ] = useState('')
  const [added, setAdded] = useState<string | null>(null)
  // The search goes to the API after a pause in typing.
  useEffect(() => {
    const timer = setTimeout(() => setQ(typed), 300)
    return () => clearTimeout(timer)
  }, [typed])
  const list = useAdvertisementList({ q, kind: '', enabled: '' })
  const ads = list.data?.pages.flatMap((page) => page.items) ?? []

  return (
    <div className="grid gap-4 px-4 pb-6">
      <search className="grid gap-2">
        <Label htmlFor="playlist-ad-search">Search advertisements</Label>
        <Input
          id="playlist-ad-search"
          type="search"
          autoComplete="off"
          enterKeyHint="search"
          className="h-11 text-base md:text-sm"
          value={typed}
          onChange={(e) => setTyped(e.target.value)}
        />
      </search>
      <p role="status" className="min-h-5 text-sm font-medium">
        {added ? `Added ${added}.` : ''}
      </p>
      {!list.data && !list.isError ? (
        <p role="status" className="text-muted-foreground">
          Loading advertisements…
        </p>
      ) : !list.data ? (
        <div role="alert">
          <p>The advertisements could not be loaded.</p>
          <Button variant="outline" className="mt-3 min-h-11 px-4" onClick={() => void list.refetch()}>
            Try again
          </Button>
        </div>
      ) : ads.length === 0 ? (
        <p>{q.trim() ? 'No advertisement matches.' : 'No advertisements yet. Create them under Advertisements.'}</p>
      ) : (
        <>
          <ul className="grid gap-2" aria-label="Advertisements">
            {ads.map((ad) => (
              <li key={ad.id}>
                <button
                  type="button"
                  className="flex min-h-11 w-full items-center gap-3 rounded-lg border p-2 text-left hover:bg-muted/50 focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
                  onClick={() => {
                    onAdd(ad)
                    setAdded(ad.name)
                  }}
                >
                  <Thumbnail mediaId={ad.media.id} kind={ad.media.kind} />
                  <span className="min-w-0 flex-1">
                    <span className="block font-medium wrap-anywhere">{ad.name}</span>
                    <span className="block text-sm text-muted-foreground">
                      {kindLabels[ad.media.kind]} · {formatPlayback(ad.durationSeconds, ad.media)}
                    </span>
                  </span>
                  {!ad.enabled && <Badge variant="outline">Disabled</Badge>}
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
      <Button type="button" variant="outline" className="min-h-11 px-4" onClick={onDone}>
        Done
      </Button>
    </div>
  )
}
