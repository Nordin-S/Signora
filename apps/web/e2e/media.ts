import { createHash } from 'node:crypto'

import { expect, type Page } from '@playwright/test'

import { literal, sql } from './database.ts'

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
export async function seedReadyImage(page: Page, name: string) {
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
