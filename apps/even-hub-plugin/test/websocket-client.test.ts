import assert from 'node:assert/strict'
import { describe, it } from 'node:test'

import type { EnvelopeV1, MessageType, PayloadByType } from '@even-voice-bridge/protocol/v1/types'

import { VoiceBridgeWebSocketClient, type SocketLike } from '../src/protocol/websocket-client.js'
import type { CredentialStore } from '../src/storage/credential-store.js'
import { FakeClock } from './fake-clock.js'

const TOKEN = 'test-only-paired-token-000000000001'
const SERVER_SESSION = '10000000-0000-4000-8000-000000000001'

class MemoryCredentialStore implements CredentialStore {
  token: string | null = null
  async getPairedToken() { return this.token }
  async setPairedToken(token: string) { this.token = token }
  async clearPairedToken() { this.token = null }
}

class FakeSocket implements SocketLike {
  readyState = 0
  onopen: (() => void) | null = null
  onmessage: ((event: { data: unknown }) => void) | null = null
  onerror: (() => void) | null = null
  onclose: (() => void) | null = null
  sent: EnvelopeV1[] = []

  open() { this.readyState = 1; this.onopen?.() }
  message(message: EnvelopeV1) { this.onmessage?.({ data: JSON.stringify(message) }) }
  send(data: string) { this.sent.push(JSON.parse(data) as EnvelopeV1) }
  close() { this.readyState = 3; this.onclose?.() }
}

function serverEnvelope<T extends MessageType>(
  sequence: number,
  type: T,
  payload: PayloadByType[T],
  sessionId = SERVER_SESSION,
): EnvelopeV1<T> {
  return {
    protocolVersion: 1,
    messageId: crypto.randomUUID(),
    sessionId,
    sequence,
    sentAt: new Date(0).toISOString(),
    type,
    payload,
  } as EnvelopeV1<T>
}

function setup(method: 'paired-token' | 'pairing-token' = 'paired-token') {
  const sockets: FakeSocket[] = []
  const clock = new FakeClock()
  const store = new MemoryCredentialStore()
  const phases: string[] = []
  const errors: string[] = []
  const client = new VoiceBridgeWebSocketClient(store, {
    onPhase: phase => phases.push(phase),
    onError: code => errors.push(code),
  }, {
    socketFactory: () => {
      const socket = new FakeSocket()
      sockets.push(socket)
      return socket
    },
    now: clock.now,
    setTimeoutFn: clock.setTimeout as typeof setTimeout,
    clearTimeoutFn: clock.clearTimeout as typeof clearTimeout,
    setIntervalFn: clock.setInterval as typeof setInterval,
    clearIntervalFn: clock.clearInterval as typeof clearInterval,
    random: () => 0,
  })
  client.connect({
    host: '127.0.0.1',
    port: 43127,
    credential: { method, token: TOKEN },
    autoReconnect: true,
  })
  const socket = sockets[0]!
  socket.open()
  const auth = socket.sent[0] as EnvelopeV1<'auth'>
  socket.message(serverEnvelope(1, 'ack', {
    acknowledgedMessageId: auth.messageId,
    status: 'applied',
    effect: 'authenticated',
  }))
  return { client, socket, sockets, clock, store, phases, errors, auth }
}

describe('WebSocket protocol v1 phone client', () => {
  it('sends auth first, validates server sequence, and answers ping with pong', () => {
    const { client, socket, errors } = setup()
    assert.equal(socket.sent[0]?.type, 'auth')
    socket.message(serverEnvelope(2, 'ping', { pingId: '20000000-0000-4000-8000-000000000001' }))
    const pong = socket.sent.at(-1) as EnvelopeV1<'pong'>
    assert.equal(pong.type, 'pong')
    assert.equal(pong.payload.pingMessageId.length, 36)

    socket.message(serverEnvelope(4, 'ping', { pingId: '20000000-0000-4000-8000-000000000002' }))
    assert.deepEqual(errors, ['OUT_OF_ORDER'])
    assert.equal(client.isAuthenticated, false)
  })

  it('stores pair.accept through the credential abstraction and never displays/logs it', async () => {
    const { socket, store } = setup('pairing-token')
    assert.equal(socket.sent[1]?.type, 'pair.request')
    socket.message(serverEnvelope(2, 'ack', {
      acknowledgedMessageId: socket.sent[1]!.messageId,
      status: 'applied',
      effect: 'pairing_accepted',
    }))
    socket.message(serverEnvelope(3, 'pair.accept', {
      pairingId: '30000000-0000-4000-8000-000000000001',
      pairingToken: TOKEN,
      acceptedAt: new Date(0).toISOString(),
    }))
    await Promise.resolve()
    assert.equal(store.token, TOKEN)
  })

  it('never queues or replays Enter/delete after a disconnect', () => {
    const { client, socket, sockets, clock } = setup()
    client.sendFinal('40000000-0000-4000-8000-000000000001', 'test', 'en-US')
    const final = socket.sent.at(-1)!
    socket.message(serverEnvelope(2, 'ack', {
      acknowledgedMessageId: final.messageId,
      status: 'applied',
      effect: 'text_inserted',
    }))
    client.sendEnter('40000000-0000-4000-8000-000000000002')
    const enter = socket.sent.at(-1) as EnvelopeV1<'command.enter'>
    assert.equal(enter.payload.gesture, 'confirmed_double_press')
    client.sendDeleteLast('40000000-0000-4000-8000-000000000003')
    socket.close()
    clock.advance(500)
    const reconnected = sockets[1]!
    reconnected.open()
    assert.deepEqual(reconnected.sent.map(message => message.type), ['auth'])
  })

  it('retries one still-valid final with the same messageId but never creates a second final', () => {
    const { client, socket, sockets, clock, auth } = setup()
    const messageId = client.sendFinal('50000000-0000-4000-8000-000000000001', 'safe retry', 'en-US')
    const original = socket.sent.at(-1) as EnvelopeV1<'text.final'>
    assert.equal(original.messageId, messageId)
    socket.close()
    clock.advance(500)
    const reconnected = sockets[1]!
    reconnected.open()
    assert.equal(reconnected.sent[0]?.messageId, auth.messageId)
    reconnected.message(serverEnvelope(1, 'ack', {
      acknowledgedMessageId: auth.messageId,
      status: 'ignored_duplicate',
      effect: 'none',
    }, '10000000-0000-4000-8000-000000000002'))
    const finals = reconnected.sent.filter(message => message.type === 'text.final')
    assert.equal(finals.length, 1)
    assert.equal(finals[0]?.messageId, messageId)
  })

  it('deduplicates final by utteranceId before anything reaches the wire', () => {
    const { client, socket } = setup()
    const utterance = '60000000-0000-4000-8000-000000000001'
    const first = client.sendFinal(utterance, 'first', 'en-US')
    const second = client.sendFinal(utterance, 'changed', 'en-US')
    assert.equal(second, first)
    assert.equal(socket.sent.filter(message => message.type === 'text.final').length, 1)
  })

  it('manual disconnect clears a pending final instead of replaying it later', () => {
    const { client, socket } = setup()
    client.sendFinal('70000000-0000-4000-8000-000000000001', 'do not replay', 'en-US')
    assert.equal(client.hasPendingFinalRetry, true)
    client.disconnect()
    assert.equal(socket.readyState, 3)
    assert.equal(client.hasPendingFinalRetry, false)
  })

  it('stops automatic reconnect after an authentication rejection', () => {
    const { socket, sockets, clock, phases, errors, auth } = setup()
    socket.message(serverEnvelope(2, 'error', {
      code: 'UNAUTHORIZED',
      message: 'Authentication is required.',
      retryable: false,
      relatedMessageId: auth.messageId,
    }))

    clock.advance(60_000)

    assert.deepEqual(errors, ['UNAUTHORIZED'])
    assert.equal(phases.at(-1), 'error')
    assert.equal(sockets.length, 1)
  })

  it('keeps the connection and never retries a final rejected by the safe input policy', () => {
    const { client, socket, clock, phases, errors } = setup()
    const finalId = client.sendFinal('70000000-0000-4000-8000-000000000002', 'blocked', 'en-US')
    socket.message(serverEnvelope(2, 'error', {
      code: 'UNSAFE_ACTION',
      message: 'The safe test box must have focus.',
      retryable: false,
      relatedMessageId: finalId,
    }))

    const sentBeforeTimeout = socket.sent.length
    clock.advance(3_000)

    assert.deepEqual(errors, ['UNSAFE_ACTION'])
    assert.equal(phases.includes('error'), false)
    assert.equal(client.isAuthenticated, true)
    assert.equal(client.hasPendingFinalRetry, false)
    assert.equal(socket.sent.length, sentBeforeTimeout)
  })

  it('rejects non-RFC1918 hosts before opening a socket', () => {
    const client = new VoiceBridgeWebSocketClient(new MemoryCredentialStore())
    assert.throws(() => client.connect({
      host: '8.8.8.8',
      port: 43127,
      credential: { method: 'paired-token', token: TOKEN },
      autoReconnect: false,
    }), /私有 IPv4/)
  })
})
