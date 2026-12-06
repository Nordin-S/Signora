import { test as base, expect, type Page } from '@playwright/test'

import { appUrl, owner } from './environment.ts'

/**
 * Every test fails on a Content-Security-Policy violation in the SPA (threat WEB-3): the API
 * serves the build with the policy, and Chromium reports what it blocks on the console.
 */
export const test = base.extend<{ cspViolations: void }>({
  cspViolations: [
    async ({ page }, use) => {
      const violations: string[] = []
      page.on('console', (message) => {
        // Where it was logged, not where the page is now: the SPA may already be off to the IdP.
        if (message.text().includes('Content Security Policy') && message.location().url.startsWith(appUrl)) {
          violations.push(message.text())
        }
      })
      await use()
      expect(violations, 'CSP violations').toEqual([])
    },
    { auto: true },
  ],
})

/**
 * Completes the mock IdP's login form (docker-compose.dev.yml `oidc`): any subject, and the ID
 * token's claims as JSON. Call it once the browser has been sent to the IdP.
 */
export async function signInAtIdp(page: Page, { subject = owner.subject, email = owner.email } = {}) {
  const username = page.locator('input[name=username]')
  await expect(username).toBeVisible()
  await username.fill(subject)
  await page.locator('textarea[name=claims]').fill(JSON.stringify({ email, email_verified: true, name: 'E2E Owner' }))
  // Enter submits the form natively. Clicking the button waits for it to be "stable" (the same box in two
  // frames), which the page's web font and a starved browser can keep from ever happening under load.
  await username.press('Enter')
}

/** How far the page scrolls sideways; 0 means it fits the viewport. */
export function horizontalOverflow(page: Page) {
  return page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)
}

export async function expectNoHorizontalScroll(page: Page) {
  expect(await horizontalOverflow(page), `${page.url()} scrolls horizontally`).toBe(0)
}
