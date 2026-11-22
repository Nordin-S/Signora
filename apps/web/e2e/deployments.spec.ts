import { randomUUID } from 'node:crypto'

import { expect, type Page } from '@playwright/test'

import { seedDevice } from './database.ts'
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

async function postJson(page: Page, path: string, data: object, status: number) {
  const response = await page.request.post(path, { headers: { 'X-XSRF-TOKEN': await xsrf(page) }, data })
  expect(response.status()).toBe(status)
  return (await response.json()) as { id: string }
}

test('an administrator opens the status of a deployment and redeploys the previous version (§19)', async ({ page }) => {
  const tag = uniqueTag()
  const deviceId = seedDevice({ name: `${tag} Entrance`, location: 'Lobby', status: 'online' })
  await signIn(page, '/advertisements')
  const playlist = await seedPlaylist(page, tag)
  const campaign = await postJson(
    page,
    '/api/v1/campaigns',
    { name: `${tag} Reception`, playlistId: playlist.id, deviceIds: [deviceId] },
    201,
  )
  await postJson(page, `/api/v1/campaigns/${campaign.id}/deploy`, {}, 201)
  await postJson(page, `/api/v1/campaigns/${campaign.id}/deploy`, {}, 201)

  await page.goto(`/campaigns/${campaign.id}`)
  await expect(page.getByRole('heading', { level: 2, name: 'Deployments' })).toBeVisible()
  await expect(page.getByRole('link', { name: /Version 2/ })).toBeVisible()
  await expectNoHorizontalScroll(page)
  await page.getByRole('link', { name: /Version 1/ }).click()

  await expect(page.getByRole('heading', { level: 1, name: `${tag} Reception, version 1` })).toBeVisible()
  // Version 2 replaced version 1 on the screen.
  const rows = page.getByRole('main').locator('li:visible, tbody tr:visible').filter({ hasText: `${tag} Entrance` })
  await expect(rows).toHaveCount(1)
  await expect(rows).toContainText('Replaced')
  await expectNoHorizontalScroll(page)

  await page.getByRole('button', { name: 'Deploy version 1 again' }).click()
  await expect(page.getByRole('alertdialog')).toBeVisible()
  await expectNoHorizontalScroll(page)
  await page.getByRole('button', { name: 'Deploy again' }).click()
  await expect(page.getByText('Version 1 was assigned again.')).toBeVisible()
  await expect(rows).toContainText('Waiting for the screen')
  await expectNoHorizontalScroll(page)

  // The device now should play version 1 and has not reported it.
  await page.goto(`/devices/${deviceId}`)
  await expect(page.getByRole('link', { name: `${tag} Reception, version 1` })).toBeVisible()
  await expect(page.getByText('Nothing reported yet')).toBeVisible()
  await expectNoHorizontalScroll(page)
})

test('a deployment that does not exist says so', async ({ page }) => {
  await signIn(page, '/campaigns')
  await page.goto('/deployments/0193a1c2-0000-7000-8000-00000000dead')
  await expect(page.getByRole('heading', { level: 1, name: 'Deployment not found' })).toBeVisible()
  await expectNoHorizontalScroll(page)
})
