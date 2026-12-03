import { keepPreviousData, useInfiniteQuery, useMutation, useQueryClient } from '@tanstack/react-query'

import { api, ApiError, type Schemas } from '@/api/client'

/** A player release (api-spec.md §4.7). */
export type PlayerRelease = Schemas['PlayerReleaseInfo']
export type ReleaseStatus = Schemas['PlayerReleaseStatus']
export type UploadTarget = Schemas['UploadTarget']

/** The problem details of a rejected request (api-spec.md §5), with the fields this page reads. */
export interface Problem {
  code?: string
  detail?: string | null
  errors?: Record<string, string[]>
}

/** A rejected request: the status and its problem details. */
export class ReleaseError extends ApiError {
  readonly problem: Problem

  constructor(status: number, problem: unknown) {
    super(status)
    this.problem = problem && typeof problem === 'object' ? (problem as Problem) : {}
  }
}

const listKey = ['system', 'releases'] as const

/** `GET /api/v1/system/player-releases` (platform admins), newest first, a page at a time. */
export function useReleaseList() {
  return useInfiniteQuery({
    queryKey: listKey,
    initialPageParam: undefined as string | undefined,
    queryFn: async ({ pageParam }) => {
      const { data, response } = await api.GET('/api/v1/system/player-releases', {
        params: { query: { cursor: pageParam } },
      })
      if (!data) throw new ApiError(response.status)
      return data
    },
    getNextPageParam: (page) => page.nextCursor ?? undefined,
    placeholderData: keepPreviousData,
    // A 403 is final: retrying would only repeat it.
    retry: (count, error) => !(error instanceof ApiError && (error.status === 403 || error.status === 401)) && count < 3,
  })
}

/** What `release.json` carries (player-spec.md §9). */
export interface ReleaseManifest {
  version: string
  sha256: string
  sizeBytes: number
  signature: string
  signingKeyId: string
  notes: string | null
}

/** `POST /api/v1/system/player-releases`: records the release and returns the presigned PUT. */
export async function createRelease(manifest: ReleaseManifest, signal?: AbortSignal) {
  const { data, error, response } = await api.POST('/api/v1/system/player-releases', { body: manifest, signal })
  if (!data) throw new ReleaseError(response.status, error)
  return data
}

/** `POST /api/v1/system/player-releases/{id}/publish`: makes the release current. */
export function usePublishRelease() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: async (id: string) => {
      const { data, error, response } = await api.POST('/api/v1/system/player-releases/{id}/publish', {
        params: { path: { id } },
      })
      if (!data) throw new ReleaseError(response.status, error)
      return data
    },
    // The previous current release is now retired: the whole list changes.
    onSettled: () => queryClient.invalidateQueries({ queryKey: listKey }),
  })
}

/** `DELETE /api/v1/system/player-releases/{id}`: removes a release that was never published, with its bundle. */
export function useDeleteRelease() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: async (id: string) => {
      const { error, response } = await api.DELETE('/api/v1/system/player-releases/{id}', { params: { path: { id } } })
      // Gone already is the state the person asked for.
      if (!response.ok && response.status !== 404) throw new ReleaseError(response.status, error)
    },
    onSettled: () => queryClient.invalidateQueries({ queryKey: listKey }),
  })
}

export function useRefreshReleases() {
  const queryClient = useQueryClient()
  return () => queryClient.invalidateQueries({ queryKey: listKey })
}

/**
 * Big enough for any real bundle (a few tens of MB, player-spec.md §9) while the whole file is
 * held in memory once for hashing. The API allows up to 1 GiB; a file over 256 MiB is refused here (phones, and a real bundle is far smaller).
 */
export const maxHashedBytes = 256 * 1024 * 1024

/** Lowercase hex SHA-256 of a file, by Web Crypto. It has no streaming API: the file is read whole. */
export async function sha256Hex(file: Blob) {
  const digest = await crypto.subtle.digest('SHA-256', await file.arrayBuffer())
  return [...new Uint8Array(digest)].map((b) => b.toString(16).padStart(2, '0')).join('')
}

/** Reads `release.json`: the six fields, or why it is not one. */
export function parseManifest(text: string): ReleaseManifest | string {
  let value: unknown
  try {
    value = JSON.parse(text)
  } catch {
    return 'release.json is not valid JSON.'
  }
  if (!value || typeof value !== 'object' || Array.isArray(value)) return 'release.json is not a JSON object.'
  const m = value as Record<string, unknown>
  for (const field of ['version', 'sha256', 'signature', 'signingKeyId'] as const) {
    if (typeof m[field] !== 'string' || m[field] === '') return `release.json has no "${field}".`
  }
  if (typeof m.sizeBytes !== 'number' || !Number.isSafeInteger(m.sizeBytes) || m.sizeBytes < 1) {
    return 'release.json has no valid "sizeBytes".'
  }
  if (m.notes != null && typeof m.notes !== 'string') return 'release.json has invalid "notes".'
  return {
    version: m.version as string,
    sha256: m.sha256 as string,
    sizeBytes: m.sizeBytes,
    signature: m.signature as string,
    signingKeyId: m.signingKeyId as string,
    notes: (m.notes as string | null | undefined) ?? null,
  }
}

/**
 * Checks the bundle against its `release.json` before anything is sent: the size, then the
 * SHA-256. Returns the manifest, or what does not match.
 */
export async function verifyFiles(manifestFile: File, bundle: File): Promise<ReleaseManifest | string> {
  const manifest = parseManifest(await manifestFile.text())
  if (typeof manifest === 'string') return manifest
  if (bundle.size !== manifest.sizeBytes) {
    return `The bundle has ${bundle.size} bytes, but release.json says ${manifest.sizeBytes}. These files do not belong together.`
  }
  if (bundle.size > maxHashedBytes) return 'The bundle is too large to check in the browser (over 256 MiB).'
  if ((await sha256Hex(bundle)) !== manifest.sha256.toLowerCase()) {
    return 'The bundle does not match the SHA-256 in release.json. These files do not belong together.'
  }
  return { ...manifest, sha256: manifest.sha256.toLowerCase() }
}
