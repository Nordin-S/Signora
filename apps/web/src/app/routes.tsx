import type { RouteObject } from 'react-router'

import { navItems } from '@/app/navigation'
import { RequireSession } from '@/components/auth/RequireSession'
import { AppShell } from '@/components/layout/AppShell'
import { AdvertisementPage, NewAdvertisementPage } from '@/pages/advertisements/AdvertisementEditorPage'
import { AdvertisementListPage } from '@/pages/advertisements/AdvertisementListPage'
import { NoAccessPage, SignedOutPage } from '@/pages/AuthPages'
import { CampaignDeployPage } from '@/pages/campaigns/CampaignDeployPage'
import { CampaignDetailPage } from '@/pages/campaigns/CampaignDetailPage'
import { EditCampaignPage, NewCampaignPage } from '@/pages/campaigns/CampaignFormPage'
import { CampaignListPage } from '@/pages/campaigns/CampaignListPage'
import { DeploymentPage } from '@/pages/campaigns/DeploymentPage'
import { ClaimDevicePage } from '@/pages/devices/ClaimDevicePage'
import { DeviceDetailPage } from '@/pages/devices/DeviceDetailPage'
import { EditDevicePage, NewDevicePage } from '@/pages/devices/DeviceFormPage'
import { DeviceListPage } from '@/pages/devices/DeviceListPage'
import { MediaDetailPage } from '@/pages/media/MediaDetailPage'
import { MediaListPage } from '@/pages/media/MediaListPage'
import { NotFoundPage } from '@/pages/NotFoundPage'
import { NewPlaylistPage, PlaylistPage } from '@/pages/playlists/PlaylistEditorPage'
import { PlaylistListPage } from '@/pages/playlists/PlaylistListPage'
import { SettingsPage } from '@/pages/settings/SettingsPage'
import { SectionPage } from '@/pages/SectionPage'

/** Sections with pages of their own (below); the rest show a placeholder. One per line, to merge easily. */
const sectionsWithPages = new Set([
  '/devices',
  '/media',
  '/advertisements',
  '/playlists',
  '/campaigns',
  '/settings',
])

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
            .filter((item) => !sectionsWithPages.has(item.to))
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
          { path: 'playlists', element: <PlaylistListPage /> },
          { path: 'playlists/new', element: <NewPlaylistPage /> },
          { path: 'playlists/:id', element: <PlaylistPage /> },
          { path: 'campaigns', element: <CampaignListPage /> },
          { path: 'campaigns/new', element: <NewCampaignPage /> },
          { path: 'campaigns/:id', element: <CampaignDetailPage /> },
          { path: 'campaigns/:id/edit', element: <EditCampaignPage /> },
          { path: 'campaigns/:id/deploy', element: <CampaignDeployPage /> },
          { path: 'deployments/:id', element: <DeploymentPage /> },
          { path: 'settings', element: <SettingsPage /> },
          { path: 'media', element: <MediaListPage /> },
          { path: 'media/:id', element: <MediaDetailPage /> },
          { path: '*', element: <NotFoundPage /> },
        ],
      },
    ],
  },
]
