import { createHash, randomUUID } from 'node:crypto'

import { expect, type Page } from '@playwright/test'

import { literal, sql } from './database.ts'
import { expectNoHorizontalScroll, signInAtIdp, test } from './support.ts'

/** A 1×1 PNG: small, and a real image the browser decodes. */
const png = Buffer.from(
  'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFBQIAX8jx0gAAAABJRU5ErkJggg==',
  'base64',
)

/** A ready 1920×1080 image, as the media pipeline would leave it (see advertisements.spec.ts). */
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

test('the owner picks and removes the fallback image', async ({ page }) => {
  const tag = `${test.info().project.name}-${randomUUID().slice(0, 8)}`
  await page.goto('/settings')
  await signInAtIdp(page)
  await expect(page.getByRole('navigation', { name: 'Main' })).toBeVisible()
  await seedReadyImage(page, `${tag}.png`)

  // Both projects share the organization and may save at the same moment: a lost race reloads
  // the page and tries again.
  await expect(async () => {
    await page.goto('/settings')
    await expect(page.getByRole('heading', { level: 1, name: 'Settings' })).toBeVisible()
    await expectNoHorizontalScroll(page)

    await page.getByRole('button', { name: /^(Choose|Change) image$/ }).click()
    const picker = page.getByRole('dialog', { name: 'Choose media' })
    await picker.getByLabel('Search media').fill(tag)
    await picker.getByRole('button', { name: new RegExp(`${tag}\\.png`) }).click()
    await expect(picker).toBeHidden()
    await expect(page.getByRole('main').getByText(`${tag}.png`)).toBeVisible()
    await page.getByRole('button', { name: 'Save' }).click()
    await expect(page.getByText('Saved.')).toBeVisible({ timeout: 3000 })
  }).toPass()
  await expectNoHorizontalScroll(page)

  await expect(async () => {
    await page.goto('/settings')
    // The other project may have removed it already.
    const remove = page.getByRole('button', { name: 'Remove fallback' })
    await expect(remove.or(page.getByText('No fallback image.'))).toBeVisible()
    if (await remove.isVisible()) await remove.click()
    await expect(page.getByText('No fallback image.')).toBeVisible()
    await page.getByRole('button', { name: 'Save' }).click()
    await expect(page.getByText('Saved.')).toBeVisible({ timeout: 3000 })
  }).toPass()
})
