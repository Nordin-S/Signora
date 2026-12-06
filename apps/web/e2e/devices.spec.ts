import { randomUUID } from 'node:crypto'

import { expect, type Page } from '@playwright/test'

import { literal, seedDevice, seedMember, sql } from './database.ts'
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

/** Device links visible at this width: the cards on phones, the table's name links from `md` up. */
function deviceLinks(page: Page, tag: string) {
  return page.getByRole('main').getByRole('link', { name: new RegExp(tag) })
}

/** Status badges visible at this width (the list renders cards or a table, not both). */
function statusBadges(page: Page, label: string) {
  return page.getByRole('main').locator('[data-slot=badge]:visible').filter({ hasText: label })
}

test('the list shows every status and filters by search, status and location', async ({ page }) => {
  const tag = uniqueTag()
  const location = `Site ${tag}`
  for (const status of ['pending', 'online', 'offline', 'degraded', 'revoked'] as const) {
    seedDevice({ name: `${tag} ${status}`, location: status === 'online' ? location : `Other ${tag}`, status })
  }

  await signIn(page, `/devices?q=${tag}`)

  await expect(page.getByRole('heading', { level: 1, name: 'Devices' })).toBeVisible()
  // Revoked devices are left out unless asked for (api-spec.md §4.2).
  await expect(deviceLinks(page, tag)).toHaveCount(4)
  for (const label of ['Pending', 'Online', 'Offline', 'Degraded']) {
    await expect(statusBadges(page, label)).toHaveCount(1)
  }
  await expectNoHorizontalScroll(page)

  await page.getByLabel('Status').selectOption('revoked')
  await expect(deviceLinks(page, tag)).toHaveCount(1)
  await expect(deviceLinks(page, tag)).toContainText(`${tag} revoked`)
  await expect(statusBadges(page, 'Revoked')).toHaveCount(1)

  await page.getByLabel('Status').selectOption('')
  await page.getByLabel('Location').fill(location)
  await expect(deviceLinks(page, tag)).toHaveCount(1)
  await expect(deviceLinks(page, tag)).toContainText(`${tag} online`)
  expect(new URL(page.url()).searchParams.get('location')).toBe(location)
  await expectNoHorizontalScroll(page)
})

test('the detail shows what a device reported, its text as text (DEV-3)', async ({ page }) => {
  const tag = uniqueTag()
  const markup = '<img src=x onerror="document.title=1">'
  const id = seedDevice({
    name: `${tag} Entrance`,
    location: 'Stockholm Office',
    status: 'online',
    inventory: {
      model: 'Raspberry Pi 4 Model B Rev 1.5',
      os: 'Debian GNU/Linux 13',
      kernel: '6.12.25',
      network: [{ name: 'wlan0', ipv4: ['192.168.1.20'], wifiSsid: markup, signalDbm: -52 }],
      edid: { manufacturer: markup, model: 'LS27', serial: null, preferredMode: '3840x2160@30' },
    },
  })

  await signIn(page, `/devices/${id}`)

  await expect(page.getByRole('heading', { level: 1, name: `${tag} Entrance` })).toBeVisible()
  const inventory = page.getByRole('region', { name: 'Inventory' })
  await expect(inventory.getByText('Raspberry Pi 4 Model B Rev 1.5')).toBeVisible()
  await expect(inventory.getByText(`Wi-Fi “${markup}”`, { exact: false })).toBeVisible()
  await expect(inventory.locator('img')).toHaveCount(0)
  await expect(page.getByRole('region', { name: 'Health' }).getByText('12.0 GB free of 27.0 GB')).toBeVisible()
  await expect(page.getByRole('region', { name: 'Display' }).getByText('3840 × 2160 @ 30 Hz')).toBeVisible()
  await expect(page.getByText('Not seen yet')).toHaveCount(0)
  await expectNoHorizontalScroll(page)
})

test('an owner creates a pending device and edits it', async ({ page }) => {
  const tag = uniqueTag()
  await signIn(page, '/devices')
  await expect(page.getByRole('heading', { level: 1, name: 'Devices' })).toBeVisible()
  await expectNoHorizontalScroll(page)

  await page.getByRole('main').getByRole('link', { name: 'New device' }).click()
  await expect(page.getByRole('heading', { level: 1, name: 'New device' })).toBeVisible()
  await expectNoHorizontalScroll(page)
  await page.getByLabel('Name').fill(`${tag} Lobby`)
  await page.getByLabel('Location').fill('Gothenburg')
  await page.getByRole('button', { name: 'Create device' }).click()

  await expect(page.getByRole('heading', { level: 1, name: `${tag} Lobby` })).toBeVisible()
  await expect(statusBadges(page, 'Pending').first()).toBeVisible()
  await expect(page.getByText('Not seen yet')).toBeVisible()
  await expectNoHorizontalScroll(page)

  await page.getByRole('link', { name: 'Edit' }).click()
  await expect(page.getByRole('heading', { level: 1, name: `Edit ${tag} Lobby` })).toBeVisible()
  await expectNoHorizontalScroll(page)
  await page.getByLabel('Name').fill(`${tag} Lobby West`)
  await page.getByLabel('Rotation').selectOption('90')
  await page.getByLabel('Default fit').selectOption('cover')
  await page.getByRole('button', { name: 'Save' }).click()

  await expect(page.getByRole('heading', { level: 1, name: `${tag} Lobby West` })).toBeVisible()
  const display = page.getByRole('region', { name: 'Display' })
  await expect(display.getByText('90°')).toBeVisible()
  await expect(display.getByText('Cover')).toBeVisible()
  await expectNoHorizontalScroll(page)

  await page.getByRole('link', { name: 'Devices', exact: true }).first().click()
  await page.getByLabel('Search').fill(tag)
  await expect(deviceLinks(page, tag)).toHaveCount(1)
  await expectNoHorizontalScroll(page)
})

test('a viewer sees devices without create or edit controls', async ({ page }) => {
  const tag = uniqueTag()
  const id = seedDevice({ name: `${tag} Viewer TV`, location: 'Malmö', status: 'offline' })
  const email = `viewer-${tag}@example.com`
  seedMember(email, 'viewer')

  await signIn(page, `/devices?q=${tag}`, { subject: `viewer-${tag}`, email })

  await expect(deviceLinks(page, tag)).toHaveCount(1)
  await expect(page.getByRole('link', { name: 'New device' })).toHaveCount(0)
  await expectNoHorizontalScroll(page)

  await deviceLinks(page, tag).click()
  await expect(page).toHaveURL(`/devices/${id}`)
  await expect(page.getByRole('heading', { level: 1, name: `${tag} Viewer TV` })).toBeVisible()
  await expect(page.getByRole('link', { name: 'Edit' })).toHaveCount(0)
  await expectNoHorizontalScroll(page)
})

test('the list flags a device whose player update failed, and the detail says which version', async ({ page }) => {
  const tag = uniqueTag()
  const id = seedDevice({ name: `${tag} Failed update`, location: 'Lund', status: 'online' })
  sql(`UPDATE device_state SET update_state = ${literal(JSON.stringify({ pendingVersion: null, failedVersion: '9.9.9', failedAt: '2026-12-01T09:00:00Z' }))}::jsonb WHERE device_id = ${literal(id)};`)

  await signIn(page, `/devices?q=${tag}`)

  await expect(deviceLinks(page, tag)).toHaveCount(1)
  await expect(statusBadges(page, 'Update failed')).toHaveCount(1)
  await expectNoHorizontalScroll(page)

  await deviceLinks(page, tag).click()
  // The detail has replaced the list first: until then the list's "Update failed" badge is still in the DOM,
  // and a getByText on both would throw a strict-mode violation without retrying.
  await expect(page.getByRole('heading', { level: 1, name: `${tag} Failed update` })).toBeVisible()
  await expect(page.getByText('Update failed', { exact: true })).toBeVisible()
  await expect(page.getByText(/^9\.9\.9/)).toBeVisible()
  await expectNoHorizontalScroll(page)
})

test('an administrator reboots a device and requests its logs; both wait as pending', async ({ page }) => {
  const tag = uniqueTag()
  const id = seedDevice({ name: `${tag} Lobby`, location: 'Stockholm Office', status: 'online' })

  await signIn(page, `/devices/${id}`)

  const commands = page.getByRole('region', { name: 'Commands' })
  await expect(commands.getByText('No commands have been sent to this device.')).toBeVisible()
  await expectNoHorizontalScroll(page)

  await commands.getByRole('button', { name: 'Reboot' }).click()
  await page.getByRole('alertdialog').getByRole('button', { name: 'Reboot device' }).click()
  await expect(page.getByRole('alertdialog')).toBeHidden()
  const list = commands.getByRole('list', { name: 'Recent commands' })
  await expect(list.getByRole('listitem')).toHaveCount(1)
  await expect(list.getByText('Pending')).toBeVisible()

  await commands.getByRole('button', { name: 'Request logs' }).click()
  await page.getByLabel(/Hours of logs/).fill('12')
  await page.getByRole('alertdialog').getByRole('button', { name: 'Request logs' }).click()
  await expect(page.getByRole('alertdialog')).toBeHidden()
  await expect(list.getByRole('listitem')).toHaveCount(2)
  await expect(list.getByText('Request logs, last 12 h')).toBeVisible()
  await expect(list.getByText('Pending')).toHaveCount(2)
  await expectNoHorizontalScroll(page)
})

test('a revoked device offers no commands', async ({ page }) => {
  const tag = uniqueTag()
  const id = seedDevice({ name: `${tag} Retired`, location: 'Stockholm Office', status: 'revoked' })

  await signIn(page, `/devices/${id}`)

  const commands = page.getByRole('region', { name: 'Commands' })
  // Loaded: the list has answered and the signed-in user is known (the heading shows after /me).
  await expect(commands.getByText('No commands have been sent to this device.')).toBeVisible()
  await expect(page.getByRole('link', { name: 'Edit' })).toBeVisible()
  await expect(commands.getByRole('button')).toHaveCount(0)
  await expectNoHorizontalScroll(page)

  // The same administrator does get the buttons on an active device.
  const activeId = seedDevice({ name: `${tag} Active`, location: 'Stockholm Office', status: 'online' })
  await page.goto(`/devices/${activeId}`)
  await expect(page.getByRole('region', { name: 'Commands' }).getByRole('button', { name: 'Reboot' })).toBeVisible()
})
