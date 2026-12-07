import type { EvenAppBridge } from '@evenrealities/even_hub_sdk'

import {
  createGatewayAsrAdapter,
  type GatewayAsrAdapterOptions,
} from '../../../g2-roadshow-assistant/src/asr/gateway-asr-adapter.js'
import type {
  AsrAdapter,
  AsrAdapterState,
  AsrTranscriptResult,
} from '../../../g2-roadshow-assistant/src/asr/asr-adapter.js'
import {
  createG2AudioCapture,
  type G2AudioCapture,
  type G2AudioCaptureOptions,
} from '../../../g2-roadshow-assistant/src/audio/g2-audio-capture.js'
import type { AudioStreamProfile } from '../../../g2-roadshow-assistant/src/audio/audio-stream-profiler.js'
import {
  createStructuredLogger,
  type StructuredLogger,
} from '../../../g2-roadshow-assistant/src/telemetry/structured-logger.js'

export type AsrVerificationState =
  | 'idle'
  | 'connecting'
  | 'recording'
  | 'finishing'
  | 'completed'
  | 'cancelled'
  | 'error'

export interface AsrVerificationCallbacks {
  onState(state: AsrVerificationState): void
  onPartial(text: string): void
  onFinal(text: string): void
  onProfile(profile: Readonly<AudioStreamProfile>): void
  onError(errorCode: string): void
}

export interface AsrVerificationOptions {
  bridge: EvenAppBridge
  gatewayUrl: string
  clientToken: string
  utteranceId: string
  callbacks: AsrVerificationCallbacks
  maxRecordingMs?: number
  allowLoopbackWs?: boolean
}

export interface AsrVerificationDependencies {
  createAdapter(options: GatewayAsrAdapterOptions): AsrAdapter
  createCapture(options: G2AudioCaptureOptions): G2AudioCapture
  requestSessionToken(gatewayUrl: string, gatewayToken: string): Promise<string>
  logger: StructuredLogger
  setTimeout(callback: () => void, delayMs: number): unknown
  clearTimeout(handle: unknown): void
  now(): number
}

export interface AsrVerificationSession {
  start(): Promise<void>
  stop(): Promise<void>
  cancel(): Promise<void>
  getState(): AsrVerificationState
}

const defaultDependencies: AsrVerificationDependencies = {
  createAdapter: createGatewayAsrAdapter,
  createCapture: createG2AudioCapture,
  requestSessionToken: requestGatewaySessionToken,
  logger: createStructuredLogger(),
  setTimeout: (callback, delayMs) => window.setTimeout(callback, delayMs),
  clearTimeout: handle => window.clearTimeout(handle as number),
  now: () => performance.now(),
}

type SessionTokenResponse = {
  token?: unknown
  expiresInSeconds?: unknown
}

export async function requestGatewaySessionToken(
  gatewayUrl: string,
  gatewayToken: string,
  fetchImplementation: typeof fetch = globalThis.fetch,
  timeoutMs = 8_000,
): Promise<string> {
  const token = gatewayToken.trim()
  if (!token) throw new Error('ASR_CLIENT_TOKEN_REQUIRED')
  const endpoint = new URL(gatewayUrl)
  endpoint.protocol = endpoint.protocol === 'wss:' ? 'https:' : 'http:'
  endpoint.pathname = '/auth/session'
  endpoint.search = ''
  endpoint.hash = ''
  const controller = new AbortController()
  const timeout = globalThis.setTimeout(() => controller.abort(), timeoutMs)
  try {
    const response = await fetchImplementation(endpoint, {
      method: 'POST',
      headers: { Authorization: `Bearer ${token}` },
      body: null,
      cache: 'no-store',
      credentials: 'omit',
      signal: controller.signal,
    })
    if (!response.ok) {
      const errorCode = response.status === 401
        ? 'ASR_GATEWAY_UNAUTHORIZED'
        : response.status === 403
          ? 'ASR_GATEWAY_ORIGIN_REJECTED'
          : response.status === 429
            ? 'ASR_GATEWAY_RATE_LIMITED'
            : 'ASR_GATEWAY_SESSION_AUTH_FAILED'
      throw new Error(errorCode)
    }
    const payload = await response.json() as SessionTokenResponse
    if (
      typeof payload.token !== 'string' ||
      payload.token.length < 32 ||
      typeof payload.expiresInSeconds !== 'number' ||
      payload.expiresInSeconds <= 0
    ) {
      throw new Error('ASR_GATEWAY_SESSION_TOKEN_INVALID')
    }
    return payload.token
  } catch (error) {
    if (error instanceof Error && /^ASR_[A-Z0-9_]+$/.test(error.message)) throw error
    throw new Error(
      controller.signal.aborted
        ? 'ASR_GATEWAY_SESSION_AUTH_TIMEOUT'
        : 'ASR_GATEWAY_SESSION_AUTH_FAILED',
    )
  } finally {
    globalThis.clearTimeout(timeout)
  }
}

export function validateAsrGateway(
  rawUrl: string,
  clientToken: string,
  allowLoopbackWs = false,
) {
  let parsed: URL
  try {
    parsed = new URL(rawUrl)
  } catch {
    throw new Error('ASR_GATEWAY_URL_INVALID')
  }
  if (parsed.username || parsed.password || parsed.search || parsed.hash) {
    throw new Error('ASR_GATEWAY_URL_CREDENTIALS_FORBIDDEN')
  }
  const loopback = parsed.hostname === '127.0.0.1' || parsed.hostname === 'localhost' || parsed.hostname === '[::1]'
  if (parsed.protocol !== 'wss:' && !(allowLoopbackWs && loopback && parsed.protocol === 'ws:')) {
    throw new Error('ASR_GATEWAY_WSS_REQUIRED')
  }
  if (parsed.pathname !== '/asr') throw new Error('ASR_GATEWAY_PATH_INVALID')
  if (!loopback && !clientToken.trim()) throw new Error('ASR_CLIENT_TOKEN_REQUIRED')
  return parsed.toString()
}

export function createAsrVerificationSession(
  options: AsrVerificationOptions,
  dependencies: AsrVerificationDependencies = defaultDependencies,
): AsrVerificationSession {
  const gatewayUrl = validateAsrGateway(
    options.gatewayUrl,
    options.clientToken,
    options.allowLoopbackWs,
  )
  const maximumMs = options.maxRecordingMs ?? 60_000
  if (!Number.isInteger(maximumMs) || maximumMs < 1_000 || maximumMs > 120_000) {
    throw new Error('ASR_MAX_RECORDING_INVALID')
  }

  let state: AsrVerificationState = 'idle'
  let capture: G2AudioCapture | null = null
  let adapter: AsrAdapter | null = null
  let maximumTimer: unknown = null
  let startPromise: Promise<void> | null = null
  let stopRequested = false
  let cancelled = false
  let terminalError: string | null = null
  const finalSegments = new Map<string, AsrTranscriptResult>()
  const startedAt = dependencies.now()

  const publishState = (next: AsrVerificationState) => {
    state = next
    options.callbacks.onState(next)
    dependencies.logger.write({
      timestamp: new Date().toISOString(),
      event: 'asr.verification_state_changed',
      utteranceId: options.utteranceId,
      state: next,
    })
  }
  const reportError = (errorCode: string) => {
    if (terminalError) return
    terminalError = errorCode
    options.callbacks.onError(errorCode)
    dependencies.logger.write({
      timestamp: new Date().toISOString(),
      event: 'asr.verification_error',
      utteranceId: options.utteranceId,
      errorCode,
      elapsedMs: Math.max(0, Math.round(dependencies.now() - startedAt)),
    })
  }
  const clearMaximumTimer = () => {
    if (maximumTimer !== null) dependencies.clearTimeout(maximumTimer)
    maximumTimer = null
  }
  const handleTranscript = (result: AsrTranscriptResult) => {
    if (cancelled) return
    if (result.isFinal) {
      if (!finalSegments.has(result.segmentId)) finalSegments.set(result.segmentId, result)
      return
    }
    if (finalSegments.has(result.segmentId)) return
    options.callbacks.onPartial(result.text)
  }

  const start = () => {
    if (startPromise) return startPromise
    if (state !== 'idle') return Promise.resolve()
    publishState('connecting')
    startPromise = new Promise<void>((resolve, reject) => {
      let connected = false
      let startFinished = false
      const failStart = (errorCode: string) => {
        if (startFinished) {
          reportError(errorCode)
          publishState('error')
          void capture?.stop()
          adapter?.stop()
          return
        }
        startFinished = true
        reportError(errorCode)
        publishState('error')
        adapter?.stop()
        reject(new Error(errorCode))
      }
      adapter = dependencies.createAdapter({
        url: gatewayUrl,
        ...(options.clientToken.trim()
          ? {
              clientTokenProvider: () => dependencies.requestSessionToken(
                gatewayUrl,
                options.clientToken.trim(),
              ),
            }
          : {}),
        logger: dependencies.logger,
        onState(asrState: Readonly<AsrAdapterState>) {
          if (asrState.status !== 'connected' || connected || startFinished) return
          connected = true
          capture = dependencies.createCapture({
            bridge: options.bridge,
            logger: dependencies.logger,
            onPacket: packet => adapter?.pushAudio(packet),
            onProfile: options.callbacks.onProfile,
            onError: reportError,
          })
          void capture.start().then(() => {
            startFinished = true
            if (cancelled) return capture?.stop().then(() => resolve())
            publishState('recording')
            maximumTimer = dependencies.setTimeout(() => {
              reportError('ASR_MAX_RECORDING_REACHED')
              void stop()
            }, maximumMs)
            resolve()
            if (stopRequested) void stop()
          }).catch(error => failStart(error instanceof Error ? error.message : 'G2_MICROPHONE_OPEN_FAILED'))
        },
        onTranscript: handleTranscript,
        onError: failStart,
      })
      adapter.start()
    })
    return startPromise
  }

  const stop = async () => {
    stopRequested = true
    try {
      await startPromise
    } catch {
      return
    }
    if (cancelled || state === 'completed' || state === 'finishing') return
    clearMaximumTimer()
    publishState('finishing')
    try {
      await capture?.stop()
      await adapter?.finish()
      const finalText = [...finalSegments.values()]
        .sort((left, right) => left.startTimeMs - right.startTimeMs)
        .map(item => item.text.trim())
        .filter(Boolean)
        .join(' ')
      if (!finalText) reportError('ASR_FINAL_MISSING')
      else options.callbacks.onFinal(finalText)
      publishState(terminalError ? 'error' : 'completed')
      dependencies.logger.write({
        timestamp: new Date().toISOString(),
        event: 'asr.verification_finished',
        utteranceId: options.utteranceId,
        finalLength: finalText.length,
        elapsedMs: Math.max(0, Math.round(dependencies.now() - startedAt)),
      })
    } catch (error) {
      reportError(error instanceof Error ? error.message : 'ASR_FINISH_FAILED')
      publishState('error')
    }
  }

  const cancel = async () => {
    if (cancelled) return
    cancelled = true
    stopRequested = false
    clearMaximumTimer()
    try {
      await capture?.stop()
    } finally {
      adapter?.stop()
      publishState('cancelled')
    }
  }

  return { start, stop, cancel, getState: () => state }
}
