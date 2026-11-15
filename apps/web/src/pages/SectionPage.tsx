import type { NavItem } from '@/app/navigation'

/** Placeholder for a main section until its milestone lands (docs/technical-blueprint.md §7). */
export function SectionPage({ item }: { item: NavItem }) {
  return (
    <section aria-labelledby="page-title">
      <h1 id="page-title" className="text-2xl font-semibold tracking-tight">
        {item.label}
      </h1>
      <p className="mt-2 text-muted-foreground">{item.description}</p>
    </section>
  )
}
