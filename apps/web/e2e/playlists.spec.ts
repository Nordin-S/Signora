import { randomUUID } from 'node:crypto'

import { expect, type Locator, type Page } from '@playwright/test'

import { seedReadyImage } from './media.ts'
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

async function xsrf(page: Page) {
  const token = (await page.context().cookies()).find((c) => c.name === 'XSRF-TOKEN')?.value ?? ''
  return decodeURIComponent(token)
}

/** Three image ads named `<tag> A`, `B` and `C` (10 s each), from one ready image. */
async function seedAds(page: Page, tag: string) {
  const mediaId = await seedReadyImage(page, `${tag}.png`)
  const ids: string[] = []
  for (const letter of ['A', 'B', 'C']) {
    const response = await page.request.post('/api/v1/advertisements', {
      headers: { 'X-XSRF-TOKEN': await xsrf(page) },
      data: { name: `${tag} ${letter}`, mediaAssetId: mediaId, durationSeconds: 10, fit: null, backgroundColor: null, enabled: true },
    })
    expect(response.status()).toBe(201)
    ids.push(((await response.json()) as { id: string }).id)
  }
  return ids
}

async function createPlaylist(page: Page, name: string, advertisementIds: string[]) {
  const response = await page.request.post('/api/v1/playlists', {
    headers: { 'X-XSRF-TOKEN': await xsrf(page) },
    data: { name, items: advertisementIds.map((advertisementId) => ({ advertisementId, durationSecondsOverride: null })) },
  })
  expect(response.status()).toBe(201)
  return { detail: (await response.json()) as { id: string; items: { id: string }[] }, etag: response.headers().etag }
}

function itemRows(page: Page) {
  return page.getByRole('list', { name: 'Playlist items' }).getByRole('listitem')
}

/** The ads in the order the list shows them, by the letter that ends their name. */
async function expectOrder(page: Page, tag: string, letters: string[]) {
  await expect(itemRows(page)).toHaveText(letters.map((l) => new RegExp(`${tag} ${l}`)))
}

function handle(row: Locator) {
  return row.getByRole('button', { name: /^Drag item/ })
}

test('an editor builds a playlist: add, reorder by buttons, keyboard and pointer, override, preview, save (§19)', async ({ page }) => {
  const tag = uniqueTag()
  await signIn(page, '/advertisements')
  await seedAds(page, tag)

  await page.goto('/playlists')
  await expect(page.getByRole('heading', { level: 1, name: 'Playlists' })).toBeVisible()
  await expectNoHorizontalScroll(page)
  await page.getByRole('link', { name: 'New playlist' }).click()
  await expect(page.getByRole('heading', { level: 1, name: 'New playlist' })).toBeVisible()
  await expectNoHorizontalScroll(page)

  await page.getByLabel('Name').fill(`${tag} Reception`)
  await page.getByRole('button', { name: 'Add advertisements' }).click()
  const picker = page.getByRole('dialog', { name: 'Add advertisements' })
  await picker.getByLabel('Search advertisements').fill(tag)
  for (const letter of ['A', 'B', 'C']) {
    await picker.getByRole('button', { name: new RegExp(`${tag} ${letter}`) }).click()
    await expect(picker.getByText(`Added ${tag} ${letter}.`)).toBeVisible()
  }
  await picker.getByRole('button', { name: 'Done' }).click()
  await expect(picker).toBeHidden()
  await expectOrder(page, tag, ['A', 'B', 'C'])
  await expect(page.getByTestId('playlist-total')).toHaveText('3 items · loop 0:30')
  await expectNoHorizontalScroll(page)

  // Duration override of the second item: 10 s becomes 25 s.
  await itemRows(page).nth(1).getByLabel(/Duration/).fill('25')
  await expect(page.getByTestId('playlist-total')).toHaveText('3 items · loop 0:45')

  // Buttons: C moves up; the focus stays with the moved item's button.
  await itemRows(page).nth(2).getByRole('button', { name: 'Move item 3 up' }).click()
  await expectOrder(page, tag, ['A', 'C', 'B'])
  await expect(itemRows(page).nth(1).getByRole('button', { name: 'Move item 2 up' })).toBeFocused()
  await expect(itemRows(page).nth(0).getByRole('button', { name: 'Move item 1 up' })).toBeDisabled()

  // Keyboard: pick up the first item with Space, move it down one place, drop it.
  // The rows a drag passes over must be on screen for dnd-kit's keyboard sensor, which a phone's short viewport may not show.
  await itemRows(page).nth(0).evaluate((row) => row.scrollIntoView({ block: 'start' }))
  await handle(itemRows(page).nth(0)).focus()
  await page.keyboard.press('Space')
  // dnd-kit measures the rows after pick-up; an arrow key before that finds nothing to move over.
  await expect(page.locator('[id^="DndLiveRegion"]')).toContainText(/was moved over droppable area/)
  await page.waitForTimeout(250)
  await page.keyboard.press('ArrowDown')
  // dnd-kit announces the item it is over once it has measured the new position; dropping earlier (or
  // while still over itself) changes nothing.
  await expect(page.locator('[id^="DndLiveRegion"]')).toContainText(/(item-\d+) was moved over droppable area (?!\1\b)/)
  await page.keyboard.press('Space')
  await expectOrder(page, tag, ['C', 'A', 'B'])

  // Pointer: drag the second item above the first.
  const from = await handle(itemRows(page).nth(1)).boundingBox()
  const to = await handle(itemRows(page).nth(0)).boundingBox()
  if (!from || !to) throw new Error('no handles')
  await page.mouse.move(from.x + from.width / 2, from.y + from.height / 2)
  await page.mouse.down()
  await page.mouse.move(from.x + from.width / 2, from.y + from.height / 2 - 12, { steps: 4 })
  await page.mouse.move(to.x + to.width / 2, to.y + to.height / 2 - 10, { steps: 12 })
  await page.mouse.up()
  await expectOrder(page, tag, ['A', 'C', 'B'])
  await expectNoHorizontalScroll(page)

  // The preview plays the first item from the rendition, and steps through the list.
  const preview = page.getByRole('img', { name: 'Image preview' })
  await expect(preview).toBeVisible()
  await expect.poll(() => preview.evaluate((img: HTMLImageElement) => img.complete && img.naturalWidth > 0)).toBe(true)
  const nowPlaying = page.getByTestId('now-playing')
  await expect(nowPlaying).toContainText(`Item 1 of 3: ${tag} A`)
  await page.getByRole('button', { name: 'Next item' }).click()
  await expect(nowPlaying).toContainText(`Item 2 of 3: ${tag} C`)
  await page.getByRole('button', { name: 'Play', exact: true }).click()
  await expect(nowPlaying).not.toContainText('0:00 of 0:10 · loop 0:10')
  await page.getByRole('button', { name: 'Pause' }).click()

  await page.getByRole('button', { name: 'Create playlist' }).click()
  await expect(page).toHaveURL(/\/playlists\/[0-9a-f-]{36}$/)
  await expect(page.getByText('Playlist created.')).toBeVisible()
  await expectOrder(page, tag, ['A', 'C', 'B'])
  await expect(page.getByTestId('playlist-total')).toHaveText('3 items · loop 0:45')
  await expectNoHorizontalScroll(page)

  // Rename and save again, now a PUT with If-Match; it survives a reload.
  await itemRows(page).nth(0).getByLabel(/Duration/).fill('12')
  await page.getByLabel('Name').fill(`${tag} Lobby`)
  await page.getByRole('button', { name: 'Save' }).click()
  await expect(page.getByText('Saved.')).toBeVisible()
  await page.reload()
  await expect(page.getByLabel('Name')).toHaveValue(`${tag} Lobby`)
  await expectOrder(page, tag, ['A', 'C', 'B'])
  await expect(itemRows(page).nth(0).getByLabel(/Duration/)).toHaveValue('12')
  await expect(itemRows(page).nth(2).getByLabel(/Duration/)).toHaveValue('25')
  await expect(page.getByTestId('playlist-total')).toHaveText('3 items · loop 0:47')

  await page.goto('/playlists')
  await expect(page.getByRole('main').getByRole('link', { name: `${tag} Lobby` }).filter({ visible: true })).toHaveCount(1)
  await expectNoHorizontalScroll(page)
})

test('a save over someone else\'s change shows "changed by someone else" and keeps the list', async ({ page }) => {
  const tag = uniqueTag()
  await signIn(page, '/advertisements')
  const [a, b, c] = await seedAds(page, tag)
  const { detail, etag } = await createPlaylist(page, `${tag} Shared`, [a, b])

  await page.goto(`/playlists/${detail.id}`)
  await expectOrder(page, tag, ['A', 'B'])
  await itemRows(page).nth(1).getByRole('button', { name: 'Move item 2 up' }).click()
  await expectOrder(page, tag, ['B', 'A'])

  // Someone else saves first.
  const other = await page.request.put(`/api/v1/playlists/${detail.id}`, {
    headers: { 'X-XSRF-TOKEN': await xsrf(page), 'If-Match': etag },
    data: { name: `${tag} Shared`, items: [{ advertisementId: c, durationSecondsOverride: null }] },
  })
  expect(other.status()).toBe(200)

  await page.getByRole('button', { name: 'Save' }).click()
  const alert = page.getByRole('alert')
  await expect(alert).toContainText('Someone else changed this playlist')
  await expectOrder(page, tag, ['B', 'A'])
  await expect(page.getByRole('button', { name: 'Save' })).toBeDisabled()
  await expectNoHorizontalScroll(page)

  await alert.getByRole('button', { name: 'Discard my changes and load the latest version' }).click()
  await expectOrder(page, tag, ['C'])
  await expect(page.getByRole('alert')).toHaveCount(0)
})

test('deleting a playlist: confirmed from the list, blocked with the campaigns when one uses it', async ({ page }) => {
  const tag = uniqueTag()
  await signIn(page, '/advertisements')
  const [a] = await seedAds(page, tag)
  const free = await createPlaylist(page, `${tag} Free`, [a])
  const used = await createPlaylist(page, `${tag} Used`, [a])
  const response = await page.request.post('/api/v1/campaigns', {
    headers: { 'X-XSRF-TOKEN': await xsrf(page) },
    data: { name: `${tag} Campaign`, playlistId: used.detail.id, deviceIds: [] },
  })
  expect(response.status()).toBe(201)

  await page.goto('/playlists')
  await expectNoHorizontalScroll(page)
  // Cards on phones, a table from md up: one of the two delete buttons is visible.
  const deleteButton = (name: string) => page.getByRole('button', { name: `Delete ${name}` }).filter({ visible: true })

  await deleteButton(`${tag} Used`).click()
  await page.getByRole('alertdialog').getByRole('button', { name: 'Delete playlist' }).click()
  const blocked = page.getByRole('alertdialog')
  await expect(blocked.getByText(/used by 1 campaign/)).toBeVisible()
  await expect(blocked.getByRole('list', { name: 'Campaigns that use this playlist' })).toContainText(`${tag} Campaign`)
  await expect(blocked.getByRole('button', { name: 'Delete playlist' })).toBeDisabled()
  await expectNoHorizontalScroll(page)
  await blocked.getByRole('button', { name: 'Cancel' }).click()

  await deleteButton(`${tag} Free`).click()
  await page.getByRole('alertdialog').getByRole('button', { name: 'Delete playlist' }).click()
  await expect(page.getByRole('main').getByRole('link', { name: `${tag} Free` })).toHaveCount(0)
  await expect(page.getByRole('main').getByRole('link', { name: `${tag} Used` }).filter({ visible: true })).toHaveCount(1)
  expect((await page.request.get(`/api/v1/playlists/${free.detail.id}`)).status()).toBe(404)
})
