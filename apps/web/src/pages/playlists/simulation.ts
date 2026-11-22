/** An item whose length is unknown plays this long in the preview, like an image's default (database-schema.md §2.5). */
export const unknownItemSeconds = 10

export interface Position {
  /** The item playing at that moment. */
  index: number
  /** Seconds into that item. */
  offset: number
}

/** Where a looping playlist is `elapsed` seconds after its start; `null` for an empty or zero-length one. */
export function locate(durations: number[], elapsed: number): Position | null {
  const total = durations.reduce((sum, d) => sum + d, 0)
  if (durations.length === 0 || total <= 0) return null
  let rest = ((elapsed % total) + total) % total
  for (let index = 0; index < durations.length; index++) {
    if (rest < durations[index]) return { index, offset: rest }
    rest -= durations[index]
  }
  return { index: durations.length - 1, offset: 0 }
}

/** Seconds from the start of the loop to the start of item `index`; the index wraps around the list. */
export function startOf(durations: number[], index: number): number {
  if (durations.length === 0) return 0
  const wrapped = ((index % durations.length) + durations.length) % durations.length
  return durations.slice(0, wrapped).reduce((sum, d) => sum + d, 0)
}
