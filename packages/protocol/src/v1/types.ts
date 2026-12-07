export const PROTOCOL_VERSION = 1 as const

export const ACK_TIMEOUT_MS = 2_000 as const
export const HEARTBEAT_INTERVAL_MS = 10_000 as const
export const PONG_TIMEOUT_MS = 5_000 as const
export const MAX_MISSED_HEARTBEATS = 3 as const
export const DEDUP_CACHE_TTL_MS = 86_400_000 as const
export const DEDUP_CACHE_MAX_ENTRIES = 10_000 as const

export const MESSAGE_TYPES = [
  'hello',
  'auth',
  'pair.request',
  'pair.accept',
  'recording.started',
  'recording.stopped',
  'stt.partial',
  'text.final',
  'command.enter',
  'command.delete_last',
  'ack',
  'error',
  'ping',
  'pong',
] as const

export type MessageType = (typeof MESSAGE_TYPES)[number]

export const ERROR_CODES = [
  'UNAUTHORIZED',
  'VERSION_MISMATCH',
  'INVALID_MESSAGE',
  'OUT_OF_ORDER',
  'DUPLICATE',
  'UNSAFE_ACTION',
  'STT_FAILED',
  'FOCUS_CHANGED',
  'INTERNAL_ERROR',
] as const

export type ErrorCode = (typeof ERROR_CODES)[number]
export type Uuid = string
export type UtcTimestamp = string

export interface PayloadByType {
  hello: {
    role: 'even-hub-plugin' | 'windows-voice-bridge'
    appVersion: string
    supportedProtocolVersions: number[]
  }
  auth: {
    method: 'paired-token' | 'pairing-token'
    token: string
  }
  'pair.request': {
    clientInstanceId: Uuid
    clientName: string
  }
  'pair.accept': {
    pairingId: Uuid
    pairingToken: string
    acceptedAt: UtcTimestamp
  }
  'recording.started': {
    utteranceId: Uuid
    startedAt: UtcTimestamp
  }
  'recording.stopped': {
    utteranceId: Uuid
    stoppedAt: UtcTimestamp
    reason: 'released' | 'user_stopped' | 'cancelled' | 'capture_error'
  }
  'stt.partial': {
    utteranceId: Uuid
    text: string
    language: string
    revision: number
  }
  'text.final': {
    utteranceId: Uuid
    text: string
    language: string
  }
  'command.enter': {
    gesture: 'confirmed_double_press'
    gestureId: Uuid
  }
  'command.delete_last': {
    gesture: 'double_press'
    gestureId: Uuid
    targetMessageId: Uuid
    strategy: 'exact_last_insertion'
  }
  ack: {
    acknowledgedMessageId: Uuid
    status: AckStatus
    effect: AckEffect
  }
  error: {
    code: ErrorCode
    message: string
    retryable: boolean
    relatedMessageId?: Uuid
  }
  ping: {
    pingId: Uuid
  }
  pong: {
    pingId: Uuid
    pingMessageId: Uuid
  }
}

export type AckStatus = 'accepted' | 'applied' | 'ignored_duplicate' | 'rejected'
export type AckEffect =
  | 'none'
  | 'authenticated'
  | 'pairing_accepted'
  | 'status_updated'
  | 'preview_updated'
  | 'text_inserted'
  | 'enter_executed'
  | 'delete_executed'

interface EnvelopeFields<T extends MessageType> {
  protocolVersion: typeof PROTOCOL_VERSION
  messageId: Uuid
  sessionId: Uuid
  sequence: number
  sentAt: UtcTimestamp
  type: T
  payload: PayloadByType[T]
}

export type EnvelopeV1<T extends MessageType = MessageType> = T extends MessageType
  ? EnvelopeFields<T>
  : never

export type ProtocolAction =
  | { kind: 'authenticated' }
  | { kind: 'peer_hello'; role: PayloadByType['hello']['role']; appVersion: string }
  | { kind: 'request_pairing'; clientInstanceId: Uuid; clientName: string }
  | { kind: 'set_status'; status: 'recording' | 'recognizing' }
  | { kind: 'preview_text'; utteranceId: Uuid; text: string; language: string; revision: number }
  | { kind: 'insert_text'; messageId: Uuid; utteranceId: Uuid; text: string; language: string }
  | { kind: 'execute_enter'; gestureId: Uuid }
  | {
      kind: 'delete_last_safely'
      gestureId: Uuid
      targetMessageId: Uuid
      strategy: 'exact_last_insertion'
    }
  | { kind: 'peer_ack'; acknowledgedMessageId: Uuid; status: AckStatus; effect: AckEffect }
  | { kind: 'peer_error'; code: ErrorCode; retryable: boolean; relatedMessageId?: Uuid }
  | { kind: 'reply_pong'; pingId: Uuid; pingMessageId: Uuid }
  | { kind: 'heartbeat_received'; pingId: Uuid }

export interface ProtocolAck {
  acknowledgedMessageId: Uuid
  status: AckStatus
  effect: AckEffect
}

export interface ProtocolError {
  code: ErrorCode
  message: string
  retryable: boolean
  relatedMessageId?: Uuid
}

export interface ReceiveResult {
  action?: ProtocolAction
  ack?: ProtocolAck
  error?: ProtocolError
}
