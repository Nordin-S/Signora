import { generateKeyPairSync, randomUUID } from 'node:crypto'

import { type APIRequestContext, expect, type Page } from '@playwright/test'

import { seedDevice, seedMember } from './database.ts'
import { appUrl } from './environment.ts'
import { expectNoHorizontalScroll, signInAtIdp, test } from './support.ts'

/** Unique per test and project, so both projects (and a retry) share the database without clashing. */
function uniqueTag() {
  return `${test.info().project.name}-${randomUUID().slice(0, 8)}`
}

interface Pairing {
  code: string
  displayCode: string
  claimUrl: string
}

/**
 * What a player does at first boot: `POST /device/v1/pairing` with a fresh Ed25519 key
 * (api-spec.md §8.1). In Development the device routes also answer on localhost.
 */
async function openPairing(request: APIRequestContext): Promise<Pairing> {
  const { publicKey } = generateKeyPairSync('ed25519')
  const response = await request.post(`${appUrl}/device/v1/pairing`, {
    data: { publicKey: publicKey.export({ format: 'jwk' }).x, deviceInfo: { model: 'E2E Player', playerVersion: '1.0.0' } },
  })
  expect(response.status()).toBe(201)
  return (await response.json()) as Pairing
}

/** Every URL the page requested, without fragments (which browsers never send). */
function recordRequests(page: Page) {
  const urls: string[] = []
  page.on('request', (request) => urls.push(request.url().split('#')[0]!))
  return urls
}

test('a signed-out administrator claims a screen from its QR link (D24, PAIR-10)', async ({ page, request }) => {
  const tag = uniqueTag()
  const pairing = await openPairing(request)
  expect(pairing.claimUrl).toBe(`${appUrl}/devices/claim#code=${pairing.code}`)
  const requested = recordRequests(page)

  await page.goto(pairing.claimUrl)
  await signInAtIdp(page)

  await expect(page.getByRole('heading', { level: 1, name: 'Claim device' })).toBeVisible()
  // Shown as the screen shows it, XXXX-XXXX.
  await expect(page.getByLabel('Pairing code')).toHaveValue(pairing.displayCode)
  // The fragment is gone from the address bar, and the code from storage, once the form has it.
  expect(new URL(page.url()).hash).toBe('')
  expect(await page.evaluate(() => sessionStorage.getItem('signora.claimCode'))).toBeNull()
  await expectNoHorizontalScroll(page)

  await page.getByLabel('Name').fill(`${tag} Entrance`)
  await page.getByLabel('Location').fill('Stockholm Office')
  await page.getByRole('button', { name: 'Claim device' }).click()

  await expect(page.getByRole('heading', { level: 1, name: `${tag} Entrance` })).toBeVisible()
  await expect(page.getByRole('region', { name: 'Status' }).getByText('Not paired yet')).toHaveCount(0)
  await expectNoHorizontalScroll(page)
  // Not in any URL: not the login redirect, its returnUrl, the IdP or an API call.
  expect(requested.filter((url) => url.toUpperCase().includes(pairing.code))).toEqual([])
})

test('a refused first sign-in returns to the claim page on retry, code kept (#178, WEB-6, PAIR-10)', async ({ page, request }) => {
  const pairing = await openPairing(request)
  const requested = recordRequests(page)

  await page.goto(pairing.claimUrl)
  await signInAtIdp(page, { subject: `stranger-${uniqueTag()}`, email: 'stranger@example.com' })

  await expect(page).toHaveURL('/no-access?returnUrl=%2Fdevices%2Fclaim')
  await expect(page.getByRole('heading', { level: 1, name: 'No access' })).toBeVisible()
  await expectNoHorizontalScroll(page)
  await page.getByRole('link', { name: 'Sign in' }).click()
  await signInAtIdp(page)

  // The retry asked the IdP for an account choice (#249).
  expect(requested.some((url) => url.includes('/auth/login?') && url.includes('prompt=select_account'))).toBe(true)
  await expect(page.getByRole('heading', { level: 1, name: 'Claim device' })).toBeVisible()
  // The code waited in sessionStorage (same tab, under 15 minutes): no re-scan.
  await expect(page.getByLabel('Pairing code')).toHaveValue(pairing.displayCode)
  expect(new URL(page.url()).hash).toBe('')
  await expectNoHorizontalScroll(page)
  expect(requested.filter((url) => url.toUpperCase().includes(pairing.code))).toEqual([])
})

test('a QR link with a trailing slash keeps the code out of every URL too (PAIR-10)', async ({ page, request }) => {
  const pairing = await openPairing(request)
  const requested = recordRequests(page)

  await page.goto(`${appUrl}/devices/claim/#code=${pairing.code}`)
  await signInAtIdp(page)

  await expect(page.getByRole('heading', { level: 1, name: 'Claim device' })).toBeVisible()
  await expect(page.getByLabel('Pairing code')).toHaveValue(pairing.displayCode)
  expect(new URL(page.url()).hash).toBe('')
  await expectNoHorizontalScroll(page)
  expect(requested.filter((url) => url.toUpperCase().includes(pairing.code))).toEqual([])
})

test('an administrator types a code into an existing pending device (PAIR-1)', async ({ page, request }) => {
  const tag = uniqueTag()
  const id = seedDevice({ name: `${tag} Lobby`, location: 'Gothenburg', status: 'pending' })
  const email = `admin-${tag}@example.com`
  seedMember(email, 'administrator')
  const pairing = await openPairing(request)

  await page.goto('/devices')
  await signInAtIdp(page, { subject: `admin-${tag}`, email })
  await page.getByRole('main').getByRole('link', { name: 'Claim device' }).click()
  await expect(page.getByRole('heading', { level: 1, name: 'Claim device' })).toBeVisible()
  await expect(page.getByLabel('Pairing code')).toHaveValue('')
  await expectNoHorizontalScroll(page)

  // A code that is not open gets the one message for every unusable code.
  await page.getByLabel('Pairing code').fill('zzzz-zzzz')
  await page.getByLabel('Name').fill(`${tag} Unused`)
  await page.getByRole('button', { name: 'Claim device' }).click()
  await expect(page.getByRole('alert')).toHaveText(
    'This code is not valid. Check it against the screen: a code works once and expires after 15 minutes.',
  )
  await expectNoHorizontalScroll(page)

  // Lower case, with a space for the dash, as someone might type it from the screen.
  const typed = `${pairing.code.slice(0, 4)} ${pairing.code.slice(4)}`.toLowerCase()
  await page.getByLabel('Pairing code').fill(typed)
  await page.getByLabel('An existing pending or revoked device').check()
  await page.getByLabel('Device', { exact: true }).selectOption(id)
  await page.getByRole('button', { name: 'Claim device' }).click()

  await expect(page).toHaveURL(`/devices/${id}`)
  await expect(page.getByRole('heading', { level: 1, name: `${tag} Lobby` })).toBeVisible()
  await expect(page.getByRole('region', { name: 'Status' }).getByText('Not paired yet')).toHaveCount(0)
  await expectNoHorizontalScroll(page)
})

test('an owner revokes a device after confirming', async ({ page }) => {
  const tag = uniqueTag()
  const id = seedDevice({ name: `${tag} Exit`, location: 'Malmö', status: 'online' })

  await page.goto(`/devices/${id}`)
  await signInAtIdp(page)
  await expect(page.getByRole('heading', { level: 1, name: `${tag} Exit` })).toBeVisible()

  await page.getByRole('button', { name: 'Revoke' }).click()
  const dialog = page.getByRole('alertdialog', { name: `Revoke ${tag} Exit?` })
  await expect(dialog).toBeVisible()
  await expectNoHorizontalScroll(page)
  await dialog.getByRole('button', { name: 'Revoke device' }).click()

  await expect(dialog).toBeHidden()
  await expect(page.getByRole('region', { name: 'Status' }).getByText('Revoked', { exact: true }).first()).toBeVisible()
  await expect(page.getByRole('button', { name: 'Revoke' })).toHaveCount(0)
  await expectNoHorizontalScroll(page)
})
