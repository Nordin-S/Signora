import { cleanup, fireEvent, screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'

import { navItems } from '@/app/navigation'
import { owner, renderApp, stubMe } from '@/test/render'

/** Signed in; resolves once the shell is on screen. */
async function renderAt(path: string) {
  const router = renderApp(path)
  await screen.findAllByRole('navigation', { name: 'Main' })
  return router
}

// jsdom ignores media queries, so both navigations are in the DOM: [sidebar, bottom bar].
function navs() {
  const [sidebar, bottomBar] = screen.getAllByRole('navigation', { name: 'Main' })
  return { sidebar, bottomBar }
}

describe('AppShell', () => {
  it('lists every section in the sidebar', async () => {
    await renderAt('/')
    const links = within(navs().sidebar).getAllByRole('link')
    expect(links.map((link) => link.textContent)).toEqual(navItems.filter((i) => !i.platformOnly).map((item) => item.label))
  })

  it('shows phone-primary sections in the bottom bar and the rest behind More', async () => {
    await renderAt('/')
    const { bottomBar } = navs()
    const tabs = within(bottomBar).getAllByRole('link').map((link) => link.textContent)
    expect(tabs).toEqual(navItems.filter((i) => i.phonePrimary).map((i) => i.shortLabel ?? i.label))

    await userEvent.click(within(bottomBar).getByRole('button', { name: 'More' }))
    const sheet = await screen.findByRole('dialog', { name: 'More' })
    const more = within(sheet).getAllByRole('link').map((link) => link.textContent)
    expect(more).toEqual(navItems.filter((i) => !i.phonePrimary && !i.platformOnly).map((i) => i.label))
  })

  it('navigates from the More sheet and closes it', async () => {
    // Devices and Playlists are real pages: they list from the API.
    vi.stubGlobal(
      'fetch',
      vi.fn(async (request: Request) =>
        Response.json(new URL(request.url).pathname === '/api/v1/me' ? owner : { items: [], nextCursor: null }),
      ),
    )
    const router = await renderAt('/devices')
    await userEvent.click(within(navs().bottomBar).getByRole('button', { name: 'More' }))
    await userEvent.click(within(await screen.findByRole('dialog')).getByRole('link', { name: 'Playlists' }))

    expect(router.state.location.pathname).toBe('/playlists')
    expect(screen.getByRole('heading', { level: 1, name: 'Playlists' })).toBeInTheDocument()
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    expect(within(navs().bottomBar).getByRole('button', { name: 'More' })).toHaveAttribute('aria-current', 'page')
  })

  it('shows System to platform admins only', async () => {
    await renderAt('/')
    expect(within(navs().sidebar).queryByRole('link', { name: 'System' })).not.toBeInTheDocument()
    vi.unstubAllGlobals()
    stubMe({ ...owner, user: { ...owner.user, isPlatformAdmin: true } })
    cleanup()
    await renderAt('/')
    expect(within(navs().sidebar).getByRole('link', { name: 'System' })).toHaveAttribute('href', '/system')
    await userEvent.click(within(navs().bottomBar).getByRole('button', { name: 'More' }))
    expect(within(await screen.findByRole('dialog', { name: 'More' })).getByRole('link', { name: 'System' })).toBeInTheDocument()
  })

  it('marks only the current section as active', async () => {
    await renderAt('/devices')
    const { sidebar } = navs()
    expect(within(sidebar).getByRole('link', { name: 'Devices' })).toHaveAttribute('aria-current', 'page')
    expect(within(sidebar).getByRole('link', { name: 'Dashboard' })).not.toHaveAttribute('aria-current')
  })

  it('is keyboard reachable, starting with the skip link', async () => {
    await renderAt('/')
    await userEvent.tab()
    expect(screen.getByRole('link', { name: 'Skip to content' })).toHaveFocus()
    await userEvent.tab()
    expect(within(navs().sidebar).getByRole('link', { name: 'Dashboard' })).toHaveFocus()
  })

  it('does not mark More active for a path that only shares a prefix with a section', async () => {
    await renderAt('/playlistsx')
    expect(within(navs().bottomBar).getByRole('button', { name: 'More' })).not.toHaveAttribute('aria-current')
  })

  it('shows a not-found page for unknown routes', async () => {
    await renderAt('/nope')
    expect(screen.getByRole('heading', { level: 1, name: 'Page not found' })).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Go to the dashboard' })).toHaveAttribute('href', '/')
  })

  it('shows the signed-in user, role and organization with sign-out', async () => {
    document.cookie = 'XSRF-TOKEN=request%2Btoken; path=/'
    await renderAt('/')
    const sidebar = screen.getByRole('complementary')

    expect(within(sidebar).getByText('Olga Owner')).toBeInTheDocument()
    expect(within(sidebar).getByText('olga@example.com')).toBeInTheDocument()
    expect(within(sidebar).getByText('Owner · Example AB')).toBeInTheDocument()
    const signOut = within(sidebar).getByRole('button', { name: 'Sign out' })
    const form = signOut.closest('form')!
    expect(form).toHaveAttribute('method', 'post')
    expect(form).toHaveAttribute('action', '/auth/logout')

    // The token is read on submit, so a cookie reissued after render is the one sent.
    document.cookie = 'XSRF-TOKEN=newer%2Btoken; path=/'
    document.addEventListener('submit', (event) => event.preventDefault(), { once: true })
    fireEvent.submit(form)
    expect(form).toHaveFormValues({ __RequestVerificationToken: 'newer+token' })
  })

  it('shows the account and sign-out from the phone header', async () => {
    stubMe({ ...owner, user: { ...owner.user, displayName: null }, role: 'viewer' })
    await renderAt('/')

    await userEvent.click(screen.getByRole('button', { name: 'Account' }))
    const sheet = await screen.findByRole('dialog', { name: 'Account' })

    expect(within(sheet).getByText('olga@example.com')).toBeInTheDocument()
    expect(within(sheet).getByText('Viewer · Example AB')).toBeInTheDocument()
    expect(within(sheet).getByRole('button', { name: 'Sign out' })).toBeInTheDocument()
  })
})
