import assert from 'node:assert/strict'
import test from 'node:test'
import type { EvenAppBridge } from '@evenrealities/even_hub_sdk'

import type { AsrAdapter, AsrAdapterState, AsrTranscriptResult } from '../../g2-roadshow-assistant/src/asr/asr-adapter.js'
import type { G2AudioCapture } from '../../g2-roadshow-assistant/src/audio/g2-audio-capture.js'
import { createMemoryLogger } from '../../g2-roadshow-assistant/src/telemetry/structured-logger.js'
import {
  createAsrVerificationSession,
  requestGatewaySessionToken,
  validateAsrGateway,
  type AsrVerificationDependencies,
} from '../src/asr/asr-verification-session.js'

function harness() {
  let adapterOptions: Parameters<AsrVerificationDependencies['createAdapter']>[0] | null = null
  const actions: string[] = []
  const state: AsrAdapterState = { status: 'idle', provider: null, reconnectAttempt: 0, queuedPackets: 0, errorCode: null }
  const adapter: AsrAdapter = {
    start() {
      actions.push('adapter.start')
      adapterOptions?.onState({ ...state, status: 'connected', provider: 'mock' })
    },
    async finish() { actions.push('adapter.finish') },
    stop() { actions.push('adapter.stop') },
    pushAudio() { actions.push('adapter.audio') },
    getState: () => state,
  }
  const capture: G2AudioCapture = {
    async start() { actions.push('capture.start') },
    async stop() { actions.push('capture.stop') },
    getProfile: () => ({
      frameCount: 0, totalBytes: 0, observedFrameBytes: [], latestFrameBytes: null,
      latestIntervalMs: null, intervalP50Ms: null, intervalP95Ms: null,
      timestampRule: 'monotonic_arrival_plus_sample_count',
    }),
  }
  const timers = new Map<number, () => void>()
  let timerId = 0
  const dependencies: AsrVerificationDependencies = {
    createAdapter(options) { adapterOptions = options; return adapter },
    createCapture() { return capture },
    async requestSessionToken() { return 'one-time-session-token-with-safe-length' },
    logger: createMemoryLogger(),
    setTimeout(callback) { const id = ++timerId; timers.set(id, callback); return id },
    clearTimeout(handle) { timers.delete(handle as number) },
    now: () => 100,
  }
  return {
    actions,
    dependencies,
    adapterOptions: () => adapterOptions,
    transcript(result: AsrTranscriptResult) { adapterOptions?.onTranscript(result) },
    runTimer() { const callback = timers.values().next().value as (() => void) | undefined; callback?.() },
  }
}

const finalResult: AsrTranscriptResult = {
  segmentId: 'session:0', revision: 1, text: '真实识别测试', isFinal: true,
  speakerId: 0, startTimeMs: 0, endTimeMs: 500, latencyMs: 100,
}

test('verification reuses capture/adapter lifecycle and exposes final only to its memory callback', async () => {
  const fixture = harness()
  const finals: string[] = []
  const errors: string[] = []
  const session = createAsrVerificationSession({
    bridge: {} as EvenAppBridge,
    gatewayUrl: 'wss://asr.example.test/asr',
    clientToken: 'ephemeral-token',
    utteranceId: 'utterance-1',
    callbacks: {
      onState: () => undefined,
      onPartial: () => undefined,
      onFinal: text => finals.push(text),
      onProfile: () => undefined,
      onError: code => errors.push(code),
    },
  }, fixture.dependencies)

  await session.start()
  assert.equal(
    await fixture.adapterOptions()?.clientTokenProvider?.(),
    'one-time-session-token-with-safe-length',
  )
  fixture.transcript(finalResult)
  fixture.transcript(finalResult)
  await session.stop()

  assert.deepEqual(fixture.actions, ['adapter.start', 'capture.start', 'capture.stop', 'adapter.finish'])
  assert.deepEqual(finals, ['真实识别测试'])
  assert.deepEqual(errors, [])
  assert.equal(JSON.stringify((fixture.dependencies.logger as ReturnType<typeof createMemoryLogger>).events).includes('真实识别测试'), false)
});

test('empty audio/final finishes safely with ASR_FINAL_MISSING', async () => {
  const fixture = harness()
  const errors: string[] = []
  const session = createAsrVerificationSession({
    bridge: {} as EvenAppBridge,
    gatewayUrl: 'ws://localhost:8787/asr',
    clientToken: '',
    utteranceId: 'empty',
    allowLoopbackWs: true,
    callbacks: {
      onState: () => undefined, onPartial: () => undefined, onFinal: () => undefined,
      onProfile: () => undefined, onError: code => errors.push(code),
    },
  }, fixture.dependencies)
  await session.start()
  await session.stop()
  assert.deepEqual(errors, ['ASR_FINAL_MISSING'])
  assert.equal(session.getState(), 'error')
});

test('maximum recording timer closes capture instead of recording forever', async () => {
  const fixture = harness()
  const errors: string[] = []
  const session = createAsrVerificationSession({
    bridge: {} as EvenAppBridge,
    gatewayUrl: 'wss://asr.example.test/asr', clientToken: 'token', utteranceId: 'timeout',
    maxRecordingMs: 1_000,
    callbacks: {
      onState: () => undefined, onPartial: () => undefined, onFinal: () => undefined,
      onProfile: () => undefined, onError: code => errors.push(code),
    },
  }, fixture.dependencies)
  await session.start()
  fixture.runTimer()
  await new Promise(resolve => setImmediate(resolve))
  assert.equal(errors.includes('ASR_MAX_RECORDING_REACHED'), true)
  assert.equal(fixture.actions.includes('capture.stop'), true)
});

test('cancellation closes microphone and ASR without producing a final', async () => {
  const fixture = harness()
  const finals: string[] = []
  const session = createAsrVerificationSession({
    bridge: {} as EvenAppBridge,
    gatewayUrl: 'wss://asr.example.test/asr', clientToken: 'token', utteranceId: 'cancel',
    callbacks: {
      onState: () => undefined, onPartial: () => undefined, onFinal: text => finals.push(text),
      onProfile: () => undefined, onError: () => undefined,
    },
  }, fixture.dependencies)
  await session.start()
  await session.cancel()
  assert.deepEqual(fixture.actions, ['adapter.start', 'capture.start', 'capture.stop', 'adapter.stop'])
  assert.deepEqual(finals, [])
});

test('gateway validation forbids URL credentials and non-TLS remote audio', () => {
  assert.throws(() => validateAsrGateway('ws://192.0.2.10:8787/asr', 'token'), /ASR_GATEWAY_WSS_REQUIRED/)
  assert.throws(() => validateAsrGateway('wss://user:contact@example.com/asr', 'token'), /CREDENTIALS_FORBIDDEN/)
  assert.throws(() => validateAsrGateway('wss://asr.example/asr', ''), /ASR_CLIENT_TOKEN_REQUIRED/)
  assert.equal(validateAsrGateway('ws://localhost:8787/asr', '', true), 'ws://localhost:8787/asr')
});

test('session auth uses Authorization and returns only the short-lived token', async () => {
  const longToken = 'long-term-gateway-token-that-must-not-be-logged'
  let requestedUrl = ''
  let authorization = ''
  const fakeFetch = (async (input: string | URL | Request, init?: RequestInit) => {
    requestedUrl = input.toString()
    authorization = new Headers(init?.headers).get('Authorization') ?? ''
    return new Response(JSON.stringify({
      token: 'one-time-token-with-at-least-thirty-two-characters',
      expiresInSeconds: 60,
    }), { status: 200, headers: { 'content-type': 'application/json' } })
  }) as typeof fetch

  const result = await requestGatewaySessionToken(
    'wss://voice.example.test/asr',
    longToken,
    fakeFetch,
  )

  assert.equal(requestedUrl, 'https://voice.example.test/auth/session')
  assert.equal(authorization, `Bearer ${longToken}`)
  assert.equal(result, 'one-time-token-with-at-least-thirty-two-characters')
})

test('session auth reports a stable code without echoing the long token', async () => {
  const longToken = 'long-term-gateway-token-that-must-not-be-echoed'
  const fakeFetch = (async () => new Response(null, { status: 401 })) as typeof fetch
  await assert.rejects(
    requestGatewaySessionToken('wss://voice.example.test/asr', longToken, fakeFetch),
    error => error instanceof Error &&
      error.message === 'ASR_GATEWAY_UNAUTHORIZED' &&
      !error.message.includes(longToken),
  )
})
