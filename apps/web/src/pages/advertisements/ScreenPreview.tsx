import { useEffect, useRef, useState, type CSSProperties } from 'react'

import { cn } from '@/lib/utils'
import { fitLabels } from '@/pages/devices/format'

import { type Fit, type MediaKind, mediaPreviewUrl } from './advertisementApi'

export type Orientation = 'landscape' | 'portrait'

/** The 1080p output mode in landscape terms (sync-protocol.md §6.3); a portrait screen is it turned. */
const screens: Record<Orientation, { width: number; height: number }> = {
  landscape: { width: 1920, height: 1080 },
  portrait: { width: 1080, height: 1920 },
}

const objectFit: Record<Exclude<Fit, 'native'>, CSSProperties['objectFit']> = {
  contain: 'contain',
  cover: 'cover',
  stretch: 'fill',
}

export interface PreviewMedia {
  id: string
  kind: MediaKind
  width: number | null
  height: number | null
}

/**
 * The media on a screen frame, landscape or portrait, with the fit and background it would play
 * with (product-spec §7.3, §15.4). It shows the rendition the screens get, through the preview
 * endpoint (api-spec.md §4.3). Media arrives at a portrait screen already turned (D26), so it is
 * upright in both frames.
 */
export function ScreenPreview({
  media,
  fit,
  background,
  fitInherited,
  backgroundInherited,
  defaultsNote = null,
  playback,
  mediaKey,
}: {
  media: PreviewMedia | null
  fit: Fit
  background: string
  fitInherited: boolean
  backgroundInherited: boolean
  /** Why an inherited fit or background may not be the organization's (still loading, or failed). */
  defaultsNote?: string | null
  /**
   * Opt in (the playlist preview): a video is played and paused by `playing`, once through and
   * without its own controls, instead of looping with controls as in the advertisement editor.
   */
  playback?: { playing: boolean }
  /** Restarts the media when it changes, though the media is the same (default: the media's ID). */
  mediaKey?: string
}) {
  const [orientation, setOrientation] = useState<Orientation>('landscape')

  return (
    <section aria-labelledby="preview-title" className="grid gap-3">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h2 id="preview-title" className="text-lg font-semibold">
          Preview
        </h2>
        <div role="group" aria-label="Screen orientation" className="inline-flex rounded-lg border p-0.5">
          {(['landscape', 'portrait'] as const).map((o) => (
            <button
              key={o}
              type="button"
              aria-pressed={orientation === o}
              className={cn(
                'min-h-11 rounded-md px-4 text-sm font-medium capitalize focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none',
                orientation === o ? 'bg-primary text-primary-foreground' : 'text-muted-foreground hover:text-foreground',
              )}
              onClick={() => setOrientation(o)}
            >
              {o}
            </button>
          ))}
        </div>
      </div>

      <div
        className={cn(
          'mx-auto w-full rounded-xl border-8 border-neutral-900 bg-neutral-900 shadow-sm dark:border-neutral-700',
          orientation === 'portrait' && 'max-w-[calc(60dvh*9/16)]',
        )}
      >
        <div
          data-testid="screen"
          data-orientation={orientation}
          data-fit={fit}
          className={cn(
            'relative w-full overflow-hidden',
            orientation === 'landscape' ? 'aspect-video' : 'aspect-[9/16]',
          )}
          style={{ backgroundColor: background }}
        >
          {media ? (
            <PreviewContent key={mediaKey ?? media.id} media={media} fit={fit} orientation={orientation} playback={playback} />
          ) : (
            <p className="absolute inset-0 grid place-items-center p-4 text-center text-sm text-neutral-300">
              Choose media to preview it.
            </p>
          )}
        </div>
      </div>

      <p className="text-sm text-muted-foreground">
        {orientation === 'landscape' ? '1920 × 1080' : '1080 × 1920'} screen · {fitLabels[fit]}
        {fitInherited ? ' (inherited)' : ''} · background {background}
        {backgroundInherited ? ' (inherited)' : ''}
      </p>
      {defaultsNote && <p className="text-sm text-muted-foreground">{defaultsNote}</p>}
      {fitInherited && (
        <p className="text-sm text-muted-foreground">
          An inherited fit follows each device&apos;s default fit, then the organization&apos;s; the preview shows the
          organization&apos;s.
        </p>
      )}
    </section>
  )
}

function PreviewContent({
  media,
  fit,
  orientation,
  playback,
}: {
  media: PreviewMedia
  fit: Fit
  orientation: Orientation
  playback?: { playing: boolean }
}) {
  const [failed, setFailed] = useState(false)
  const video = useRef<HTMLVideoElement>(null)
  const playing = playback?.playing
  useEffect(() => {
    if (playing === undefined || !video.current) return
    if (playing) void video.current.play?.()?.catch(() => {})
    else video.current.pause()
  }, [playing])
  const style = contentStyle(media, fit, orientation)
  const className = cn(
    'absolute',
    fit === 'native' && media.width && media.height
      ? 'top-1/2 left-1/2 -translate-x-1/2 -translate-y-1/2'
      : 'inset-0 h-full w-full',
  )

  if (failed) {
    return (
      <p role="alert" className="absolute inset-0 grid place-items-center p-4 text-center text-sm text-neutral-300">
        The preview could not be loaded.
      </p>
    )
  }

  return media.kind === 'video' ? (
    <video
      src={mediaPreviewUrl(media.id)}
      aria-label="Video preview"
      className={className}
      style={style}
      ref={video}
      muted
      playsInline
      loop={!playback}
      autoPlay={!playback}
      controls={!playback}
      onError={() => setFailed(true)}
    />
  ) : (
    <img
      src={mediaPreviewUrl(media.id)}
      alt="Image preview"
      className={className}
      style={style}
      onError={() => setFailed(true)}
    />
  )
}

/**
 * Contain, cover and stretch map to `object-fit`. Native shows the media at its own size on the
 * 1080p screen, scaled down only when it is larger (player-spec.md §7.3: `video-unscaled=downscale-big`).
 */
function contentStyle(media: PreviewMedia, fit: Fit, orientation: Orientation): CSSProperties {
  if (fit !== 'native') return { objectFit: objectFit[fit] }
  if (!media.width || !media.height) return { objectFit: 'contain' }
  const screen = screens[orientation]
  const scale = Math.min(1, screen.width / media.width, screen.height / media.height)
  return {
    width: `${((media.width * scale) / screen.width) * 100}%`,
    height: `${((media.height * scale) / screen.height) * 100}%`,
    objectFit: 'fill',
  }
}
