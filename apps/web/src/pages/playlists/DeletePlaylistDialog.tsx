import { Trash2 } from 'lucide-react'
import { type ReactNode, useEffect, useState } from 'react'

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

import { PlaylistWriteError, useDeletePlaylist, usePlaylist } from './playlistApi'

/**
 * Delete after a confirmation (api-spec.md §4.5). A campaign that uses the playlist blocks it
 * (`409 in_use`); the problem lists only IDs, so the campaigns' names come from the playlist.
 */
export function DeletePlaylistDialog({
  id,
  name,
  onDeleted,
  label = 'Delete',
  className,
}: {
  id: string
  name: string
  onDeleted: () => void
  /** The trigger's accessible name; rows of a list say which playlist. */
  label?: string
  className?: string
}) {
  const remove = useDeletePlaylist(id)
  const [open, setOpen] = useState(false)
  const failure = remove.error instanceof PlaylistWriteError ? remove.error : null
  const inUse = failure?.status === 409

  return (
    <AlertDialog
      open={open}
      onOpenChange={(next) => {
        setOpen(next)
        if (!next) remove.reset()
      }}
    >
      <AlertDialogTrigger asChild>
        <Button type="button" variant="destructive" className={className ?? 'min-h-11 px-4'} aria-label={label}>
          <Trash2 aria-hidden />
          Delete
        </Button>
      </AlertDialogTrigger>
      <AlertDialogContent>
        <AlertDialogHeader>
          <AlertDialogTitle className="wrap-anywhere">Delete {name}?</AlertDialogTitle>
          <AlertDialogDescription>The playlist is removed. Its advertisements stay in your library.</AlertDialogDescription>
        </AlertDialogHeader>
        {remove.isError && (
          <div role="alert" className="text-sm text-destructive">
            {inUse ? (
              <InUse id={id} detail={failure.detail} />
            ) : failure?.status === 404 ? (
              <p>This playlist no longer exists.</p>
            ) : (
              <p>The playlist could not be deleted. Try again.</p>
            )}
          </div>
        )}
        <AlertDialogFooter>
          <AlertDialogCancel className="min-h-11 px-4">{failure?.status === 404 ? 'Close' : 'Cancel'}</AlertDialogCancel>
          <Button
            variant="destructive"
            className="min-h-11 px-4"
            disabled={remove.isPending || inUse}
            onClick={() => remove.mutateAsync().then(onDeleted, () => {})}
          >
            {remove.isPending ? 'Deleting…' : 'Delete playlist'}
          </Button>
        </AlertDialogFooter>
      </AlertDialogContent>
    </AlertDialog>
  )
}

function InUse({ id, detail }: { id: string; detail: string | null }): ReactNode {
  const playlist = usePlaylist(id)
  // The cached playlist may predate the campaign that blocked the delete.
  const { refetch } = playlist
  useEffect(() => {
    void refetch()
  }, [refetch])
  const campaigns = playlist.data?.playlist.usedByCampaigns ?? []
  return (
    <>
      <p>{detail ?? 'This playlist is used by a campaign.'} Change those campaigns first.</p>
      {campaigns.length > 0 && (
        <ul aria-label="Campaigns that use this playlist" className="mt-2 list-disc pl-5">
          {campaigns.map((c) => (
            <li key={c.id} className="wrap-anywhere">
              {c.name}
            </li>
          ))}
        </ul>
      )}
    </>
  )
}
