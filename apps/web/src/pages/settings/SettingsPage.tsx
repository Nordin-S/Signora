import { type FormEvent, useState } from 'react'

import { ApiError } from '@/api/client'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { NativeSelect, NativeSelectOption } from '@/components/ui/native-select'
import { hasRole, useMe } from '@/lib/session'
import type { AdvertisementMedia } from '@/pages/advertisements/advertisementApi'
import { MediaPicker, Thumbnail } from '@/pages/advertisements/MediaPicker'
import { FormField } from '@/pages/devices/DeviceFormPage'
import { fitLabels, fits } from '@/pages/devices/format'

import {
  type Fit,
  type Organization,
  type OrganizationSettings,
  SettingsWriteError,
  useFallbackAsset,
  useOrganizationSettings,
  useUpdateOrganization,
} from './settingsApi'

/** `/settings`: the organization (api-spec.md §4.1). Everyone reads it; only the Owner changes it. */
export function SettingsPage() {
  const query = useOrganizationSettings()
  const { data: me, error: meError, refetch: refetchMe } = useMe()
  // The form remounts, from the latest data, only when the user asks for the latest version.
  const [generation, setGeneration] = useState(0)
  const [reloadError, setReloadError] = useState<Error | null>(null)

  async function reload() {
    const result = await query.refetch()
    if (!me) void refetchMe()
    if (result.isError) {
      setReloadError(result.error)
      return
    }
    setReloadError(null)
    setGeneration((g) => g + 1)
  }

  const loadError = reloadError ?? (query.data ? null : query.error) ?? (me ? null : meError)
  if (loadError || !query.data || !me) {
    if (!loadError) {
      return (
        <p role="status" className="text-muted-foreground">
          Loading settings…
        </p>
      )
    }
    const notFound = loadError instanceof ApiError && loadError.status === 404
    return (
      <section aria-labelledby="page-title">
        <h1 id="page-title" className="text-2xl font-semibold tracking-tight">
          {notFound ? 'Organization not found' : 'The settings could not be loaded'}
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
    <SettingsForm
      key={`${query.data.organization.id}:${generation}`}
      organization={query.data.organization}
      etag={query.data.etag}
      canEdit={hasRole(me.role, 'owner')}
      onReload={reload}
    />
  )
}

/** The request fields this form shows, so their API messages appear next to them. */
const formFields = ['name', 'defaultFit', 'defaultBackgroundColor', 'fallbackAssetId'] as const

const fieldClass = 'h-11 text-base md:text-sm'
const selectClass = 'w-full [&>select]:h-11 [&>select]:text-base md:[&>select]:text-sm'

function SettingsForm({
  organization,
  etag,
  canEdit,
  onReload,
}: {
  organization: Organization
  etag: string | null
  canEdit: boolean
  onReload: () => Promise<void>
}) {
  const update = useUpdateOrganization()
  // The version the form was filled from (then the one it saved), for If-Match.
  const [baseEtag, setBaseEtag] = useState(etag)
  const [name, setName] = useState(organization.name)
  const [fit, setFit] = useState<Fit>(organization.defaultFit)
  const [color, setColor] = useState(organization.defaultBackgroundColor)
  const [fallbackId, setFallbackId] = useState(organization.fallbackAssetId)
  // The asset chosen in this form; the saved one is looked up by id.
  const [picked, setPicked] = useState<AdvertisementMedia | null>(null)
  const fallback = useFallbackAsset(fallbackId && picked?.id !== fallbackId ? fallbackId : null)
  const fallbackName = picked?.id === fallbackId ? picked.name : fallback.data?.name

  const error = update.error
  const fieldErrors = error instanceof SettingsWriteError ? error.fieldErrors : {}
  const stale = error instanceof SettingsWriteError && error.status === 412
  const shownAtField = formFields.some((field) => fieldErrors[field])

  function submit(event: FormEvent) {
    event.preventDefault()
    const settings: OrganizationSettings = {
      name: name.trim(),
      defaultFit: fit,
      defaultBackgroundColor: color,
      fallbackAssetId: fallbackId,
    }
    update.mutateAsync({ settings, etag: baseEtag }).then((result) => setBaseEtag((previous) => result.etag ?? previous), () => {})
  }

  return (
    <section aria-labelledby="page-title">
      <h1 id="page-title" className="text-2xl font-semibold tracking-tight">
        Settings
      </h1>
      <p className="mt-1 text-muted-foreground">
        {canEdit ? 'Your organization and what its screens show by default.' : 'Only the owner can change the organization settings.'}
      </p>
      <p role="status" className="mt-2 text-sm font-medium empty:hidden">
        {update.isSuccess ? 'Saved.' : ''}
      </p>

      <form className="mt-6 grid max-w-xl gap-8" onSubmit={submit}>
        <fieldset disabled={!canEdit} className="grid min-w-0 content-start gap-5">
          <legend className="sr-only">Organization settings</legend>
          <FormField id="org-name" label="Name" errors={fieldErrors.name}>
            <Input
              id="org-name"
              required
              autoComplete="off"
              className={fieldClass}
              value={name}
              aria-invalid={fieldErrors.name ? true : undefined}
              aria-describedby={fieldErrors.name ? 'org-name-error' : undefined}
              onChange={(e) => {
                update.reset()
                setName(e.target.value)
              }}
            />
          </FormField>

          <FormField
            id="org-fit"
            label="Default fit"
            hint="How media that does not match a screen is fitted, unless the device or the advertisement says otherwise."
            errors={fieldErrors.defaultFit}
          >
            <NativeSelect
              id="org-fit"
              className={selectClass}
              value={fit}
              aria-invalid={fieldErrors.defaultFit ? true : undefined}
              aria-describedby={fieldErrors.defaultFit ? 'org-fit-hint org-fit-error' : 'org-fit-hint'}
              onChange={(e) => {
                update.reset()
                setFit(e.target.value as Fit)
              }}
            >
              {fits.map((f) => (
                <NativeSelectOption key={f} value={f}>
                  {fitLabels[f]}
                </NativeSelectOption>
              ))}
            </NativeSelect>
          </FormField>

          <FormField
            id="org-background"
            label="Default background"
            hint="Behind media that does not fill the screen."
            errors={fieldErrors.defaultBackgroundColor}
          >
            <label className="inline-flex min-h-11 items-center gap-2 text-sm">
              <input
                id="org-background"
                type="color"
                className="h-11 w-16 cursor-pointer rounded-md border bg-transparent p-1"
                value={color}
                aria-invalid={fieldErrors.defaultBackgroundColor ? true : undefined}
                aria-describedby={fieldErrors.defaultBackgroundColor ? 'org-background-hint org-background-error' : 'org-background-hint'}
                onChange={(e) => {
                update.reset()
                setColor(e.target.value)
              }}
              />
              <span className="font-mono">{color}</span>
            </label>
          </FormField>

          <div className="grid gap-2">
            <span className="text-sm leading-none font-medium">Fallback image</span>
            <p id="org-fallback-hint" className="text-sm text-muted-foreground">
              Shown on a screen when nothing can play. Without one, the screen is black. A new fallback takes a moment to
              reach screens that are turned.
            </p>
            {fallbackId ? (
              <div className="flex items-center gap-3 rounded-lg border p-2">
                <Thumbnail mediaId={fallbackId} kind="image" />
                <span className="min-w-0 wrap-anywhere">
                  {fallbackName ?? (fallback.isError ? 'The image could not be loaded.' : 'Loading…')}
                </span>
              </div>
            ) : (
              <p className="text-sm text-muted-foreground">No fallback image.</p>
            )}
            {canEdit && (
              <div className="flex flex-col gap-3 sm:flex-row">
                <MediaPicker
                  id="org-fallback"
                  kind="image"
                  value={picked}
                  describedBy={fieldErrors.fallbackAssetId ? 'org-fallback-hint org-fallback-error' : 'org-fallback-hint'}
                  invalid={!!fieldErrors.fallbackAssetId}
                  triggerLabel={fallbackId ? 'Change image' : 'Choose image'}
                  hideSummary
                  onChange={(media) => {
                    update.reset()
                    setPicked(media)
                    setFallbackId(media.id)
                  }}
                />
                {fallbackId && (
                  <Button
                    type="button"
                    variant="outline"
                    className="min-h-11 w-full px-4 sm:w-fit"
                    onClick={() => {
                      update.reset()
                      setPicked(null)
                      setFallbackId(null)
                    }}
                  >
                    Remove fallback
                  </Button>
                )}
              </div>
            )}
            {fieldErrors.fallbackAssetId && (
              <p id="org-fallback-error" className="text-sm text-destructive">
                {fieldErrors.fallbackAssetId.join(' ')}
              </p>
            )}
          </div>
        </fieldset>

        {canEdit && (
          <div className="grid min-w-0 content-start gap-4">
            {error && !shownAtField && (
              <div role="alert" className="rounded-lg border border-destructive/40 p-4 text-sm">
                {stale ? (
                  <>
                    <p>Someone else changed the settings while you were editing them.</p>
                    <Button type="button" variant="outline" className="mt-3 min-h-11 px-4" onClick={() => void onReload()}>
                      Load the latest version
                    </Button>
                  </>
                ) : (
                  <p>The settings could not be saved. Try again.</p>
                )}
              </div>
            )}
            <Button type="submit" className="min-h-11 w-full px-4 sm:w-fit" disabled={update.isPending || stale}>
              {update.isPending ? 'Saving…' : 'Save'}
            </Button>
          </div>
        )}
      </form>
    </section>
  )
}
