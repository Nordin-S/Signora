import { expect, type Page } from '@playwright/test'

import { owner } from './environment.ts'

/**
 * Completes the mock IdP's login form (docker-compose.dev.yml `oidc`): any subject, and the ID
 * token's claims as JSON. Call it once the browser has been sent to the IdP.
 */
export async function signInAtIdp(page: Page, { subject = owner.subject, email = owner.email } = {}) {
  const username = page.locator('input[name=username]')
  await expect(username).toBeVisible()
  await username.fill(subject)
  await page.locator('textarea[name=claims]').fill(JSON.stringify({ email, email_verified: true, name: 'E2E Owner' }))
  await page.getByRole('button', { name: 'Sign-in' }).click()
}

/** How far the page scrolls sideways; 0 means it fits the viewport. */
export function horizontalOverflow(page: Page) {
  return page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)
}

export async function expectNoHorizontalScroll(page: Page) {
  expect(await horizontalOverflow(page), `${page.url()} scrolls horizontally`).toBe(0)
}
