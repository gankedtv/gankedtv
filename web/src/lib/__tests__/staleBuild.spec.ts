import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

// Fresh module per test: the "reload started" flag is module state.
async function load() {
  vi.resetModules()
  return import('../staleBuild')
}

describe('isChunkLoadError', () => {
  it.each([
    'Failed to fetch dynamically imported module: https://ganked.tv/assets/GamesView-abc.js',
    'error loading dynamically imported module: https://ganked.tv/assets/GamesView-abc.js',
    'Importing a module script failed.',
    'Unable to preload CSS for /assets/ClipView-abc.css',
  ])('recognises %s', async (message) => {
    const { isChunkLoadError } = await load()
    expect(isChunkLoadError(new TypeError(message))).toBe(true)
  })

  it('ignores other errors and non-errors', async () => {
    const { isChunkLoadError } = await load()
    expect(isChunkLoadError(new Error('boom'))).toBe(false)
    expect(isChunkLoadError('Failed to fetch dynamically imported module')).toBe(false)
    expect(isChunkLoadError(undefined)).toBe(false)
  })
})

describe('reloadForNewBuild', () => {
  const assign = vi.fn()
  const reload = vi.fn()

  beforeEach(() => {
    sessionStorage.clear()
    assign.mockReset()
    reload.mockReset()
    vi.stubGlobal('location', {
      href: 'https://ganked.tv/clips#top',
      pathname: '/clips',
      search: '',
      assign,
      reload,
    })
  })

  afterEach(() => {
    vi.unstubAllGlobals()
    vi.useRealTimers()
    vi.restoreAllMocks()
  })

  it('loads the target page in full and flags the reload', async () => {
    const { reloadForNewBuild, isReloadingForNewBuild } = await load()
    expect(isReloadingForNewBuild()).toBe(false)

    expect(reloadForNewBuild('/games')).toBe(true)

    expect(assign).toHaveBeenCalledWith('/games')
    expect(reload).not.toHaveBeenCalled()
    expect(isReloadingForNewBuild()).toBe(true)
  })

  // The first navigation of a page load fails while the URL already is the target.
  it('reloads when the target is the current page, also with a #fragment', async () => {
    const { reloadForNewBuild } = await load()

    expect(reloadForNewBuild('/clips#top')).toBe(true)

    expect(reload).toHaveBeenCalledTimes(1)
    expect(assign).not.toHaveBeenCalled()
  })

  it('does not reload again within 10 s, so a really missing asset surfaces', async () => {
    vi.useFakeTimers()
    vi.setSystemTime(new Date('2026-11-22T12:00:00Z'))
    expect((await load()).reloadForNewBuild('/games')).toBe(true)

    // The page after the reload is a new module instance; only sessionStorage carries over.
    vi.setSystemTime(new Date('2026-11-22T12:00:05Z'))
    const afterReload = await load()
    expect(afterReload.reloadForNewBuild('/games')).toBe(false)
    expect(afterReload.isReloadingForNewBuild()).toBe(false)
    expect(assign).toHaveBeenCalledTimes(1)

    vi.setSystemTime(new Date('2026-11-22T12:00:11Z'))
    expect((await load()).reloadForNewBuild('/games')).toBe(true)
    expect(assign).toHaveBeenCalledTimes(2)
  })

  it('does not reload when sessionStorage is blocked', async () => {
    vi.spyOn(Storage.prototype, 'getItem').mockImplementation(() => {
      throw new DOMException('denied', 'SecurityError')
    })
    const { reloadForNewBuild, isReloadingForNewBuild } = await load()

    expect(reloadForNewBuild('/games')).toBe(false)
    expect(assign).not.toHaveBeenCalled()
    expect(isReloadingForNewBuild()).toBe(false)
  })
})
