import { createHash } from 'node:crypto'

import {
  DEDUP_CACHE_MAX_ENTRIES,
  DEDUP_CACHE_TTL_MS,
  PROTOCOL_VERSION,
  type AckEffect,
  type EnvelopeV1,
  type ProtocolAction,
  type ProtocolError,
  type ReceiveResult,
} from './types.js'
import { validateEnvelope } from './validator.js'

interface CacheEntry {
  fingerprint: string
  seenAt: number
}

interface ReceiverOptions {
  authenticate(token: string): boolean
  now?: () => number
  cacheTtlMs?: number
  cacheLimit?: number
}

export class ProtocolV1Receiver {
  private authenticated = false
  private readonly seenMessages = new Map<string, CacheEntry>()
  private readonly appliedUtterances = new Map<string, number>()
  private readonly appliedGestures = new Map<string, number>()
  private readonly lastSequenceBySession = new Map<string, number>()
  private readonly now: () => number
  private readonly cacheTtlMs: number
  private readonly cacheLimit: number

  constructor(private readonly options: ReceiverOptions) {
    this.now = options.now ?? Date.now
    this.cacheTtlMs = options.cacheTtlMs ?? DEDUP_CACHE_TTL_MS
    this.cacheLimit = options.cacheLimit ?? DEDUP_CACHE_MAX_ENTRIES
  }

  resetConnection() {
    this.authenticated = false
    this.pruneCaches()
  }

  receive(candidate: unknown): ReceiveResult {
    if (
      isRecord(candidate) &&
      typeof candidate.protocolVersion === 'number' &&
      candidate.protocolVersion !== PROTOCOL_VERSION
    ) {
      return this.fail('VERSION_MISMATCH', `Only protocol version ${PROTOCOL_VERSION} is supported.`, false)
    }

    const validation = validateEnvelope(candidate)
    if (!validation.ok) {
      return this.fail('INVALID_MESSAGE', validation.errors.join('; ').slice(0, 256), false)
    }

    const message = validation.value
    this.pruneCaches()

    if (!this.authenticated && message.type !== 'auth') {
      return this.fail('UNAUTHORIZED', 'auth must be the first validated message on this connection.', false, message.messageId)
    }

    const replay = this.replayResult(message)
    if (replay) return replay

    if (this.authenticated && message.type === 'auth') {
      return this.fail(
        'INVALID_MESSAGE',
        'auth is allowed only as the first validated message on a connection.',
        false,
        message.messageId,
      )
    }

    if (message.type === 'pair.accept') {
      return this.fail(
        'INVALID_MESSAGE',
        'pair.accept is sent by Windows and cannot be received by the Windows bridge.',
        false,
        message.messageId,
      )
    }

    const sequenceError = this.checkSequence(message)
    if (sequenceError) return sequenceError

    if (message.type === 'auth') {
      if (!this.options.authenticate(message.payload.token)) {
        return this.fail('UNAUTHORIZED', 'The pairing token was rejected.', false, message.messageId)
      }

      this.authenticated = true
      this.acceptSequence(message)
      this.rememberMessage(message)
      return this.applied(message.messageId, 'authenticated', { kind: 'authenticated' })
    }

    const routed = this.route(message)
    this.acceptSequence(message)
    this.rememberMessage(message)
    return routed
  }

  private route(
    message: Exclude<EnvelopeV1, EnvelopeV1<'auth' | 'pair.accept'>>,
  ): ReceiveResult {
    switch (message.type) {
      case 'hello':
        return this.accepted(message.messageId, {
          kind: 'peer_hello',
          role: message.payload.role,
          appVersion: message.payload.appVersion,
        })
      case 'pair.request':
        return this.accepted(message.messageId, {
          kind: 'request_pairing',
          clientInstanceId: message.payload.clientInstanceId,
          clientName: message.payload.clientName,
        })
      case 'recording.started':
        return this.accepted(message.messageId, {
          kind: 'set_status',
          status: 'recording',
        })
      case 'recording.stopped':
        return this.accepted(message.messageId, {
          kind: 'set_status',
          status: 'recognizing',
        })
      case 'stt.partial':
        return this.accepted(message.messageId, {
          kind: 'preview_text',
          utteranceId: message.payload.utteranceId,
          text: message.payload.text,
          language: message.payload.language,
          revision: message.payload.revision,
        })
      case 'text.final':
        if (this.appliedUtterances.has(message.payload.utteranceId)) {
          return this.ignoredDuplicate(message.messageId)
        }
        this.rememberBounded(this.appliedUtterances, message.payload.utteranceId)
        return this.accepted(message.messageId, {
          kind: 'insert_text',
          messageId: message.messageId,
          utteranceId: message.payload.utteranceId,
          text: message.payload.text,
          language: message.payload.language,
        })
      case 'command.enter':
        if (this.appliedGestures.has(message.payload.gestureId)) {
          return this.ignoredDuplicate(message.messageId)
        }
        this.rememberBounded(this.appliedGestures, message.payload.gestureId)
        return this.accepted(message.messageId, {
          kind: 'execute_enter',
          gestureId: message.payload.gestureId,
        })
      case 'command.delete_last':
        if (this.appliedGestures.has(message.payload.gestureId)) {
          return this.ignoredDuplicate(message.messageId)
        }
        this.rememberBounded(this.appliedGestures, message.payload.gestureId)
        return this.accepted(message.messageId, {
          kind: 'delete_last_safely',
          gestureId: message.payload.gestureId,
          targetMessageId: message.payload.targetMessageId,
          strategy: message.payload.strategy,
        })
      case 'ack':
        return {
          action: {
            kind: 'peer_ack',
            acknowledgedMessageId: message.payload.acknowledgedMessageId,
            status: message.payload.status,
            effect: message.payload.effect,
          },
        }
      case 'error': {
        const action: ProtocolAction = {
          kind: 'peer_error',
          code: message.payload.code,
          retryable: message.payload.retryable,
          ...(message.payload.relatedMessageId === undefined
            ? {}
            : { relatedMessageId: message.payload.relatedMessageId }),
        }
        return { action }
      }
      case 'ping':
        return {
          action: {
            kind: 'reply_pong',
            pingId: message.payload.pingId,
            pingMessageId: message.messageId,
          },
        }
      case 'pong':
        return {
          action: {
            kind: 'heartbeat_received',
            pingId: message.payload.pingId,
          },
        }
    }
  }

  private checkSequence(message: EnvelopeV1): ReceiveResult | undefined {
    const expected = (this.lastSequenceBySession.get(message.sessionId) ?? 0) + 1
    if (message.sequence !== expected) {
      return this.fail(
        'OUT_OF_ORDER',
        `Expected sequence ${expected}, received ${message.sequence}.`,
        true,
        message.messageId,
      )
    }
    return undefined
  }

  private acceptSequence(message: EnvelopeV1) {
    this.lastSequenceBySession.set(message.sessionId, message.sequence)
  }

  private replayResult(message: EnvelopeV1): ReceiveResult | undefined {
    const existing = this.seenMessages.get(message.messageId)
    if (!existing) return undefined

    if (existing.fingerprint !== fingerprint(message)) {
      return this.fail('DUPLICATE', 'messageId was reused with different content.', false, message.messageId)
    }

    return this.ignoredDuplicate(message.messageId)
  }

  private rememberMessage(message: EnvelopeV1) {
    this.seenMessages.set(message.messageId, {
      fingerprint: fingerprint(message),
      seenAt: this.now(),
    })
    this.trimOldest(this.seenMessages)
  }

  private rememberBounded(cache: Map<string, number>, id: string) {
    cache.set(id, this.now())
    this.trimOldest(cache)
  }

  private pruneCaches() {
    const threshold = this.now() - this.cacheTtlMs
    pruneOlderThan(this.seenMessages, threshold, entry => entry.seenAt)
    pruneOlderThan(this.appliedUtterances, threshold, value => value)
    pruneOlderThan(this.appliedGestures, threshold, value => value)
  }

  private trimOldest<T>(cache: Map<string, T>) {
    while (cache.size > this.cacheLimit) {
      const oldest = cache.keys().next().value as string | undefined
      if (oldest === undefined) return
      cache.delete(oldest)
    }
  }

  private accepted(messageId: string, action: ProtocolAction): ReceiveResult {
    return {
      action,
      ack: { acknowledgedMessageId: messageId, status: 'accepted', effect: 'none' },
    }
  }

  private applied(messageId: string, effect: AckEffect, action: ProtocolAction): ReceiveResult {
    return {
      action,
      ack: { acknowledgedMessageId: messageId, status: 'applied', effect },
    }
  }

  private ignoredDuplicate(messageId: string): ReceiveResult {
    return {
      ack: { acknowledgedMessageId: messageId, status: 'ignored_duplicate', effect: 'none' },
    }
  }

  private fail(
    code: ProtocolError['code'],
    message: string,
    retryable: boolean,
    relatedMessageId?: string,
  ): ReceiveResult {
    return {
      error: {
        code,
        message,
        retryable,
        ...(relatedMessageId === undefined ? {} : { relatedMessageId }),
      },
    }
  }
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

function fingerprint(message: EnvelopeV1) {
  return createHash('sha256').update(canonicalJson(message)).digest('hex')
}

function canonicalJson(value: unknown): string {
  if (Array.isArray(value)) {
    return `[${value.map(canonicalJson).join(',')}]`
  }

  if (isRecord(value)) {
    return `{${Object.keys(value)
      .sort()
      .map(key => `${JSON.stringify(key)}:${canonicalJson(value[key])}`)
      .join(',')}}`
  }

  const serialized = JSON.stringify(value)
  if (serialized === undefined) throw new TypeError('Envelope contains a non-JSON value.')
  return serialized
}

function pruneOlderThan<T>(cache: Map<string, T>, threshold: number, timestampOf: (value: T) => number) {
  for (const [key, value] of cache) {
    if (timestampOf(value) < threshold) cache.delete(key)
  }
}
