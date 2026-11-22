import { TriangleAlert, Trash2 } from 'lucide-react'
import { type FormEvent, type ReactNode, useEffect, useState } from 'react'
import { Link, useLocation, useNavigate, useParams } from 'react-router'

import { ApiError } from '@/api/client'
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
import { Input } from '@/components/ui/input'
import { NativeSelect, NativeSelectOption } from '@/components/ui/native-select'
import { hasRole, useMe } from '@/lib/session'
import { BackLink, FormField } from '@/pages/devices/DeviceFormPage'
import { fitLabels, fits } from '@/pages/devices/format'

import {
  type AdvertisementDetail,
  type AdvertisementMedia,
  type AdvertisementSettings,
  AdvertisementWriteError,
  type AspectWarning,
  type Fit,
  useAdvertisement,
  useCreateAdvertisement,
  useDeleteAdvertisement,
  useOrganization,
  useUpdateAdvertisement,
} from './advertisementApi'
import { defaultImageSeconds, formatClock, maxDurationSeconds } from './format'
import { MediaPicker } from './MediaPicker'
import { ScreenPreview } from './ScreenPreview'

/** `/advertisements/new` (Editor+, api-spec.md §4.4). */
export function NewAdvertisementPage() {
  const { data: me } = useMe()
  if (!me) return <Loading />
  if (!hasRole(me.role, 'editor')) {
    return (
      <section aria-labelledby="page-title">
        <BackLink to="/advertisements" label="Advertisements" />
        <h1 id="page-title" className="mt-4 text-2xl font-semibold tracking-tight">
          Editors only
        </h1>
        <p className="mt-2 text-muted-foreground">Only editors, administrators and owners can create advertisements.</p>
      </section>
    )
  }
  return <NewAdvertisementForm />
}

function NewAdvertisementForm() {
  const navigate = useNavigate()
  const create = useCreateAdvertisement()
  return (
    <AdvertisementForm
      title="New advertisement"
      submitLabel="Create advertisement"
      saved={null}
      canEdit
      pending={create.isPending}
      error={create.error}
      onSubmit={(settings) =>
        create.mutateAsync(settings).then(
          ({ advertisement }) => navigate(`/advertisements/${advertisement.id}`, { state: { created: true } }),
          ignoreShownError,
        )
      }
    />
  )
}

/** `/advertisements/:id`: the editor for Editors and up, the same view read-only for Viewers. */
export function AdvertisementPage() {
  const { id = '' } = useParams()
  const query = useAdvertisement(id)
  const { data: me } = useMe()
  // The form remounts, from the latest data, only when the user asks for the latest version.
  const [generation, setGeneration] = useState(0)
  // A failed "Load the latest version" (a 404: deleted meanwhile) replaces the stale form.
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
        <BackLink to="/advertisements" label="Advertisements" />
        <h1 id="page-title" className="mt-4 text-2xl font-semibold tracking-tight">
          {notFound ? 'Advertisement not found' : 'The advertisement could not be loaded'}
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
    <EditAdvertisementForm
      // Another advertisement, or the latest version of this one, starts a fresh form.
      key={`${id}:${generation}`}
      advertisement={query.data.advertisement}
      etag={query.data.etag}
      canEdit={hasRole(me.role, 'editor')}
      onReload={reload}
    />
  )
}

function EditAdvertisementForm({
  advertisement,
  etag,
  canEdit,
  onReload,
}: {
  advertisement: AdvertisementDetail
  etag: string | null
  canEdit: boolean
  onReload: () => Promise<void>
}) {
  const location = useLocation()
  const navigate = useNavigate()
  const update = useUpdateAdvertisement(advertisement.id)
  // The version the form was filled from (then the one it saved), for If-Match.
  const [baseEtag, setBaseEtag] = useState(etag)
  // Read once, and cleared from the history entry at once: a reload, back/forward or a remount
  // does not announce the creation again.
  const [created] = useState(() => isCreatedState(location.state))
  useEffect(() => {
    if (isCreatedState(location.state)) void navigate(location.pathname, { replace: true, state: null })
  }, [location.state, location.pathname, navigate])

  return (
    <AdvertisementForm
      title={canEdit ? `Edit ${advertisement.name}` : advertisement.name}
      submitLabel="Save"
      saved={advertisement}
      canEdit={canEdit}
      pending={update.isPending}
      error={update.error}
      status={update.isSuccess ? 'Saved.' : created && update.isIdle ? 'Advertisement created.' : ''}
      onReload={() => void onReload()}
      onSubmit={(settings) =>
        update.mutateAsync({ settings, etag: baseEtag }).then((result) => setBaseEtag(result.etag), ignoreShownError)
      }
      extraActions={canEdit && <DeleteButton advertisement={advertisement} etag={baseEtag} onReload={() => void onReload()} />}
    />
  )
}

function isCreatedState(state: unknown) {
  return (state as { created?: boolean } | null)?.created === true
}

/** The mutation's `error` drives the form's messages; the rejected promise needs no handling. */
function ignoreShownError() {}

function Loading() {
  return (
    <p role="status" className="text-muted-foreground">
      Loading advertisement…
    </p>
  )
}

/** The request fields this form shows, so their API messages appear next to them. */
const formFields = ['name', 'mediaAssetId', 'durationSeconds', 'fit', 'backgroundColor', 'enabled'] as const

const fieldClass = 'h-11 text-base md:text-sm'
const selectClass = 'w-full [&>select]:h-11 [&>select]:text-base md:[&>select]:text-sm'

function AdvertisementForm({
  title,
  submitLabel,
  saved,
  canEdit,
  pending,
  error,
  status = '',
  onSubmit,
  onReload,
  extraActions,
}: {
  title: string
  submitLabel: string
  /** The advertisement as stored, or null for a new one. */
  saved: AdvertisementDetail | null
  canEdit: boolean
  pending: boolean
  error: Error | null
  status?: string
  onSubmit: (settings: AdvertisementSettings) => unknown
  onReload?: () => void
  extraActions?: ReactNode
}) {
  const organization = useOrganization()
  const [name, setName] = useState(saved?.name ?? '')
  const [media, setMedia] = useState<AdvertisementMedia | null>(saved?.media ?? null)
  const [duration, setDuration] = useState(String(saved?.durationSeconds ?? defaultImageSeconds))
  const [fit, setFit] = useState<Fit | ''>(saved?.fit ?? '')
  const [customBackground, setCustomBackground] = useState(saved?.backgroundColor != null)
  const [color, setColor] = useState(saved?.backgroundColor ?? '#000000')
  const [enabled, setEnabled] = useState(saved?.enabled ?? true)
  const [mediaMissing, setMediaMissing] = useState(false)

  const fieldErrors = error instanceof AdvertisementWriteError ? error.fieldErrors : {}
  const stale = error instanceof AdvertisementWriteError && error.status === 412
  const shownAtField = formFields.some((field) => fieldErrors[field])
  const mediaErrors = mediaMissing ? ['Choose the media to show.'] : fieldErrors.mediaAssetId

  // Until the organization's defaults are known, the preview assumes the schema's (database-schema.md
  // §2.1) and says so.
  const orgFit = organization.data?.defaultFit ?? 'contain'
  const orgBackground = organization.data?.defaultBackgroundColor ?? '#000000'
  const orgBackgroundLabel = organization.data?.defaultBackgroundColor ?? (organization.isError ? 'unknown' : 'loading…')
  const defaultsNote = organization.data
    ? null
    : organization.isError
      ? 'The organization defaults could not be loaded; the preview assumes Contain on black.'
      : 'Loading the organization defaults…'

  function submit(event: FormEvent) {
    event.preventDefault()
    if (!media) {
      setMediaMissing(true)
      return
    }
    onSubmit({
      name: name.trim(),
      mediaAssetId: media.id,
      durationSeconds: media.kind === 'image' ? Number(duration) : null,
      fit: fit || null,
      backgroundColor: customBackground ? color : null,
      enabled,
    })
  }

  return (
    <section aria-labelledby="page-title">
      <BackLink to="/advertisements" label="Advertisements" />
      <h1 id="page-title" className="mt-4 text-2xl font-semibold tracking-tight wrap-anywhere">
        {title}
      </h1>
      {!canEdit && (
        <p className="mt-1 text-muted-foreground">Only editors, administrators and owners can change advertisements.</p>
      )}
      <p role="status" className="mt-2 text-sm font-medium empty:hidden">
        {status}
      </p>

      <form className="mt-6 grid gap-8 lg:grid-cols-2" onSubmit={submit}>
        <fieldset disabled={!canEdit} className="grid min-w-0 content-start gap-5">
          <legend className="sr-only">Advertisement settings</legend>
          <FormField id="ad-name" label="Name" errors={fieldErrors.name}>
            <Input
              id="ad-name"
              required
              maxLength={200}
              autoComplete="off"
              className={fieldClass}
              value={name}
              aria-invalid={fieldErrors.name ? true : undefined}
              aria-describedby={fieldErrors.name ? 'ad-name-error' : undefined}
              onChange={(e) => setName(e.target.value)}
            />
          </FormField>

          <div className="grid gap-2">
            <span className="text-sm leading-none font-medium" id="ad-media-label">
              Media
            </span>
            <MediaPicker
              value={media}
              disabled={!canEdit}
              invalid={!!mediaErrors}
              describedBy={mediaErrors ? 'ad-media-error' : undefined}
              onChange={(next) => {
                setMedia(next)
                setMediaMissing(false)
              }}
            />
            {mediaErrors && (
              <p id="ad-media-error" className="text-sm text-destructive">
                {mediaErrors.join(' ')}
              </p>
            )}
            <AspectCheck saved={saved} media={media} />
          </div>

          {media?.kind === 'video' ? (
            <div className="grid gap-2">
              <span className="text-sm leading-none font-medium">Duration</span>
              <p className="text-sm text-muted-foreground">
                Videos play to the end{media.durationMs != null ? ` (${formatClock(media.durationMs)})` : ''}.
              </p>
            </div>
          ) : (
            <FormField
              id="ad-duration"
              label="Duration (seconds)"
              hint={`How long the image stays on screen, 1 to ${maxDurationSeconds} seconds.`}
              errors={fieldErrors.durationSeconds}
            >
              <Input
                id="ad-duration"
                type="number"
                inputMode="numeric"
                required
                min={1}
                max={maxDurationSeconds}
                step={1}
                className={`${fieldClass} sm:max-w-40`}
                value={duration}
                aria-invalid={fieldErrors.durationSeconds ? true : undefined}
                aria-describedby={fieldErrors.durationSeconds ? 'ad-duration-error' : 'ad-duration-hint'}
                onChange={(e) => setDuration(e.target.value)}
              />
            </FormField>
          )}

          <FormField
            id="ad-fit"
            label="Fit"
            hint="How media that does not match the screen is fitted."
            errors={fieldErrors.fit}
          >
            <NativeSelect
              id="ad-fit"
              className={selectClass}
              value={fit}
              aria-describedby="ad-fit-hint"
              onChange={(e) => setFit(e.target.value as Fit | '')}
            >
              <NativeSelectOption value="">Inherit from the device or organization</NativeSelectOption>
              {fits.map((f) => (
                <NativeSelectOption key={f} value={f}>
                  {fitLabels[f]}
                </NativeSelectOption>
              ))}
            </NativeSelect>
          </FormField>

          <FormField id="ad-background" label="Background" errors={fieldErrors.backgroundColor}>
            <div className="flex flex-wrap items-center gap-3">
              <NativeSelect
                id="ad-background"
                className={`${selectClass} sm:w-auto`}
                value={customBackground ? 'custom' : 'inherit'}
                onChange={(e) => setCustomBackground(e.target.value === 'custom')}
              >
                <NativeSelectOption value="inherit">Organization default ({orgBackgroundLabel})</NativeSelectOption>
                <NativeSelectOption value="custom">Color</NativeSelectOption>
              </NativeSelect>
              {customBackground && (
                <label className="inline-flex min-h-11 items-center gap-2 text-sm">
                  <input
                    type="color"
                    aria-label="Background color"
                    className="h-11 w-16 cursor-pointer rounded-md border bg-transparent p-1"
                    value={color}
                    onChange={(e) => setColor(e.target.value)}
                  />
                  <span className="font-mono">{color}</span>
                </label>
              )}
            </div>
          </FormField>

          <div className="grid gap-2">
            <label className="inline-flex min-h-11 items-center gap-3 text-sm font-medium">
              <input
                type="checkbox"
                className="size-5 accent-primary"
                checked={enabled}
                aria-describedby="ad-enabled-hint"
                onChange={(e) => setEnabled(e.target.checked)}
              />
              Enabled
            </label>
            <p id="ad-enabled-hint" className="text-sm text-muted-foreground">
              Only enabled advertisements can be used in playlists.
            </p>
            {fieldErrors.enabled && <p className="text-sm text-destructive">{fieldErrors.enabled.join(' ')}</p>}
          </div>
        </fieldset>

        <div className="min-w-0 lg:col-start-2 lg:row-span-2 lg:row-start-1">
          <div className="lg:sticky lg:top-6">
            <ScreenPreview
              media={media}
              fit={fit || orgFit}
              fitInherited={!fit}
              background={customBackground ? color : orgBackground}
              backgroundInherited={!customBackground}
              defaultsNote={!fit || !customBackground ? defaultsNote : null}
            />
          </div>
        </div>

        {canEdit && (
          <div className="grid min-w-0 content-start gap-4 lg:col-start-1">
            {error && !shownAtField && (
              <div role="alert" className="rounded-lg border border-destructive/40 p-4 text-sm">
                {stale ? (
                  <>
                    <p>Someone else changed this advertisement while you were editing it.</p>
                    {onReload && (
                      <Button type="button" variant="outline" className="mt-3 min-h-11 px-4" onClick={onReload}>
                        Load the latest version
                      </Button>
                    )}
                  </>
                ) : (
                  <p>The advertisement could not be saved. Try again.</p>
                )}
              </div>
            )}
            <div className="flex flex-col-reverse gap-3 sm:flex-row sm:flex-wrap">
              <Button asChild variant="outline" className="min-h-11 px-4">
                <Link to="/advertisements">{saved ? 'Back to list' : 'Cancel'}</Link>
              </Button>
              <Button type="submit" className="min-h-11 px-4" disabled={pending || stale}>
                {pending ? 'Saving…' : submitLabel}
              </Button>
              {extraActions}
            </div>
          </div>
        )}
      </form>
    </section>
  )
}

/**
 * The server's check of the media against the target screens (api-spec.md §4.4). It belongs to
 * the saved media, so a newly chosen one is checked when it is saved.
 */
function AspectCheck({ saved, media }: { saved: AdvertisementDetail | null; media: AdvertisementMedia | null }) {
  if (!media) return null
  if (!saved || saved.media.id !== media.id) {
    return <p className="text-sm text-muted-foreground">Saving checks the media against your screens.</p>
  }
  if (saved.aspectWarnings.length === 0) return null
  return <AspectWarnings warnings={saved.aspectWarnings} />
}

function AspectWarnings({ warnings }: { warnings: AspectWarning[] }) {
  return (
    <div role="note" aria-labelledby="aspect-title" className="rounded-lg border border-amber-300 p-3 text-sm dark:border-amber-800">
      <p id="aspect-title" className="flex items-center gap-2 font-medium">
        <TriangleAlert aria-hidden className="size-4 shrink-0 text-amber-600 dark:text-amber-400" />
        The media&apos;s shape does not match some screens
      </p>
      <ul className="mt-2 grid gap-1">
        {warnings.map((w) => (
          <li key={w.screen} className="wrap-anywhere">
            {w.deviceCount} {w.deviceCount === 1 ? 'screen is' : 'screens are'} {w.screen}; the media is {w.media}.
          </li>
        ))}
      </ul>
      <p className="mt-2 text-muted-foreground">The fit decides how it is shown there. This is advisory only.</p>
    </div>
  )
}

/** Delete after a confirmation (api-spec.md §4.4). A playlist that uses the ad blocks it (`409 in_use`). */
function DeleteButton({
  advertisement,
  etag,
  onReload,
}: {
  advertisement: AdvertisementDetail
  etag: string | null
  onReload: () => void
}) {
  const navigate = useNavigate()
  const remove = useDeleteAdvertisement(advertisement.id)
  const [open, setOpen] = useState(false)
  const failure = remove.error instanceof AdvertisementWriteError ? remove.error : null

  return (
    <AlertDialog
      open={open}
      onOpenChange={(next) => {
        setOpen(next)
        if (!next) remove.reset()
      }}
    >
      <AlertDialogTrigger asChild>
        <Button type="button" variant="destructive" className="min-h-11 px-4 sm:ml-auto">
          <Trash2 aria-hidden />
          Delete
        </Button>
      </AlertDialogTrigger>
      <AlertDialogContent>
        <AlertDialogHeader>
          <AlertDialogTitle className="wrap-anywhere">Delete {advertisement.name}?</AlertDialogTitle>
          <AlertDialogDescription>
            The advertisement is removed. Its media stays in the media library.
          </AlertDialogDescription>
        </AlertDialogHeader>
        {remove.isError && (
          <div role="alert" className="text-sm text-destructive">
            {failure?.status === 409 ? (
              <p>{failure.detail ?? 'This advertisement is used by a playlist.'} Remove it from its playlists first.</p>
            ) : failure?.status === 412 ? (
              <>
                <p>Someone else changed this advertisement. Look at the latest version before deleting it.</p>
                <Button
                  type="button"
                  variant="outline"
                  className="mt-3 min-h-11 px-4"
                  onClick={() => {
                    setOpen(false)
                    onReload()
                  }}
                >
                  Load the latest version
                </Button>
              </>
            ) : (
              <p>The advertisement could not be deleted. Try again.</p>
            )}
          </div>
        )}
        <AlertDialogFooter>
          <AlertDialogCancel className="min-h-11 px-4">Cancel</AlertDialogCancel>
          <Button
            variant="destructive"
            className="min-h-11 px-4"
            disabled={remove.isPending || failure?.status === 409 || failure?.status === 412}
            onClick={() =>
              remove.mutateAsync({ etag }).then(() => navigate('/advertisements', { replace: true }), ignoreShownError)
            }
          >
            {remove.isPending ? 'Deleting…' : 'Delete advertisement'}
          </Button>
        </AlertDialogFooter>
      </AlertDialogContent>
    </AlertDialog>
  )
}
