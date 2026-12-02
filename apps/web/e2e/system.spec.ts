import { createHash, randomBytes, randomUUID } from 'node:crypto'

import { expect, type Page } from '@playwright/test'

import { literal, seedMember, sql } from './database.ts'
import { expectNoHorizontalScroll, signInAtIdp, test } from './support.ts'

/** Unique per test and project, so both projects (and a retry) share the database without clashing. */
function uniqueTag() {
  return `${test.info().project.name}-${randomUUID().slice(0, 8)}`
}

/** A member who is also a platform admin (api-spec.md §3). Set before the first sign-in: the flag is cached per session. */
function seedPlatformAdmin(email: string) {
  seedMember(email, 'administrator')
  sql(`UPDATE app_user SET is_platform_admin = true WHERE lower(email) = lower(${literal(email)});`)
}

/** A release the release machine could have built: the bundle's bytes and its `release.json`. */
function buildRelease(version: string) {
  const bundle = randomBytes(2048)
  const manifest = {
    version,
    sha256: createHash('sha256').update(bundle).digest('hex'),
    sizeBytes: bundle.length,
    signature: randomBytes(64).toString('base64'),
    signingKeyId: 'e2e-key',
    notes: `Built by the e2e test <b>${version}</b>`,
  }
  return { bundle, manifest }
}

/** A version no other test uses: the project picks the minor, the run the patch. */
function uniqueVersion() {
  const minor = test.info().project.name === 'phone' ? 1 : 2
  return `99.${minor}.${Math.floor(Math.random() * 1_000_000)}`
}

function isMobileProject(_page: Page) {
  return test.info().project.name === 'phone'
}

async function signIn(page: Page, path: string, as: { subject: string; email: string }) {
  await page.goto(path)
  await signInAtIdp(page, as)
  await expect(page.getByRole('navigation', { name: 'Main' })).toBeVisible()
}

async function addFiles(page: Page, manifest: object, bundle: Buffer) {
  await page.getByLabel('release.json').setInputFiles({
    name: 'release.json',
    mimeType: 'application/json',
    buffer: Buffer.from(JSON.stringify(manifest)),
  })
  await page.getByLabel('Bundle (.tar.zst)').setInputFiles({ name: 'bundle.tar.zst', mimeType: 'application/zstd', buffer: bundle })
}

test('a platform admin uploads and publishes a release', async ({ page }) => {
  const tag = uniqueTag()
  const email = `platform-${tag}@example.com`
  seedPlatformAdmin(email)
  const { bundle, manifest } = buildRelease(uniqueVersion())

  await signIn(page, '/', { subject: `platform-${tag}`, email })
  await expectNoHorizontalScroll(page)

  // The entry is in the sidebar on desktop and behind More on the phone.
  if (test.info().project.name === 'phone') {
    await page.getByRole('navigation', { name: 'Main' }).getByRole('button', { name: 'More' }).click()
    await page.getByRole('dialog', { name: 'More' }).getByRole('link', { name: 'System' }).click()
  } else {
    await page.getByRole('navigation', { name: 'Main' }).getByRole('link', { name: 'System' }).click()
  }
  await expect(page.getByRole('heading', { level: 1, name: 'System' })).toBeVisible()
  await expectNoHorizontalScroll(page)

  // A mismatching bundle is refused before anything is sent.
  await addFiles(page, { ...manifest, sha256: '0'.repeat(64) }, bundle)
  await expect(page.getByRole('alert')).toContainText('does not match the SHA-256')
  await expect(page.getByRole('button', { name: 'Upload release' })).toBeDisabled()
  await expectNoHorizontalScroll(page)

  await addFiles(page, manifest, bundle)
  await expect(page.getByText('the bundle matches release.json')).toBeVisible()
  await page.getByRole('button', { name: 'Upload release' }).click()
  await expect(page.getByText(`Version ${manifest.version} is uploaded`)).toBeVisible()
  await expectNoHorizontalScroll(page)

  // Notes are text, not markup.
  const main = page.getByRole('main')
  await expect(main.getByText(manifest.notes).locator('visible=true')).toBeVisible()
  await page.getByRole('button', { name: `Publish ${manifest.version}` }).click()
  const dialog = page.getByRole('alertdialog')
  await expect(dialog).toBeVisible()
  await dialog.getByRole('button', { name: 'Publish release' }).click()
  await expect(dialog).toBeHidden()
  // Visible at this width: the card on phones, the table row from md up. The other project may
  // publish its own release right after, which retires this one.
  const row = isMobileProject(page)
    ? main.getByRole('listitem', { name: `Release ${manifest.version}` })
    : main.getByRole('row', { name: new RegExp(manifest.version.replaceAll('.', '\\.')) })
  await expect(row.getByText(/^(Current|Retired)$/)).toBeVisible()
  await expect(page.getByRole('button', { name: `Publish ${manifest.version}` })).toHaveCount(0)
  await expectNoHorizontalScroll(page)
})

test('a member who is not a platform admin sees no System entry and gets the 403 state', async ({ page }) => {
  const tag = uniqueTag()
  const email = `admin-${tag}@example.com`
  seedMember(email, 'administrator')

  await signIn(page, '/', { subject: `admin-${tag}`, email })
  if (test.info().project.name === 'phone') {
    await page.getByRole('navigation', { name: 'Main' }).getByRole('button', { name: 'More' }).click()
    await expect(page.getByRole('dialog', { name: 'More' }).getByRole('link', { name: 'Settings' })).toBeVisible()
  }
  await expect(page.getByRole('link', { name: 'System' })).toHaveCount(0)

  await page.goto('/system')
  await expect(page.getByText('You do not have access to this page.')).toBeVisible()
  await expect(page.getByText('Add release')).toHaveCount(0)
  await expectNoHorizontalScroll(page)
})

test('an unpublished release is deleted and the same version is added again', async ({ page }) => {
  const tag = uniqueTag()
  const email = `platform-${tag}@example.com`
  seedPlatformAdmin(email)
  const { bundle, manifest } = buildRelease(uniqueVersion())

  await signIn(page, '/system', { subject: `platform-${tag}`, email })
  await expect(page.getByRole('heading', { level: 1, name: 'System' })).toBeVisible()
  await addFiles(page, manifest, bundle)
  await expect(page.getByText('the bundle matches release.json')).toBeVisible()
  await page.getByRole('button', { name: 'Upload release' }).click()
  await expect(page.getByText(`Version ${manifest.version} is uploaded`)).toBeVisible()

  const main = page.getByRole('main')
  const row = isMobileProject(page)
    ? main.getByRole('listitem', { name: `Release ${manifest.version}` })
    : main.getByRole('row', { name: new RegExp(manifest.version.replaceAll('.', '\\.')) })
  await expect(row).toBeVisible()
  await row.getByRole('button', { name: `Delete ${manifest.version}` }).click()
  const dialog = page.getByRole('alertdialog')
  await expect(dialog).toBeVisible()
  await expectNoHorizontalScroll(page)
  await dialog.getByRole('button', { name: 'Delete release' }).click()
  await expect(dialog).toBeHidden()
  await expect(row).toHaveCount(0)

  // The version is free again.
  await addFiles(page, manifest, bundle)
  await expect(page.getByText('the bundle matches release.json')).toBeVisible()
  await page.getByRole('button', { name: 'Upload release' }).click()
  await expect(page.getByText(`Version ${manifest.version} is uploaded`)).toBeVisible()
  await expect(row).toBeVisible()
  await expectNoHorizontalScroll(page)
})
