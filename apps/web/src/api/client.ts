import createClient, { type Middleware } from 'openapi-fetch'

import type { components, paths } from './schema'

/**
 * Request and response shapes from the committed contract, `packages/contracts/openapi.json`
 * (api-spec.md §1). `npm run api:types` regenerates `schema.d.ts` after the contract changes.
 */
export type Schemas = components['schemas']

/** A non-2xx API response. `status` is what the query retry policy in main.tsx looks at. */
export class ApiError extends Error {
  readonly status: number

  constructor(status: number) {
    super(`API request failed with ${status}`)
    this.name = 'ApiError'
    this.status = status
  }
}

/** The antiforgery request token (api-spec.md §3), readable by design. `GET /api/v1/me` sets it. */
export function xsrfToken() {
  const prefix = 'XSRF-TOKEN='
  const cookie = document.cookie.split('; ').find((c) => c.startsWith(prefix))
  return cookie ? decodeURIComponent(cookie.slice(prefix.length)) : ''
}

const safeMethods = new Set(['GET', 'HEAD', 'OPTIONS', 'TRACE'])

/** Unsafe requests echo the token in `X-XSRF-TOKEN`; the API answers 400 without it. */
export const antiforgery: Middleware = {
  onRequest({ request }) {
    if (!safeMethods.has(request.method)) request.headers.set('X-XSRF-TOKEN', xsrfToken())
    return request
  },
}

/** The management API on this origin, typed by path, method and status. */
export const api = createClient<paths>({
  baseUrl: globalThis.location.origin,
  headers: { Accept: 'application/json' },
  // Resolved per call rather than captured at import, so tests can stub `fetch`.
  fetch: (request) => globalThis.fetch(request),
})
api.use(antiforgery)
