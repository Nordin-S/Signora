import { afterEach, describe, expect, it } from 'vitest'

import { antiforgery } from './client'

function intercept(method: string) {
  const request = new Request(`${location.origin}/api/v1/example`, { method })
  // Only `request` matters to this middleware; the rest of the callback parameters do not.
  const onRequest = antiforgery.onRequest as (params: { request: Request }) => Request
  return onRequest({ request })
}

describe('api client', () => {
  afterEach(() => {
    document.cookie = 'XSRF-TOKEN=; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/'
  })

  it('sends the antiforgery token on unsafe methods', () => {
    document.cookie = 'XSRF-TOKEN=CfDJ8%2Ba%2Fb; path=/'
    for (const method of ['POST', 'PUT', 'PATCH', 'DELETE']) {
      expect(intercept(method).headers.get('X-XSRF-TOKEN')).toBe('CfDJ8+a/b')
    }
  })

  it('leaves safe methods alone', () => {
    document.cookie = 'XSRF-TOKEN=token; path=/'
    expect(intercept('GET').headers.has('X-XSRF-TOKEN')).toBe(false)
  })
})
