import { type FormEvent, useState } from 'react'
import { Link, useNavigate, useParams } from 'react-router'

import { ApiError } from '@/api/client'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { NativeSelect } from '@/components/ui/native-select'
import { AdminOnly, BackLink, FormField } from '@/pages/devices/DeviceFormPage'
import { maxNameLength, nameError, normalizeName } from '@/pages/playlists/editorState'
import { usePlaylistList } from '@/pages/playlists/playlistApi'

import {
  CampaignError,
  type StoredCampaign,
  useCampaign,
  useCreateCampaign,
  useUpdateCampaign,
} from './campaignApi'
import { DevicePicker } from './DevicePicker'

/** `/campaigns/new` (Admin+, api-spec.md §4.6). */
export function NewCampaignPage() {
  return (
    <AdminOnly backTo="/campaigns" backLabel="Campaigns">
      <CampaignForm stored={null} />
    </AdminOnly>
  )
}

/** `/campaigns/:id/edit` (Admin+). */
export function EditCampaignPage() {
  const { id = '' } = useParams()
  return (
    <AdminOnly backTo={`/campaigns/${id}`} backLabel="Campaign">
      <EditCampaign id={id} />
    </AdminOnly>
  )
}

function EditCampaign({ id }: { id: string }) {
  // No refetch on focus: the form must not be replaced under the user; a newer version shows up as 412 on save.
  const query = useCampaign(id, { live: false })
  // The form remounts, from the latest data, only when the user asks for it after a 412.
  const [generation, setGeneration] = useState(0)

  if (!query.data) {
    if (!query.isError) {
      return (
        <p role="status" className="text-muted-foreground">
          Loading campaign…
        </p>
      )
    }
    const notFound = query.error instanceof ApiError && query.error.status === 404
    return (
      <section aria-labelledby="page-title">
        <BackLink to="/campaigns" label="Campaigns" />
        <h1 id="page-title" className="mt-4 text-2xl font-semibold tracking-tight">
          {notFound ? 'Campaign not found' : 'The campaign could not be loaded'}
        </h1>
        {!notFound && (
          <Button variant="outline" className="mt-4 min-h-11 px-4" onClick={() => void query.refetch()}>
            Try again
          </Button>
        )}
      </section>
    )
  }
  return (
    <CampaignForm
      // Filled once, with the ETag it came with; a newer version shows as 412 on save, never as a reset form.
      key={`${id}:${generation}`}
      stored={query.data}
      onReload={async () => {
        await query.refetch()
        setGeneration((g) => g + 1)
      }}
    />
  )
}

const fieldClass = 'h-11 text-base md:text-sm'

function CampaignForm({ stored, onReload }: { stored: StoredCampaign | null; onReload?: () => Promise<void> }) {
  const navigate = useNavigate()
  const create = useCreateCampaign()
  const update = useUpdateCampaign(stored?.campaign.id ?? '')
  const mutation = stored ? update : create

  // The version the form was filled from, for If-Match: a save over a newer version gets 412.
  const [baseEtag] = useState(stored?.etag ?? null)
  const [name, setName] = useState(stored?.campaign.name ?? '')
  const [playlistId, setPlaylistId] = useState(stored?.campaign.playlist.id ?? '')
  // Revoked screens are not accepted in a campaign (api-spec.md §4.6), so saving leaves them out.
  const revoked = stored?.campaign.targets.filter((d) => d.status === 'revoked').length ?? 0
  const [deviceIds, setDeviceIds] = useState(() =>
    (stored?.campaign.targets ?? []).filter((d) => d.status !== 'revoked').map((d) => d.id),
  )
  const [shown, setShown] = useState(false)

  const error = mutation.error instanceof CampaignError ? mutation.error : null
  const stale = error?.status === 412
  const nameProblem = nameError(name)
  const playlistProblem = playlistId === '' ? 'Choose a playlist.' : null

  function submit(event: FormEvent) {
    event.preventDefault()
    setShown(true)
    if (nameProblem || playlistProblem || mutation.isPending) return
    const body = { name: normalizeName(name), playlistId, deviceIds }
    const done = (result: StoredCampaign) => navigate(`/campaigns/${result.campaign.id}`)
    if (stored) update.mutateAsync({ body, etag: baseEtag }).then(done, () => {})
    else create.mutateAsync(body).then(done, () => {})
  }

  const nameErrors = [...(shown && nameProblem ? [nameProblem] : []), ...(error?.fieldErrors.name ?? [])]
  const playlistErrors = [...(shown && playlistProblem ? [playlistProblem] : []), ...(error?.fieldErrors.playlistId ?? [])]
  const backTo = stored ? `/campaigns/${stored.campaign.id}` : '/campaigns'

  return (
    <section aria-labelledby="page-title">
      <BackLink to={backTo} label={stored ? stored.campaign.name : 'Campaigns'} />
      <h1 id="page-title" className="mt-4 text-2xl font-semibold tracking-tight wrap-anywhere">
        {stored ? `Edit ${stored.campaign.name}` : 'New campaign'}
      </h1>
      <p className="mt-1 text-muted-foreground">Saving changes nothing on screen until you deploy.</p>

      <form className="mt-6 grid max-w-2xl gap-6" onSubmit={submit} noValidate>
        <fieldset disabled={mutation.isPending} className="grid min-w-0 gap-6">
          <legend className="sr-only">Campaign</legend>
          <FormField id="campaign-name" label="Name" errors={nameErrors.length > 0 ? nameErrors : undefined}>
            <Input
              id="campaign-name"
              maxLength={maxNameLength * 2}
              autoComplete="off"
              className={fieldClass}
              value={name}
              aria-invalid={nameErrors.length > 0 ? true : undefined}
              aria-describedby={nameErrors.length > 0 ? 'campaign-name-error' : undefined}
              onChange={(e) => setName(e.target.value)}
              onBlur={() => setShown(true)}
            />
          </FormField>

          <FormField id="campaign-playlist" label="Playlist" errors={playlistErrors.length > 0 ? playlistErrors : undefined}>
            <PlaylistSelect
              value={playlistId}
              current={stored?.campaign.playlist ?? null}
              invalid={playlistErrors.length > 0}
              onChange={setPlaylistId}
            />
          </FormField>

          <div className="grid gap-3">
            <h2 className="text-lg font-semibold">Screens</h2>
            <p className="text-sm text-muted-foreground">
              A screen is in one campaign at a time: choosing a screen that is in another campaign moves it here.
            </p>
            {revoked > 0 && (
              <p className="text-sm text-muted-foreground">
                {revoked} revoked {revoked === 1 ? 'screen is' : 'screens are'} left out when you save.
              </p>
            )}
            <DevicePicker campaignId={stored?.campaign.id ?? null} selected={deviceIds} onChange={setDeviceIds} />
            {error?.fieldErrors.deviceIds && (
              <p className="text-sm text-destructive">{error.fieldErrors.deviceIds.join(' ')}</p>
            )}
          </div>

          {error && stale && (
            <div role="alert" className="rounded-lg border border-destructive/40 p-4 text-sm">
              <p>Someone else changed this campaign while you were editing it.</p>
              <p className="mt-1 text-muted-foreground">Nothing was saved. Loading the latest version replaces your changes.</p>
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
                <p>The campaign was not saved. Check the messages above.</p>
              ) : error.status === 404 ? (
                <p>This campaign no longer exists.</p>
              ) : (
                <p>The campaign could not be saved. Try again.</p>
              )}
            </div>
          )}
          {mutation.isError && !error && (
            <div role="alert" className="rounded-lg border border-destructive/40 p-4 text-sm">
              <p>The campaign could not be saved. Try again.</p>
            </div>
          )}

          <div className="flex flex-col-reverse gap-3 sm:flex-row">
            <Button asChild variant="outline" className="min-h-11 px-4">
              <Link to={backTo}>Cancel</Link>
            </Button>
            <Button type="submit" className="min-h-11 px-4" disabled={mutation.isPending || stale}>
              {mutation.isPending ? 'Saving…' : stored ? 'Save' : 'Create campaign'}
            </Button>
          </div>
        </fieldset>
      </form>
    </section>
  )
}

function PlaylistSelect({
  value,
  current,
  invalid,
  onChange,
}: {
  value: string
  /** The campaign's playlist, listed even before (or without) the page that holds it loading. */
  current: { id: string; name: string } | null
  invalid: boolean
  onChange: (id: string) => void
}) {
  const list = usePlaylistList()
  const playlists = list.data?.pages.flatMap((page) => page.items) ?? []
  const options = current && !playlists.some((p) => p.id === current.id) ? [current, ...playlists] : playlists

  return (
    <div className="grid gap-2">
      <NativeSelect
        id="campaign-playlist"
        className="w-full [&>select]:h-11 [&>select]:text-base md:[&>select]:text-sm"
        value={value}
        aria-invalid={invalid ? true : undefined}
        aria-describedby={invalid ? 'campaign-playlist-error' : undefined}
        onChange={(e) => onChange(e.target.value)}
      >
        <option value="">{list.isError && !list.data ? 'Playlists could not be loaded' : options.length === 0 && !list.data ? 'Loading playlists…' : 'Choose a playlist'}</option>
        {options.map((p) => (
          <option key={p.id} value={p.id}>
            {p.name}
          </option>
        ))}
      </NativeSelect>
      {list.hasNextPage && (
        <Button
          type="button"
          variant="outline"
          className="min-h-11 w-full px-4 sm:w-fit"
          disabled={list.isFetchingNextPage}
          onClick={() => void list.fetchNextPage()}
        >
          {list.isFetchingNextPage ? 'Loading…' : 'Load more playlists'}
        </Button>
      )}
      {list.isError && list.data && (
        <p role="alert" className="text-sm text-destructive">
          More playlists could not be loaded.
        </p>
      )}
      {list.isError && !list.data && (
        <Button type="button" variant="outline" className="min-h-11 w-full px-4 sm:w-fit" onClick={() => void list.refetch()}>
          Try again
        </Button>
      )}
    </div>
  )
}
