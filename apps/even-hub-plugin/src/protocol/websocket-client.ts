import type {
  AckEffect,
  AckStatus,
  EnvelopeV1,
  ErrorCode,
  MessageType,
  PayloadByType,
} from '@even-voice-bridge/protocol/v1/types'
import { validateEnvelope } from '@even-voice-bridge/protocol/v1/validator'

import type { CredentialStore } from '../storage/credential-store.js'
import { createUuidV4 } from '../platform/uuid.js'

const PROTOCOL_VERSION = 1 as const
const AUTH_TIMEOUT_MS = 5_000
const ACK_TIMEOUT_MS = 2_000
const HEARTBEAT_INTERVAL_MS = 10_000
const PONG_TIMEOUT_MS = 5_000
const FINAL_RETRY_TTL_MS = 12_000
const MAX_RECONNECT_DELAY_MS = 8_000

export type ConnectionPhase =
  | 'disconnected'
  | 'connecting'
  | 'authenticating'
  | 'pairing'
  | 'connected'
  | 'reconnecting'
  | 'error'

export interface VoiceBridgeClientConfig {
  host: string
  port: number
  credential: { method: 'paired-token' | 'pairing-token'; token: string }
  autoReconnect: boolean
}

export interface ClientEvents {
  onPhase?(phase: ConnectionPhase): void
  onAck?(messageType: MessageType, status: AckStatus, effect: AckEffect): void
  onError?(code: ErrorCode | 'NETWORK_ERROR', safeMessage: string): void
  onPaired?(): void
  onFinalRetry?(pending: boolean): void
}

export interface SocketLike {
  readonly readyState: number
  onopen: ((event?: unknown) => void) | null
  onmessage: ((event: { data: unknown }) => void) | null
  onerror: ((event?: unknown) => void) | null
  onclose: ((event?: unknown) => void) | null
  send(data: string): void
  close(code?: number, reason?: string): void
}

type SocketFactory = (uri: string) => SocketLike

interface PendingAck {
  type: MessageType
  timer: ReturnType<typeof setTimeout>
}

interface PendingFinal {
  envelope: EnvelopeV1<'text.final'>
  expiresAt: number
  attempts: number
}

interface ClientDependencies {
  socketFactory?: SocketFactory
  now?: () => number
  setTimeoutFn?: typeof setTimeout
  clearTimeoutFn?: typeof clearTimeout
  setIntervalFn?: typeof setInterval
  clearIntervalFn?: typeof clearInterval
  random?: () => number
}

function defaultSocketFactory(uri: string): SocketLike {
  return new WebSocket(uri) as unknown as SocketLike
}

function isPrivateIpv4(host: string) {
  const parts = host.split('.').map(Number)
  if (parts.length !== 4 || parts.some(part => !Number.isInteger(part) || part < 0 || part > 255)) return false
  const [a, b] = parts as [number, number, number, number]
  return a === 10 || a === 127 || (a === 172 && b >= 16 && b <= 31) || (a === 192 && b === 168)
}

export function validateConnectionConfig(config: VoiceBridgeClientConfig): string | null {
  if (!isPrivateIpv4(config.host)) return '只允许 Windows 的私有 IPv4（10.x、172.16-31.x、192.168.x）或本机 127.x。'
  if (!Number.isInteger(config.port) || config.port < 1024 || config.port > 65_535) return '端口必须是 1024 到 65535。'
  if (!/^[A-Za-z0-9._~-]{32,256}$/.test(config.credential.token)) return '配对码/令牌格式不正确。'
  return null
}

export class VoiceBridgeWebSocketClient {
  private socket: SocketLike | null = null
  private config: VoiceBridgeClientConfig | null = null
  private sessionId = createUuidV4()
  private nextSequence = 1
  private authEnvelope: EnvelopeV1<'auth'> | null = null
  private authenticated = false
  private manualDisconnect = true
  private reconnectAttempt = 0
  private reconnectTimer: ReturnType<typeof setTimeout> | null = null
  private heartbeatTimer: ReturnType<typeof setInterval> | null = null
  private authTimer: ReturnType<typeof setTimeout> | null = null
  private pendingAcks = new Map<string, PendingAck>()
  private pendingPings = new Map<string, ReturnType<typeof setTimeout>>()
  private pendingFinal: PendingFinal | null = null
  private mustStartFreshSessionOnReconnect = false
  private sentUtterances = new Map<string, string>()
  private lastFinalMessageId: string | null = null
  private serverSequences = new Map<string, number>()
  private receivedMessageIds = new Set<string>()
  private readonly now: () => number
  private readonly setTimeoutFn: typeof setTimeout
  private readonly clearTimeoutFn: typeof clearTimeout
  private readonly setIntervalFn: typeof setInterval
  private readonly clearIntervalFn: typeof clearInterval
  private readonly random: () => number
  private readonly socketFactory: SocketFactory

  constructor(
    private readonly credentialStore: CredentialStore,
    private readonly events: ClientEvents = {},
    dependencies: ClientDependencies = {},
  ) {
    this.socketFactory = dependencies.socketFactory ?? defaultSocketFactory
    this.now = dependencies.now ?? Date.now
    this.setTimeoutFn = dependencies.setTimeoutFn ?? setTimeout
    this.clearTimeoutFn = dependencies.clearTimeoutFn ?? clearTimeout
    this.setIntervalFn = dependencies.setIntervalFn ?? setInterval
    this.clearIntervalFn = dependencies.clearIntervalFn ?? clearInterval
    this.random = dependencies.random ?? Math.random
  }

  get isAuthenticated() { return this.authenticated }
  get hasPendingFinalRetry() { return this.pendingFinal !== null }
  get lastInsertionMessageId() { return this.lastFinalMessageId }

  connect(config: VoiceBridgeClientConfig) {
    const validationError = validateConnectionConfig(config)
    if (validationError) throw new Error(validationError)
    this.disconnect(true)
    this.config = { ...config, credential: { ...config.credential } }
    this.manualDisconnect = false
    this.resetSession()
    this.openSocket('connecting')
  }

  disconnect(manual = true) {
    this.manualDisconnect = manual
    this.authenticated = false
    this.cancelReconnect()
    this.clearConnectionTimers()
    this.rejectPendingNonFinalAcks()
    if (manual) {
      this.pendingFinal = null
      this.events.onFinalRetry?.(false)
    }
    const socket = this.socket
    this.socket = null
    if (socket && socket.readyState < 2) socket.close(1000, 'Client disconnect')
    this.events.onPhase?.('disconnected')
  }

  simulateNetworkDrop() {
    this.manualDisconnect = false
    this.socket?.close(4000, 'Development network drop')
  }

  sendRecordingStarted(utteranceId: string) {
    return this.sendNew('recording.started', { utteranceId, startedAt: this.utcNow() })
  }

  sendRecordingStopped(utteranceId: string, reason: 'released' | 'user_stopped' | 'cancelled' | 'capture_error' = 'user_stopped') {
    return this.sendNew('recording.stopped', { utteranceId, stoppedAt: this.utcNow(), reason })
  }

  sendPartial(utteranceId: string, text: string, language = 'zh-CN', revision = 1) {
    return this.sendNew('stt.partial', { utteranceId, text, language, revision })
  }

  sendFinal(utteranceId: string, text: string, language = 'zh-CN') {
    const existing = this.sentUtterances.get(utteranceId)
    if (existing) return existing
    const envelope = this.makeEnvelope('text.final', { utteranceId, text, language })
    this.sentUtterances.set(utteranceId, envelope.messageId)
    if (this.sentUtterances.size > 512) {
      const oldest = this.sentUtterances.keys().next().value
      if (oldest) this.sentUtterances.delete(oldest)
    }
    this.lastFinalMessageId = envelope.messageId
    this.pendingFinal = { envelope, expiresAt: this.now() + FINAL_RETRY_TTL_MS, attempts: 0 }
    this.events.onFinalRetry?.(true)
    this.sendEnvelope(envelope, true)
    return envelope.messageId
  }

  sendEnter(gestureId: string = createUuidV4()) {
    return this.sendNew('command.enter', { gesture: 'confirmed_double_press', gestureId })
  }

  sendDeleteLast(gestureId: string = createUuidV4()) {
    if (!this.lastFinalMessageId) throw new Error('没有可安全删除的最近一次语音插入。')
    return this.sendNew('command.delete_last', {
      gesture: 'double_press',
      gestureId,
      targetMessageId: this.lastFinalMessageId,
      strategy: 'exact_last_insertion',
    })
  }

  private resetSession() {
    this.sessionId = createUuidV4()
    this.nextSequence = 1
    this.authEnvelope = null
    this.serverSequences.clear()
    this.receivedMessageIds.clear()
    this.mustStartFreshSessionOnReconnect = false
  }

  private openSocket(phase: 'connecting' | 'reconnecting') {
    if (!this.config || this.manualDisconnect) return
    this.events.onPhase?.(phase)
    const uri = `ws://${this.config.host}:${this.config.port}/voice-bridge/v1`
    let socket: SocketLike
    try {
      socket = this.socketFactory(uri)
    } catch {
      this.networkFailure('无法创建局域网 WebSocket。')
      return
    }
    this.socket = socket
    socket.onopen = () => this.handleOpen(socket)
    socket.onmessage = event => this.handleMessage(socket, event.data)
    socket.onerror = () => this.events.onError?.('NETWORK_ERROR', '局域网连接发生错误。')
    socket.onclose = () => this.handleClose(socket)
  }

  private handleOpen(socket: SocketLike) {
    if (socket !== this.socket || !this.config) return
    this.events.onPhase?.('authenticating')
    this.authEnvelope ??= this.makeEnvelope('auth', this.config.credential)
    this.rawSend(this.authEnvelope)
    this.authTimer = this.setTimeoutFn(() => {
      if (!this.authenticated) socket.close(4001, 'Authentication timeout')
    }, AUTH_TIMEOUT_MS)
  }

  private handleMessage(socket: SocketLike, data: unknown) {
    if (socket !== this.socket || typeof data !== 'string') return
    let candidate: unknown
    try { candidate = JSON.parse(data) } catch {
      this.protocolFailure('INVALID_MESSAGE', 'Windows 返回了无效 JSON。')
      return
    }
    const validation = validateEnvelope(candidate)
    if (!validation.ok) {
      this.protocolFailure('INVALID_MESSAGE', 'Windows 返回了不符合协议 v1 的消息。')
      return
    }
    const message = validation.value
    if (this.receivedMessageIds.has(message.messageId)) return
    const previous = this.serverSequences.get(message.sessionId) ?? 0
    if (message.sequence !== previous + 1) {
      this.protocolFailure('OUT_OF_ORDER', 'Windows 响应顺序异常，已停止本次连接。')
      return
    }
    this.receivedMessageIds.add(message.messageId)
    if (this.receivedMessageIds.size > 2_048) {
      const oldest = this.receivedMessageIds.values().next().value
      if (oldest) this.receivedMessageIds.delete(oldest)
    }
    this.serverSequences.set(message.sessionId, message.sequence)

    switch (message.type) {
      case 'ack': this.handleAck(message); break
      case 'pair.accept': void this.handlePairAccept(message); break
      case 'error': this.handleServerError(message); break
      case 'ping': this.sendNew('pong', { pingId: message.payload.pingId, pingMessageId: message.messageId }); break
      case 'pong': {
        const timer = this.pendingPings.get(message.payload.pingId)
        if (timer) this.clearTimeoutFn(timer)
        this.pendingPings.delete(message.payload.pingId)
        const pending = this.pendingAcks.get(message.payload.pingMessageId)
        if (pending) this.clearTimeoutFn(pending.timer)
        this.pendingAcks.delete(message.payload.pingMessageId)
        break
      }
    }
  }

  private handleServerError(message: EnvelopeV1<'error'>) {
    const { code, message: safeMessage, relatedMessageId } = message.payload
    if (relatedMessageId) {
      const pending = this.pendingAcks.get(relatedMessageId)
      if (pending) {
        this.clearTimeoutFn(pending.timer)
        this.pendingAcks.delete(relatedMessageId)
      }
      if (relatedMessageId === this.pendingFinal?.envelope.messageId) {
        this.pendingFinal = null
        this.events.onFinalRetry?.(false)
      }
      if (pending?.type === 'command.enter' || pending?.type === 'command.delete_last') {
        this.mustStartFreshSessionOnReconnect = false
      }
    }

    this.events.onError?.(code, safeMessage)
    if (code === 'UNAUTHORIZED' || code === 'VERSION_MISMATCH' || code === 'INVALID_MESSAGE' ||
      code === 'OUT_OF_ORDER' || code === 'DUPLICATE') {
      this.stopForFatalError(code)
    }
    // Action-level errors (for example UNSAFE_ACTION or FOCUS_CHANGED) keep
    // the authenticated socket alive. They are not network failures and the
    // rejected final/command must never be retried automatically.
  }

  private handleAck(message: EnvelopeV1<'ack'>) {
    const id = message.payload.acknowledgedMessageId
    const pending = this.pendingAcks.get(id)
    if (pending) {
      this.clearTimeoutFn(pending.timer)
      this.pendingAcks.delete(id)
      this.events.onAck?.(pending.type, message.payload.status, message.payload.effect)
      if (pending.type === 'command.enter' || pending.type === 'command.delete_last') {
        this.mustStartFreshSessionOnReconnect = false
      }
    }
    if (
      id === this.authEnvelope?.messageId &&
      (message.payload.effect === 'authenticated' || message.payload.status === 'ignored_duplicate')
    ) {
      this.authenticated = true
      this.reconnectAttempt = 0
      if (this.authTimer) this.clearTimeoutFn(this.authTimer)
      this.authTimer = null
      if (this.config?.credential.method === 'pairing-token') {
        this.events.onPhase?.('pairing')
        this.sendNew('pair.request', { clientInstanceId: createUuidV4(), clientName: 'Even Hub phone' })
      } else {
        this.events.onPhase?.('connected')
        this.startHeartbeat()
        this.retryFinalAfterReconnect()
      }
    }
    if (id === this.pendingFinal?.envelope.messageId) {
      this.pendingFinal = null
      this.events.onFinalRetry?.(false)
    }
  }

  private async handlePairAccept(message: EnvelopeV1<'pair.accept'>) {
    try {
      await this.credentialStore.setPairedToken(message.payload.pairingToken)
    } catch {
      this.protocolFailure('INTERNAL_ERROR', '长期令牌无法保存，已停止配对。')
      return
    }
    this.events.onPaired?.()
    if (!this.config) return
    this.config = {
      ...this.config,
      credential: { method: 'paired-token', token: message.payload.pairingToken },
    }
    this.authenticated = false
    this.resetSession()
    const socket = this.socket
    this.socket = null
    socket?.close(1000, 'Reconnect with paired credential')
    this.openSocket('reconnecting')
  }

  private handleClose(socket: SocketLike) {
    if (socket !== this.socket) return
    const hasUnacknowledgedNonRetryableAction = [...this.pendingAcks.entries()].some(
      ([id, pending]) => id !== this.pendingFinal?.envelope.messageId &&
        (pending.type === 'command.enter' || pending.type === 'command.delete_last'),
    )
    this.socket = null
    this.authenticated = false
    this.clearConnectionTimers()
    this.rejectPendingNonFinalAcks()
    if (hasUnacknowledgedNonRetryableAction || this.mustStartFreshSessionOnReconnect) {
      // Commands are deliberately dropped, never replayed. A fresh session also
      // prevents their unused sequence numbers from poisoning future traffic.
      this.pendingFinal = null
      this.events.onFinalRetry?.(false)
      this.resetSession()
    }
    if (!this.manualDisconnect && this.config?.autoReconnect) this.scheduleReconnect()
    else this.events.onPhase?.('disconnected')
  }

  private scheduleReconnect() {
    if (this.reconnectTimer) return
    const base = Math.min(500 * 2 ** this.reconnectAttempt, MAX_RECONNECT_DELAY_MS)
    const delay = Math.round(base * (0.8 + this.random() * 0.4))
    this.reconnectAttempt += 1
    this.events.onPhase?.('reconnecting')
    this.reconnectTimer = this.setTimeoutFn(() => {
      this.reconnectTimer = null
      this.openSocket('reconnecting')
    }, delay)
  }

  private retryFinalAfterReconnect() {
    const pending = this.pendingFinal
    if (!pending) return
    if (this.now() > pending.expiresAt || pending.attempts >= 2) {
      this.pendingFinal = null
      this.events.onFinalRetry?.(false)
      return
    }
    this.sendEnvelope(pending.envelope, true)
  }

  private startHeartbeat() {
    if (this.heartbeatTimer) this.clearIntervalFn(this.heartbeatTimer)
    this.heartbeatTimer = this.setIntervalFn(() => {
      if (!this.authenticated) return
      const pingId = createUuidV4()
      this.sendNew('ping', { pingId })
      const timer = this.setTimeoutFn(() => {
        this.pendingPings.delete(pingId)
        this.socket?.close(4002, 'Heartbeat timeout')
      }, PONG_TIMEOUT_MS)
      this.pendingPings.set(pingId, timer)
    }, HEARTBEAT_INTERVAL_MS)
  }

  private sendNew<T extends MessageType>(type: T, payload: PayloadByType[T]) {
    if (!this.authenticated && type !== 'auth') throw new Error('尚未通过 Windows 认证。')
    const envelope = this.makeEnvelope(type, payload)
    this.sendEnvelope(envelope, false)
    return envelope.messageId
  }

  private makeEnvelope<T extends MessageType>(type: T, payload: PayloadByType[T]): EnvelopeV1<T> {
    return {
      protocolVersion: PROTOCOL_VERSION,
      messageId: createUuidV4(),
      sessionId: this.sessionId,
      sequence: this.nextSequence++,
      sentAt: this.utcNow(),
      type,
      payload,
    } as EnvelopeV1<T>
  }

  private sendEnvelope<T extends MessageType>(envelope: EnvelopeV1<T>, allowFinalRetry: boolean) {
    this.rawSend(envelope)
    if (allowFinalRetry && this.pendingFinal) this.pendingFinal.attempts += 1
    const timer = this.setTimeoutFn(() => {
      this.pendingAcks.delete(envelope.messageId)
      if (allowFinalRetry) this.retryFinalAfterReconnect()
      if (envelope.type === 'command.enter' || envelope.type === 'command.delete_last') {
        this.mustStartFreshSessionOnReconnect = true
      }
    }, ACK_TIMEOUT_MS)
    this.pendingAcks.set(envelope.messageId, { type: envelope.type, timer })
  }

  private rawSend(envelope: EnvelopeV1) {
    if (!this.socket || this.socket.readyState !== 1) throw new Error('WebSocket 尚未连接。')
    const validation = validateEnvelope(envelope)
    if (!validation.ok) throw new Error('拒绝发送不符合协议 v1 的消息。')
    this.socket.send(JSON.stringify(envelope))
  }

  private rejectPendingNonFinalAcks() {
    for (const [id, pending] of this.pendingAcks) {
      this.clearTimeoutFn(pending.timer)
      this.pendingAcks.delete(id)
    }
  }

  private clearConnectionTimers() {
    if (this.authTimer) this.clearTimeoutFn(this.authTimer)
    if (this.heartbeatTimer) this.clearIntervalFn(this.heartbeatTimer)
    this.authTimer = null
    this.heartbeatTimer = null
    for (const timer of this.pendingPings.values()) this.clearTimeoutFn(timer)
    this.pendingPings.clear()
  }

  private cancelReconnect() {
    if (this.reconnectTimer) this.clearTimeoutFn(this.reconnectTimer)
    this.reconnectTimer = null
  }

  private protocolFailure(code: ErrorCode, safeMessage: string) {
    this.events.onError?.(code, safeMessage)
    this.stopForFatalError(code)
  }

  private stopForFatalError(code: ErrorCode) {
    this.manualDisconnect = true
    this.authenticated = false
    this.cancelReconnect()
    this.clearConnectionTimers()
    this.rejectPendingNonFinalAcks()
    this.pendingFinal = null
    this.events.onFinalRetry?.(false)
    const socket = this.socket
    this.socket = null
    if (socket && socket.readyState < 2) socket.close(4003, code)
    this.events.onPhase?.('error')
  }

  private networkFailure(safeMessage: string) {
    this.events.onError?.('NETWORK_ERROR', safeMessage)
    this.events.onPhase?.('error')
    if (this.config?.autoReconnect && !this.manualDisconnect) this.scheduleReconnect()
  }

  private utcNow() { return new Date(this.now()).toISOString() }
}
