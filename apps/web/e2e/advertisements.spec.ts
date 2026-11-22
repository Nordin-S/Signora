import { createHash, randomUUID } from 'node:crypto'

import { expect, type Page } from '@playwright/test'

import { literal, seedDevice, sql } from './database.ts'
import { expectNoHorizontalScroll, signInAtIdp, test } from './support.ts'

/** Unique per test and project, so both projects (and a retry) share the database without clashing. */
function uniqueTag() {
  return `${test.info().project.name}-${randomUUID().slice(0, 8)}`
}

async function signIn(page: Page, path: string) {
  await page.goto(path)
  await signInAtIdp(page)
  await expect(page.getByRole('navigation', { name: 'Main' })).toBeVisible()
}

/** A 1×1 PNG: small, and a real image the browser decodes. */
const png = Buffer.from(
  'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFBQIAX8jx0gAAAABJRU5ErkJggg==',
  'base64',
)

/**
 * A ready 1920×1080 image in the bootstrap organization, as the media pipeline would leave it. It
 * is uploaded the way the dashboard uploads (api-spec.md §4.3: start, then PUT to storage), so the
 * preview and thumbnail redirects lead to a real object. The worker does not run in the
 * end-to-end environment, so its outcome (a rendition and a thumbnail, here the original itself)
 * is written with SQL. Needs a signed-in page, whose session and antiforgery cookie it uses.
 */
async function seedReadyImage(page: Page, name: string) {
  const xsrf = (await page.context().cookies()).find((c) => c.name === 'XSRF-TOKEN')?.value ?? ''
  const started = await page.request.post('/api/v1/media/uploads', {
    headers: { 'X-XSRF-TOKEN': decodeURIComponent(xsrf) },
    data: { filename: name, mimeType: 'image/png', sizeBytes: png.length },
  })
  expect(started.status()).toBe(201)
  const { asset, upload } = (await started.json()) as {
    asset: { id: string }
    upload: { url: string; headers: Record<string, string> }
  }
  const put = await page.request.put(upload.url, { headers: upload.headers, data: png })
  expect(put.ok()).toBe(true)

  const checksum = createHash('sha256').update(png).digest('hex')
  sql(`
    UPDATE media_asset SET status = 'ready', width = 1920, height = 1080, checksum_sha256 = ${literal(checksum)},
      thumbnail_key = storage_key, processed_at = now()
    WHERE id = ${literal(asset.id)};
    INSERT INTO media_rendition (organization_id, media_asset_id, profile, storage_key, checksum_sha256, size_bytes, mime_type, width, height)
    SELECT organization_id, id, 'image_1080p', storage_key, ${literal(checksum)}, size_bytes, 'image/png', 1920, 1080
    FROM media_asset WHERE id = ${literal(asset.id)};`)
  return asset.id
}

/** A portrait screen: a 1080p device turned 90°, so a landscape image gets an aspect warning. */
function seedPortraitScreen(name: string) {
  const id = seedDevice({ name, location: 'E2E', status: 'online' })
  sql(`UPDATE device SET rotation = 90 WHERE id = ${literal(id)};`)
}

/** Links visible at this width: the cards on phones, the table's name links from `md` up. */
function adLinks(page: Page, tag: string) {
  return page.getByRole('main').getByRole('link', { name: new RegExp(tag) })
}

test('an editor creates an ad, configures the image duration, previews and saves it (§19)', async ({ page }) => {
  const tag = uniqueTag()
  seedPortraitScreen(`${tag} Portrait`)
  await signIn(page, '/advertisements')
  await seedReadyImage(page, `${tag}.png`)

  await expect(page.getByRole('heading', { level: 1, name: 'Advertisements' })).toBeVisible()
  await page.getByRole('link', { name: 'New advertisement' }).click()
  await expect(page.getByRole('heading', { level: 1, name: 'New advertisement' })).toBeVisible()
  await expectNoHorizontalScroll(page)

  await page.getByLabel('Name').fill(`${tag} Summer`)
  await page.getByRole('button', { name: 'Choose media' }).click()
  const picker = page.getByRole('dialog', { name: 'Choose media' })
  await picker.getByLabel('Search media').fill(tag)
  await picker.getByRole('button', { name: new RegExp(`${tag}\\.png`) }).click()
  await expect(picker).toBeHidden()

  // The preview loads the rendition through the preview endpoint and storage, under the CSP.
  const preview = page.getByRole('img', { name: 'Image preview' })
  await expect(preview).toBeVisible()
  await expect.poll(() => preview.evaluate((img: HTMLImageElement) => img.complete && img.naturalWidth > 0)).toBe(true)

  await expect(page.getByLabel('Duration (seconds)')).toHaveValue('10')
  await page.getByLabel('Duration (seconds)').fill('20')
  await page.getByLabel('Fit').selectOption('cover')
  await page.getByLabel('Background').selectOption('custom')
  const screen = page.getByTestId('screen')
  await expect(screen).toHaveAttribute('data-fit', 'cover')
  await page.getByRole('button', { name: 'portrait' }).click()
  await expect(screen).toHaveAttribute('data-orientation', 'portrait')
  await expectNoHorizontalScroll(page)

  await page.getByRole('button', { name: 'Create advertisement' }).click()
  await expect(page).toHaveURL(/\/advertisements\/[0-9a-f-]{36}$/)
  await expect(page.getByText('Advertisement created.')).toBeVisible()
  await expect(page.getByLabel('Duration (seconds)')).toHaveValue('20')
  // The server compares the landscape image with the screens, the portrait one among them.
  await expect(page.getByRole('note').getByText(/1080x1920 \(portrait\); the media is 1920x1080 \(landscape\)/)).toBeVisible()
  await expectNoHorizontalScroll(page)

  await page.getByLabel('Duration (seconds)').fill('25')
  await page.getByRole('button', { name: 'Save' }).click()
  await expect(page.getByText('Saved.')).toBeVisible()

  await page.reload()
  await expect(page.getByLabel('Duration (seconds)')).toHaveValue('25')
  await expect(page.getByLabel('Fit')).toHaveValue('cover')

  await page.goto(`/advertisements?q=${tag}`)
  await expect(adLinks(page, tag)).toHaveCount(1)
  await expect(page.getByRole('main').getByText('25 s').filter({ visible: true })).toHaveCount(1)
  await expectNoHorizontalScroll(page)
})

test('an editor deletes an ad from its page', async ({ page }) => {
  const tag = uniqueTag()
  await signIn(page, '/advertisements')
  const mediaId = await seedReadyImage(page, `${tag}.png`)
  const created = await page.request.post('/api/v1/advertisements', {
    headers: {
      'X-XSRF-TOKEN': decodeURIComponent((await page.context().cookies()).find((c) => c.name === 'XSRF-TOKEN')?.value ?? ''),
    },
    data: { name: `${tag} Old`, mediaAssetId: mediaId, durationSeconds: 10, fit: null, backgroundColor: null, enabled: true },
  })
  expect(created.status()).toBe(201)

  await page.goto(`/advertisements?q=${tag}`)
  await adLinks(page, tag).click()
  await expect(page.getByRole('heading', { level: 1, name: `Edit ${tag} Old` })).toBeVisible()
  await expectNoHorizontalScroll(page)
  await page.getByRole('button', { name: 'Delete', exact: true }).click()
  await page.getByRole('alertdialog').getByRole('button', { name: 'Delete advertisement' }).click()

  await expect(page).toHaveURL(/\/advertisements$/)
  await page.goto(`/advertisements?q=${tag}`)
  await expect(page.getByText('No advertisements match these filters.')).toBeVisible()
  await expectNoHorizontalScroll(page)
})
