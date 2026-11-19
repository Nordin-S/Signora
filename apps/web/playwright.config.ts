import { fileURLToPath } from 'node:url'

import { defineConfig, devices } from '@playwright/test'

import { appUrl, connectionString, owner } from './e2e/environment.ts'

/**
 * Every test runs in both projects (product-spec §15.7, blueprint D23): `phone` is a 360 px
 * touch device, `desktop` a 1280 px window. `npm run e2e` prepares the environment first.
 */
export default defineConfig({
  testDir: './e2e',
  forbidOnly: !!process.env.CI,
  retries: process.env.CI ? 1 : 0,
  reporter: process.env.CI ? [['github'], ['html', { open: 'never' }]] : [['list'], ['html', { open: 'never' }]],
  use: {
    baseURL: appUrl,
    trace: 'retain-on-failure',
    screenshot: 'only-on-failure',
  },
  projects: [
    {
      name: 'phone',
      use: { ...devices['Pixel 7'], viewport: { width: 360, height: 780 } },
    },
    {
      name: 'desktop',
      use: { ...devices['Desktop Chrome'], viewport: { width: 1280, height: 800 } },
    },
  ],
  webServer: {
    // The production build, served by the API like in the image (blueprint D2), with its headers.
    command: 'npx vite build && dotnet run --project ../api/Signora.Api --no-launch-profile --no-restore',
    url: `${appUrl}/healthz`,
    timeout: 180_000,
    reuseExistingServer: !process.env.CI,
    env: {
      ASPNETCORE_ENVIRONMENT: 'Development',
      ASPNETCORE_WEBROOT: fileURLToPath(new URL('./dist', import.meta.url)),
      Urls: appUrl,
      ConnectionStrings__Signora: connectionString('signora_app'),
      Signora__PublicAppUrl: appUrl,
      Bootstrap__OrganizationName: owner.organization,
      Bootstrap__OwnerEmail: owner.email,
    },
  },
})
