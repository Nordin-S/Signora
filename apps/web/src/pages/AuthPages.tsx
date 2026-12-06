import type { ReactNode } from 'react'
import { useSearchParams } from 'react-router'

import { Button } from '@/components/ui/button'
import { loginUrl } from '@/lib/session'

/** Pages outside the session guard: they must render without a session. */
function AuthMessage({ title, signInHref = '/auth/login', children }: { title: string; signInHref?: string; children: ReactNode }) {
  return (
    <main className="mx-auto flex min-h-dvh max-w-md flex-col justify-center px-4 py-10">
      <p className="text-lg font-semibold tracking-tight">Signora</p>
      <h1 className="mt-6 text-2xl font-semibold tracking-tight">{title}</h1>
      {children}
      <Button asChild className="mt-6 min-h-11 self-start">
        {/* /auth is served by the API: a full navigation, not a router link. */}
        <a href={signInHref}>Sign in</a>
      </Button>
    </main>
  )
}

/** The login succeeded at the IdP, but the account is unknown, disabled or has no membership. */
export function NoAccessPage() {
  // Where the person was headed (set by the API's denied login, #178). Not trusted: /auth/login
  // validates it again and turns anything but a local path into `/`. Sign in asks the IdP for an
  // account choice (#249): an SSO session would otherwise sign the same wrong account in again.
  const returnUrl = useSearchParams()[0].get('returnUrl')
  return (
    <AuthMessage title="No access" signInHref={returnUrl ? loginUrl(returnUrl, 'select_account') : '/auth/login?prompt=select_account'}>
      <p className="mt-2 text-muted-foreground">
        You signed in, but this account has no access to Signora. Ask an owner of your organization to add your
        email address, then sign in again.
      </p>
    </AuthMessage>
  )
}

/** Where logout ends, and where a failed or cancelled sign-in lands (`?error=sign_in_failed`), or is turned away by the sign-in limit (`?error=rate_limited`). */
export function SignedOutPage() {
  const [params] = useSearchParams()
  const error = params.get('error')
  const [title, message] =
    error === 'sign_in_failed'
      ? ['Sign-in did not complete', 'The sign-in was cancelled or took too long. Try again.']
      : error === 'rate_limited'
        ? ['Too many sign-in attempts', 'Wait a minute and try again.']
        : ['Signed out', 'You have signed out of Signora.']
  return (
    <AuthMessage title={title}>
      <p className="mt-2 text-muted-foreground">{message}</p>
    </AuthMessage>
  )
}
