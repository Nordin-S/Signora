import { render, screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { createMemoryRouter, RouterProvider } from 'react-router'
import { describe, expect, it } from 'vitest'

import { navItems } from '@/app/navigation'
import { routes } from '@/app/routes'

function renderAt(path: string) {
  const router = createMemoryRouter(routes, { initialEntries: [path] })
  render(<RouterProvider router={router} />)
  return router
}

// jsdom ignores media queries, so both navigations are in the DOM: [sidebar, bottom bar].
function navs() {
  const [sidebar, bottomBar] = screen.getAllByRole('navigation', { name: 'Main' })
  return { sidebar, bottomBar }
}

describe('AppShell', () => {
  it('lists every section in the sidebar', () => {
    renderAt('/')
    const links = within(navs().sidebar).getAllByRole('link')
    expect(links.map((link) => link.textContent)).toEqual(navItems.map((item) => item.label))
  })

  it('shows phone-primary sections in the bottom bar and the rest behind More', async () => {
    renderAt('/')
    const { bottomBar } = navs()
    const tabs = within(bottomBar).getAllByRole('link').map((link) => link.textContent)
    expect(tabs).toEqual(navItems.filter((i) => i.phonePrimary).map((i) => i.shortLabel ?? i.label))

    await userEvent.click(within(bottomBar).getByRole('button', { name: 'More' }))
    const sheet = await screen.findByRole('dialog', { name: 'More' })
    const more = within(sheet).getAllByRole('link').map((link) => link.textContent)
    expect(more).toEqual(navItems.filter((i) => !i.phonePrimary).map((i) => i.label))
  })

  it('navigates from the More sheet and closes it', async () => {
    const router = renderAt('/')
    await userEvent.click(within(navs().bottomBar).getByRole('button', { name: 'More' }))
    await userEvent.click(within(await screen.findByRole('dialog')).getByRole('link', { name: 'Playlists' }))

    expect(router.state.location.pathname).toBe('/playlists')
    expect(screen.getByRole('heading', { level: 1, name: 'Playlists' })).toBeInTheDocument()
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    expect(within(navs().bottomBar).getByRole('button', { name: 'More' })).toHaveAttribute('aria-current', 'page')
  })

  it('marks only the current section as active', () => {
    renderAt('/devices')
    const { sidebar } = navs()
    expect(within(sidebar).getByRole('link', { name: 'Devices' })).toHaveAttribute('aria-current', 'page')
    expect(within(sidebar).getByRole('link', { name: 'Dashboard' })).not.toHaveAttribute('aria-current')
  })

  it('is keyboard reachable, starting with the skip link', async () => {
    renderAt('/')
    await userEvent.tab()
    expect(screen.getByRole('link', { name: 'Skip to content' })).toHaveFocus()
    await userEvent.tab()
    expect(within(navs().sidebar).getByRole('link', { name: 'Dashboard' })).toHaveFocus()
  })

  it('does not mark More active for a path that only shares a prefix with a section', () => {
    renderAt('/playlistsx')
    expect(within(navs().bottomBar).getByRole('button', { name: 'More' })).not.toHaveAttribute('aria-current')
  })

  it('shows a not-found page for unknown routes', () => {
    renderAt('/nope')
    expect(screen.getByRole('heading', { level: 1, name: 'Page not found' })).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Go to the dashboard' })).toHaveAttribute('href', '/')
  })
})
