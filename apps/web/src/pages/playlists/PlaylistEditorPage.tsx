import {
  closestCenter,
  DndContext,
  type DragEndEvent,
  KeyboardSensor,
  PointerSensor,
  useSensor,
  useSensors,
} from '@dnd-kit/core'
import { SortableContext, sortableKeyboardCoordinates, useSortable, verticalListSortingStrategy } from '@dnd-kit/sortable'
import { CSS } from '@dnd-kit/utilities'
import { ArrowDown, ArrowUp, GripVertical, TriangleAlert, X } from 'lucide-react'
import { type FormEvent, useEffect, useRef, useState } from 'react'
import { Link, useBlocker, useLocation, useNavigate, useParams } from 'react-router'

import { ApiError } from '@/api/client'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { hasRole, useMe } from '@/lib/session'
import { type AdvertisementDetail } from '@/pages/advertisements/advertisementApi'
import { formatClock } from '@/pages/advertisements/format'
import { BackLink, FormField } from '@/pages/devices/DeviceFormPage'

import { AdvertisementPicker } from './AdvertisementPicker'
import { DeletePlaylistDialog } from './DeletePlaylistDialog'
import {
  type AdTiming,
  addAdvertisements,
  disabledItems,
  hasInvalidOverride,
  type EditorItem,
  type EditorState,
  effectiveSeconds,
  emptyState,
  formatTotal,
  fromPlaylist,
  isDirty,
  maxNameLength,
  parseOverride,
  moveItem,
  moveItemByKey,
  nameError,
  removeItem,
  setName,
  setOverride,
  toRequest,
  totalSeconds,
} from './editorState'
import { PlaybackSimulation } from './PlaybackSimulation'
import {
  PlaylistWriteError,
  type StoredPlaylist,
  useAdvertisementDetails,
  useCreatePlaylist,
  usePlaylist,
  useSavePlaylist,
} from './playlistApi'

/** `/playlists/new` (Editor+, api-spec.md §4.5). */
export function NewPlaylistPage() {
  const { data: me } = useMe()
  if (!me) return <Loading />
  if (!hasRole(me.role, 'editor')) {
    return (
      <section aria-labelledby="page-title">
        <BackLink to="/playlists" label="Playlists" />
        <h1 id="page-title" className="mt-4 text-2xl font-semibold tracking-tight">
          Editors only
        </h1>
        <p className="mt-2 text-muted-foreground">Only editors, administrators and owners can create playlists.</p>
      </section>
    )
  }
  return <PlaylistEditor stored={null} canEdit />
}

/** `/playlists/:id`: the editor for Editors and up, the same view read-only for Viewers. */
export function PlaylistPage() {
  const { id = '' } = useParams()
  const query = usePlaylist(id)
  const { data: me } = useMe()
  // The editor remounts, from the latest data, only when the user asks for the latest version.
  const [generation, setGeneration] = useState(0)
  // A failed "load the latest version" (a 404: deleted meanwhile) replaces the stale editor.
  const [reloadError, setReloadError] = useState<Error | null>(null)

  async function reload() {
    const result = await query.refetch()
    if (result.isError) {
      setReloadError(result.error)
      return
    }
    setReloadError(null)
    setGeneration((g) => g + 1)
  }

  const loadError = reloadError ?? (query.data ? null : query.error)
  if (loadError || !query.data || !me) {
    if (!loadError) return <Loading />
    const notFound = loadError instanceof ApiError && loadError.status === 404
    return (
      <section aria-labelledby="page-title">
        <BackLink to="/playlists" label="Playlists" />
        <h1 id="page-title" className="mt-4 text-2xl font-semibold tracking-tight">
          {notFound ? 'Playlist not found' : 'The playlist could not be loaded'}
        </h1>
        {!notFound && (
          <Button variant="outline" className="mt-4 min-h-11 px-4" onClick={() => void reload()}>
            Try again
          </Button>
        )}
      </section>
    )
  }

  return (
    <PlaylistEditor
      // Another playlist, or the latest version of this one, starts a fresh editor.
      key={`${id}:${generation}`}
      stored={query.data}
      canEdit={hasRole(me.role, 'editor')}
      onReload={reload}
    />
  )
}

function Loading() {
  return (
    <p role="status" className="text-muted-foreground">
      Loading playlist…
    </p>
  )
}

function isCreatedState(state: unknown) {
  return (state as { created?: boolean } | null)?.created === true
}

const fieldClass = 'h-11 text-base md:text-sm'

/** The `If-Match` version, the edited list and what the server last said about it live here; the page above only loads. */
function PlaylistEditor({
  stored,
  canEdit,
  onReload,
}: {
  /** The playlist as loaded, or `null` for a new one. */
  stored: StoredPlaylist | null
  canEdit: boolean
  onReload?: () => Promise<void>
}) {
  const navigate = useNavigate()
  const location = useLocation()
  const playlistId = stored?.playlist.id ?? null
  const create = useCreatePlaylist()
  const save = useSavePlaylist(playlistId ?? '')
  const mutation = playlistId ? save : create

  const [state, setState] = useState<EditorState>(() => (stored ? fromPlaylist(stored.playlist) : emptyState()))
  // The version the list was loaded from (then the one it saved), for If-Match.
  const [etag, setEtag] = useState(stored?.etag ?? null)
  const [nameShown, setNameShown] = useState(false)
  // Read once, and cleared from the history entry at once: a reload does not announce it again.
  const [created] = useState(() => isCreatedState(location.state))
  useEffect(() => {
    if (isCreatedState(location.state)) void navigate(location.pathname, { replace: true, state: null })
  }, [location.state, location.pathname, navigate])

  const dirty = isDirty(state)
  const error = mutation.error instanceof PlaylistWriteError ? mutation.error : null
  const stale = error?.status === 412

  // Leaving with unsaved edits asks first; saving or deleting leaves on purpose.
  const leaving = useRef(false)
  const blocker = useBlocker(
    ({ currentLocation, nextLocation }) => dirty && !leaving.current && currentLocation.pathname !== nextLocation.pathname,
  )
  useEffect(() => {
    if (blocker.state !== 'blocked') return
    if (globalThis.confirm('Leave without saving your changes to this playlist?')) blocker.proceed()
    else blocker.reset()
  }, [blocker])
  useEffect(() => {
    if (!dirty) return
    const warn = (event: BeforeUnloadEvent) => event.preventDefault()
    globalThis.addEventListener('beforeunload', warn)
    return () => globalThis.removeEventListener('beforeunload', warn)
  }, [dirty])

  /** Every edit goes through here: it clears an old save's messages (row errors would point at moved rows), except "changed by someone else". */
  function edit(change: (s: EditorState) => EditorState) {
    // While a save is in flight the form is disabled: an edit now would be overwritten by the saved
    // version, and resetting the mutation would let Save go out again with the old ETag.
    if (mutation.isPending) return
    setState(change)
    if (!stale && !mutation.isIdle) mutation.reset()
  }

  // What items do not carry, from their advertisements: media for the preview, default durations.
  const adIds = [...new Set(state.items.map((i) => i.advertisementId))]
  const detailQueries = useAdvertisementDetails(adIds)
  const details: Record<string, AdvertisementDetail | undefined> = {}
  const timings: Record<string, AdTiming | undefined> = { ...state.picked }
  adIds.forEach((id, index) => {
    const ad = detailQueries[index]?.data?.advertisement
    if (!ad) return
    details[id] = ad
    timings[id] = { durationSeconds: ad.durationSeconds, durationMs: ad.media.durationMs }
  })

  // The advertisement's current name and state win over what the playlist was loaded with.
  const items = state.items.map((i) => {
    const ad = details[i.advertisementId]
    return ad ? { ...i, name: ad.name, enabled: ad.enabled } : i
  })
  const total = totalSeconds(items, timings)
  const disabled = disabledItems(items)
  const invalidOverride = hasInvalidOverride(state.items)
  const nameProblem = nameError(state.name)

  // A button move re-inserts the row and drops focus with it; the button is focused again after the render.
  const pendingFocus = useRef<{ key: string; action: 'up' | 'down' } | null>(null)
  useEffect(() => {
    const pending = pendingFocus.current
    if (!pending) return
    pendingFocus.current = null
    const row = document.querySelector(`[data-item-key="${globalThis.CSS.escape(pending.key)}"]`)
    const wanted = row?.querySelector<HTMLButtonElement>(`[data-action="${pending.action}"]`)
    const other = row?.querySelector<HTMLButtonElement>(`[data-action="${pending.action === 'up' ? 'down' : 'up'}"]`)
    ;(wanted && !wanted.disabled ? wanted : other)?.focus()
  })

  function submit(event: FormEvent) {
    event.preventDefault()
    setNameShown(true)
    if (nameProblem || invalidOverride || mutation.isPending) return
    const body = toRequest(state)
    const onSaved = ({ playlist, etag: next }: StoredPlaylist) => {
      setEtag(next)
      setState(fromPlaylist(playlist))
      return playlist
    }
    if (playlistId) {
      save.mutateAsync({ body, etag }).then(onSaved, () => {})
    } else {
      create.mutateAsync(body).then(
        (result) => {
          leaving.current = true
          void navigate(`/playlists/${result.playlist.id}`, { state: { created: true } })
        },
        () => {},
      )
    }
  }

  const nameErrors = [...(nameShown && nameProblem ? [nameProblem] : []), ...(error?.fieldErrors.name ?? [])]
  const unplaced = error
    ? Object.entries(error.fieldErrors).filter(([key]) => key !== 'name' && !/^items\[\d+\]\./.test(key))
    : []

  return (
    <section aria-labelledby="page-title">
      <BackLink to="/playlists" label="Playlists" />
      <h1 id="page-title" className="mt-4 text-2xl font-semibold tracking-tight wrap-anywhere">
        {stored ? (canEdit ? `Edit ${stored.playlist.name}` : stored.playlist.name) : 'New playlist'}
      </h1>
      {!canEdit && <p className="mt-1 text-muted-foreground">Only editors, administrators and owners can change playlists.</p>}
      <p role="status" className="mt-2 text-sm font-medium empty:hidden">
        {save.isSuccess ? 'Saved.' : created && mutation.isIdle && !dirty ? 'Playlist created.' : ''}
      </p>

      <form className="mt-6 grid gap-8 lg:grid-cols-2" onSubmit={submit} noValidate>
        <fieldset disabled={mutation.isPending} className="grid min-w-0 content-start gap-5">
          <legend className="sr-only">Playlist</legend>
          <FormField id="playlist-name" label="Name" errors={nameErrors.length > 0 ? nameErrors : undefined}>
            <Input
              id="playlist-name"
              maxLength={maxNameLength * 2}
              autoComplete="off"
              className={fieldClass}
              disabled={!canEdit}
              value={state.name}
              aria-invalid={nameErrors.length > 0 ? true : undefined}
              aria-describedby={nameErrors.length > 0 ? 'playlist-name-error' : undefined}
              onChange={(e) => edit((s) => setName(s, e.target.value))}
              onBlur={() => setNameShown(true)}
            />
          </FormField>

          <div className="grid gap-3">
            <div className="flex flex-wrap items-center justify-between gap-3">
              <h2 className="text-lg font-semibold">Advertisements</h2>
              {canEdit && <AdvertisementPicker onAdd={(ad) => edit((s) => addAdvertisements(s, [ad]))} />}
            </div>

            <p className="text-sm text-muted-foreground" data-testid="playlist-total">
              {state.items.length} {state.items.length === 1 ? 'item' : 'items'} · loop{' '}
              {total.complete ? '' : 'at least '}
              {formatTotal(total.seconds)}
            </p>

            {disabled.length > 0 && <DisabledWarning items={disabled} />}

            {state.items.length === 0 ? (
              <p className="rounded-lg border border-dashed p-4 text-sm text-muted-foreground">
                No advertisements yet.{canEdit ? ' Add some to build the playlist.' : ''}
              </p>
            ) : (
              <ItemList
                state={{ ...state, items }}
                timings={timings}
                canEdit={canEdit}
                errors={error?.fieldErrors ?? {}}
                onMove={(key, action) => {
                  pendingFocus.current = { key, action }
                  edit((s) => moveItemByKey(s, key, action === 'up' ? -1 : 1))
                }}
                onReorder={(from, to) => edit((s) => moveItem(s, from, to))}
                onRemove={(key) => edit((s) => removeItem(s, key))}
                onOverride={(key, text) => edit((s) => setOverride(s, key, text))}
              />
            )}
          </div>

          {canEdit && (
            <div className="grid gap-4">
              {error && stale && (
                <div role="alert" className="rounded-lg border border-destructive/40 p-4 text-sm">
                  <p>Someone else changed this playlist while you were editing it.</p>
                  <p className="mt-1 text-muted-foreground">
                    Your list is still shown here and nothing was saved. Loading the latest version replaces it.
                  </p>
                  {onReload && (
                    <Button
                      type="button"
                      variant="outline"
                      className="mt-3 h-auto min-h-11 w-full px-4 py-2 whitespace-normal sm:w-auto"
                      onClick={() => void onReload()}
                    >
                      Discard my changes and load the latest version
                    </Button>
                  )}
                </div>
              )}
              {error && !stale && (
                <div role="alert" className="rounded-lg border border-destructive/40 p-4 text-sm">
                  {error.status === 400 ? (
                    <>
                      <p>The playlist was not saved. Check the messages above.</p>
                      {unplaced.map(([key, messages]) => (
                        <p key={key}>
                          {key}: {messages.join(' ')}
                        </p>
                      ))}
                    </>
                  ) : error.status === 404 ? (
                    <p>This playlist no longer exists.</p>
                  ) : (
                    <p>The playlist could not be saved. Try again.</p>
                  )}
                </div>
              )}
              {mutation.isError && !error && (
                <div role="alert" className="rounded-lg border border-destructive/40 p-4 text-sm">
                  <p>The playlist could not be saved. Try again.</p>
                </div>
              )}
              <div className="flex flex-col-reverse gap-3 sm:flex-row sm:flex-wrap">
                <Button asChild variant="outline" className="min-h-11 px-4">
                  <Link to="/playlists">{stored ? 'Back to list' : 'Cancel'}</Link>
                </Button>
                <Button type="submit" className="min-h-11 px-4" disabled={mutation.isPending || stale || invalidOverride || (!!stored && !dirty)}>
                  {mutation.isPending ? 'Saving…' : stored ? 'Save' : 'Create playlist'}
                </Button>
                {stored && (
                  <DeletePlaylistDialog
                    id={stored.playlist.id}
                    name={stored.playlist.name}
                    className="min-h-11 px-4 sm:ml-auto"
                    onDeleted={() => {
                      leaving.current = true
                      void navigate('/playlists', { replace: true })
                    }}
                  />
                )}
              </div>
            </div>
          )}

          {stored && <UsedBy playlistId={stored.playlist.id} initial={stored.playlist.usedByCampaigns} />}
        </fieldset>

        <div className="min-w-0 lg:col-start-2 lg:row-start-1">
          <div className="lg:sticky lg:top-6">
            <PlaybackSimulation items={items} timings={timings} details={details} />
          </div>
        </div>
      </form>
    </section>
  )
}

function UsedBy({ playlistId, initial }: { playlistId: string; initial: { id: string; name: string }[] }) {
  // The page's own copy is as old as the editor; a newer one from the cache (a delete attempt refetches) is as good.
  const latest = usePlaylist(playlistId, false).data?.playlist.usedByCampaigns ?? initial
  if (latest.length === 0) return null
  return (
    <div className="text-sm">
      <h2 className="font-medium">Used by campaigns</h2>
      <ul className="mt-1 list-disc pl-5 text-muted-foreground">
        {latest.map((c) => (
          <li key={c.id} className="wrap-anywhere">
            {c.name}
          </li>
        ))}
      </ul>
      <p className="mt-1 text-muted-foreground">Saving changes nothing on screen until the campaign is deployed again.</p>
    </div>
  )
}

function DisabledWarning({ items }: { items: EditorItem[] }) {
  return (
    <div role="note" aria-labelledby="disabled-title" className="rounded-lg border border-amber-300 p-3 text-sm dark:border-amber-800">
      <p id="disabled-title" className="flex items-center gap-2 font-medium">
        <TriangleAlert aria-hidden className="size-4 shrink-0 text-amber-600 dark:text-amber-400" />
        {items.length === 1 ? 'An advertisement is disabled' : `${items.length} advertisements are disabled`}
      </p>
      <p className="mt-1 text-muted-foreground">
        A playlist with a disabled advertisement cannot be deployed. Enable it under Advertisements or remove it here:{' '}
        {[...new Set(items.map((i) => i.name))].join(', ')}.
      </p>
    </div>
  )
}

function ItemList({
  state,
  timings,
  canEdit,
  errors,
  onMove,
  onReorder,
  onRemove,
  onOverride,
}: {
  state: EditorState
  timings: Record<string, AdTiming | undefined>
  canEdit: boolean
  errors: Record<string, string[]>
  onMove: (key: string, action: 'up' | 'down') => void
  onReorder: (from: number, to: number) => void
  onRemove: (key: string) => void
  onOverride: (key: string, text: string) => void
}) {
  // The distance keeps a tap on the handle from starting a drag; touch works because the handle
  // sets touch-action: none.
  const sensors = useSensors(
    useSensor(PointerSensor, { activationConstraint: { distance: 6 } }),
    useSensor(KeyboardSensor, { coordinateGetter: sortableKeyboardCoordinates }),
  )
  const keys = state.items.map((i) => i.key)

  function onDragEnd({ active, over }: DragEndEvent) {
    if (!over || active.id === over.id) return
    onReorder(keys.indexOf(String(active.id)), keys.indexOf(String(over.id)))
  }

  return (
    <DndContext sensors={sensors} collisionDetection={closestCenter} onDragEnd={onDragEnd}>
      <SortableContext items={keys} strategy={verticalListSortingStrategy} disabled={!canEdit}>
        <ol className="grid gap-3" aria-label="Playlist items">
          {state.items.map((item, index) => (
            <ItemRow
              key={item.key}
              item={item}
              index={index}
              count={state.items.length}
              seconds={effectiveSeconds(item, timings)}
              defaultSeconds={timings[item.advertisementId]?.durationSeconds ?? null}
              canEdit={canEdit}
              errors={[
                ...(errors[`items[${index}].advertisementId`] ?? []),
                ...(errors[`items[${index}].durationSecondsOverride`] ?? []),
                ...(errors[`items[${index}].id`] ?? []),
              ]}
              onMove={onMove}
              onRemove={onRemove}
              onOverride={onOverride}
            />
          ))}
        </ol>
      </SortableContext>
    </DndContext>
  )
}

function ItemRow({
  item,
  index,
  count,
  seconds,
  defaultSeconds,
  canEdit,
  errors,
  onMove,
  onRemove,
  onOverride,
}: {
  item: EditorItem
  index: number
  count: number
  seconds: number | null
  defaultSeconds: number | null
  canEdit: boolean
  errors: string[]
  onMove: (key: string, action: 'up' | 'down') => void
  onRemove: (key: string) => void
  onOverride: (key: string, text: string) => void
}) {
  const { attributes, listeners, setNodeRef, setActivatorNodeRef, transform, transition, isDragging } = useSortable({
    id: item.key,
    disabled: !canEdit,
  })
  const position = index + 1
  const overrideId = `override-${item.key}`
  const typed = item.kind === 'image' ? parseOverride(item.overrideText).error : null
  const messages = [...(typed ? [typed] : []), ...errors]

  return (
    <li
      ref={setNodeRef}
      data-item-key={item.key}
      style={{ transform: CSS.Translate.toString(transform), transition }}
      className={`grid gap-3 rounded-lg border bg-card p-3 ${isDragging ? 'relative z-10 shadow-lg' : ''}`}
    >
      <div className="flex items-start gap-3">
        {canEdit && (
          <button
            type="button"
            ref={setActivatorNodeRef}
            {...attributes}
            {...listeners}
            aria-label={`Drag item ${position}: ${item.name}`}
            className="grid size-11 shrink-0 cursor-grab touch-none place-items-center rounded-md border text-muted-foreground focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none active:cursor-grabbing"
          >
            <GripVertical aria-hidden />
          </button>
        )}
        <div className="min-w-0 flex-1">
          <p className="font-medium wrap-anywhere">
            <span className="text-muted-foreground">{position}.</span> {item.name}
          </p>
          <p className="mt-1 flex flex-wrap items-center gap-2 text-sm text-muted-foreground">
            <span>{item.kind === 'image' ? 'Image' : 'Video'}</span>
            <span>·</span>
            <span>{seconds == null ? 'Length unknown' : `${formatClock(seconds * 1000)} on screen`}</span>
            {!item.enabled && <Badge variant="outline">Disabled</Badge>}
          </p>
        </div>
      </div>

      <div className="flex flex-wrap items-end gap-3">
        {item.kind === 'image' ? (
          <div className="grid gap-1">
            <label htmlFor={overrideId} className="text-sm font-medium">
              Duration (s)<span className="sr-only"> for item {position}</span>
            </label>
            <Input
              id={overrideId}
              inputMode="numeric"
              autoComplete="off"
              disabled={!canEdit}
              placeholder={defaultSeconds == null ? '' : String(defaultSeconds)}
              className={`${fieldClass} w-28`}
              value={item.overrideText}
              aria-invalid={messages.length > 0 ? true : undefined}
              aria-describedby={messages.length > 0 ? `${overrideId}-error` : undefined}
              onChange={(e) => onOverride(item.key, e.target.value)}
            />
          </div>
        ) : (
          <p className="min-h-11 content-center text-sm text-muted-foreground">Videos play to the end.</p>
        )}
        {canEdit && (
          <div className="ml-auto flex gap-2">
            <Button
              type="button"
              variant="outline"
              className="min-h-11 min-w-11 px-3"
              data-action="up"
              aria-label={`Move item ${position} up`}
              disabled={index === 0}
              onClick={() => onMove(item.key, 'up')}
            >
              <ArrowUp aria-hidden />
            </Button>
            <Button
              type="button"
              variant="outline"
              className="min-h-11 min-w-11 px-3"
              data-action="down"
              aria-label={`Move item ${position} down`}
              disabled={index === count - 1}
              onClick={() => onMove(item.key, 'down')}
            >
              <ArrowDown aria-hidden />
            </Button>
            <Button
              type="button"
              variant="outline"
              className="min-h-11 min-w-11 px-3"
              aria-label={`Remove item ${position}`}
              onClick={() => onRemove(item.key)}
            >
              <X aria-hidden />
            </Button>
          </div>
        )}
      </div>
      {messages.length > 0 && (
        <p id={`${overrideId}-error`} className="text-sm text-destructive">
          {messages.join(' ')}
        </p>
      )}
    </li>
  )
}
