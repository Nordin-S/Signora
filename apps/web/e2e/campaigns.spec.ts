import { randomUUID } from 'node:crypto'

import { expect, type Page } from '@playwright/test'

import { seedDevice, seedMember } from './database.ts'
import { seedReadyImage } from './media.ts'
import { expectNoHorizontalScroll, signInAtIdp, test } from './support.ts'

/** Unique per test and project, so both projects (and a retry) share the database without clashing. */
function uniqueTag() {
  return `${test.info().project.name}-${randomUUID().slice(0, 8)}`
}

async function signIn(page: Page, path: string, as?: { subject: string; email: string }) {
  await page.goto(path)
  await signInAtIdp(page, as)
  await expect(page.getByRole('navigation', { name: 'Main' })).toBeVisible()
}

async function xsrf(page: Page) {
  const token = (await page.context().cookies()).find((c) => c.name === 'XSRF-TOKEN')?.value ?? ''
  return decodeURIComponent(token)
}

/** A playlist `<tag> Lobby` with one 10 s image advertisement, through the API; needs a signed-in page. */
async function seedPlaylist(page: Page, tag: string) {
  const mediaId = await seedReadyImage(page, `${tag}.png`)
  const ad = await page.request.post('/api/v1/advertisements', {
    headers: { 'X-XSRF-TOKEN': await xsrf(page) },
    data: { name: `${tag} Ad`, mediaAssetId: mediaId, durationSeconds: 10, fit: null, backgroundColor: null, enabled: true },
  })
  expect(ad.status()).toBe(201)
  const { id: advertisementId } = (await ad.json()) as { id: string }
  const playlist = await page.request.post('/api/v1/playlists', {
    headers: { 'X-XSRF-TOKEN': await xsrf(page) },
    data: { name: `${tag} Lobby`, items: [{ advertisementId, durationSecondsOverride: null }] },
  })
  expect(playlist.status()).toBe(201)
  return { id: ((await playlist.json()) as { id: string }).id, name: `${tag} Lobby` }
}

test('an administrator creates a campaign for two screens and deploys it through the preview (§19)', async ({ page }) => {
  const tag = uniqueTag()
  seedDevice({ name: `${tag} Entrance`, location: 'Lobby', status: 'online' })
  seedDevice({ name: `${tag} Cafe`, location: 'Lobby', status: 'offline' })
  seedDevice({ name: `${tag} Unpaired`, location: 'Lobby', status: 'pending' })
  await signIn(page, '/advertisements')
  const playlist = await seedPlaylist(page, tag)

  await page.goto('/campaigns')
  await expect(page.getByRole('heading', { level: 1, name: 'Campaigns' })).toBeVisible()
  await expectNoHorizontalScroll(page)
  await page.getByRole('link', { name: 'New campaign' }).click()
  await expect(page.getByRole('heading', { level: 1, name: 'New campaign' })).toBeVisible()
  await expectNoHorizontalScroll(page)

  await page.getByLabel('Name').fill(`${tag} Reception`)
  await page.getByLabel('Playlist').selectOption({ label: playlist.name })
  await page.getByLabel('Search screens').fill(tag)
  const screens = page.getByRole('list', { name: 'Screens' })
  await expect(screens.getByRole('listitem')).toHaveCount(3)
  await expect(screens.getByText('Not activated yet; a deploy skips it')).toBeVisible()
  await screens.getByRole('checkbox', { name: new RegExp(`${tag} Entrance`) }).check()
  await screens.getByRole('checkbox', { name: new RegExp(`${tag} Cafe`) }).check()
  await expect(page.getByText('2 screens selected')).toBeVisible()
  await expectNoHorizontalScroll(page)
  await page.getByRole('button', { name: 'Create campaign' }).click()

  await expect(page.getByRole('heading', { level: 1, name: `${tag} Reception` })).toBeVisible()
  await expect(page.getByText('Not deployed yet. Nothing is on screen until you deploy.')).toBeVisible()
  await expect(page.getByRole('link', { name: new RegExp(`${tag} Entrance`) })).toBeVisible()
  await expectNoHorizontalScroll(page)

  await page.getByRole('link', { name: 'Deploy' }).click()
  await expect(page.getByRole('heading', { level: 1, name: `Deploy ${tag} Reception` })).toBeVisible()
  await expect(page.getByRole('heading', { level: 2, name: '2 screens' })).toBeVisible()
  // Rows visible at this width: cards below md, the table from md up.
  const rows = page.getByRole('main').locator('li:visible, tbody tr:visible').filter({ hasText: tag })
  await expect(rows).toHaveCount(2)
  await expect(rows.filter({ hasText: `${tag} Entrance` })).toContainText(`${tag} Reception v1`)
  await expect(rows.filter({ hasText: `${tag} Entrance` })).toContainText('Nothing')
  await expectNoHorizontalScroll(page)

  await page.getByRole('button', { name: 'Deploy to 2 screens' }).click()
  await expect(page).toHaveURL(/\/campaigns\/[0-9a-f-]{36}$/)
  await expect(page.getByText('Deployed as version 1.')).toBeVisible()
  await expect(page.getByRole('list').filter({ hasText: 'Version 1' })).toContainText('2 screens')
  await expectNoHorizontalScroll(page)

  await page.goto('/campaigns')
  await expect(page.getByRole('main').getByText(/v1 · /).and(page.locator(':visible')).first()).toBeVisible()
  await expectNoHorizontalScroll(page)
})

test('a campaign that cannot be deployed says why and links to the fix', async ({ page }) => {
  const tag = uniqueTag()
  await signIn(page, '/advertisements')
  const playlist = await seedPlaylist(page, tag)
  // No screens: the preview blocks with no_devices.
  const created = await page.request.post('/api/v1/campaigns', {
    headers: { 'X-XSRF-TOKEN': await xsrf(page) },
    data: { name: `${tag} Empty`, playlistId: playlist.id, deviceIds: [] },
  })
  expect(created.status()).toBe(201)
  const { id } = (await created.json()) as { id: string }

  await page.goto(`/campaigns/${id}/deploy`)
  await expect(page.getByText('No screen is left to deploy to.')).toBeVisible()
  await expect(page.getByRole('link', { name: 'Choose screens' })).toBeVisible()
  await expect(page.getByRole('button', { name: /^Deploy to/ })).toBeDisabled()
  await expectNoHorizontalScroll(page)

  await page.goto('/campaigns/0193a1c2-0000-7000-8000-00000000dead')
  await expect(page.getByRole('heading', { level: 1, name: 'Campaign not found' })).toBeVisible()
  await expectNoHorizontalScroll(page)
})

test('a viewer sees campaigns without write actions', async ({ page }) => {
  const tag = uniqueTag()
  const email = `viewer-${tag}@example.com`
  seedMember(email, 'viewer')
  await signIn(page, '/advertisements')
  const playlist = await seedPlaylist(page, tag)
  const created = await page.request.post('/api/v1/campaigns', {
    headers: { 'X-XSRF-TOKEN': await xsrf(page) },
    data: { name: `${tag} Shown`, playlistId: playlist.id, deviceIds: [] },
  })
  const { id } = (await created.json()) as { id: string }
  await page.context().clearCookies()

  await signIn(page, '/campaigns', { subject: `viewer-${tag}`, email })
  await expect(page.getByRole('link', { name: 'New campaign' })).toHaveCount(0)
  await page.getByRole('main').getByRole('link', { name: `${tag} Shown` }).first().click()
  await expect(page).toHaveURL(`/campaigns/${id}`)
  await expect(page.getByRole('heading', { level: 1, name: `${tag} Shown` })).toBeVisible()
  await expect(page.getByRole('link', { name: 'Deploy' })).toHaveCount(0)
  await expect(page.getByRole('link', { name: 'Edit' })).toHaveCount(0)
  await expectNoHorizontalScroll(page)

  await page.goto(`/campaigns/${id}/deploy`)
  await expect(page.getByRole('heading', { level: 1, name: 'Administrators only' })).toBeVisible()
  await expectNoHorizontalScroll(page)
})
