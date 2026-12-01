import { CircleUserRound, Ellipsis } from 'lucide-react'
import { useState } from 'react'
import { NavLink, Outlet, useLocation } from 'react-router'

import { navItems, type NavItem } from '@/app/navigation'
import { SignOutButton } from '@/components/auth/SignOutButton'
import { Sheet, SheetContent, SheetDescription, SheetHeader, SheetTitle, SheetTrigger } from '@/components/ui/sheet'
import { roleLabels, useMe } from '@/lib/session'
import { cn } from '@/lib/utils'

/** The sections this user may open: System only for platform admins. */
function useNavItems() {
  const { data: me } = useMe()
  const platformAdmin = me?.user.isPlatformAdmin === true
  return navItems.filter((item) => !item.platformOnly || platformAdmin)
}

/**
 * Mobile-first shell (product-spec §15.7): a top bar and a bottom tab bar on small
 * screens, and a fixed sidebar from `lg` up. Every target is at least 44 px tall.
 */
export function AppShell() {
  return (
    <div className="min-h-dvh bg-background text-foreground">
      <a
        href="#main"
        className="sr-only focus:not-sr-only focus:fixed focus:top-2 focus:left-2 focus:z-50 focus:rounded-md focus:bg-background focus:px-4 focus:py-3 focus:ring-2 focus:ring-ring"
      >
        Skip to content
      </a>

      <Sidebar />

      <header className="sticky top-0 z-30 flex h-[calc(3.5rem+env(safe-area-inset-top))] items-center justify-between border-b bg-background/95 px-4 pt-[env(safe-area-inset-top)] backdrop-blur lg:hidden">
        <Brand />
        <AccountSheet />
      </header>

      {/* The sidebar offset sits on a wrapper so the centered max-width container starts after it. */}
      <div className="lg:pl-64">
        <main
          id="main"
          tabIndex={-1}
          className="mx-auto w-full max-w-7xl px-4 pt-6 pb-[calc(4.5rem+env(safe-area-inset-bottom))] outline-none sm:px-6 lg:px-8 lg:pb-10"
        >
          <Outlet />
        </main>
      </div>

      <BottomNav />
    </div>
  )
}

function Brand() {
  return (
    <span className="text-lg font-semibold tracking-tight">
      Signora
    </span>
  )
}

function Sidebar() {
  const items = useNavItems()
  return (
    <aside className="fixed inset-y-0 left-0 z-30 hidden w-64 flex-col border-r bg-sidebar text-sidebar-foreground lg:flex">
      <div className="flex h-16 items-center px-6">
        <Brand />
      </div>
      <nav aria-label="Main" className="flex-1 overflow-y-auto px-3 pb-6">
        <ul className="space-y-1">
          {items.map((item) => (
            <li key={item.to}>
              <SidebarLink item={item} />
            </li>
          ))}
        </ul>
      </nav>
      <div className="border-t p-3">
        <Account />
        <SignOutButton className="mt-3" />
      </div>
    </aside>
  )
}

/** Who is signed in, in which organization and role. Rendered under the session guard. */
function Account() {
  const { data: me } = useMe()
  if (!me) return null
  const name = me.user.displayName ?? me.user.email
  return (
    <div className="min-w-0 px-3 text-sm">
      <p className="truncate font-medium">{name}</p>
      {me.user.displayName && <p className="truncate text-muted-foreground">{me.user.email}</p>}
      <p className="truncate text-muted-foreground">
        {roleLabels[me.role]} · {me.organization.name}
      </p>
    </div>
  )
}

/** The phone's way to the account and sign-out, which live in the sidebar from `lg` up. */
function AccountSheet() {
  return (
    <Sheet>
      <SheetTrigger asChild>
        <button
          type="button"
          aria-label="Account"
          className="-mr-2 flex size-11 items-center justify-center rounded-md focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring"
        >
          <CircleUserRound aria-hidden className="size-6" />
        </button>
      </SheetTrigger>
      <SheetContent side="bottom" className="pb-[calc(1rem+env(safe-area-inset-bottom))]">
        <SheetHeader>
          <SheetTitle>Account</SheetTitle>
          <SheetDescription className="sr-only">Signed-in user and sign-out</SheetDescription>
        </SheetHeader>
        <div className="px-1">
          <Account />
          <SignOutButton className="mt-4 px-3" />
        </div>
      </SheetContent>
    </Sheet>
  )
}

function SidebarLink({ item }: { item: NavItem }) {
  const Icon = item.icon
  return (
    <NavLink
      to={item.to}
      end={item.to === '/'}
      className={({ isActive }) =>
        cn(
          'flex min-h-11 items-center gap-3 rounded-md px-3 text-sm font-medium transition-colors',
          'hover:bg-sidebar-accent hover:text-sidebar-accent-foreground',
          'focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-sidebar-ring',
          isActive && 'bg-sidebar-accent text-sidebar-accent-foreground',
        )
      }
    >
      <Icon aria-hidden className="size-5 shrink-0" />
      {item.label}
    </NavLink>
  )
}

function BottomNav() {
  const [moreOpen, setMoreOpen] = useState(false)
  const { pathname } = useLocation()
  const items = useNavItems()
  const phoneItems = items.filter((item) => item.phonePrimary)
  const moreItems = items.filter((item) => !item.phonePrimary)
  const moreActive = moreItems.some((item) => isWithin(pathname, item.to))

  return (
    <nav
      aria-label="Main"
      className="fixed inset-x-0 bottom-0 z-30 border-t bg-background/95 pb-[env(safe-area-inset-bottom)] backdrop-blur lg:hidden"
    >
      <ul className="grid auto-cols-fr grid-flow-col">
        {phoneItems.map((item) => (
          <li key={item.to}>
            <TabLink item={item} />
          </li>
        ))}
        <li>
          <Sheet open={moreOpen} onOpenChange={setMoreOpen}>
            <SheetTrigger asChild>
              <button type="button" className={tabClass(moreActive)} aria-current={moreActive ? 'page' : undefined}>
                <Ellipsis aria-hidden className="size-5" />
                <span>More</span>
              </button>
            </SheetTrigger>
            <SheetContent side="bottom" className="pb-[calc(1rem+env(safe-area-inset-bottom))]">
              <SheetHeader>
                <SheetTitle>More</SheetTitle>
                <SheetDescription className="sr-only">Other sections</SheetDescription>
              </SheetHeader>
              <ul className="space-y-1 px-4">
                {moreItems.map((item) => (
                  <li key={item.to}>
                    <MoreLink item={item} onNavigate={() => setMoreOpen(false)} />
                  </li>
                ))}
              </ul>
            </SheetContent>
          </Sheet>
        </li>
      </ul>
    </nav>
  )
}

/** True when `pathname` is `section` or below it, matching whole path segments only. */
function isWithin(pathname: string, section: string) {
  return pathname === section || pathname.startsWith(`${section}/`)
}

function tabClass(active: boolean) {
  return cn(
    'flex min-h-14 w-full flex-col items-center justify-center gap-1 text-xs font-medium text-muted-foreground transition-colors',
    'focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-inset',
    active && 'text-foreground',
  )
}

function TabLink({ item }: { item: NavItem }) {
  const Icon = item.icon
  return (
    <NavLink to={item.to} end={item.to === '/'} className={({ isActive }) => tabClass(isActive)}>
      <Icon aria-hidden className="size-5" />
      <span>{item.shortLabel ?? item.label}</span>
    </NavLink>
  )
}

function MoreLink({ item, onNavigate }: { item: NavItem; onNavigate: () => void }) {
  const Icon = item.icon
  return (
    <NavLink
      to={item.to}
      onClick={onNavigate}
      className={({ isActive }) =>
        cn(
          'flex min-h-12 items-center gap-3 rounded-md px-3 text-base font-medium',
          'hover:bg-accent focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring',
          isActive && 'bg-accent',
        )
      }
    >
      <Icon aria-hidden className="size-5 shrink-0" />
      {item.label}
    </NavLink>
  )
}
