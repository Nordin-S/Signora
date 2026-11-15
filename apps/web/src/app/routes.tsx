import type { RouteObject } from 'react-router'

import { navItems } from '@/app/navigation'
import { RequireSession } from '@/components/auth/RequireSession'
import { AppShell } from '@/components/layout/AppShell'
import { NoAccessPage, SignedOutPage } from '@/pages/AuthPages'
import { NotFoundPage } from '@/pages/NotFoundPage'
import { SectionPage } from '@/pages/SectionPage'

export const routes: RouteObject[] = [
  // The API redirects here after a denied login and after logout (api-spec.md §3).
  { path: '/no-access', element: <NoAccessPage /> },
  { path: '/signed-out', element: <SignedOutPage /> },
  {
    element: <RequireSession />,
    children: [
      {
        element: <AppShell />,
        children: [
          ...navItems.map((item) =>
            item.to === '/'
              ? { index: true, element: <SectionPage item={item} /> }
              : { path: item.to.slice(1), element: <SectionPage item={item} /> },
          ),
          { path: '*', element: <NotFoundPage /> },
        ],
      },
    ],
  },
]
