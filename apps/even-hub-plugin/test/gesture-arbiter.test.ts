import assert from 'node:assert/strict'
import { describe, it } from 'node:test'

import { GestureArbiter, type GestureActions } from '../src/gesture/gesture-arbiter.js'
import { FakeClock } from './fake-clock.js'

function setup(options: ConstructorParameters<typeof GestureArbiter>[1] = {}) {
  const clock = new FakeClock()
  const emitted: string[] = []
  const states: string[] = []
  const actions: GestureActions = {
    recordingStarted: () => emitted.push('recording.started'),
    recordingStopped: () => emitted.push('recording.stopped'),
    enterConfirmed: () => emitted.push('command.enter'),
    stateChanged: state => states.push(state),
  }
  const arbiter = new GestureArbiter(actions, options, clock)
  arbiter.setConnected(true)
  return { clock, emitted, states, arbiter }
}

function confirmedClick(clock: FakeClock, arbiter: GestureArbiter, eventKey: string) {
  arbiter.sdkClick(eventKey)
  clock.advance(301)
}

describe('GestureArbiter production V1 click-toggle rules', () => {
  it('Idle click emits recording.started exactly once and enters Recording', () => {
    const { clock, emitted, arbiter } = setup()
    confirmedClick(clock, arbiter, 'start')
    assert.deepEqual(emitted, ['recording.started'])
    assert.equal(arbiter.state, 'recording')
  })

  it('Recording click emits recording.stopped exactly once, enters WaitingFinal, and never Enter', () => {
    const { clock, emitted, arbiter } = setup()
    confirmedClick(clock, arbiter, 'start')
    confirmedClick(clock, arbiter, 'stop')
    assert.deepEqual(emitted, ['recording.started', 'recording.stopped'])
    assert.equal(arbiter.state, 'waitingFinal')
    assert.equal(emitted.includes('command.enter'), false)
  })

  it('text.final completion returns WaitingFinal to Idle without any Enter action', () => {
    const { clock, emitted, arbiter } = setup()
    confirmedClick(clock, arbiter, 'start')
    confirmedClick(clock, arbiter, 'stop')
    assert.equal(arbiter.finalInserted(), true)
    assert.equal(arbiter.finalInserted(), false)
    assert.equal(arbiter.state, 'idle')
    assert.deepEqual(emitted, ['recording.started', 'recording.stopped'])
  })

  it('official double-click cancels a pending click and emits one Enter without toggling recording', () => {
    const { clock, emitted, arbiter } = setup()
    arbiter.sdkClick('click-before-double')
    clock.advance(120)
    arbiter.sdkDoubleClick('official-double')
    clock.advance(1_000)
    assert.deepEqual(emitted, ['command.enter'])
    assert.equal(arbiter.state, 'idle')
  })

  it('299/300 ms are inside the inclusive double window; 301 ms is outside', () => {
    for (const interval of [299, 300]) {
      const { clock, emitted, arbiter } = setup()
      arbiter.sdkClick(`single-${interval}`)
      clock.advance(interval)
      arbiter.sdkDoubleClick(`double-${interval}`)
      clock.advance(1_000)
      assert.deepEqual(emitted, ['command.enter'], `interval=${interval}`)
      assert.equal(arbiter.state, 'idle')
    }

    const { clock, emitted, arbiter } = setup()
    arbiter.sdkClick('single-301')
    clock.advance(301)
    arbiter.sdkDoubleClick('double-301')
    assert.deepEqual(emitted, ['recording.started', 'command.enter'])
    assert.equal(arbiter.state, 'recording')
  })

  it('duplicate CLICK_EVENT ids and SDK jitter cannot flip state twice', () => {
    const { clock, emitted, arbiter } = setup()
    arbiter.sdkClick('same-click')
    arbiter.sdkClick('same-click')
    clock.advance(20)
    arbiter.sdkClick('jitter-with-different-envelope')
    clock.advance(281)
    assert.deepEqual(emitted, ['recording.started'])
    assert.equal(arbiter.state, 'recording')
  })

  it('duplicate DOUBLE_CLICK_EVENT ids and jitter cannot Enter twice', () => {
    const { clock, emitted, arbiter } = setup()
    arbiter.sdkDoubleClick('same-double')
    arbiter.sdkDoubleClick('same-double')
    clock.advance(20)
    arbiter.sdkDoubleClick('jitter-different-envelope')
    assert.deepEqual(emitted, ['command.enter'])
  })

  it('a trailing CLICK_EVENT reported after DOUBLE cannot toggle recording', () => {
    const { clock, emitted, arbiter } = setup()
    arbiter.sdkDoubleClick('double-first')
    clock.advance(120)
    arbiter.sdkClick('trailing-click')
    clock.advance(1_000)
    assert.deepEqual(emitted, ['command.enter'])
    assert.equal(arbiter.state, 'idle')
  })

  it('a click while WaitingFinal is ignored until final completes', () => {
    const { clock, emitted, arbiter } = setup()
    confirmedClick(clock, arbiter, 'start')
    confirmedClick(clock, arbiter, 'stop')
    confirmedClick(clock, arbiter, 'waiting-click')
    assert.deepEqual(emitted, ['recording.started', 'recording.stopped'])
    assert.equal(arbiter.state, 'waitingFinal')
  })

  it('disconnect cancels pending click and safely resets Recording/WaitingFinal to Idle', () => {
    const { clock, emitted, arbiter } = setup()
    arbiter.sdkClick('pending')
    arbiter.setConnected(false)
    clock.advance(1_000)
    assert.deepEqual(emitted, [])
    assert.equal(arbiter.state, 'idle')

    arbiter.setConnected(true)
    confirmedClick(clock, arbiter, 'start')
    arbiter.setConnected(false)
    assert.equal(arbiter.state, 'idle')
    assert.deepEqual(emitted, ['recording.started'])

    arbiter.setConnected(true)
    confirmedClick(clock, arbiter, 'start-2')
    confirmedClick(clock, arbiter, 'stop-2')
    arbiter.setConnected(false)
    assert.equal(arbiter.state, 'idle')
    assert.deepEqual(emitted, ['recording.started', 'recording.started', 'recording.stopped'])
  })

  it('offline double-click is dropped and is not replayed after reconnect', () => {
    const { clock, emitted, arbiter } = setup()
    arbiter.setConnected(false)
    arbiter.sdkDoubleClick('offline-enter')
    arbiter.setConnected(true)
    arbiter.sdkDoubleClick('offline-enter')
    assert.deepEqual(emitted, [])
    clock.advance(41)
    arbiter.sdkDoubleClick('new-user-double')
    assert.deepEqual(emitted, ['command.enter'])
  })

  it('offline CLICK_EVENT is dropped and cannot be replayed into a recording toggle', () => {
    const { clock, emitted, arbiter } = setup()
    arbiter.setConnected(false)
    arbiter.sdkClick('offline-click')
    arbiter.setConnected(true)
    arbiter.sdkClick('offline-click')
    clock.advance(301)
    assert.deepEqual(emitted, [])
  })
})

describe('experimental simulator-only hold research', () => {
  it('is disabled by default and cannot affect production V1', () => {
    const { clock, emitted, arbiter } = setup()
    arbiter.pointerDown('sim-down')
    clock.advance(500)
    arbiter.pointerUp('sim-up')
    assert.deepEqual(emitted, [])
    assert.equal(arbiter.isExperimentalHoldEnabled, false)
  })

  it('requires explicit enablement and release still never emits Enter', () => {
    const { clock, emitted, arbiter } = setup({ experimentalHoldEnabled: true })
    arbiter.pointerDown('sim-down')
    clock.advance(450)
    arbiter.pointerUp('sim-up')
    assert.deepEqual(emitted, ['recording.started', 'recording.stopped'])
    assert.equal(emitted.includes('command.enter'), false)
    assert.equal(arbiter.state, 'waitingFinal')
  })
})
