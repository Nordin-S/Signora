import { Badge } from '@/components/ui/badge'
import { cn } from '@/lib/utils'

import type { DeviceStatus } from './deviceApi'
import { statusLabels } from './format'

// The label always carries the meaning; colour only reinforces it (WCAG 1.4.1).
const statusClasses: Record<DeviceStatus, string> = {
  pending: 'bg-sky-100 text-sky-900 dark:bg-sky-950 dark:text-sky-200',
  online: 'bg-emerald-100 text-emerald-900 dark:bg-emerald-950 dark:text-emerald-200',
  offline: 'bg-zinc-200 text-zinc-900 dark:bg-zinc-800 dark:text-zinc-100',
  degraded: 'bg-amber-100 text-amber-900 dark:bg-amber-950 dark:text-amber-200',
  revoked: 'bg-red-100 text-red-900 dark:bg-red-950 dark:text-red-200',
}

/** The derived device status (database-schema.md §5). */
export function DeviceStatusBadge({ status, className }: { status: DeviceStatus; className?: string }) {
  return (
    <Badge className={cn(statusClasses[status], className)} data-status={status}>
      {statusLabels[status]}
    </Badge>
  )
}
