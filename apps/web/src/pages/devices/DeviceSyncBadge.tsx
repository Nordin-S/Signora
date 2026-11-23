import { Badge } from '@/components/ui/badge'
import { DeploymentStatusBadge } from '@/pages/campaigns/DeploymentStatusBadge'

import type { DeviceListItem } from './deviceApi'

/**
 * Whether the screen plays what it should (principle 7, api-spec.md §4.2): "In sync" when the
 * reported manifest is the desired one, else "Out of sync" with the state of its assignment.
 * Renders nothing, or a dash where `empty` is set, when no deployment is assigned. A waiting assignment shows as "Preparing new content".
 */
export function DeviceSyncBadge({ device, empty }: { device: DeviceListItem; empty?: string }) {
  const { desired } = device
  // A newer assignment is waiting for its media: whatever the screen plays now, it is changing.
  if (device.hasPendingAssignment) {
    return <Badge className="bg-sky-100 text-sky-900 dark:bg-sky-950 dark:text-sky-200">Preparing new content</Badge>
  }
  if (!desired) return empty ? <span>{empty}</span> : null
  if (device.reported?.inSync === true) {
    return <Badge className="bg-emerald-100 text-emerald-900 dark:bg-emerald-950 dark:text-emerald-200">In sync</Badge>
  }
  return (
    <span className="inline-flex flex-wrap items-center gap-1">
      <Badge className="bg-amber-100 text-amber-900 dark:bg-amber-950 dark:text-amber-200">Out of sync</Badge>
      <DeploymentStatusBadge status={desired.status} />
    </span>
  )
}
