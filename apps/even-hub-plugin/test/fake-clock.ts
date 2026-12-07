import type { GestureClock } from '../src/gesture/gesture-arbiter.js'

interface Timer {
  id: number
  dueAt: number
  callback: () => void
  intervalMs?: number
}

export class FakeClock implements GestureClock {
  private current = 0
  private nextId = 1
  private timers = new Map<number, Timer>()

  now = () => this.current

  setTimeout = (callback: () => void, delayMs: number) => {
    const id = this.nextId++
    this.timers.set(id, { id, dueAt: this.current + delayMs, callback })
    return id
  }

  clearTimeout = (handle: unknown) => {
    this.timers.delete(handle as number)
  }

  setInterval = (callback: () => void, intervalMs: number) => {
    const id = this.nextId++
    this.timers.set(id, { id, dueAt: this.current + intervalMs, callback, intervalMs })
    return id
  }

  clearInterval = this.clearTimeout

  advance(milliseconds: number) {
    const target = this.current + milliseconds
    for (;;) {
      const due = [...this.timers.values()]
        .filter(timer => timer.dueAt <= target)
        .sort((left, right) => left.dueAt - right.dueAt || left.id - right.id)[0]
      if (!due) break
      this.current = due.dueAt
      this.timers.delete(due.id)
      due.callback()
      if (due.intervalMs && !this.timers.has(due.id)) {
        this.timers.set(due.id, { ...due, dueAt: this.current + due.intervalMs })
      }
    }
    this.current = target
  }
}
