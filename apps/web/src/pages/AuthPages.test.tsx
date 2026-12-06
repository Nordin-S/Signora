import { screen } from '@testing-library/react'
import { describe, expect, it } from 'vitest'

import { renderApp, stubMe } from '@/test/render'

describe('NoAccessPage', () => {
  it('signs in again to where the person was headed', async () => {
    stubMe(null, 401)
    renderApp('/no-access?returnUrl=%2Fdevices%2Fclaim')

    expect(await screen.findByRole('heading', { level: 1, name: 'No access' })).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Sign in' })).toHaveAttribute('href', '/auth/login?returnUrl=%2Fdevices%2Fclaim&prompt=select_account')
  })

  it('signs in to the dashboard without a return URL', async () => {
    stubMe(null, 401)
    renderApp('/no-access')

    expect(await screen.findByRole('heading', { level: 1, name: 'No access' })).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Sign in' })).toHaveAttribute('href', '/auth/login?prompt=select_account')
  })

  it('hands a hostile return URL to the API as an encoded value, never as a link target', async () => {
    stubMe(null, 401)
    renderApp('/no-access?returnUrl=https%3A%2F%2Fevil.example.com%2F')

    await screen.findByRole('heading', { level: 1, name: 'No access' })
    expect(screen.getByRole('link', { name: 'Sign in' })).toHaveAttribute(
      'href',
      '/auth/login?returnUrl=https%3A%2F%2Fevil.example.com%2F&prompt=select_account',
    )
  })
})
