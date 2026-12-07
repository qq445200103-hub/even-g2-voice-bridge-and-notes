import assert from 'node:assert/strict'
import { describe, it } from 'node:test'
import { OsEventTypeList, type EvenHubEvent } from '@evenrealities/even_hub_sdk'

import { OfficialEvenGestureAdapter } from '../src/even/official-event-adapter.js'
import { GestureArbiter } from '../src/gesture/gesture-arbiter.js'
import { FakeClock } from './fake-clock.js'

function setup() {
  const clock = new FakeClock()
  const emitted: string[] = []
  const arbiter = new GestureArbiter({
    recordingStarted: () => emitted.push('start'),
    recordingStopped: () => emitted.push('stop'),
    enterConfirmed: () => emitted.push('enter'),
  }, undefined, clock)
  arbiter.setConnected(true)
  return { clock, emitted, arbiter, adapter: new OfficialEvenGestureAdapter(arbiter, clock.now) }
}

describe('official Even Hub SDK 0.0.13 event adapter', () => {
  it('treats omitted zero eventType as CLICK only when an event envelope exists', () => {
    const { clock, emitted, adapter } = setup()
    adapter.handle({ audioEvent: { audioPcm: new Uint8Array([1]) } } as EvenHubEvent)
    clock.advance(1_000)
    assert.deepEqual(emitted, [])

    adapter.handle({ sysEvent: {} } as EvenHubEvent)
    clock.advance(301)
    assert.deepEqual(emitted, ['start'])
  })

  it('routes official CLICK_EVENT through the V1 recording toggle', () => {
    const { clock, emitted, adapter } = setup()
    adapter.handle({ sysEvent: { eventType: OsEventTypeList.CLICK_EVENT } } as EvenHubEvent)
    clock.advance(301)
    adapter.handle({ sysEvent: { eventType: OsEventTypeList.CLICK_EVENT } } as EvenHubEvent)
    clock.advance(301)
    assert.deepEqual(emitted, ['start', 'stop'])
    assert.equal(emitted.includes('enter'), false)
  })

  it('routes real DOUBLE_CLICK_EVENT to one Enter and suppresses immediate duplicate SDK events', () => {
    const { clock, emitted, adapter } = setup()
    const event = { sysEvent: { eventType: OsEventTypeList.DOUBLE_CLICK_EVENT } } as EvenHubEvent
    adapter.handle(event)
    clock.advance(20)
    adapter.handle(event)
    assert.deepEqual(emitted, ['enter'])
  })

  it('gives DOUBLE_CLICK_EVENT priority and cancels a pending CLICK envelope', () => {
    const { clock, emitted, adapter } = setup()
    adapter.handle({ sysEvent: { eventType: OsEventTypeList.CLICK_EVENT } } as EvenHubEvent)
    clock.advance(120)
    adapter.handle({
      sysEvent: { eventType: OsEventTypeList.CLICK_EVENT },
      textEvent: { eventType: OsEventTypeList.DOUBLE_CLICK_EVENT },
    } as EvenHubEvent)
    clock.advance(1_000)
    assert.deepEqual(emitted, ['enter'])
  })

  it('suppresses a separate trailing CLICK envelope after DOUBLE_CLICK_EVENT', () => {
    const { clock, emitted, adapter } = setup()
    adapter.handle({ sysEvent: { eventType: OsEventTypeList.DOUBLE_CLICK_EVENT } } as EvenHubEvent)
    clock.advance(120)
    adapter.handle({ sysEvent: { eventType: OsEventTypeList.CLICK_EVENT } } as EvenHubEvent)
    clock.advance(1_000)
    assert.deepEqual(emitted, ['enter'])
  })

  it('has no adapter path for simulator pointerDown/pointerUp or delete', () => {
    const { adapter } = setup()
    assert.equal('pointerDown' in adapter, false)
    assert.equal('pointerUp' in adapter, false)
    assert.equal('deleteConfirmed' in adapter, false)
  })
})
