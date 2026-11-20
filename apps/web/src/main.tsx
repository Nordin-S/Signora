import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import { createBrowserRouter, RouterProvider } from 'react-router'

import { routes } from '@/app/routes'
import { captureClaimCode } from '@/pages/devices/claimCode'
import './index.css'

// Retry network errors and 5xx once. A 4xx (401 in particular, which sends the user to
// /auth/login) will not change on retry. API calls throw ApiError, which carries `status`.
function retryOnceUnlessClientError(failureCount: number, error: unknown) {
  const status = (error as { status?: unknown } | null)?.status
  const clientError = typeof status === 'number' && status >= 400 && status < 500
  return failureCount < 1 && !clientError
}

const queryClient = new QueryClient({
  defaultOptions: { queries: { staleTime: 30_000, retry: retryOnceUnlessClientError } },
})
// Before the router reads the URL, so the pairing code never reaches it (blueprint D24).
captureClaimCode()
const router = createBrowserRouter(routes)

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <QueryClientProvider client={queryClient}>
      <RouterProvider router={router} />
    </QueryClientProvider>
  </StrictMode>,
)
