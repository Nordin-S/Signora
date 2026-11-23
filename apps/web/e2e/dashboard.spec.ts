import { randomUUID } from 'node:crypto'

import { expect, type Page } from '@playwright/test'

import { seedDevice } from './database.ts'
import { seedReadyImage } from './media.ts'
import { expectNoHorizontalScroll, signInAtIdp, test } from './support.ts'

/** Unique per test and project, so both projects (and a retry) share the database without clashing. */
function uniqueTag() {
  return `${test.info().project.name}-${randomUUID().slice(0, 8)}`
}

async function xsrf(page: Page) {
  const token = (await page.context().cookies()).find((c) => c.name === 'XSRF-TOKEN')?.value ?? ''
  return decodeURIComponent(token)
}

async function postJson(page: Page, path: string, data: object, status: number) {
  const response = await page.request.post(path, { headers: { 'X-XSRF-TOKEN': await xsrf(page) }, data })
  expect(response.status()).toBe(status)
  return (await response.json()) as { id: string }
}

test('the dashboard shows alerts and recent deployments and links to them (§6.2)', async ({ page }) => {
  const tag = uniqueTag()
  const online = seedDevice({ name: `${tag} Entrance`, location: 'Lobby', status: 'online' })
  seedDevice({ name: `${tag} Cafe`, location: 'Cafe', status: 'offline' })
  await page.goto('/advertisements')
  await signInAtIdp(page)
  await expect(page.getByRole('navigation', { name: 'Main' })).toBeVisible()

  const mediaId = await seedReadyImage(page, `${tag}.png`)
  const ad = await postJson(
    page,
    '/api/v1/advertisements',
    { name: `${tag} Ad`, mediaAssetId: mediaId, durationSeconds: 10, fit: null, backgroundColor: null, enabled: true },
    201,
  )
  const playlist = await postJson(
    page,
    '/api/v1/playlists',
    { name: `${tag} Lobby`, items: [{ advertisementId: ad.id, durationSecondsOverride: null }] },
    201,
  )
  const campaign = await postJson(
    page,
    '/api/v1/campaigns',
    { name: `${tag} Reception`, playlistId: playlist.id, deviceIds: [online] },
    201,
  )
  await postJson(page, `/api/v1/campaigns/${campaign.id}/deploy`, {}, 201)

  await page.goto('/')
  await expect(page.getByRole('heading', { level: 1, name: 'Dashboard' })).toBeVisible()
  await expect(page.getByRole('link', { name: `${tag} Cafe is offline`, exact: false })).toBeVisible()
  await expect(page.getByRole('link', { name: /^Screens\s*\d+$/ })).toBeVisible()
  await expectNoHorizontalScroll(page)

  await page.getByRole('link', { name: new RegExp(`${tag} Reception, version 1`) }).click()
  await expect(page.getByRole('heading', { level: 1, name: `${tag} Reception, version 1` })).toBeVisible()
  await expectNoHorizontalScroll(page)

  // The screen has not reported the new version: the list says it is out of sync and still waiting.
  await page.goto(`/devices?q=${encodeURIComponent(`${tag} Entrance`)}`)
  const row = page.getByRole('main').locator('li:visible, tbody tr:visible').filter({ hasText: `${tag} Entrance` })
  await expect(row).toContainText('Out of sync')
  await expect(row).toContainText('Waiting for the screen')
  await expectNoHorizontalScroll(page)
})
