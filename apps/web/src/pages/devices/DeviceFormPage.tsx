import { ChevronLeft } from 'lucide-react'
import { type FormEvent, type ReactNode, useState } from 'react'
import { Link, useNavigate, useParams } from 'react-router'

import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { NativeSelect, NativeSelectOption } from '@/components/ui/native-select'
import { hasRole, useMe } from '@/lib/session'

import {
  type DeviceDetail,
  type DeviceSettings,
  DeviceWriteError,
  type Fit,
  useCreateDevice,
  useDevice,
  useUpdateDevice,
} from './deviceApi'
import { fitLabels, fits, formatRotation, rotations } from './format'

/** `/devices/new`: create a pending device (Admin+, api-spec.md §4.2). */
export function NewDevicePage() {
  return (
    <AdminOnly backTo="/devices" backLabel="Devices">
      <NewDeviceForm />
    </AdminOnly>
  )
}

function NewDeviceForm() {
  const navigate = useNavigate()
  const create = useCreateDevice()
  return (
    <DeviceForm
      title="New device"
      description="A pending device. It becomes active once a screen is paired with it."
      submitLabel="Create device"
      initial={{ name: '', location: null, rotation: 0, defaultFit: null }}
      backTo="/devices"
      backLabel="Devices"
      pending={create.isPending}
      error={create.error}
      onSubmit={(settings) =>
        create.mutateAsync(settings).then((device) => navigate(`/devices/${device.id}`), ignoreShownError)
      }
    />
  )
}

/** `/devices/:id/edit`: name, location, rotation and default fit (Admin+). */
export function EditDevicePage() {
  const { id = '' } = useParams()
  return (
    <AdminOnly backTo={`/devices/${id}`} backLabel="Device">
      <EditDeviceLoader id={id} />
    </AdminOnly>
  )
}

function EditDeviceLoader({ id }: { id: string }) {
  // No refetch on focus or reconnect while editing; a newer version only matters on save (412).
  const query = useDevice(id, { live: false })
  // The form remounts, from the latest data, only when the user asks for the latest version.
  const [generation, setGeneration] = useState(0)

  if (!query.data) {
    return query.isError ? (
      <section aria-labelledby="page-title">
        <BackLink to="/devices" label="Devices" />
        <h1 id="page-title" className="mt-4 text-2xl font-semibold tracking-tight">
          The device could not be loaded
        </h1>
        <Button variant="outline" className="mt-4 min-h-11 px-4" onClick={() => void query.refetch()}>
          Try again
        </Button>
      </section>
    ) : (
      <p role="status" className="text-muted-foreground">
        Loading device…
      </p>
    )
  }

  return (
    <EditDeviceForm
      key={generation}
      device={query.data.device}
      etag={query.data.etag}
      onReload={async () => {
        await query.refetch()
        setGeneration((g) => g + 1)
      }}
    />
  )
}

function EditDeviceForm({
  device,
  etag,
  onReload,
}: {
  device: DeviceDetail
  etag: string | null
  onReload: () => Promise<void>
}) {
  const navigate = useNavigate()
  const update = useUpdateDevice(device.id)
  // The version the form was filled from, for If-Match: a save over a newer version gets 412.
  const [baseEtag] = useState(etag)
  const [initial] = useState<DeviceSettings>(() => ({
    name: device.name,
    location: device.location,
    rotation: device.display.rotation,
    defaultFit: device.display.defaultFit,
  }))
  const backTo = `/devices/${device.id}`
  return (
    <DeviceForm
      title={`Edit ${initial.name}`}
      submitLabel="Save"
      initial={initial}
      backTo={backTo}
      backLabel={initial.name}
      pending={update.isPending}
      error={update.error}
      onReload={() => void onReload()}
      onSubmit={(settings) =>
        update.mutateAsync({ settings, etag: baseEtag }).then(() => navigate(backTo), ignoreShownError)
      }
    />
  )
}

/** The mutation's `error` drives the form's messages; the rejected promise needs no handling. */
function ignoreShownError() {}

/** The create, edit and claim pages are for administrators; others get a plain explanation. */
export function AdminOnly({ backTo, backLabel, children }: { backTo: string; backLabel: string; children: ReactNode }) {
  const { data: me } = useMe()
  if (!me) {
    return (
      <p role="status" className="text-muted-foreground">
        Loading…
      </p>
    )
  }
  if (!hasRole(me.role, 'administrator')) {
    return (
      <section aria-labelledby="page-title">
        <BackLink to={backTo} label={backLabel} />
        <h1 id="page-title" className="mt-4 text-2xl font-semibold tracking-tight">
          Administrators only
        </h1>
        <p className="mt-2 text-muted-foreground">Only administrators and owners can create, claim or change devices.</p>
      </section>
    )
  }
  return children
}

export function BackLink({ to, label }: { to: string; label: string }) {
  return (
    <Link
      to={to}
      className="-ml-2 inline-flex min-h-11 max-w-full items-center gap-1 rounded-md px-2 text-sm font-medium text-muted-foreground hover:text-foreground focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
    >
      <ChevronLeft aria-hidden className="size-4 shrink-0" />
      <span className="truncate">{label}</span>
    </Link>
  )
}

/** The request fields this form shows, so their API messages appear next to them. */
const formFields = ['name', 'location', 'rotation', 'defaultFit'] as const

const fieldClass = 'h-11 text-base md:text-sm'
const selectClass = 'w-full [&>select]:h-11 [&>select]:text-base md:[&>select]:text-sm'

function DeviceForm({
  title,
  description,
  submitLabel,
  initial,
  backTo,
  backLabel,
  pending,
  error,
  onSubmit,
  onReload,
}: {
  title: string
  description?: string
  submitLabel: string
  initial: DeviceSettings
  backTo: string
  backLabel: string
  pending: boolean
  error: Error | null
  onSubmit: (settings: DeviceSettings) => unknown
  onReload?: () => void
}) {
  const [name, setName] = useState(initial.name)
  const [location, setLocation] = useState(initial.location ?? '')
  const [rotation, setRotation] = useState(initial.rotation)
  const [defaultFit, setDefaultFit] = useState<Fit | ''>(initial.defaultFit ?? '')

  const fieldErrors = error instanceof DeviceWriteError ? error.fieldErrors : {}
  const stale = error instanceof DeviceWriteError && error.status === 412
  // A 400 without a message for a field shown here (antiforgery, a body the API could not read)
  // still needs saying, or the save would fail silently.
  const shownAtField = formFields.some((field) => fieldErrors[field])

  function submit(event: FormEvent) {
    event.preventDefault()
    onSubmit({
      name: name.trim(),
      location: location.trim() || null,
      rotation,
      defaultFit: defaultFit || null,
    })
  }

  return (
    <section aria-labelledby="page-title" className="max-w-xl">
      <BackLink to={backTo} label={backLabel} />
      <h1 id="page-title" className="mt-4 text-2xl font-semibold tracking-tight wrap-anywhere">
        {title}
      </h1>
      {description && <p className="mt-1 text-muted-foreground">{description}</p>}

      <form className="mt-6 grid gap-5" onSubmit={submit}>
        <FormField id="device-name" label="Name" errors={fieldErrors.name}>
          <Input
            id="device-name"
            required
            maxLength={100}
            autoComplete="off"
            className={fieldClass}
            value={name}
            aria-invalid={fieldErrors.name ? true : undefined}
            aria-describedby={fieldErrors.name ? 'device-name-error' : undefined}
            onChange={(e) => setName(e.target.value)}
          />
        </FormField>

        <FormField id="device-location" label="Location" hint="Optional, for example the site or room." errors={fieldErrors.location}>
          <Input
            id="device-location"
            maxLength={200}
            autoComplete="off"
            className={fieldClass}
            value={location}
            aria-invalid={fieldErrors.location ? true : undefined}
            aria-describedby={fieldErrors.location ? 'device-location-error' : 'device-location-hint'}
            onChange={(e) => setLocation(e.target.value)}
          />
        </FormField>

        <FormField id="device-rotation" label="Rotation" hint="How the screen is mounted." errors={fieldErrors.rotation}>
          <NativeSelect
            id="device-rotation"
            className={selectClass}
            value={String(rotation)}
            aria-describedby="device-rotation-hint"
            onChange={(e) => setRotation(Number(e.target.value))}
          >
            {rotations.map((r) => (
              <NativeSelectOption key={r} value={r}>
                {formatRotation(r)}
              </NativeSelectOption>
            ))}
          </NativeSelect>
        </FormField>

        <FormField
          id="device-fit"
          label="Default fit"
          hint="How media that does not match the screen is fitted, unless an ad says otherwise."
          errors={fieldErrors.defaultFit}
        >
          <NativeSelect
            id="device-fit"
            className={selectClass}
            value={defaultFit}
            aria-describedby="device-fit-hint"
            onChange={(e) => setDefaultFit(e.target.value as Fit | '')}
          >
            <NativeSelectOption value="">Organization default</NativeSelectOption>
            {fits.map((fit) => (
              <NativeSelectOption key={fit} value={fit}>
                {fitLabels[fit]}
              </NativeSelectOption>
            ))}
          </NativeSelect>
        </FormField>

        {error && !shownAtField && (
          <div role="alert" className="rounded-lg border border-destructive/40 p-4 text-sm">
            {stale ? (
              <>
                <p>Someone else changed this device while you were editing it.</p>
                {onReload && (
                  <Button type="button" variant="outline" className="mt-3 min-h-11 px-4" onClick={onReload}>
                    Load the latest version
                  </Button>
                )}
              </>
            ) : (
              <p>The device could not be saved. Try again.</p>
            )}
          </div>
        )}

        <div className="flex flex-col-reverse gap-3 sm:flex-row">
          <Button asChild variant="outline" className="min-h-11 px-4">
            <Link to={backTo}>Cancel</Link>
          </Button>
          <Button type="submit" className="min-h-11 px-4" disabled={pending || stale}>
            {pending ? 'Saving…' : submitLabel}
          </Button>
        </div>
      </form>
    </section>
  )
}

export function FormField({
  id,
  label,
  hint,
  errors,
  children,
}: {
  id: string
  label: string
  hint?: string
  errors?: string[]
  children: ReactNode
}) {
  return (
    <div className="grid gap-2">
      <Label htmlFor={id}>{label}</Label>
      {children}
      {hint && (
        <p id={`${id}-hint`} className="text-sm text-muted-foreground">
          {hint}
        </p>
      )}
      {errors && (
        <p id={`${id}-error`} className="text-sm text-destructive">
          {errors.join(' ')}
        </p>
      )}
    </div>
  )
}
