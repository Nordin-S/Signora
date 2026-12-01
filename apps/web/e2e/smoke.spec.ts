import { expect, type Page } from '@playwright/test'

import { navItems } from '../src/app/navigation.ts'
import { owner } from './environment.ts'
import { expectNoHorizontalScroll, horizontalOverflow, signInAtIdp, test } from './support.ts'

async function signIn(page: Page, path = '/') {
  await page.goto(path)
  await signInAtIdp(page)
  await expect(page.getByRole('navigation', { name: 'Main' })).toBeVisible()
}

test('signing in returns to the requested page', async ({ page }) => {
  await signIn(page, '/devices?status=offline')

  await expect(page).toHaveURL('/devices?status=offline')
  await expect(page.getByRole('heading', { level: 1, name: 'Devices' })).toBeVisible()
  await expectNoHorizontalScroll(page)
})

test('every main section opens from the navigation without horizontal scroll', async ({ page, isMobile }) => {
  await signIn(page)
  // Only the navigation for this width is visible: the bottom bar on phones, the sidebar on desktop.
  const nav = page.getByRole('navigation', { name: 'Main' })

  for (const item of navItems.filter((i) => !i.platformOnly)) {
    if (isMobile && !item.phonePrimary) {
      await nav.getByRole('button', { name: 'More' }).click()
      await page.getByRole('dialog', { name: 'More' }).getByRole('link', { name: item.label }).click()
    } else {
      await nav.getByRole('link', { name: isMobile ? (item.shortLabel ?? item.label) : item.label, exact: true }).click()
    }

    await expect(page).toHaveURL(item.to)
    await expect(page.getByRole('heading', { level: 1, name: item.label })).toBeVisible()
    await expectNoHorizontalScroll(page)
  }
})

test('the shell shows who is signed in, and signing out ends at the signed-out page', async ({ page, isMobile }) => {
  await signIn(page)
  // The sidebar holds the account on desktop; on phones it is a sheet behind the header button.
  if (isMobile) await page.getByRole('button', { name: 'Account' }).click()
  const account = isMobile ? page.getByRole('dialog', { name: 'Account' }) : page.getByRole('complementary')

  await expect(account.getByText(`Owner · ${owner.organization}`)).toBeVisible()
  await account.getByRole('button', { name: 'Sign out' }).click()

  await expect(page).toHaveURL('/signed-out')
  await expect(page.getByRole('heading', { level: 1, name: 'Signed out' })).toBeVisible()
  await expectNoHorizontalScroll(page)

  // The session is gone: the app sends the browser back to the IdP.
  await page.goto('/')
  await expect(page.locator('input[name=username]')).toBeVisible()
})

test('an unknown account is told it has no access', async ({ page }) => {
  await page.goto('/')
  await signInAtIdp(page, { subject: `stranger-${test.info().project.name}`, email: 'stranger@example.com' })

  await expect(page).toHaveURL('/no-access')
  await expect(page.getByRole('heading', { level: 1, name: 'No access' })).toBeVisible()
  await expectNoHorizontalScroll(page)
})

test('the SPA is served with security headers and a strict script policy', async ({ page }) => {
  // index.html for a client-side route, from the API; the SPA then sends the browser to the IdP.
  const headers = (await page.goto('/devices'))!.headers()

  expect(headers['content-type']).toContain('text/html')
  expect(headers['x-content-type-options']).toBe('nosniff')
  expect(headers['x-frame-options']).toBe('DENY')
  expect(headers['referrer-policy']).toBe('no-referrer')
  expect(headers['content-security-policy']).toContain("script-src 'self';")
  expect(headers['content-security-policy']).toContain("frame-ancestors 'none'")
})

test('the horizontal scroll check catches an element wider than the viewport', async ({ page }) => {
  await signIn(page)
  const width = page.viewportSize()!.width + 40
  await page.locator('main').evaluate((main, px) => {
    const wide = document.createElement('div')
    wide.style.width = `${px}px`
    wide.style.height = '1px'
    main.append(wide)
  }, width)

  expect(await horizontalOverflow(page)).toBeGreaterThan(0)
})
