import { expect, test as setup } from '@playwright/test'

import { signInAtIdp } from './support.ts'

setup('the bootstrap owner signs in for the first time', async ({ page }) => {
  await page.goto('/')
  await signInAtIdp(page)
  await expect(page.getByRole('heading', { level: 1, name: 'Dashboard' })).toBeVisible()
})
