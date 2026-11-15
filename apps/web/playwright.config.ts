import { defineConfig, devices } from '@playwright/test'

import { apiUrl, appUrl, connectionString, owner } from './e2e/environment.ts'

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
    // Binds the bootstrap owner once, so parallel first logins do not race for the binding.
    { name: 'setup', testMatch: /setup\.ts/ },
    {
      name: 'phone',
      dependencies: ['setup'],
      use: { ...devices['Pixel 7'], viewport: { width: 360, height: 780 } },
    },
    {
      name: 'desktop',
      dependencies: ['setup'],
      use: { ...devices['Desktop Chrome'], viewport: { width: 1280, height: 800 } },
    },
  ],
  webServer: [
    {
      command: 'dotnet run --project ../api/Signora.Api --no-launch-profile',
      url: `${apiUrl}/healthz`,
      timeout: 180_000,
      reuseExistingServer: !process.env.CI,
      env: {
        ASPNETCORE_ENVIRONMENT: 'Development',
        Urls: apiUrl,
        ConnectionStrings__Signora: connectionString('signora_app'),
        Signora__PublicAppUrl: appUrl,
        Bootstrap__OrganizationName: owner.organization,
        Bootstrap__OwnerEmail: owner.email,
      },
    },
    {
      // The production build, served with the same /api and /auth proxy as `npm run dev`.
      command: 'npx vite build && npx vite preview --port 4173 --strictPort',
      url: appUrl,
      timeout: 120_000,
      reuseExistingServer: !process.env.CI,
      env: { SIGNORA_API_URL: apiUrl },
    },
  ],
})
