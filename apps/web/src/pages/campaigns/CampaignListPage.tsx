import { Plus } from 'lucide-react'
import { Link } from 'react-router'

import { Button } from '@/components/ui/button'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { hasRole, useMe } from '@/lib/session'
import { StaleWarning } from '@/pages/devices/DeviceDetailPage'
import { formatDateTime } from '@/pages/devices/format'

import { type CampaignListItem, useCampaignList } from './campaignApi'
import { latestLabel, screensLabel } from './format'

/** The Campaigns page (api-spec.md §4.6): cards below `md`, a table from `md` up (product-spec §15.7). */
export function CampaignListPage() {
  const { data: me } = useMe()
  const canWrite = me ? hasRole(me.role, 'administrator') : false
  const list = useCampaignList()
  const campaigns = list.data?.pages.flatMap((page) => page.items) ?? []

  return (
    <section aria-labelledby="page-title">
      <div className="flex flex-wrap items-start justify-between gap-4">
        <div className="min-w-0">
          <h1 id="page-title" className="text-2xl font-semibold tracking-tight">
            Campaigns
          </h1>
          <p className="mt-1 text-muted-foreground">Playlists deployed to screens.</p>
        </div>
        {canWrite && (
          <Button asChild className="min-h-11 px-4">
            <Link to="/campaigns/new">
              <Plus aria-hidden />
              New campaign
            </Link>
          </Button>
        )}
      </div>

      <div className="mt-6">
        {list.data && list.isError && <StaleWarning onRetry={() => void list.refetch()} />}
        {!list.data && !list.isError ? (
          <p role="status" className="text-muted-foreground">
            Loading campaigns…
          </p>
        ) : !list.data ? (
          <div role="alert">
            <p>The campaigns could not be loaded.</p>
            <Button variant="outline" className="mt-3 min-h-11 px-4" onClick={() => void list.refetch()}>
              Try again
            </Button>
          </div>
        ) : campaigns.length === 0 ? (
          <div>
            <p>No campaigns yet.</p>
            {canWrite && (
              <Button asChild variant="outline" className="mt-3 min-h-11 px-4">
                <Link to="/campaigns/new">Create the first campaign</Link>
              </Button>
            )}
          </div>
        ) : (
          <>
            <CampaignCards campaigns={campaigns} />
            <CampaignTable campaigns={campaigns} />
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

function CampaignCards({ campaigns }: { campaigns: CampaignListItem[] }) {
  return (
    <ul className="grid gap-3 md:hidden">
      {campaigns.map((c) => (
        <li key={c.id} className="rounded-lg border bg-card p-3">
          <Link
            to={`/campaigns/${c.id}`}
            className="block rounded-md focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
          >
            <span className="block font-medium wrap-anywhere">{c.name}</span>
            <span className="mt-1 block text-sm wrap-anywhere text-muted-foreground">
              {c.playlist.name} · {screensLabel(c.targetCount)}
            </span>
            <span className="block text-sm text-muted-foreground">{latestLabel(c.latestDeployment)}</span>
          </Link>
        </li>
      ))}
    </ul>
  )
}

function CampaignTable({ campaigns }: { campaigns: CampaignListItem[] }) {
  return (
    <div className="hidden rounded-lg border md:block">
      <Table>
        <TableHeader>
          <TableRow>
            <TableHead className="px-4">Name</TableHead>
            <TableHead>Playlist</TableHead>
            <TableHead>Screens</TableHead>
            <TableHead>Latest deployment</TableHead>
            <TableHead>Updated</TableHead>
          </TableRow>
        </TableHeader>
        <TableBody>
          {campaigns.map((c) => (
            <TableRow key={c.id}>
              <TableCell className="max-w-80 px-4 whitespace-normal">
                <Link
                  to={`/campaigns/${c.id}`}
                  className="inline-flex min-h-11 items-center font-medium wrap-anywhere underline-offset-4 hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
                >
                  {c.name}
                </Link>
              </TableCell>
              <TableCell className="max-w-64 whitespace-normal wrap-anywhere">{c.playlist.name}</TableCell>
              <TableCell>{c.targetCount}</TableCell>
              <TableCell>{latestLabel(c.latestDeployment)}</TableCell>
              <TableCell>{formatDateTime(c.updatedAt)}</TableCell>
            </TableRow>
          ))}
        </TableBody>
      </Table>
    </div>
  )
}
