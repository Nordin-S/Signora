import type { RouteObject } from 'react-router'

import { navItems } from '@/app/navigation'
import { AppShell } from '@/components/layout/AppShell'
import { NotFoundPage } from '@/pages/NotFoundPage'
import { SectionPage } from '@/pages/SectionPage'

export const routes: RouteObject[] = [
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
]
