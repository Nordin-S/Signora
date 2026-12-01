import type { RouteObject } from 'react-router'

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
import { DashboardPage } from '@/pages/dashboard/DashboardPage'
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
import { SystemPage } from '@/pages/system/SystemPage'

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
          { index: true, element: <DashboardPage /> },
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
          { path: 'system', element: <SystemPage /> },
          { path: 'media', element: <MediaListPage /> },
          { path: 'media/:id', element: <MediaDetailPage /> },
          { path: '*', element: <NotFoundPage /> },
        ],
      },
    ],
  },
]
