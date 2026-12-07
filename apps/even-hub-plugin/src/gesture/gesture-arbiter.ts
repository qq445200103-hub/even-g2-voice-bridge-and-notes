import { createUuidV4 } from '../platform/uuid.js'

export type VoiceInputState = 'idle' | 'recording' | 'waitingFinal'

export interface GestureThresholds {
  doubleClickWindowMs: number
  duplicateWindowMs: number
  experimentalLongPressMs: number
}

export interface GestureArbiterOptions extends Partial<GestureThresholds> {
  /** Simulator/research only. The current public G2 SDK does not expose these edges. */
  experimentalHoldEnabled?: boolean
}

export interface GestureActions {
  recordingStarted(gestureId: string): void
  recordingStopped(gestureId: string): void
  enterConfirmed(gestureId: string): void
  stateChanged?(state: VoiceInputState): void
}

export interface GestureClock {
  now(): number
  setTimeout(callback: () => void, delayMs: number): unknown
  clearTimeout(handle: unknown): void
}

const defaultClock: GestureClock = {
  now: Date.now,
  setTimeout: (callback, delayMs) => setTimeout(callback, delayMs),
  clearTimeout: handle => clearTimeout(handle as ReturnType<typeof setTimeout>),
}

interface PendingClick {
  gestureId: string
  timer: unknown
}

interface ExperimentalPointerGesture {
  gestureId: string
  longStarted: boolean
  timer: unknown
}

/**
 * Production V1 gesture state machine.
 *
 * Official SDK CLICK_EVENT is delayed until the double-click window closes,
 * then toggles idle -> recording -> waitingFinal. Official DOUBLE_CLICK_EVENT
 * cancels the pending click and emits Enter only. pointerDown/pointerUp are
 * retained exclusively for simulator research and are disabled by default;
 * they are not evidence of a public G2 hold API.
 */
export class GestureArbiter {
  private thresholds: GestureThresholds
  private connected = false
  private voiceState: VoiceInputState = 'idle'
  private pendingClick: PendingClick | null = null
  private experimentalPointer: ExperimentalPointerGesture | null = null
  private experimentalHoldEnabled: boolean
  private recentSdkEvents = new Map<string, number>()
  private lastSdkEventByKind = new Map<'click' | 'double', number>()
  private suppressClicksThrough = Number.NEGATIVE_INFINITY

  constructor(
    private readonly actions: GestureActions,
    options: GestureArbiterOptions = {},
    private readonly clock: GestureClock = defaultClock,
  ) {
    this.thresholds = {
      doubleClickWindowMs: options.doubleClickWindowMs ?? 300,
      duplicateWindowMs: options.duplicateWindowMs ?? 40,
      experimentalLongPressMs: options.experimentalLongPressMs ?? 450,
    }
    this.experimentalHoldEnabled = options.experimentalHoldEnabled ?? false
    this.assertThresholds(this.thresholds)
  }

  get state() { return this.voiceState }
  get isConnected() { return this.connected }
  get isExperimentalHoldEnabled() { return this.experimentalHoldEnabled }

  configure(options: Pick<GestureThresholds, 'doubleClickWindowMs' | 'experimentalLongPressMs'>) {
    const next = { ...this.thresholds, ...options }
    this.assertThresholds(next)
    this.resetToIdle()
    this.thresholds = next
  }

  setExperimentalHoldEnabled(enabled: boolean) {
    this.cancelExperimentalPointer()
    this.experimentalHoldEnabled = enabled
  }

  /** Only authenticated connections may turn physical gestures into protocol actions. */
  setConnected(connected: boolean) {
    this.connected = connected
    if (!connected) this.resetToIdle()
  }

  /**
   * Official SDK 0.0.13 CLICK_EVENT. It never emits Enter. The confirmed click
   * toggles recording only after the inclusive double-click window has elapsed.
   */
  sdkClick(eventKey: string = createUuidV4()) {
    if (this.isDuplicateSdkEvent('click', eventKey) || !this.connected) return
    if (this.clock.now() <= this.suppressClicksThrough) return
    // A second CLICK_EVENT while one is pending is treated as SDK jitter. Only
    // an explicit official DOUBLE_CLICK_EVENT may confirm the Enter gesture.
    if (this.pendingClick) return

    const gestureId = createUuidV4()
    // +1 keeps an event exactly at 300 ms inside the configured window.
    const timer = this.clock.setTimeout(() => {
      if (this.pendingClick?.gestureId !== gestureId || !this.connected) return
      this.pendingClick = null
      this.confirmRecordingToggle(gestureId)
    }, this.thresholds.doubleClickWindowMs + 1)
    this.pendingClick = { gestureId, timer }
  }

  /** Official DOUBLE_CLICK_EVENT wins over a pending click and emits Enter once. */
  sdkDoubleClick(eventKey: string = createUuidV4()) {
    if (this.isDuplicateSdkEvent('double', eventKey)) return
    this.cancelPendingClick()
    if (!this.connected) return
    // Some firmware/event-envelope sequences may surface CLICK after DOUBLE.
    // Quarantine that trailing CLICK through the same inclusive window.
    this.suppressClicksThrough = this.clock.now() + this.thresholds.doubleClickWindowMs
    this.actions.enterConfirmed(createUuidV4())
  }

  /** Called only after Windows ACKs one text.final insertion (or its idempotent replay). */
  finalInserted() {
    if (this.voiceState !== 'waitingFinal') return false
    this.transitionTo('idle')
    return true
  }

  /** STT/final failure abandons the current utterance without any input action. */
  finalAbandoned() {
    if (this.voiceState !== 'waitingFinal') return false
    this.transitionTo('idle')
    return true
  }

  /**
   * Experimental simulator-only edge. Disabled in production V1 because
   * @evenrealities/even_hub_sdk 0.0.13 exposes no press-down event.
   */
  pointerDown(eventKey: string = createUuidV4()) {
    if (!this.experimentalHoldEnabled || !this.connected || this.experimentalPointer ||
      this.isDuplicate(`experimental-down:${eventKey}`)) return
    const pointer: ExperimentalPointerGesture = {
      gestureId: createUuidV4(),
      longStarted: false,
      timer: 0,
    }
    pointer.timer = this.clock.setTimeout(() => {
      if (this.experimentalPointer !== pointer || pointer.longStarted || this.voiceState !== 'idle') return
      pointer.longStarted = true
      this.cancelPendingClick()
      this.transitionTo('recording')
      this.actions.recordingStarted(pointer.gestureId)
    }, this.thresholds.experimentalLongPressMs)
    this.experimentalPointer = pointer
  }

  /**
   * Experimental simulator-only release edge. It emits recording.stopped only;
   * it can never emit Enter and is never called by OfficialEvenGestureAdapter.
   */
  pointerUp(eventKey: string = createUuidV4()) {
    if (!this.experimentalHoldEnabled || this.isDuplicate(`experimental-up:${eventKey}`)) return
    const pointer = this.experimentalPointer
    if (!pointer) return
    this.experimentalPointer = null
    this.clock.clearTimeout(pointer.timer)
    if (pointer.longStarted && this.connected && this.voiceState === 'recording') {
      this.transitionTo('waitingFinal')
      this.actions.recordingStopped(pointer.gestureId)
    }
  }

  /** Disconnect/error/cancel clears pending work and emits no protocol action. */
  cancel() {
    this.resetToIdle()
  }

  private confirmRecordingToggle(gestureId: string) {
    if (this.voiceState === 'idle') {
      this.transitionTo('recording')
      this.actions.recordingStarted(gestureId)
      return
    }
    if (this.voiceState === 'recording') {
      this.transitionTo('waitingFinal')
      this.actions.recordingStopped(gestureId)
    }
    // A click in waitingFinal is ignored. A new utterance cannot start until
    // the current final is inserted or explicitly abandoned.
  }

  private transitionTo(state: VoiceInputState) {
    if (state === this.voiceState) return
    this.voiceState = state
    this.actions.stateChanged?.(state)
  }

  private resetToIdle() {
    this.cancelPendingClick()
    this.cancelExperimentalPointer()
    this.transitionTo('idle')
  }

  private cancelPendingClick() {
    if (this.pendingClick) this.clock.clearTimeout(this.pendingClick.timer)
    this.pendingClick = null
  }

  private cancelExperimentalPointer() {
    if (this.experimentalPointer) this.clock.clearTimeout(this.experimentalPointer.timer)
    this.experimentalPointer = null
  }

  private isDuplicateSdkEvent(kind: 'click' | 'double', eventKey: string) {
    const now = this.clock.now()
    const previousKindAt = this.lastSdkEventByKind.get(kind)
    if (this.isDuplicate(`${kind}:${eventKey}`)) return true
    if (previousKindAt !== undefined && now - previousKindAt <= this.thresholds.duplicateWindowMs) return true
    this.lastSdkEventByKind.set(kind, now)
    return false
  }

  private isDuplicate(key: string) {
    const now = this.clock.now()
    const previous = this.recentSdkEvents.get(key)
    for (const [candidate, seenAt] of this.recentSdkEvents) {
      if (now - seenAt > this.thresholds.duplicateWindowMs) this.recentSdkEvents.delete(candidate)
    }
    if (previous !== undefined && now - previous <= this.thresholds.duplicateWindowMs) return true
    this.recentSdkEvents.set(key, now)
    return false
  }

  private assertThresholds(thresholds: GestureThresholds) {
    if (!Number.isInteger(thresholds.experimentalLongPressMs) || thresholds.experimentalLongPressMs < 250 || thresholds.experimentalLongPressMs > 1_500)
      throw new RangeError('experimentalLongPressMs must be between 250 and 1500.')
    if (!Number.isInteger(thresholds.doubleClickWindowMs) || thresholds.doubleClickWindowMs < 150 || thresholds.doubleClickWindowMs > 800)
      throw new RangeError('doubleClickWindowMs must be between 150 and 800.')
    if (!Number.isInteger(thresholds.duplicateWindowMs) || thresholds.duplicateWindowMs < 0 || thresholds.duplicateWindowMs > 100)
      throw new RangeError('duplicateWindowMs must be between 0 and 100.')
  }
}
