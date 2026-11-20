import { type FormEvent, useEffect, useState } from 'react'
import { Link, useNavigate } from 'react-router'

import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { NativeSelect, NativeSelectOption } from '@/components/ui/native-select'
import { captureClaimCode, clearClaimCode, formatClaimCode, storedClaimCode } from '@/lib/claimCode'

import { type ClaimTarget, DeviceWriteError, useClaimableDevices, useClaimDevice } from './deviceApi'
import { AdminOnly, BackLink, FormField } from './DeviceFormPage'
import { formatRotation, rotations, statusLabels } from './format'

/**
 * `/devices/claim`: bind the screen showing a pairing code to a new or an existing device
 * (api-spec.md §4.2, Admin+). The QR on the screen opens it with the code in the fragment, which
 * main.tsx has already moved to `sessionStorage` (blueprint D24).
 */
export function ClaimDevicePage() {
  // Read once and removed: from here on the code lives only in the form (security.md PAIR-10).
  const [initialCode] = useState(() => {
    // Again here for a same-tab navigation to a QR link, which does not reload main.tsx.
    captureClaimCode()
    return formatClaimCode(storedClaimCode())
  })
  useEffect(() => {
    clearClaimCode()
  }, [])
  return (
    <AdminOnly backTo="/devices" backLabel="Devices">
      <ClaimForm initialCode={initialCode} />
    </AdminOnly>
  )
}

type Mode = 'new' | 'existing'

/** The request fields each mode shows, so their API messages appear next to them. */
const formFields: Record<Mode, string[]> = {
  new: ['code', 'name', 'location', 'rotation'],
  existing: ['code', 'deviceId'],
}

const fieldClass = 'h-11 text-base md:text-sm'
const selectClass = 'w-full [&>select]:h-11 [&>select]:text-base md:[&>select]:text-sm'

function ClaimForm({ initialCode }: { initialCode: string }) {
  const navigate = useNavigate()
  const claim = useClaimDevice()
  const claimable = useClaimableDevices()
  const [code, setCode] = useState(initialCode)
  const [mode, setMode] = useState<Mode>('new')
  const [name, setName] = useState('')
  const [location, setLocation] = useState('')
  const [rotation, setRotation] = useState(0)
  const [deviceId, setDeviceId] = useState('')

  const error = claim.error
  const fieldErrors = error instanceof DeviceWriteError ? error.fieldErrors : {}
  // An error on a field this mode hides still needs saying, in the alert below.
  const shownAtField = formFields[mode].some((field) => fieldErrors[field])
  const devices = claimable.data?.items ?? []
  const incomplete = !!claimable.data?.nextCursor

  function submit(event: FormEvent) {
    event.preventDefault()
    const target: ClaimTarget =
      mode === 'existing' ? { deviceId } : { name: name.trim(), location: location.trim() || null, rotation }
    claim.mutateAsync({ code, target }).then(
      (device) => navigate(`/devices/${device.id}`),
      // The mutation's `error` drives the messages below.
      () => {},
    )
  }

  return (
    <section aria-labelledby="page-title" className="max-w-xl">
      <BackLink to="/devices" label="Devices" />
      <h1 id="page-title" className="mt-4 text-2xl font-semibold tracking-tight">
        Claim device
      </h1>
      <p className="mt-1 text-muted-foreground">Pair the screen that shows a pairing code with this organization.</p>

      <form className="mt-6 grid gap-5" onSubmit={submit}>
        <FormField
          id="claim-code"
          label="Pairing code"
          hint={
            initialCode
              ? 'From the QR code. Check that it matches the code on the screen.'
              : 'The 8 characters on the screen, for example 7KQ3-M9XD.'
          }
          errors={fieldErrors.code}
        >
          <Input
            id="claim-code"
            required
            maxLength={20}
            autoComplete="off"
            autoCapitalize="characters"
            autoCorrect="off"
            spellCheck={false}
            className={`${fieldClass} font-mono tracking-wider`}
            value={code}
            aria-invalid={fieldErrors.code ? true : undefined}
            aria-describedby={fieldErrors.code ? 'claim-code-error' : 'claim-code-hint'}
            onChange={(e) => setCode(formatClaimCode(e.target.value))}
          />
        </FormField>

        <fieldset className="grid gap-2">
          <legend className="mb-2 text-sm font-medium">Claim into</legend>
          <ModeOption value="new" mode={mode} onChange={setMode} label="A new device" />
          <ModeOption
            value="existing"
            mode={mode}
            onChange={setMode}
            label="An existing pending or revoked device"
          />
        </fieldset>

        {mode === 'new' ? (
          <>
            <FormField id="claim-name" label="Name" errors={fieldErrors.name}>
              <Input
                id="claim-name"
                required
                maxLength={100}
                autoComplete="off"
                className={fieldClass}
                value={name}
                aria-invalid={fieldErrors.name ? true : undefined}
                aria-describedby={fieldErrors.name ? 'claim-name-error' : undefined}
                onChange={(e) => setName(e.target.value)}
              />
            </FormField>
            <FormField
              id="claim-location"
              label="Location"
              hint="Optional, for example the site or room."
              errors={fieldErrors.location}
            >
              <Input
                id="claim-location"
                maxLength={200}
                autoComplete="off"
                className={fieldClass}
                value={location}
                aria-invalid={fieldErrors.location ? true : undefined}
                aria-describedby={fieldErrors.location ? 'claim-location-error' : 'claim-location-hint'}
                onChange={(e) => setLocation(e.target.value)}
              />
            </FormField>
            <FormField id="claim-rotation" label="Rotation" hint="How the screen is mounted." errors={fieldErrors.rotation}>
              <NativeSelect
                id="claim-rotation"
                className={selectClass}
                value={String(rotation)}
                aria-invalid={fieldErrors.rotation ? true : undefined}
                aria-describedby={fieldErrors.rotation ? 'claim-rotation-error' : 'claim-rotation-hint'}
                onChange={(e) => setRotation(Number(e.target.value))}
              >
                {rotations.map((r) => (
                  <NativeSelectOption key={r} value={r}>
                    {formatRotation(r)}
                  </NativeSelectOption>
                ))}
              </NativeSelect>
            </FormField>
          </>
        ) : claimable.isPending ? (
          <p role="status" className="text-muted-foreground">
            Loading devices…
          </p>
        ) : claimable.isError && devices.length === 0 ? (
          <div role="alert">
            <p>The devices could not be loaded.</p>
            <Button type="button" variant="outline" className="mt-3 min-h-11 px-4" onClick={() => void claimable.refetch()}>
              Try again
            </Button>
          </div>
        ) : devices.length === 0 ? (
          <p className="text-sm text-muted-foreground">No device is pending or revoked. Claim into a new device instead.</p>
        ) : (
          <FormField
            id="claim-device"
            label="Device"
            hint={
              incomplete
                ? 'It keeps its name and settings. Only the first 200 pending or revoked devices, by name, are listed.'
                : 'It keeps its name and settings.'
            }
            errors={fieldErrors.deviceId}
          >
            <NativeSelect
              id="claim-device"
              required
              className={selectClass}
              value={deviceId}
              aria-invalid={fieldErrors.deviceId ? true : undefined}
              aria-describedby={fieldErrors.deviceId ? 'claim-device-error' : 'claim-device-hint'}
              onChange={(e) => setDeviceId(e.target.value)}
            >
              <NativeSelectOption value="">Choose a device</NativeSelectOption>
              {devices.map((d) => (
                <NativeSelectOption key={d.id} value={d.id}>
                  {`${d.name}${d.location ? `, ${d.location}` : ''} (${statusLabels[d.status]})`}
                </NativeSelectOption>
              ))}
            </NativeSelect>
          </FormField>
        )}

        {error && !shownAtField && (
          <div role="alert" className="rounded-lg border border-destructive/40 p-4 text-sm">
            <p>{claimErrorMessage(error)}</p>
          </div>
        )}

        <div className="flex flex-col-reverse gap-3 sm:flex-row">
          <Button asChild variant="outline" className="min-h-11 px-4">
            <Link to="/devices">Cancel</Link>
          </Button>
          <Button
            type="submit"
            className="min-h-11 px-4"
            disabled={claim.isPending || (mode === 'existing' && devices.length === 0)}
          >
            {claim.isPending ? 'Claiming…' : 'Claim device'}
          </Button>
        </div>
      </form>
    </section>
  )
}

function ModeOption({
  value,
  mode,
  label,
  onChange,
}: {
  value: Mode
  mode: Mode
  label: string
  onChange: (mode: Mode) => void
}) {
  return (
    <label className="flex min-h-11 cursor-pointer items-center gap-3 rounded-lg border px-3 py-2 text-sm has-checked:border-primary has-focus-visible:ring-2 has-focus-visible:ring-ring">
      <input
        type="radio"
        name="claim-mode"
        value={value}
        checked={mode === value}
        className="size-4 accent-primary"
        onChange={() => onChange(value)}
      />
      {label}
    </label>
  )
}

/**
 * One message per outcome. Every unusable code is the same `404` (security.md PAIR-1), so the
 * message cannot say whether it was mistyped, expired or already claimed.
 */
function claimErrorMessage(error: Error) {
  switch (error instanceof DeviceWriteError ? error.status : 0) {
    case 404:
      return 'This code is not valid. Check it against the screen: a code works once and expires after 15 minutes.'
    case 409:
      return 'This device is already paired with a screen. Revoke it first, or choose another device.'
    case 412:
      return 'The device changed while you were claiming it. Try again.'
    case 429:
      return 'Too many claim attempts. Wait a while and try again.'
    default:
      return 'The device could not be claimed. Try again.'
  }
}
