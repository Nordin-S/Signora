import type { RouteObject } from 'react-router'

import { navItems } from '@/app/navigation'
import { RequireSession } from '@/components/auth/RequireSession'
import { AppShell } from '@/components/layout/AppShell'
import { AdvertisementPage, NewAdvertisementPage } from '@/pages/advertisements/AdvertisementEditorPage'
import { AdvertisementListPage } from '@/pages/advertisements/AdvertisementListPage'
import { NoAccessPage, SignedOutPage } from '@/pages/AuthPages'
import { ClaimDevicePage } from '@/pages/devices/ClaimDevicePage'
import { DeviceDetailPage } from '@/pages/devices/DeviceDetailPage'
import { EditDevicePage, NewDevicePage } from '@/pages/devices/DeviceFormPage'
import { DeviceListPage } from '@/pages/devices/DeviceListPage'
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
          // Sections without their own pages yet show a placeholder.
          ...navItems
            .filter((item) => !['/devices', '/advertisements'].includes(item.to))
            .map((item) =>
              item.to === '/'
                ? { index: true, element: <SectionPage item={item} /> }
                : { path: item.to.slice(1), element: <SectionPage item={item} /> },
            ),
          { path: 'devices', element: <DeviceListPage /> },
          { path: 'devices/new', element: <NewDevicePage /> },
          { path: 'devices/claim', element: <ClaimDevicePage /> },
          { path: 'devices/:id', element: <DeviceDetailPage /> },
          { path: 'devices/:id/edit', element: <EditDevicePage /> },
          { path: 'advertisements', element: <AdvertisementListPage /> },
          { path: 'advertisements/new', element: <NewAdvertisementPage /> },
          { path: 'advertisements/:id', element: <AdvertisementPage /> },
          { path: '*', element: <NotFoundPage /> },
        ],
      },
    ],
  },
]
