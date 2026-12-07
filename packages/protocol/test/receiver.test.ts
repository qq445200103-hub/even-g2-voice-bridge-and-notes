import assert from 'node:assert/strict'
import test from 'node:test'

import { ProtocolV1Receiver } from '../src/v1/receiver.js'
import type { EnvelopeV1, MessageType, PayloadByType } from '../src/v1/types.js'

const sessionId = '10000000-0000-4000-8000-000000000001'
const token = 'test-only-pairing-token-000000000000'

function uuid(index: number) {
  return `00000000-0000-4000-8000-${String(index).padStart(12, '0')}`
}

function message<T extends MessageType>(
  type: T,
  sequence: number,
  payload: PayloadByType[T],
  messageIndex = sequence,
): EnvelopeV1<T> {
  return {
    protocolVersion: 1,
    messageId: uuid(messageIndex),
    sessionId,
    sequence,
    sentAt: '2026-08-13T02:00:00.000Z',
    type,
    payload,
  } as EnvelopeV1<T>
}

function receiver() {
  return new ProtocolV1Receiver({ authenticate: candidate => candidate === token })
}

function authenticate(target: ProtocolV1Receiver, sequence = 1, messageIndex = sequence) {
  return target.receive(message('auth', sequence, { method: 'paired-token', token }, messageIndex))
}

test('auth is the first validated message and a wrong token is unauthorized', () => {
  const target = receiver()
  const premature = target.receive(message('hello', 1, {
    role: 'even-hub-plugin',
    appVersion: '0.1.0',
    supportedProtocolVersions: [1],
  }))
  assert.equal(premature.error?.code, 'UNAUTHORIZED')

  const wrong = target.receive(message('auth', 1, {
    method: 'paired-token',
    token: 'wrong-test-token-0000000000000000',
  }, 20))
  assert.equal(wrong.error?.code, 'UNAUTHORIZED')

  const accepted = authenticate(target, 1, 21)
  assert.equal(accepted.action?.kind, 'authenticated')
})

test('a new auth message is rejected after the connection is authenticated', () => {
  const target = receiver()
  authenticate(target)

  const repeatedAuth = target.receive(message('auth', 2, {
    method: 'paired-token',
    token,
  }, 22))

  assert.equal(repeatedAuth.error?.code, 'INVALID_MESSAGE')
  assert.equal(repeatedAuth.action, undefined)
})

test('the Windows receiver rejects a pair.accept sent in the wrong direction', () => {
  const target = receiver()
  authenticate(target)
  const result = target.receive(message('pair.accept', 2, {
    pairingId: uuid(23),
    pairingToken: 'test-only-new-pairing-token-0000000001',
    acceptedAt: '2026-08-13T02:00:00.000Z',
  }, 24))

  assert.equal(result.error?.code, 'INVALID_MESSAGE')
  assert.equal(result.action, undefined)
})

test('recording.stopped only changes status to recognizing and never inserts or sends', () => {
  const target = receiver()
  authenticate(target)
  const utteranceId = uuid(100)

  const started = target.receive(message('recording.started', 2, {
    utteranceId,
    startedAt: '2026-08-13T02:00:01.000Z',
  }))
  const stopped = target.receive(message('recording.stopped', 3, {
    utteranceId,
    stoppedAt: '2026-08-13T02:00:03.000Z',
    reason: 'released',
  }))

  assert.deepEqual(started.action, { kind: 'set_status', status: 'recording' })
  assert.deepEqual(stopped.action, { kind: 'set_status', status: 'recognizing' })
  assert.notEqual(stopped.action?.kind, 'insert_text')
  assert.notEqual(stopped.action?.kind, 'execute_enter')
})

test('stt.partial previews only; text.final inserts once and never implies Enter', () => {
  const target = receiver()
  authenticate(target)
  const utteranceId = uuid(101)

  const partial = target.receive(message('stt.partial', 2, {
    utteranceId,
    text: '预览',
    language: 'zh-CN',
    revision: 1,
  }))
  assert.equal(partial.action?.kind, 'preview_text')

  const final = message('text.final', 3, {
    utteranceId,
    text: '最终文字',
    language: 'zh-CN',
  })
  const first = target.receive(final)
  const exactReplay = target.receive(final)
  const sameUtteranceNewMessage = target.receive(message('text.final', 4, {
    utteranceId,
    text: '最终文字',
    language: 'zh-CN',
  }, 104))

  assert.deepEqual(first.action, {
    kind: 'insert_text',
    messageId: final.messageId,
    utteranceId,
    text: '最终文字',
    language: 'zh-CN',
  })
  assert.notEqual(first.action?.kind, 'execute_enter')
  assert.equal(exactReplay.action, undefined)
  assert.equal(exactReplay.ack?.status, 'ignored_duplicate')
  assert.equal(sameUtteranceNewMessage.action, undefined)
  assert.equal(sameUtteranceNewMessage.ack?.status, 'ignored_duplicate')
})

test('duplicate Enter messageId or gestureId never executes twice', () => {
  const target = receiver()
  authenticate(target)
  const gestureId = uuid(200)
  const enter = message('command.enter', 2, {
    gesture: 'confirmed_double_press',
    gestureId,
  })

  const first = target.receive(enter)
  const exactReplay = target.receive(enter)
  const sameGestureNewMessage = target.receive(message('command.enter', 3, {
    gesture: 'confirmed_double_press',
    gestureId,
  }, 203))

  assert.deepEqual(first.action, { kind: 'execute_enter', gestureId })
  assert.equal(exactReplay.action, undefined)
  assert.equal(exactReplay.ack?.status, 'ignored_duplicate')
  assert.equal(sameGestureNewMessage.action, undefined)
  assert.equal(sameGestureNewMessage.ack?.status, 'ignored_duplicate')
})

test('reconnect and replay of an Enter message never executes it twice', () => {
  const target = receiver()
  authenticate(target)
  const gestureId = uuid(220)
  const enter = message('command.enter', 2, {
    gesture: 'confirmed_double_press',
    gestureId,
  }, 221)

  assert.deepEqual(target.receive(enter).action, { kind: 'execute_enter', gestureId })

  target.resetConnection()
  assert.equal(authenticate(target, 3, 223).action?.kind, 'authenticated')
  const replay = target.receive(enter)
  assert.equal(replay.action, undefined)
  assert.equal(replay.ack?.status, 'ignored_duplicate')
})

test('reusing a messageId with different content is a DUPLICATE protocol error', () => {
  const target = receiver()
  authenticate(target)
  const first = message('command.enter', 2, {
    gesture: 'confirmed_double_press',
    gestureId: uuid(250),
  })
  assert.equal(target.receive(first).action?.kind, 'execute_enter')

  const altered = {
    ...first,
    payload: {
      gesture: 'confirmed_double_press' as const,
      gestureId: uuid(251),
    },
  }
  const result = target.receive(altered)
  assert.equal(result.action, undefined)
  assert.equal(result.error?.code, 'DUPLICATE')
})

test('the same message with reordered JSON properties is still a harmless replay', () => {
  const target = receiver()
  authenticate(target)
  const original = message('command.enter', 2, {
    gesture: 'confirmed_double_press',
    gestureId: uuid(260),
  }, 261)
  assert.equal(target.receive(original).action?.kind, 'execute_enter')

  const reordered = {
    payload: {
      gestureId: original.payload.gestureId,
      gesture: original.payload.gesture,
    },
    type: original.type,
    sentAt: original.sentAt,
    sequence: original.sequence,
    sessionId: original.sessionId,
    messageId: original.messageId,
    protocolVersion: original.protocolVersion,
  }
  const result = target.receive(reordered)
  assert.equal(result.error, undefined)
  assert.equal(result.action, undefined)
  assert.equal(result.ack?.status, 'ignored_duplicate')
})

test('delete_last routes only to the guarded deletion action and never Ctrl+Z', () => {
  const target = receiver()
  authenticate(target)
  const gestureId = uuid(300)
  const targetMessageId = uuid(299)
  const result = target.receive(message('command.delete_last', 2, {
    gesture: 'double_press',
    gestureId,
    targetMessageId,
    strategy: 'exact_last_insertion',
  }))

  assert.deepEqual(result.action, {
    kind: 'delete_last_safely',
    gestureId,
    targetMessageId,
    strategy: 'exact_last_insertion',
  })
  assert.equal('keyCode' in (result.action ?? {}), false)
  assert.equal('script' in (result.action ?? {}), false)

  const repeatedGesture = target.receive(message('command.delete_last', 3, {
    gesture: 'double_press',
    gestureId,
    targetMessageId,
    strategy: 'exact_last_insertion',
  }, 303))
  assert.equal(repeatedGesture.action, undefined)
  assert.equal(repeatedGesture.ack?.status, 'ignored_duplicate')
})

test('out-of-order or skipped sequence is rejected without consuming the missing sequence', () => {
  const target = receiver()
  authenticate(target)
  const skipped = target.receive(message('recording.started', 3, {
    utteranceId: uuid(400),
    startedAt: '2026-08-13T02:00:01.000Z',
  }))
  assert.equal(skipped.error?.code, 'OUT_OF_ORDER')

  const expected = target.receive(message('recording.started', 2, {
    utteranceId: uuid(400),
    startedAt: '2026-08-13T02:00:01.000Z',
  }, 402))
  assert.equal(expected.action?.kind, 'set_status')
})

test('unsupported versions and invalid messages return stable error codes', () => {
  const target = receiver()
  const incompatible = target.receive({
    ...message('auth', 1, { method: 'paired-token', token }),
    protocolVersion: 2,
  })
  assert.equal(incompatible.error?.code, 'VERSION_MISMATCH')

  const invalid = target.receive({
    ...message('text.final', 1, {
      utteranceId: uuid(500),
      text: '   ',
      language: 'zh-CN',
    }),
  })
  assert.equal(invalid.error?.code, 'INVALID_MESSAGE')
})

test('reconnect can replay text.final with its original messageId without reinserting', () => {
  const target = receiver()
  authenticate(target)
  const final = message('text.final', 2, {
    utteranceId: uuid(600),
    text: '只插入一次',
    language: 'zh-CN',
  })
  assert.equal(target.receive(final).action?.kind, 'insert_text')

  target.resetConnection()
  assert.equal(authenticate(target, 3, 603).action?.kind, 'authenticated')
  const replay = target.receive(final)
  assert.equal(replay.action, undefined)
  assert.equal(replay.ack?.status, 'ignored_duplicate')
})
