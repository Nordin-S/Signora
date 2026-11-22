import { Pause, Play, SkipBack, SkipForward } from 'lucide-react'
import { useEffect, useState } from 'react'

import { Button } from '@/components/ui/button'
import { type AdvertisementDetail, useOrganization } from '@/pages/advertisements/advertisementApi'
import { formatClock } from '@/pages/advertisements/format'
import { ScreenPreview } from '@/pages/advertisements/ScreenPreview'

import { type AdTiming, effectiveSeconds, type EditorItem } from './editorState'
import { locate, startOf, unknownItemSeconds } from './simulation'

/**
 * Plays the list as the player would, client-side (api-spec.md §4.5): each item for its effective
 * duration, from the preview URLs of its media, then around again. It starts paused.
 */
export function PlaybackSimulation({
  items,
  timings,
  details,
}: {
  items: EditorItem[]
  timings: Record<string, AdTiming | undefined>
  /** The advertisements by ID; one that has not loaded (or failed) shows no media. */
  details: Record<string, AdvertisementDetail | undefined>
}) {
  const organization = useOrganization()
  const [playing, setPlaying] = useState(false)
  const [elapsed, setElapsed] = useState(0)

  const durations = items.map((item) => effectiveSeconds(item, timings) ?? unknownItemSeconds)
  const total = durations.reduce((sum, d) => sum + d, 0)
  const position = locate(durations, elapsed)

  useEffect(() => {
    if (!playing || total <= 0) return
    let last = Date.now()
    const timer = setInterval(() => {
      const now = Date.now()
      setElapsed((e) => e + (now - last) / 1000)
      last = now
    }, 200)
    return () => clearInterval(timer)
  }, [playing, total])

  if (!position) {
    return (
      <section aria-labelledby="simulation-title" className="grid gap-3">
        <h2 id="simulation-title" className="text-lg font-semibold">
          Preview
        </h2>
        <p className="text-sm text-muted-foreground">Add advertisements to preview the playlist.</p>
      </section>
    )
  }

  const item = items[position.index]
  const ad = details[item.advertisementId]
  const orgFit = organization.data?.defaultFit ?? 'contain'
  const orgBackground = organization.data?.defaultBackgroundColor ?? '#000000'
  const fit = ad?.fit ?? orgFit
  const background = ad?.backgroundColor ?? orgBackground

  function jump(index: number) {
    setElapsed(startOf(durations, index))
  }

  return (
    <div className="grid gap-3">
      <ScreenPreview
        media={ad ? ad.media : null}
        playback={{ playing }}
        // Each item, and each lap of the loop, starts its media afresh.
        mediaKey={`${position.index}:${Math.floor(elapsed / total)}`}
        fit={fit}
        fitInherited={!ad?.fit}
        background={background}
        backgroundInherited={!ad?.backgroundColor}
      />
      <div className="flex flex-wrap items-center gap-2" role="group" aria-label="Playback">
        <Button type="button" variant="outline" className="min-h-11 min-w-11 px-3" aria-label="Previous item" onClick={() => jump(position.index - 1)}>
          <SkipBack aria-hidden />
        </Button>
        <Button type="button" variant="outline" className="min-h-11 px-4" onClick={() => setPlaying((p) => !p)}>
          {playing ? <Pause aria-hidden /> : <Play aria-hidden />}
          {playing ? 'Pause' : 'Play'}
        </Button>
        <Button type="button" variant="outline" className="min-h-11 min-w-11 px-3" aria-label="Next item" onClick={() => jump(position.index + 1)}>
          <SkipForward aria-hidden />
        </Button>
      </div>
      <p className="text-sm text-muted-foreground wrap-anywhere" data-testid="now-playing">
        Item {position.index + 1} of {items.length}: {item.name} · {formatClock(position.offset * 1000)} of{' '}
        {formatClock(durations[position.index] * 1000)} · loop {formatClock(((elapsed % total) + total) % total * 1000)} of{' '}
        {formatClock(total * 1000)}
      </p>
      {ad === undefined && <p className="text-sm text-muted-foreground">The media of this item is not available to preview.</p>}
    </div>
  )
}
