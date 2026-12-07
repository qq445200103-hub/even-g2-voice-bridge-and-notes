import { createInterface } from 'node:readline'

import type { MessageType } from '@even-voice-bridge/protocol/v1/types'

import { GestureArbiter } from '../src/gesture/gesture-arbiter.js'
import { VoiceBridgeWebSocketClient } from '../src/protocol/websocket-client.js'
import type { CredentialStore } from '../src/storage/credential-store.js'

const uri = new URL(process.argv[2] ?? '')
const token = process.env.EVB_E2E_TOKEN
if (uri.protocol !== 'ws:' || !token) throw new Error('A loopback ws:// URI and EVB_E2E_TOKEN are required.')

class MemoryCredentialStore implements CredentialStore {
  async getPairedToken() { return null }
  async setPairedToken(_token: string) {}
  async clearPairedToken() {}
}

const ackWaiters = new Map<MessageType, Array<() => void>>()
let connectedResolve: (() => void) | undefined
let finished = false
let fatalError: string | null = null
const connected = new Promise<void>(resolve => { connectedResolve = resolve })

const client = new VoiceBridgeWebSocketClient(new MemoryCredentialStore(), {
  onPhase: phase => {
    if (phase === 'connected') connectedResolve?.()
    if (phase === 'error' && !finished) fatalError = 'The live Windows client entered an error phase.'
  },
  onError: (code, message) => { if (!finished) fatalError = `${code}: ${message}` },
  onAck: type => ackWaiters.get(type)?.shift()?.(),
})

function nextAck(type: MessageType) {
  return new Promise<void>(resolve => {
    const waiters = ackWaiters.get(type) ?? []
    waiters.push(resolve)
    ackWaiters.set(type, waiters)
  })
}

function timeout<T>(promise: Promise<T>, label: string) {
  return Promise.race([
    promise,
    new Promise<never>((_, reject) => setTimeout(() => reject(new Error(`${label} timed out.`)), 8_000)),
  ])
}

function waitForContinue() {
  const input = createInterface({ input: process.stdin, terminal: false })
  return new Promise<void>(resolve => input.once('line', () => { input.close(); resolve() }))
}

let utteranceId: string | null = null
const arbiter = new GestureArbiter({
  recordingStarted: () => {
    utteranceId = crypto.randomUUID()
    client.sendRecordingStarted(utteranceId)
  },
  recordingStopped: () => {
    if (!utteranceId) throw new Error('Missing utterance after the V1 stop click.')
    client.sendRecordingStopped(utteranceId, 'user_stopped')
  },
  enterConfirmed: () => { throw new Error('A single-click recording toggle emitted Enter.') },
})
arbiter.setConnected(true)

client.connect({
  host: uri.hostname,
  port: Number(uri.port),
  credential: { method: 'paired-token', token },
  autoReconnect: false,
})
await timeout(connected, 'authentication')

const startedAck = nextAck('recording.started')
arbiter.sdkClick('live-start-click')
await timeout(startedAck, 'recording.started ACK')
const stoppedAck = nextAck('recording.stopped')
arbiter.sdkClick('live-stop-click')
await timeout(stoppedAck, 'recording.stopped ACK')
console.log('TOGGLE_STOPPED_ACK_NO_ENTER')

await timeout(waitForContinue(), 'Windows empty-box assertion')
if (!utteranceId) throw new Error('Missing utterance before fake final.')
const finalAck = nextAck('text.final')
const firstId = client.sendFinal(utteranceId, '这是 Even G2 测试文字', 'zh-CN')
const duplicateId = client.sendFinal(utteranceId, '不应第二次发送', 'zh-CN')
if (duplicateId !== firstId) throw new Error('Duplicate utterance created a second final message.')
await timeout(finalAck, 'text.final ACK')
arbiter.finalInserted()
if (fatalError) throw new Error(fatalError)
console.log('FINAL_ACK_ONCE_NO_ENTER')
finished = true
client.disconnect()
await new Promise(resolve => setTimeout(resolve, 20))
process.exit(0)
