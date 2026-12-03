import { Badge } from '@/components/ui/badge'
import { cn } from '@/lib/utils'

const labels: Record<string, string> = {
  preparing: 'Preparing media',
  preparing_failed: 'Preparing failed',
  pending: 'Waiting for the screen',
  downloading: 'Downloading',
  staged: 'Ready to switch',
  active: 'Playing',
  failed: 'Failed',
  superseded: 'Replaced',
}

// The label always carries the meaning; colour only reinforces it (WCAG 1.4.1).
const classes: Record<string, string> = {
  preparing: 'bg-sky-100 text-sky-900 dark:bg-sky-950 dark:text-sky-200',
  pending: 'bg-sky-100 text-sky-900 dark:bg-sky-950 dark:text-sky-200',
  downloading: 'bg-sky-100 text-sky-900 dark:bg-sky-950 dark:text-sky-200',
  staged: 'bg-amber-100 text-amber-900 dark:bg-amber-950 dark:text-amber-200',
  active: 'bg-emerald-100 text-emerald-900 dark:bg-emerald-950 dark:text-emerald-200',
  failed: 'bg-red-100 text-red-900 dark:bg-red-950 dark:text-red-200',
  preparing_failed: 'bg-red-100 text-red-900 dark:bg-red-950 dark:text-red-200',
  superseded: 'bg-zinc-200 text-zinc-900 dark:bg-zinc-800 dark:text-zinc-100',
}

/** A screen's state for a deployment (sync-protocol.md §9). An unknown value shows as it is. */
export function DeploymentStatusBadge({ status, className }: { status: string; className?: string }) {
  return (
    <Badge className={cn(classes[status] ?? classes.superseded, className)} data-status={status}>
      {labels[status] ?? status}
    </Badge>
  )
}
