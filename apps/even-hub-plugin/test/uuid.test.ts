import assert from 'node:assert/strict'
import { describe, it } from 'node:test'

import { createUuidV4 } from '../src/platform/uuid.js'

describe('LAN WebView UUID generation', () => {
  it('creates a valid RFC 4122 version 4 UUID without crypto.randomUUID', () => {
    const uuid = createUuidV4(values => {
      values.forEach((_, index) => { values[index] = index })
      return values
    })

    assert.equal(uuid, '00010203-0405-4607-8809-0a0b0c0d0e0f')
    assert.match(uuid, /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/)
  })
})
