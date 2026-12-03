import { useEffect, useState } from 'react'
import { useQueries } from '@tanstack/react-query'

import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { DeviceStatusBadge } from '@/pages/devices/DeviceStatusBadge'
import { useDeviceList } from '@/pages/devices/deviceApi'

import { campaignDetailQuery, useCampaignList } from './campaignApi'
import { screensLabel } from './format'

/**
 * Chooses the screens of a campaign: search, tick several, and see which campaign each screen is
 * in now, so it is clear that choosing it moves it here (D10, api-spec.md §4.6). Revoked devices
 * are not listed (the API refuses them in a campaign). The selection is kept across searches.
 */
export function DevicePicker({
  campaignId,
  selected,
  onChange,
  disabled,
}: {
  /** The campaign being edited, or `null` for a new one. */
  campaignId: string | null
  selected: string[]
  onChange: (ids: string[]) => void
  disabled?: boolean
}) {
  const [typed, setTyped] = useState('')
  const [q, setQ] = useState('')
  // The search goes to the API after a pause in typing.
  useEffect(() => {
    const timer = setTimeout(() => setQ(typed), 300)
    return () => clearTimeout(timer)
  }, [typed])

  const devices = useDeviceList({ q, status: '', location: '' })
  const rows = devices.data?.pages.flatMap((page) => page.items) ?? []
  const campaignOf = useCampaignOfDevices(campaignId)

  function toggle(id: string, on: boolean) {
    onChange(on ? [...selected, id] : selected.filter((s) => s !== id))
  }

  return (
    <div className="grid gap-3">
      <search className="grid gap-2">
        <Label htmlFor="campaign-device-search">Search screens</Label>
        <Input
          id="campaign-device-search"
          type="search"
          autoComplete="off"
          enterKeyHint="search"
          className="h-11 text-base md:text-sm"
          value={typed}
          onChange={(e) => setTyped(e.target.value)}
        />
      </search>
      <div className="flex flex-wrap items-center gap-2">
        <p role="status" className="text-sm font-medium">
          {screensLabel(selected.length)} selected
        </p>
        {selected.length > 0 && !disabled && (
          <Button type="button" variant="link" className="min-h-11 px-2" onClick={() => onChange([])}>
            Clear selection
          </Button>
        )}
      </div>
      {!devices.data && !devices.isError ? (
        <p role="status" className="text-muted-foreground">
          Loading screens…
        </p>
      ) : !devices.data ? (
        <div role="alert">
          <p>The screens could not be loaded.</p>
          <Button type="button" variant="outline" className="mt-3 min-h-11 px-4" onClick={() => void devices.refetch()}>
            Try again
          </Button>
        </div>
      ) : rows.length === 0 ? (
        <p>{q.trim() ? 'No screen matches.' : 'No screens yet. Add one under Devices.'}</p>
      ) : (
        <>
          <ul aria-label="Screens" className="grid gap-2">
            {rows.map((d) => {
              const checked = selected.includes(d.id)
              const other = campaignOf.get(d.id)
              return (
                <li key={d.id}>
                  <label className="flex min-h-11 cursor-pointer items-start gap-3 rounded-lg border bg-card p-3 has-[:focus-visible]:ring-2 has-[:focus-visible]:ring-ring has-[:checked]:border-primary">
                    <input
                      type="checkbox"
                      className="mt-0.5 size-5 shrink-0"
                      checked={checked}
                      disabled={disabled}
                      onChange={(e) => toggle(d.id, e.target.checked)}
                    />
                    <span className="min-w-0 flex-1">
                      <span className="block font-medium wrap-anywhere">{d.name}</span>
                      {d.location && <span className="block text-sm wrap-anywhere text-muted-foreground">{d.location}</span>}
                      {other && (
                        <span className="block text-sm wrap-anywhere text-muted-foreground">
                          {checked ? `Moves from campaign ${other}` : `In campaign ${other}`}
                        </span>
                      )}
                      {d.status === 'pending' && (
                        <span className="block text-sm text-muted-foreground">Not activated yet; a deploy skips it</span>
                      )}
                    </span>
                    <DeviceStatusBadge status={d.status} />
                  </label>
                </li>
              )
            })}
          </ul>
          {devices.hasNextPage && (
            <Button
              type="button"
              variant="outline"
              className="min-h-11 w-full px-4 sm:w-auto"
              disabled={devices.isFetchingNextPage}
              onClick={() => void devices.fetchNextPage()}
            >
              {devices.isFetchingNextPage ? 'Loading…' : 'Load more screens'}
            </Button>
          )}
        </>
      )}
    </div>
  )
}

/**
 * Device id to the name of the other campaign it targets. The device list does not carry a
 * device's campaign, so the targets of the organization's other campaigns are read (MVP: one
 * organization with a handful of campaigns).
 */
function useCampaignOfDevices(exceptId: string | null) {
  const list = useCampaignList()
  const { hasNextPage, isFetchingNextPage, fetchNextPage } = list
  useEffect(() => {
    if (hasNextPage && !isFetchingNextPage) void fetchNextPage()
  }, [hasNextPage, isFetchingNextPage, fetchNextPage])
  const others = (list.data?.pages.flatMap((page) => page.items) ?? []).filter((c) => c.id !== exceptId && c.targetCount > 0)
  const details = useQueries({ queries: others.map((c) => campaignDetailQuery(c.id, false)) })
  const map = new Map<string, string>()
  details.forEach((query, index) => {
    const campaign = query.data?.campaign
    if (!campaign) return
    for (const target of campaign.targets) map.set(target.id, others[index]?.name ?? campaign.name)
  })
  return map
}
