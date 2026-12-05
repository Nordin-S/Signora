import { tmpdir } from 'node:os'
import { join } from 'node:path'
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
  webServer: [
    {
      // The production build (from e2e/prepare.ts), served by the API like in the image (blueprint
      // D2), with its headers.
      command: 'dotnet run --project ../api/Signora.Api --no-launch-profile --no-restore',
      url: `${appUrl}/healthz`,
      timeout: 180_000,
      reuseExistingServer: !process.env.CI,
      env: {
        ASPNETCORE_ENVIRONMENT: 'Development',
        ASPNETCORE_WEBROOT: fileURLToPath(new URL('./dist', import.meta.url)),
        Urls: appUrl,
        ConnectionStrings__Signora: connectionString('signora_app'),
        Signora__PublicAppUrl: appUrl,
        // The dev bucket (docker-compose.dev.yml), so the CSP allows what its CORS allows.
        Storage__ServiceUrl: 'http://localhost:9000',
        // One address signs in for every test: far above the production 30 / min.
        Signora__RateLimits__AuthPerMinute: '100000',
        // One user makes every request of a test run: above the production 600 / min.
        Signora__RateLimits__ApiPerMinute: '100000',
        Bootstrap__OrganizationName: owner.organization,
        Bootstrap__OwnerEmail: owner.email,
      },
    },
    {
      // The worker processes the uploads of the media tests (infrastructure.md §11): it needs ffmpeg
      // and vips on the PATH. Always a fresh one, stopped after the run: without a port, Playwright
      // could not tell a running worker's database, and one on the dev database never sees e2e jobs.
      command: 'dotnet run --project ../worker/Signora.Worker --no-launch-profile --no-restore',
      // Hangfire logs this once a server has registered and starts fetching jobs. Its log stays
      // out of the report (stderr still shows).
      wait: { stdout: /successfully announced/ },
      timeout: 180_000,
      reuseExistingServer: false,
      env: {
        DOTNET_ENVIRONMENT: 'Development',
        ConnectionStrings__Signora: connectionString('signora_app'),
        Media__ScratchPath: join(tmpdir(), 'signora-e2e-scratch'),
      },
    },
  ],
})
