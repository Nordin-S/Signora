import { Link } from 'react-router'

import { Button } from '@/components/ui/button'

export function NotFoundPage() {
  return (
    <section aria-labelledby="page-title">
      <h1 id="page-title" className="text-2xl font-semibold tracking-tight">
        Page not found
      </h1>
      <p className="mt-2 text-muted-foreground">This page does not exist.</p>
      <Button asChild className="mt-6 min-h-11">
        <Link to="/">Go to the dashboard</Link>
      </Button>
    </section>
  )
}
