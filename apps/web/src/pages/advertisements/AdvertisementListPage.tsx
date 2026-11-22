import { Plus } from 'lucide-react'
import { useEffect, useRef, useState } from 'react'
import { Link, useSearchParams } from 'react-router'

import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { NativeSelect, NativeSelectOption } from '@/components/ui/native-select'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { hasRole, useMe } from '@/lib/session'
import { StaleWarning } from '@/pages/devices/DeviceDetailPage'

import { type AdvertisementListItem, useAdvertisementList } from './advertisementApi'
import { formatFit, formatPlayback, kindLabels } from './format'
import { Thumbnail } from './MediaPicker'

const filterKeys = ['q', 'kind', 'enabled'] as const

/**
 * The Advertisements page (api-spec.md §4.4): search and filters kept in the URL, cards below
 * `md` and a table from `md` up (product-spec §15.7).
 */
export function AdvertisementListPage() {
  const { data: me } = useMe()
  const canEdit = me ? hasRole(me.role, 'editor') : false
  const [params, setParams] = useSearchParams()
  // A value the filters do not offer (a hand-edited URL) counts as no filter.
  const filters = {
    q: params.get('q') ?? '',
    kind: oneOf(params.get('kind'), ['image', 'video']),
    enabled: oneOf(params.get('enabled'), ['true', 'false']),
  }
  const filtered = filterKeys.some((key) => filters[key] !== '')
  const list = useAdvertisementList(filters)
  const ads = list.data?.pages.flatMap((page) => page.items) ?? []

  function setFilter(key: (typeof filterKeys)[number], value: string) {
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

  return (
    <section aria-labelledby="page-title">
      <div className="flex flex-wrap items-start justify-between gap-4">
        <div className="min-w-0">
          <h1 id="page-title" className="text-2xl font-semibold tracking-tight">
            Advertisements
          </h1>
          <p className="mt-1 text-muted-foreground">Media with playback settings.</p>
        </div>
        {canEdit && (
          <Button asChild className="min-h-11 px-4">
            <Link to="/advertisements/new">
              <Plus aria-hidden />
              New advertisement
            </Link>
          </Button>
        )}
      </div>

      <search className="mt-6 grid gap-4 sm:grid-cols-3">
        <SearchField value={filters.q} onCommit={(value) => setFilter('q', value)} />
        <div className="grid gap-2">
          <Label htmlFor="ad-kind">Media</Label>
          <NativeSelect
            id="ad-kind"
            className="w-full [&>select]:h-11 [&>select]:text-base md:[&>select]:text-sm"
            value={filters.kind}
            onChange={(e) => setFilter('kind', e.target.value)}
          >
            <NativeSelectOption value="">Images and videos</NativeSelectOption>
            <NativeSelectOption value="image">Images</NativeSelectOption>
            <NativeSelectOption value="video">Videos</NativeSelectOption>
          </NativeSelect>
        </div>
        <div className="grid gap-2">
          <Label htmlFor="ad-enabled">State</Label>
          <NativeSelect
            id="ad-enabled"
            className="w-full [&>select]:h-11 [&>select]:text-base md:[&>select]:text-sm"
            value={filters.enabled}
            onChange={(e) => setFilter('enabled', e.target.value)}
          >
            <NativeSelectOption value="">Enabled and disabled</NativeSelectOption>
            <NativeSelectOption value="true">Enabled</NativeSelectOption>
            <NativeSelectOption value="false">Disabled</NativeSelectOption>
          </NativeSelect>
        </div>
      </search>

      <div className="mt-6">
        {list.data && list.isError && <StaleWarning onRetry={() => void list.refetch()} />}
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
          filtered ? (
            <div>
              <p>No advertisements match these filters.</p>
              <Button variant="outline" className="mt-3 min-h-11 px-4" onClick={() => setParams({}, { replace: true })}>
                Clear filters
              </Button>
            </div>
          ) : (
            <div>
              <p>No advertisements yet.</p>
              {canEdit && (
                <Button asChild variant="outline" className="mt-3 min-h-11 px-4">
                  <Link to="/advertisements/new">Create the first advertisement</Link>
                </Button>
              )}
            </div>
          )
        ) : (
          <>
            <AdvertisementCards ads={ads} />
            <AdvertisementTable ads={ads} />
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

function oneOf(value: string | null, allowed: string[]) {
  return value !== null && allowed.includes(value) ? value : ''
}

/** Follows typing at once, reports to the URL after a pause; a change from outside resets it. */
function SearchField({ value: current, onCommit }: { value: string; onCommit: (value: string) => void }) {
  const [value, setValue] = useState(current)
  const [seen, setSeen] = useState(current)
  if (seen !== current) {
    setSeen(current)
    setValue(current)
  }
  const commitRef = useRef(onCommit)
  useEffect(() => {
    commitRef.current = onCommit
  })
  useEffect(() => {
    if (value === current) return
    const timer = setTimeout(() => commitRef.current(value), 300)
    return () => clearTimeout(timer)
  }, [value, current])

  return (
    <div className="grid gap-2">
      <Label htmlFor="ad-search">Search</Label>
      <Input
        id="ad-search"
        type="search"
        placeholder="Name"
        autoComplete="off"
        enterKeyHint="search"
        className="h-11 text-base md:text-sm"
        value={value}
        onChange={(e) => setValue(e.target.value)}
      />
    </div>
  )
}

function EnabledBadge({ enabled }: { enabled: boolean }) {
  return <Badge variant={enabled ? 'secondary' : 'outline'}>{enabled ? 'Enabled' : 'Disabled'}</Badge>
}

function AdvertisementCards({ ads }: { ads: AdvertisementListItem[] }) {
  return (
    <ul className="grid gap-3 md:hidden">
      {ads.map((ad) => (
        <li key={ad.id}>
          <Link
            to={`/advertisements/${ad.id}`}
            className="flex gap-3 rounded-lg border bg-card p-3 transition-colors hover:bg-muted/50 focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
          >
            <Thumbnail mediaId={ad.media.id} kind={ad.media.kind} />
            <span className="min-w-0 flex-1">
              <span className="flex items-start justify-between gap-3">
                <span className="min-w-0 font-medium wrap-anywhere">{ad.name}</span>
                <EnabledBadge enabled={ad.enabled} />
              </span>
              <span className="mt-1 block text-sm text-muted-foreground">
                {kindLabels[ad.media.kind]} · {formatPlayback(ad.durationSeconds, ad.media)}
              </span>
              <span className="mt-1 block text-sm text-muted-foreground">Fit: {formatFit(ad.fit)}</span>
            </span>
          </Link>
        </li>
      ))}
    </ul>
  )
}

function AdvertisementTable({ ads }: { ads: AdvertisementListItem[] }) {
  return (
    <div className="hidden rounded-lg border md:block">
      <Table>
        <TableHeader>
          <TableRow>
            <TableHead className="px-4">Name</TableHead>
            <TableHead>Media</TableHead>
            <TableHead>Plays</TableHead>
            <TableHead>Fit</TableHead>
            <TableHead>Background</TableHead>
            <TableHead className="px-4">State</TableHead>
          </TableRow>
        </TableHeader>
        <TableBody>
          {ads.map((ad) => (
            <TableRow key={ad.id}>
              <TableCell className="max-w-72 px-4 whitespace-normal">
                <span className="flex items-center gap-3">
                  <Thumbnail
                    mediaId={ad.media.id}
                    kind={ad.media.kind}
                    className="grid size-11 shrink-0 place-items-center overflow-hidden rounded-md bg-muted"
                  />
                  <Link
                    to={`/advertisements/${ad.id}`}
                    className="inline-flex min-h-11 items-center font-medium wrap-anywhere underline-offset-4 hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
                  >
                    {ad.name}
                  </Link>
                </span>
              </TableCell>
              <TableCell className="max-w-56 whitespace-normal wrap-anywhere">
                {kindLabels[ad.media.kind]}: {ad.media.name}
              </TableCell>
              <TableCell>{formatPlayback(ad.durationSeconds, ad.media)}</TableCell>
              <TableCell>{formatFit(ad.fit)}</TableCell>
              <TableCell>
                {ad.backgroundColor ? (
                  <span className="inline-flex items-center gap-2 font-mono text-xs">
                    <span aria-hidden className="size-4 rounded border" style={{ backgroundColor: ad.backgroundColor }} />
                    {ad.backgroundColor}
                  </span>
                ) : (
                  'Inherited'
                )}
              </TableCell>
              <TableCell className="px-4">
                <EnabledBadge enabled={ad.enabled} />
              </TableCell>
            </TableRow>
          ))}
        </TableBody>
      </Table>
    </div>
  )
}
