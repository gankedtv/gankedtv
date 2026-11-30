import { describe, it, expect, vi, beforeEach } from 'vitest'
import type { App } from 'vue'
import type { Router } from 'vue-router'
import type { Breadcrumb, ErrorEvent } from '@sentry/vue'
import * as Sentry from '@sentry/vue'
import {
  beforeSend,
  initSentry,
  scrubEvent,
  scrubBreadcrumb,
  scrubSpan,
  reportPlaybackFailure,
  notePlaybackRecovery,
  notePlayerState,
} from '../sentry'
import { isReloadingForNewBuild } from '../staleBuild'

vi.mock('@sentry/vue', () => ({
  captureMessage: vi.fn(),
  addBreadcrumb: vi.fn(),
  init: vi.fn(),
  browserTracingIntegration: vi.fn(),
  withStaticSpan: vi.fn((callback: unknown) => callback),
}))
vi.mock('../staleBuild', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../staleBuild')>()),
  isReloadingForNewBuild: vi.fn(() => false),
}))

describe('initSentry', () => {
  it('keeps PII off and sends transactions, which GlitchTip ingests', () => {
    window.__APP_CONFIG__ = { VITE_SENTRY_DSN: 'https://key@glitchtip.test/1' }
    try {
      initSentry({} as App, {} as Router)
    } finally {
      delete window.__APP_CONFIG__
    }

    expect(Sentry.init).toHaveBeenCalledWith(
      expect.objectContaining({
        dsn: 'https://key@glitchtip.test/1',
        dataCollection: {
          userInfo: false,
          cookies: false,
          httpHeaders: false,
          httpBodies: [],
          urlQueryParams: {
            deny: ['token', 'refresh', 'code', 'state', 'access_token', 'id_token'],
          },
        },
        traceLifecycle: 'static',
        beforeSendSpan: scrubSpan,
      }),
    )
  })
})

describe('scrubSpan', () => {
  it('drops sensitive route query attributes and keeps the rest', () => {
    const span = {
      data: {
        'query.refresh': 'rt',
        'query.Token': 'jwt',
        'query.page': '2',
        'params.id': 'clp_01',
      },
    }

    expect(scrubSpan(span).data).toEqual({ 'query.page': '2', 'params.id': 'clp_01' })
  })
})

describe('scrubEvent', () => {
  it('drops request headers and cookies', () => {
    const event = {
      request: {
        url: '/feed',
        headers: { Authorization: 'Bearer jwt', 'Content-Type': 'application/json' },
        cookies: { refresh: 'rt' },
      },
    } as unknown as ErrorEvent

    const out = scrubEvent(event)

    expect(out.request?.headers).toBeUndefined()
    expect(out.request?.cookies).toBeUndefined()
  })

  it('redacts sensitive query params from the request url', () => {
    const event = {
      request: { url: '/auth/callback?token=jwt&refresh=rt&foo=bar' },
    } as unknown as ErrorEvent

    expect(scrubEvent(event).request?.url).toBe('/auth/callback?foo=bar')
  })

  it('passes an event without request data through unchanged', () => {
    const event = { message: 'boom' } as ErrorEvent
    expect(scrubEvent(event)).toBe(event)
  })
})

describe('beforeSend', () => {
  const chunkError = new TypeError(
    'Failed to fetch dynamically imported module: https://ganked.tv/assets/GamesView-abc.js',
  )

  it('drops the chunk error a stale-build reload is handling', () => {
    vi.mocked(isReloadingForNewBuild).mockReturnValueOnce(true)
    expect(beforeSend({} as ErrorEvent, { originalException: chunkError })).toBeNull()
  })

  it('reports the chunk error when no reload was started (the asset is really missing)', () => {
    const event = { message: 'chunk' } as ErrorEvent
    expect(beforeSend(event, { originalException: chunkError })).toBe(event)
  })

  it('still scrubs and reports other errors during a reload', () => {
    vi.mocked(isReloadingForNewBuild).mockReturnValueOnce(true)
    const event = { request: { url: '/feed', cookies: { refresh: 'rt' } } } as unknown as ErrorEvent

    const out = beforeSend(event, { originalException: new Error('boom') })

    expect(out?.request?.cookies).toBeUndefined()
  })
})

describe('scrubBreadcrumb', () => {
  it('redacts url/from/to in breadcrumb data', () => {
    const crumb: Breadcrumb = {
      category: 'navigation',
      data: {
        url: '/auth/callback?code=abc&keep=1',
        from: '/login?state=xyz',
        to: '/feed?refresh=rt',
      },
    }

    const out = scrubBreadcrumb(crumb)

    expect(out.data?.url).toBe('/auth/callback?keep=1')
    expect(out.data?.from).toBe('/login')
    expect(out.data?.to).toBe('/feed')
  })

  it('passes a breadcrumb without data through unchanged', () => {
    const crumb: Breadcrumb = { message: 'navigated' }
    expect(scrubBreadcrumb(crumb)).toBe(crumb)
  })
})

describe('playback reporting', () => {
  beforeEach(() => {
    vi.mocked(Sentry.captureMessage).mockReset()
    vi.mocked(Sentry.addBreadcrumb).mockReset()
  })

  it('reports a failed playback as one tagged warning', () => {
    reportPlaybackFailure({
      clipId: 'clp_01',
      mode: 'direct',
      codec: 'av1',
      mediaErrorCode: 4,
      detail: 'MEDIA_ELEMENT_ERROR: Format error',
    })

    expect(Sentry.captureMessage).toHaveBeenCalledWith('Clip playback failed', {
      level: 'warning',
      tags: { 'playback.mode': 'direct', 'playback.codec': 'av1', 'playback.media_error': '4' },
      extra: { clipId: 'clp_01', detail: 'MEDIA_ELEMENT_ERROR: Format error' },
    })
  })

  it('tags an unknown codec and a missing media error explicitly', () => {
    reportPlaybackFailure({ clipId: 'clp_01', mode: 'hls.js', codec: null, mediaErrorCode: null })

    expect(Sentry.captureMessage).toHaveBeenCalledWith('Clip playback failed', {
      level: 'warning',
      tags: {
        'playback.mode': 'hls.js',
        'playback.codec': 'unknown',
        'playback.media_error': 'none',
      },
      extra: { clipId: 'clp_01', detail: null },
    })
  })

  it('records a recovery step as a breadcrumb, not an event', () => {
    notePlaybackRecovery('Falling back to the JIT stream', { clipId: 'clp_01' })

    expect(Sentry.addBreadcrumb).toHaveBeenCalledWith({
      category: 'playback',
      level: 'warning',
      message: 'Falling back to the JIT stream',
      data: { clipId: 'clp_01' },
    })
    expect(Sentry.captureMessage).not.toHaveBeenCalled()
  })

  it('records a player state change as an info breadcrumb', () => {
    notePlayerState('pause', { mode: 'direct', readyState: 4, currentTime: 1.5 })

    expect(Sentry.addBreadcrumb).toHaveBeenCalledWith({
      category: 'playback',
      level: 'info',
      message: 'pause',
      data: { mode: 'direct', readyState: 4, currentTime: 1.5 },
    })
  })
})
