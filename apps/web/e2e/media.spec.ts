import { execFileSync } from 'node:child_process'
import { randomUUID } from 'node:crypto'
import { mkdirSync } from 'node:fs'
import { join } from 'node:path'

import { expect, type Locator, type Page } from '@playwright/test'

import { seedMember } from './database.ts'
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

/**
 * A small PNG and a 1 s H.264 MP4, made with ffmpeg (which the worker needs anyway) rather than
 * committed. Named after `tag`, so the library search finds this test's assets only.
 */
function makeFixtures(tag: string) {
  const dir = test.info().outputPath('fixtures')
  mkdirSync(dir, { recursive: true })
  const image = join(dir, `${tag} poster.png`)
  const video = join(dir, `${tag} clip.mp4`)
  const ffmpeg = (args: string[]) => execFileSync('ffmpeg', ['-hide_banner', '-loglevel', 'error', '-y', ...args])
  ffmpeg(['-f', 'lavfi', '-i', 'color=c=0x3366cc:s=640x360', '-frames:v', '1', image])
  ffmpeg([
    '-f', 'lavfi', '-i', 'testsrc2=duration=1:size=640x360:rate=30',
    '-c:v', 'libx264', '-pix_fmt', 'yuv420p', '-movflags', '+faststart', video,
  ])
  return { image, video }
}

/** Asset links visible at this width: the cards on phones, the table's name links from `md` up. */
function assetLinks(page: Page, tag: string) {
  return page.getByRole('main').getByRole('link', { name: new RegExp(tag) }).filter({ visible: true })
}

/** Resolves once the image has been fetched and decoded (through the presigned redirect). */
async function expectLoaded(image: Locator) {
  await expect.poll(() => image.evaluate((img: HTMLImageElement) => img.complete && img.naturalWidth > 0)).toBe(true)
}

test('an owner uploads an image and a video, sees them processed, renames and deletes', async ({ page }) => {
  // Two uploads and a transcode by the real worker (playwright.config.ts).
  test.setTimeout(180_000)
  const tag = uniqueTag()
  const files = makeFixtures(tag)

  await signIn(page, `/media?q=${tag}`)
  await expect(page.getByRole('heading', { level: 1, name: 'Media Library' })).toBeVisible()
  await expectNoHorizontalScroll(page)

  // Straight to the dev bucket with the presigned PUT (CORS from s3-init), then `complete`.
  await page.getByLabel('Upload media').setInputFiles([files.image, files.video])

  const uploads = page.getByRole('region', { name: 'Uploads' })
  for (const name of [`${tag} poster.png`, `${tag} clip.mp4`]) {
    const row = uploads.getByRole('listitem', { name })
    await expect(row.locator('[data-status=ready]')).toBeVisible({ timeout: 120_000 })
  }
  await expectNoHorizontalScroll(page)

  // The library lists both, with thumbnails from the worker.
  await expect(assetLinks(page, tag)).toHaveCount(2)
  const thumbnails = page.getByRole('main').locator('img:visible')
  await expect(thumbnails).toHaveCount(2)
  for (const thumbnail of await thumbnails.all()) await expectLoaded(thumbnail)

  await page.getByLabel('Kind').selectOption('video')
  // Assert by name first: `toContainText` on `assetLinks(page, tag)` would throw (strict mode, no retry)
  // if the list still holds both assets for a moment while the filter refreshes.
  await expect(assetLinks(page, `${tag} poster`)).toHaveCount(0)
  await expect(assetLinks(page, `${tag} clip.mp4`)).toHaveCount(1)
  await expect(assetLinks(page, tag)).toHaveCount(1)
  await page.getByLabel('Kind').selectOption('')

  // The image: preview of its rendition, then a rename.
  await assetLinks(page, `${tag} poster`).click()
  await expect(page.getByRole('heading', { level: 1, name: `${tag} poster.png` })).toBeVisible()
  await expectLoaded(page.getByRole('img', { name: `Preview of ${tag} poster.png` }))
  await expect(page.getByRole('region', { name: 'Renditions' })).toContainText('Image 1080p')
  await expectNoHorizontalScroll(page)

  await page.getByLabel('Name').fill(`${tag} renamed poster`)
  await page.getByRole('button', { name: 'Rename' }).click()
  await expect(page.getByRole('heading', { level: 1, name: `${tag} renamed poster` })).toBeVisible()

  // The video: its H.264 rendition, then a delete. Playwright's Chromium has no H.264 decoder, so
  // the test checks what the <video> gets: the preview redirect to the rendition in storage.
  await page.goBack()
  await assetLinks(page, `${tag} clip`).click()
  await expect(page.getByRole('heading', { level: 1, name: `${tag} clip.mp4` })).toBeVisible()
  await expect(page.getByRole('region', { name: 'Renditions' })).toContainText('H.264 1080p30')
  const video = page.getByRole('region', { name: 'Preview' }).locator('video')
  const src = await video.getAttribute('src')
  expect(src).toMatch(/^\/api\/v1\/media\/[0-9a-f-]+\/preview$/)
  const rendition = await page.request.get(src!)
  expect(rendition.status()).toBe(200)
  expect(rendition.headers()['content-type']).toBe('video/mp4')
  await expectNoHorizontalScroll(page)

  await page.getByRole('button', { name: 'Delete' }).click()
  await page.getByRole('button', { name: 'Delete media' }).click()
  await expect(page).toHaveURL(/\/media$/)
  // The deleted video leaves the upload list too; the poster stays there, ready.
  await expect(uploads.getByRole('listitem', { name: `${tag} clip.mp4` })).toHaveCount(0)
  await expect(uploads.getByRole('listitem', { name: `${tag} poster.png` }).locator('[data-status=ready]')).toBeVisible()
  await page.getByLabel('Search').fill(tag)
  // Wait for the refreshed list by the renamed link, then check nothing else matches. A bare
  // `toContainText` would throw on a still-stale list that shows both links (#253).
  await expect(assetLinks(page, `${tag} renamed poster`)).toHaveCount(1)
  await expect(assetLinks(page, tag)).toHaveCount(1)
})

test('a Viewer sees the library read-only', async ({ page }) => {
  const tag = uniqueTag()
  const email = `viewer-${tag}@example.com`
  seedMember(email, 'viewer')

  await signIn(page, '/media', { subject: `viewer-${tag}`, email })

  await expect(page.getByRole('heading', { level: 1, name: 'Media Library' })).toBeVisible()
  await expect(page.getByLabel('Search')).toBeVisible()
  await expect(page.getByLabel('Upload media')).toHaveCount(0)
  await expectNoHorizontalScroll(page)
})
