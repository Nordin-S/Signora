import type { MediaKind } from '@/pages/advertisements/advertisementApi'

import type { PlaylistDetail, PlaylistRequest } from './playlistApi'

/**
 * The playlist editor's state as plain functions, so the rules are tested without a browser
 * (api-spec.md §4.5): the list is replaced as a whole on save, an item's `id` ties it to a stored
 * one, and a video item never carries a duration override (it plays to completion).
 */

export const maxOverrideSeconds = 3600
export const maxNameLength = 200

export interface EditorItem {
  /** Stable across reorders, for React and drag and drop. */
  key: string
  /** The stored item's ID; `null` for an item added in this session. */
  id: string | null
  advertisementId: string
  name: string
  kind: MediaKind
  enabled: boolean
  /** What the user typed in the duration field, as typed; `''` plays the advertisement's own duration. Image items only. */
  overrideText: string
  /** What the server said this item plays for when the list was loaded; `null` when unknown. */
  serverSeconds: number | null
}

/** What the editor needs to know about an advertisement beyond the item: its own duration. */
export interface AdTiming {
  /** An image's duration, `null` for a video. */
  durationSeconds: number | null
  /** A video's length. */
  durationMs: number | null
}

export interface EditorState {
  name: string
  items: EditorItem[]
  /** Advertisements picked in this session, whose timing the server has not told us about. */
  picked: Record<string, AdTiming>
  /** The name and list as stored, to tell whether anything was edited. */
  saved: string
}

let counter = 0
const newKey = () => `item-${++counter}`

export function emptyState(): EditorState {
  return { name: '', items: [], picked: {}, saved: signature('', []) }
}

/** The state a stored playlist starts as (and the state after a save: the server's version is the baseline). */
export function fromPlaylist(playlist: PlaylistDetail): EditorState {
  const items = playlist.items
    .toSorted((a, b) => a.position - b.position)
    .map<EditorItem>((item) => ({
      key: item.id,
      id: item.id,
      advertisementId: item.advertisement.id,
      name: item.advertisement.name,
      kind: item.advertisement.kind,
      enabled: item.advertisement.enabled,
      overrideText: item.advertisement.kind === 'image' && item.durationSecondsOverride != null ? String(item.durationSecondsOverride) : '',
      serverSeconds: item.effectiveDurationSeconds,
    }))
  return { name: playlist.name, items, picked: {}, saved: signature(playlist.name, items) }
}

function signature(name: string, items: EditorItem[]) {
  return JSON.stringify([normalizeName(name), items.map((i) => [i.id, i.advertisementId, i.overrideText.trim()])])
}

export function isDirty(state: EditorState) {
  return signature(state.name, state.items) !== state.saved
}

export function setName(state: EditorState, name: string): EditorState {
  return { ...state, name }
}

/** The part of an advertisement (list item or detail) that becomes a playlist item. */
export interface PickedAdvertisement {
  id: string
  name: string
  enabled: boolean
  durationSeconds: number | null
  media: { kind: MediaKind; durationMs: number | null }
}

/** Appends advertisements (the same one may appear more than once). */
export function addAdvertisements(state: EditorState, ads: PickedAdvertisement[]): EditorState {
  const picked = { ...state.picked }
  const added = ads.map<EditorItem>((ad) => {
    picked[ad.id] = { durationSeconds: ad.durationSeconds, durationMs: ad.media.durationMs }
    return {
      key: newKey(),
      id: null,
      advertisementId: ad.id,
      name: ad.name,
      kind: ad.media.kind,
      enabled: ad.enabled,
      overrideText: '',
      serverSeconds: null,
    }
  })
  return { ...state, picked, items: [...state.items, ...added] }
}

export function removeItem(state: EditorState, key: string): EditorState {
  return { ...state, items: state.items.filter((i) => i.key !== key) }
}

/** Moves the item at `from` to index `to`, both clamped to the list; out-of-range or no-op moves return the same state. */
export function moveItem(state: EditorState, from: number, to: number): EditorState {
  const last = state.items.length - 1
  if (from < 0 || from > last) return state
  const target = Math.min(Math.max(to, 0), last)
  if (target === from) return state
  const items = [...state.items]
  const [moved] = items.splice(from, 1)
  items.splice(target, 0, moved)
  return { ...state, items }
}

export function moveItemByKey(state: EditorState, key: string, offset: number): EditorState {
  const from = state.items.findIndex((i) => i.key === key)
  return from < 0 ? state : moveItem(state, from, from + offset)
}

/** Sets what is typed in an image item's duration field; whatever it is, it is kept as typed (see {@link parseOverride}). */
export function setOverride(state: EditorState, key: string, text: string): EditorState {
  return {
    ...state,
    items: state.items.map((i) => (i.key === key && i.kind === 'image' ? { ...i, overrideText: text } : i)),
  }
}

/** The override typed for an item: `value` is `null` for none, `error` says why a text is not 1 to 3600 whole seconds. */
export function parseOverride(text: string): { value: number | null; error: string | null } {
  const trimmed = text.trim()
  if (trimmed === '') return { value: null, error: null }
  const value = /^\d{1,5}$/.test(trimmed) ? Number(trimmed) : NaN
  if (!(value >= 1 && value <= maxOverrideSeconds)) {
    return { value: null, error: `Enter whole seconds from 1 to ${maxOverrideSeconds}, or leave it empty.` }
  }
  return { value, error: null }
}

/** An item's override as the API takes it; `null` when empty or invalid. */
export function overrideOf(item: EditorItem): number | null {
  return item.kind === 'image' ? parseOverride(item.overrideText).value : null
}

export function hasInvalidOverride(items: EditorItem[]) {
  return items.some((i) => i.kind === 'image' && parseOverride(i.overrideText).error !== null)
}

/** How long an item plays: an image its override or the advertisement's duration, a video its length rounded up. */
export function effectiveSeconds(item: EditorItem, timings: Record<string, AdTiming | undefined>): number | null {
  const timing = timings[item.advertisementId]
  if (item.kind === 'video') {
    return timing?.durationMs != null ? Math.ceil(timing.durationMs / 1000) : item.serverSeconds
  }
  const override = overrideOf(item)
  if (override != null) return override
  return timing?.durationSeconds ?? item.serverSeconds
}

/** The loop's length; `complete` is false while some item's length is not known (the total is then a lower bound). */
export function totalSeconds(items: EditorItem[], timings: Record<string, AdTiming | undefined>) {
  let seconds = 0
  let complete = true
  for (const item of items) {
    const s = effectiveSeconds(item, timings)
    if (s == null) complete = false
    else seconds += s
  }
  return { seconds, complete }
}

/** Disabled advertisements stay in the list but do not deploy (`advertisement_disabled`, api-spec.md §4.5). */
export function disabledItems(items: EditorItem[]) {
  return items.filter((i) => !i.enabled)
}

/** The name as the API reads it: trimmed (`400` when empty, over 200 code points or holding control characters). */
export function normalizeName(name: string) {
  return name.trim()
}

export function nameError(name: string): string | null {
  const trimmed = normalizeName(name)
  if (trimmed === '') return 'Enter a name.'
  if ([...trimmed].length > maxNameLength) return `Use at most ${maxNameLength} characters.`
  if (/\p{Cc}/u.test(trimmed)) return 'The name cannot contain control characters.'
  return null
}

export function toRequest(state: EditorState): PlaylistRequest {
  return {
    name: normalizeName(state.name),
    items: state.items.map((i) => ({
      id: i.id,
      advertisementId: i.advertisementId,
      durationSecondsOverride: overrideOf(i),
    })),
  }
}

/** "1:05" or "1:02:05" for the loop's length. */
export function formatTotal(seconds: number) {
  const h = Math.floor(seconds / 3600)
  const m = Math.floor((seconds % 3600) / 60)
  const s = String(seconds % 60).padStart(2, '0')
  return h > 0 ? `${h}:${String(m).padStart(2, '0')}:${s}` : `${m}:${s}`
}
