import { LogOut } from 'lucide-react'

import { Button } from '@/components/ui/button'
import { xsrfToken } from '@/lib/session'

/**
 * A form POST, not fetch: logout ends with a redirect to the IdP, which only a navigation can
 * follow. The antiforgery token travels as a form field (api-spec.md §3).
 */
export function SignOutButton({ className }: { className?: string }) {
  return (
    <form
      method="post"
      action="/auth/logout"
      className={className}
      // Read when submitted, not rendered: the cookie may have been reissued since.
      onSubmit={(event) => {
        const field = event.currentTarget.elements.namedItem('__RequestVerificationToken') as HTMLInputElement
        field.value = xsrfToken()
      }}
    >
      <input type="hidden" name="__RequestVerificationToken" defaultValue="" />
      <Button type="submit" variant="outline" className="min-h-11 w-full">
        <LogOut aria-hidden />
        Sign out
      </Button>
    </form>
  )
}
