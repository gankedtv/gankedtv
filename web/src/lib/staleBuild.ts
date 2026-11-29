// After a deploy, a tab still running the previous build asks for hashed route chunks that no
// longer exist. One full page load picks up the new build.

// Chromium, Firefox, WebKit, and Vite's CSS preload helper, in that order.
const CHUNK_LOAD_ERROR =
  /Failed to fetch dynamically imported module|error loading dynamically imported module|Importing a module script failed|Unable to preload CSS/i
const RELOADED_AT_KEY = 'gankedtv:stale-build-reload'
// A second failure this soon after reloading means the asset is really missing, not stale.
const RELOAD_LOOP_WINDOW_MS = 10_000

let reloading = false

export function isChunkLoadError(err: unknown): boolean {
  return err instanceof Error && CHUNK_LOAD_ERROR.test(err.message)
}

/** Full navigation to `path`, unless we just did one; false means the error should surface. */
export function reloadForNewBuild(path: string): boolean {
  try {
    if (Date.now() - Number(sessionStorage.getItem(RELOADED_AT_KEY)) < RELOAD_LOOP_WINDOW_MS) {
      return false
    }
    sessionStorage.setItem(RELOADED_AT_KEY, String(Date.now()))
  } catch {
    // No sessionStorage (blocked storage): without the loop guard, don't reload at all.
    return false
  }
  reloading = true
  const target = new URL(path, window.location.href)
  // Assigning the current URL with a #fragment only scrolls; it doesn't load the page again.
  if (target.pathname === window.location.pathname && target.search === window.location.search) {
    window.location.reload()
  } else {
    window.location.assign(path)
  }
  return true
}

export function isReloadingForNewBuild(): boolean {
  return reloading
}
