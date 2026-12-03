import { Film, ImageIcon } from 'lucide-react'
import { useState } from 'react'

import { Badge } from '@/components/ui/badge'
import { cn } from '@/lib/utils'

import { statusLabels } from './format'
import { type MediaAsset, type MediaStatus, thumbnailUrl } from './mediaApi'

// The label always carries the meaning; colour only reinforces it (WCAG 1.4.1).
const statusClasses: Record<MediaStatus, string> = {
  uploading: 'bg-sky-100 text-sky-900 dark:bg-sky-950 dark:text-sky-200',
  processing: 'bg-amber-100 text-amber-900 dark:bg-amber-950 dark:text-amber-200',
  ready: 'bg-emerald-100 text-emerald-900 dark:bg-emerald-950 dark:text-emerald-200',
  failed: 'bg-red-100 text-red-900 dark:bg-red-950 dark:text-red-200',
}

export function MediaStatusBadge({ status, className }: { status: MediaStatus; className?: string }) {
  return (
    <Badge className={cn(statusClasses[status], className)} data-status={status}>
      {statusLabels[status]}
    </Badge>
  )
}

/**
 * The asset's thumbnail (a redirect to a presigned URL), or its kind's icon while there is none
 * yet, or when it does not load. Decorative: the name next to it says what it is.
 */
export function MediaThumbnail({ asset, className }: { asset: Pick<MediaAsset, 'id' | 'kind' | 'status'>; className?: string }) {
  const [failed, setFailed] = useState(false)
  const Icon = asset.kind === 'video' ? Film : ImageIcon
  return (
    <span className={cn('flex shrink-0 items-center justify-center overflow-hidden rounded-md bg-muted', className)}>
      {asset.status === 'ready' && !failed ? (
        <img
          src={thumbnailUrl(asset.id)}
          alt=""
          loading="lazy"
          className="size-full object-cover"
          onError={() => setFailed(true)}
        />
      ) : (
        <Icon aria-hidden className="size-5 text-muted-foreground" />
      )}
    </span>
  )
}
