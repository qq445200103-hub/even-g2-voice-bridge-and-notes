import { OsEventTypeList, type EvenHubEvent } from '@evenrealities/even_hub_sdk'

import type { GestureArbiter } from '../gesture/gesture-arbiter.js'

interface EventEnvelope {
  eventType?: OsEventTypeList
  eventSource?: number
  containerID?: number
}

/**
 * Maps only event names actually exported by Even Hub SDK 0.0.13.
 * CLICK_EVENT is numeric zero and may be omitted by protobuf, so undefined is
 * treated as CLICK only after confirming that an event envelope exists.
 */
export class OfficialEvenGestureAdapter {
  private previousSignature = ''
  private previousAt = Number.NEGATIVE_INFINITY

  constructor(
    private readonly arbiter: GestureArbiter,
    private readonly now: () => number = Date.now,
  ) {}

  handle(event: EvenHubEvent) {
    const envelopes = [event.sysEvent, event.textEvent].filter(Boolean) as EventEnvelope[]
    const candidates = envelopes.map(envelope => ({
      envelope,
      type: envelope.eventType ?? OsEventTypeList.CLICK_EVENT,
    }))
    const selected = candidates.find(candidate => candidate.type === OsEventTypeList.DOUBLE_CLICK_EVENT) ??
      candidates.find(candidate => candidate.type === OsEventTypeList.CLICK_EVENT)
    if (!selected) return
    const { envelope, type } = selected

    const signature = `${type}:${envelope.eventSource ?? 'unknown'}:${envelope.containerID ?? 'unknown'}`
    const at = this.now()
    if (signature === this.previousSignature && at - this.previousAt <= 40) return
    this.previousSignature = signature
    this.previousAt = at
    const eventKey = `${signature}:${at}`

    // Double must be routed before click because CLICK_EVENT is zero/omittable.
    if (type === OsEventTypeList.DOUBLE_CLICK_EVENT) this.arbiter.sdkDoubleClick(eventKey)
    else this.arbiter.sdkClick(eventKey)
  }
}
