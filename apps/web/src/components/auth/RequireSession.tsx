import { useEffect } from 'react'
import { Outlet, useLocation } from 'react-router'

import { ApiError } from '@/api/client'
import { Button } from '@/components/ui/button'
import { clearClaimCode, isClaimPath } from '@/lib/claimCode'
import { browser, loginUrl, useMe } from '@/lib/session'

/**
 * Renders its routes only with a session. A 401 from `/api/v1/me` sends the browser to the
 * login, which comes back to the current URL (api-spec.md §3).
 */
export function RequireSession() {
  const { data, error, isPending, refetch } = useMe()
  const location = useLocation()
  const signedOut = error instanceof ApiError && error.status === 401

  // Never the fragment: it can carry a pairing code (blueprint D24), and returnUrl is a query
  // string that reaches the API's and Cloudflare's logs (security.md PAIR-10).
  useEffect(() => {
    if (signedOut) browser.navigate(loginUrl(location.pathname + location.search))
  }, [signedOut, location.pathname, location.search])

  // A code captured from a QR link is for the claim page only; leaving for elsewhere drops it.
  useEffect(() => {
    if (!isClaimPath(location.pathname)) clearClaimCode()
  }, [location.pathname])

  if (data) return <Outlet />

  if (isPending || signedOut) {
    return (
      <p role="status" className="p-6 text-muted-foreground">
        {signedOut ? 'Redirecting to sign-in…' : 'Loading…'}
      </p>
    )
  }

  return (
    <section aria-labelledby="page-title" className="mx-auto max-w-md p-6">
      <h1 id="page-title" className="text-2xl font-semibold tracking-tight">
        Signora could not load your session
      </h1>
      <p className="mt-2 text-muted-foreground">Check your connection and try again.</p>
      <Button className="mt-6 min-h-11" onClick={() => void refetch()}>
        Try again
      </Button>
    </section>
  )
}
