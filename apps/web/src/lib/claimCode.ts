/**
 * The pairing code from a QR link, `/devices/claim#code=<code>` (blueprint D24, security.md
 * PAIR-10). The code travels only in the URL fragment, which never reaches a server, and in this
 * tab's `sessionStorage` across the login redirect. It never goes into a query string or a log.
 */
const storageKey = 'signora.claimCode'

/** A pairing code expires after 15 minutes (api-spec.md §8.1), so a stored one is useless after that. */
const maxAgeMs = 15 * 60 * 1000

/** The claim page, as the router matches it: any letter case, with or without a trailing slash. */
export function isClaimPath(pathname: string) {
  return pathname.replace(/\/+$/, '').toLowerCase() === '/devices/claim'
}

/**
 * Moves `#code=` from the URL into `sessionStorage` and removes the fragment from the address bar
 * and history. main.tsx calls it before the router starts, so nothing else sees the code in the
 * URL. The claim page calls it again for a same-tab navigation, which does not reload.
 */
export function captureClaimCode() {
  if (!isClaimPath(location.pathname)) return
  const code = new URLSearchParams(location.hash.slice(1)).get('code')
  if (code === null) return
  history.replaceState(history.state, '', location.pathname + location.search)
  try {
    sessionStorage.setItem(storageKey, JSON.stringify({ code, savedAt: Date.now() }))
  } catch {
    // Storage blocked: the code is lost and gets typed instead.
  }
}

/** The captured code if it is younger than a pairing code lives, else ''. */
export function storedClaimCode() {
  try {
    const stored = JSON.parse(sessionStorage.getItem(storageKey) ?? 'null') as { code?: unknown; savedAt?: unknown } | null
    if (
      stored &&
      typeof stored.code === 'string' &&
      typeof stored.savedAt === 'number' &&
      Date.now() - stored.savedAt < maxAgeMs
    ) {
      return stored.code
    }
  } catch {
    // Blocked storage or a value this code did not write.
  }
  clearClaimCode()
  return ''
}

export function clearClaimCode() {
  try {
    sessionStorage.removeItem(storageKey)
  } catch {
    // Nothing was stored.
  }
}

/**
 * A pairing code as the screen shows it: upper case, `XXXX-XXXX` (api-spec.md §8.1). Spaces and
 * dashes are dropped first; the API ignores them either way.
 */
export function formatClaimCode(input: string) {
  const symbols = input.replace(/[\s-]+/g, '').toUpperCase()
  return symbols.length > 4 ? `${symbols.slice(0, 4)}-${symbols.slice(4)}` : symbols
}
