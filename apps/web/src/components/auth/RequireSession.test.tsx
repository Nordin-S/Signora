import { screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'

import { browser } from '@/lib/session'
import { owner, renderApp, stubMe } from '@/test/render'

describe('RequireSession', () => {
  it('sends a signed-out visitor to the login, returning to the same path and query but never the fragment', async () => {
    stubMe(null, 401)
    const navigate = vi.spyOn(browser, 'navigate').mockImplementation(() => {})

    // The fragment can carry a pairing code (D24); returnUrl is a query string, which gets logged.
    renderApp('/devices?status=offline#code=7KQ3M9XD')

    await vi.waitFor(() => expect(navigate).toHaveBeenCalledWith('/auth/login?returnUrl=%2Fdevices%3Fstatus%3Doffline'))
    expect(screen.getByRole('status')).toHaveTextContent('Redirecting to sign-in…')
    expect(screen.queryByRole('navigation')).not.toBeInTheDocument()
  })

  it('shows the app once /me answers', async () => {
    const fetchMock = stubMe(owner)

    renderApp('/media')

    expect(await screen.findByRole('heading', { level: 1, name: 'Media Library' })).toBeInTheDocument()
    expect(fetchMock.mock.calls[0]![0].url).toBe(`${location.origin}/api/v1/me`)
  })

  it('offers a retry when the API cannot be reached', async () => {
    const fetchMock = stubMe(null, 503)
    const navigate = vi.spyOn(browser, 'navigate')

    renderApp('/')

    expect(await screen.findByRole('heading', { name: 'Signora could not load your session' })).toBeInTheDocument()
    expect(navigate).not.toHaveBeenCalled()
    stubMe(owner)
    await userEvent.click(screen.getByRole('button', { name: 'Try again' }))
    expect(await screen.findByRole('heading', { level: 1, name: 'Dashboard' })).toBeInTheDocument()
    expect(fetchMock).toHaveBeenCalledTimes(1)
  })
})

describe('pages outside the session', () => {
  it('explains a denied login without calling the API', async () => {
    const fetchMock = stubMe(null, 401)

    renderApp('/no-access')

    expect(screen.getByRole('heading', { level: 1, name: 'No access' })).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Sign in' })).toHaveAttribute('href', '/auth/login?prompt=select_account')
    expect(fetchMock).not.toHaveBeenCalled()
  })

  it('confirms a logout', () => {
    stubMe(null, 401)
    renderApp('/signed-out')
    expect(screen.getByRole('heading', { level: 1, name: 'Signed out' })).toBeInTheDocument()
  })

  it('says when a sign-in did not complete', () => {
    stubMe(null, 401)
    renderApp('/signed-out?error=sign_in_failed')
    expect(screen.getByRole('heading', { level: 1, name: 'Sign-in did not complete' })).toBeInTheDocument()
  })

  it('says when sign-in is rate limited', () => {
    stubMe(null, 401)
    renderApp('/signed-out?error=rate_limited')
    expect(screen.getByRole('heading', { level: 1, name: 'Too many sign-in attempts' })).toBeInTheDocument()
  })
})
