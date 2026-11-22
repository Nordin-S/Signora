import { describe, expect, it } from 'vitest'

import type { PlaylistDetail } from './playlistApi'
import {
  addAdvertisements,
  disabledItems,
  effectiveSeconds,
  emptyState,
  formatTotal,
  fromPlaylist,
  hasInvalidOverride,
  isDirty,
  moveItem,
  parseOverride,
  moveItemByKey,
  nameError,
  removeItem,
  setName,
  setOverride,
  toRequest,
  totalSeconds,
} from './editorState'
import { locate, startOf } from './simulation'

const image = { id: 'ad-image', name: 'Coffee', enabled: true, durationSeconds: 15, media: { kind: 'image', durationMs: null } } as const
const video = { id: 'ad-video', name: 'Promo', enabled: true, durationSeconds: null, media: { kind: 'video', durationMs: 20_200 } } as const
const off = { ...image, id: 'ad-off', name: 'Old', enabled: false }

function stored(): PlaylistDetail {
  const item = (
    n: number,
    ad: { id: string; name: string; kind: 'image' | 'video' },
    override: number | null,
    effective: number,
  ) => ({
    id: `item-${n}`,
    position: n,
    advertisement: { id: ad.id, name: ad.name, kind: ad.kind, enabled: true },
    durationSecondsOverride: override,
    effectiveDurationSeconds: effective,
  })
  return {
    id: 'pl',
    name: 'Reception',
    // Out of order on purpose: position decides.
    items: [
      item(1, { id: 'ad-video', name: 'Promo', kind: 'video' }, null, 21),
      item(0, { id: 'ad-image', name: 'Coffee', kind: 'image' }, 20, 20),
    ],
    totalDurationSeconds: 41,
    warnings: [],
    usedByCampaigns: [],
    createdAt: '2026-11-01T08:00:00Z',
    updatedAt: '2026-11-01T08:00:00Z',
  }
}

const names = (s: { items: { name: string }[] }) => s.items.map((i) => i.name)

describe('loading a playlist', () => {
  it('orders items by position and starts clean', () => {
    const state = fromPlaylist(stored())
    expect(names(state)).toEqual(['Coffee', 'Promo'])
    expect(isDirty(state)).toBe(false)
    expect(state.items.map((i) => i.id)).toEqual(['item-0', 'item-1'])
  })
})

describe('adding, removing and reordering', () => {
  it('appends new items without an id, and the same ad may repeat', () => {
    let state = addAdvertisements(emptyState(), [image])
    state = addAdvertisements(state, [image, video])
    expect(names(state)).toEqual(['Coffee', 'Coffee', 'Promo'])
    expect(state.items.every((i) => i.id === null)).toBe(true)
    expect(new Set(state.items.map((i) => i.key)).size).toBe(3)
    expect(isDirty(state)).toBe(true)
  })

  it('removes by key', () => {
    const state = addAdvertisements(emptyState(), [image, video])
    expect(names(removeItem(state, state.items[0].key))).toEqual(['Promo'])
  })

  it('moves an item to an index, clamped, and ignores a no-op or unknown move', () => {
    const state = addAdvertisements(emptyState(), [image, video, off])
    expect(names(moveItem(state, 0, 2))).toEqual(['Promo', 'Old', 'Coffee'])
    expect(names(moveItem(state, 2, 0))).toEqual(['Old', 'Coffee', 'Promo'])
    expect(names(moveItem(state, 0, 99))).toEqual(['Promo', 'Old', 'Coffee'])
    expect(moveItem(state, 1, 1)).toBe(state)
    expect(moveItem(state, 7, 0)).toBe(state)
  })

  it('moves up and down by key, stopping at the ends', () => {
    const state = addAdvertisements(emptyState(), [image, video])
    const [first, second] = state.items
    expect(names(moveItemByKey(state, second.key, -1))).toEqual(['Promo', 'Coffee'])
    expect(names(moveItemByKey(state, first.key, 1))).toEqual(['Promo', 'Coffee'])
    expect(moveItemByKey(state, first.key, -1)).toBe(state)
    expect(moveItemByKey(state, 'missing', 1)).toBe(state)
  })

  it('is clean again once the order is restored', () => {
    const state = fromPlaylist(stored())
    const moved = moveItem(state, 0, 1)
    expect(isDirty(moved)).toBe(true)
    expect(isDirty(moveItem(moved, 1, 0))).toBe(false)
  })
})

describe('duration overrides', () => {
  it('keeps what was typed, for images only', () => {
    const state = addAdvertisements(emptyState(), [image, video])
    const [img, vid] = state.items
    expect(setOverride(state, img.key, '20').items[0].overrideText).toBe('20')
    expect(setOverride(state, img.key, '4000').items[0].overrideText).toBe('4000')
    expect(setOverride(state, img.key, '2.5').items[0].overrideText).toBe('2.5')
    expect(setOverride(state, vid.key, '20')).toEqual(state)
  })

  it('accepts whole seconds from 1 to 3600, or nothing', () => {
    expect(parseOverride('')).toEqual({ value: null, error: null })
    expect(parseOverride(' 20 ')).toEqual({ value: 20, error: null })
    expect(parseOverride('3600').value).toBe(3600)
    for (const bad of ['0', '3601', '4000', '2.5', '1e3', '-5', 'abc', '+5', '0x10', '1 0']) {
      expect(parseOverride(bad).error, bad).toMatch(/1 to 3600/)
    }
  })

  it('flags an invalid override, which blocks nothing in the request but is reported', () => {
    let state = addAdvertisements(emptyState(), [image, video])
    expect(hasInvalidOverride(state.items)).toBe(false)
    state = setOverride(state, state.items[0].key, '4000')
    expect(hasInvalidOverride(state.items)).toBe(true)
    // An invalid text is never sent as a number.
    expect(toRequest(state).items?.[0]?.durationSecondsOverride).toBeNull()
    expect(hasInvalidOverride(setOverride(state, state.items[0].key, '30').items)).toBe(false)
  })

  it('makes the list dirty, and an override survives a reorder with its item', () => {
    const state = fromPlaylist(stored())
    const changed = setOverride(state, state.items[0].key, '30')
    expect(isDirty(changed)).toBe(true)
    expect(moveItem(changed, 0, 1).items[1].overrideText).toBe('30')
    expect(isDirty(setOverride(state, state.items[0].key, ' 20 '))).toBe(false)
  })
})

describe('durations', () => {
  it('plays an image for its override or its own duration, a video for its length rounded up', () => {
    const state = addAdvertisements(emptyState(), [image, video])
    const [img, vid] = state.items
    expect(effectiveSeconds(img, state.picked)).toBe(15)
    expect(effectiveSeconds(setOverride(state, img.key, '20').items[0], state.picked)).toBe(20)
    expect(effectiveSeconds(vid, state.picked)).toBe(21)
  })

  it('totals the loop and says when an item has no known length', () => {
    const state = addAdvertisements(emptyState(), [image, video])
    expect(totalSeconds(state.items, state.picked)).toEqual({ seconds: 36, complete: true })
    expect(totalSeconds(state.items, {})).toEqual({ seconds: 0, complete: false })
  })

  it('falls back to what the server said for a loaded item whose ad is not known yet', () => {
    const state = fromPlaylist(stored())
    expect(totalSeconds(state.items, {})).toEqual({ seconds: 41, complete: true })
    // The override wins over the ad's own duration.
    expect(effectiveSeconds(state.items[0], { 'ad-image': { durationSeconds: 99, durationMs: null } })).toBe(20)
  })

  it('formats the total', () => {
    expect(formatTotal(65)).toBe('1:05')
    expect(formatTotal(3725)).toBe('1:02:05')
  })
})

describe('warnings', () => {
  it('lists disabled advertisements', () => {
    const state = addAdvertisements(emptyState(), [image, off])
    expect(disabledItems(state.items).map((i) => i.name)).toEqual(['Old'])
  })
})

describe('name', () => {
  it('is trimmed, counted in code points and free of control characters', () => {
    expect(nameError('  ')).toBe('Enter a name.')
    expect(nameError('  Lobby  ')).toBeNull()
    expect(nameError('a'.repeat(200))).toBeNull()
    expect(nameError('a'.repeat(201))).not.toBeNull()
    // 200 emoji are 400 UTF-16 units but 200 code points.
    expect(nameError('😀'.repeat(200))).toBeNull()
    expect(nameError('😀'.repeat(201))).not.toBeNull()
    expect(nameError('a\u0000b')).toMatch(/control/)
    expect(nameError('a\tb')).toMatch(/control/)
  })

  it('changing only whitespace around the name is not an edit', () => {
    const state = fromPlaylist(stored())
    expect(isDirty(setName(state, ' Reception '))).toBe(false)
    expect(isDirty(setName(state, 'Lobby'))).toBe(true)
  })
})

describe('the save request', () => {
  it('sends the whole list in order, ids of stored items, no override on videos', () => {
    let state = fromPlaylist(stored())
    state = addAdvertisements(state, [video])
    state = moveItem(state, 2, 0)
    state = setName(state, '  Lobby ')
    expect(toRequest(state)).toEqual({
      name: 'Lobby',
      items: [
        { id: null, advertisementId: 'ad-video', durationSecondsOverride: null },
        { id: 'item-0', advertisementId: 'ad-image', durationSecondsOverride: 20 },
        { id: 'item-1', advertisementId: 'ad-video', durationSecondsOverride: null },
      ],
    })
  })

  it('a saved response becomes the new baseline', () => {
    const edited = setOverride(fromPlaylist(stored()), 'item-0', '30')
    expect(isDirty(edited)).toBe(true)
    const savedResponse = stored()
    savedResponse.items[1].durationSecondsOverride = 30
    expect(isDirty(fromPlaylist(savedResponse))).toBe(false)
  })
})

describe('playback simulation', () => {
  it('loops through the durations', () => {
    const durations = [10, 20, 5]
    expect(locate(durations, 0)).toEqual({ index: 0, offset: 0 })
    expect(locate(durations, 9.5)).toEqual({ index: 0, offset: 9.5 })
    expect(locate(durations, 10)).toEqual({ index: 1, offset: 0 })
    expect(locate(durations, 34)).toEqual({ index: 2, offset: 4 })
    expect(locate(durations, 35)).toEqual({ index: 0, offset: 0 })
    expect(locate(durations, 47)).toEqual({ index: 1, offset: 2 })
    expect(locate([], 3)).toBeNull()
  })

  it('finds where an item starts, wrapping around the list', () => {
    expect(startOf([10, 20, 5], 2)).toBe(30)
    expect(startOf([10, 20, 5], 3)).toBe(0)
    expect(startOf([10, 20, 5], -1)).toBe(30)
  })
})
