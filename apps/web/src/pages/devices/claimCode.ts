/**
 * The pairing code from a QR link, `/devices/claim#code=<code>` (blueprint D24, security.md
 * PAIR-10). The code travels only in the URL fragment, which never reaches a server, and in this
 * tab's `sessionStorage` across the login redirect. It never goes into a query string or a log.
 */
export const claimPath = '/devices/claim'

const storageKey = 'signora.claimCode'

/**
 * Moves `#code=` from the URL into `sessionStorage` and removes the fragment from the address bar
 * and history. main.tsx calls it before the router starts, so nothing else sees the code in the
 * URL: in particular the login redirect, whose `returnUrl` is then plain `/devices/claim`.
 */
export function captureClaimCode() {
  if (location.pathname !== claimPath) return
  const code = new URLSearchParams(location.hash.slice(1)).get('code')
  if (code === null) return
  history.replaceState(history.state, '', location.pathname + location.search)
  try {
    sessionStorage.setItem(storageKey, code)
  } catch {
    // Storage blocked: the code is lost and gets typed instead.
  }
}

/** The captured code, if any. The claim page reads it once and then calls `clearClaimCode`. */
export function storedClaimCode() {
  try {
    return sessionStorage.getItem(storageKey) ?? ''
  } catch {
    return ''
  }
}

export function clearClaimCode() {
  try {
    sessionStorage.removeItem(storageKey)
  } catch {
    // Nothing was stored.
  }
}
