import { Plus } from 'lucide-react'
import { Link } from 'react-router'

import { Button } from '@/components/ui/button'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { hasRole, useMe } from '@/lib/session'
import { formatDateTime } from '@/pages/devices/format'
import { StaleWarning } from '@/pages/devices/DeviceDetailPage'

import { DeletePlaylistDialog } from './DeletePlaylistDialog'
import { formatTotal } from './editorState'
import { type PlaylistListItem, usePlaylistList } from './playlistApi'

const itemsLabel = (count: number) => `${count} ${count === 1 ? 'item' : 'items'}`

/** The Playlists page (api-spec.md §4.5): cards below `md`, a table from `md` up (product-spec §15.7). */
export function PlaylistListPage() {
  const { data: me } = useMe()
  const canEdit = me ? hasRole(me.role, 'editor') : false
  const list = usePlaylistList()
  const playlists = list.data?.pages.flatMap((page) => page.items) ?? []

  return (
    <section aria-labelledby="page-title">
      <div className="flex flex-wrap items-start justify-between gap-4">
        <div className="min-w-0">
          <h1 id="page-title" className="text-2xl font-semibold tracking-tight">
            Playlists
          </h1>
          <p className="mt-1 text-muted-foreground">Ordered sequences of advertisements.</p>
        </div>
        {canEdit && (
          <Button asChild className="min-h-11 px-4">
            <Link to="/playlists/new">
              <Plus aria-hidden />
              New playlist
            </Link>
          </Button>
        )}
      </div>

      <div className="mt-6">
        {list.data && list.isError && <StaleWarning onRetry={() => void list.refetch()} />}
        {!list.data && !list.isError ? (
          <p role="status" className="text-muted-foreground">
            Loading playlists…
          </p>
        ) : !list.data ? (
          <div role="alert">
            <p>The playlists could not be loaded.</p>
            <Button variant="outline" className="mt-3 min-h-11 px-4" onClick={() => void list.refetch()}>
              Try again
            </Button>
          </div>
        ) : playlists.length === 0 ? (
          <div>
            <p>No playlists yet.</p>
            {canEdit && (
              <Button asChild variant="outline" className="mt-3 min-h-11 px-4">
                <Link to="/playlists/new">Create the first playlist</Link>
              </Button>
            )}
          </div>
        ) : (
          <>
            <PlaylistCards playlists={playlists} canEdit={canEdit} onDeleted={() => void list.refetch()} />
            <PlaylistTable playlists={playlists} canEdit={canEdit} onDeleted={() => void list.refetch()} />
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

interface ListProps {
  playlists: PlaylistListItem[]
  canEdit: boolean
  onDeleted: () => void
}

function PlaylistCards({ playlists, canEdit, onDeleted }: ListProps) {
  return (
    <ul className="grid gap-3 md:hidden">
      {playlists.map((p) => (
        <li key={p.id} className="rounded-lg border bg-card p-3">
          <Link
            to={`/playlists/${p.id}`}
            className="block rounded-md focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
          >
            <span className="block font-medium wrap-anywhere">{p.name}</span>
            <span className="mt-1 block text-sm text-muted-foreground">
              {itemsLabel(p.itemCount)} · {formatTotal(p.totalDurationSeconds)} loop
            </span>
          </Link>
          {canEdit && (
            <div className="mt-3">
              <DeletePlaylistDialog id={p.id} name={p.name} label={`Delete ${p.name}`} onDeleted={onDeleted} />
            </div>
          )}
        </li>
      ))}
    </ul>
  )
}

function PlaylistTable({ playlists, canEdit, onDeleted }: ListProps) {
  return (
    <div className="hidden rounded-lg border md:block">
      <Table>
        <TableHeader>
          <TableRow>
            <TableHead className="px-4">Name</TableHead>
            <TableHead>Items</TableHead>
            <TableHead>Loop</TableHead>
            <TableHead>Updated</TableHead>
            <TableHead className="px-4">
              <span className="sr-only">Actions</span>
            </TableHead>
          </TableRow>
        </TableHeader>
        <TableBody>
          {playlists.map((p) => (
            <TableRow key={p.id}>
              <TableCell className="max-w-80 px-4 whitespace-normal">
                <Link
                  to={`/playlists/${p.id}`}
                  className="inline-flex min-h-11 items-center font-medium wrap-anywhere underline-offset-4 hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
                >
                  {p.name}
                </Link>
              </TableCell>
              <TableCell>{p.itemCount}</TableCell>
              <TableCell>{formatTotal(p.totalDurationSeconds)}</TableCell>
              <TableCell>{formatDateTime(p.updatedAt)}</TableCell>
              <TableCell className="px-4 text-right">
                {canEdit && (
                  <DeletePlaylistDialog id={p.id} name={p.name} label={`Delete ${p.name}`} onDeleted={onDeleted} />
                )}
              </TableCell>
            </TableRow>
          ))}
        </TableBody>
      </Table>
    </div>
  )
}
