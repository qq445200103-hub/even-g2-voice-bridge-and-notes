import assert from 'node:assert/strict'
import { readdir, readFile } from 'node:fs/promises'
import { basename, dirname, join } from 'node:path'
import test from 'node:test'
import { fileURLToPath } from 'node:url'

import { ERROR_CODES, MESSAGE_TYPES } from '../src/v1/types.js'
import { validateEnvelope } from '../src/v1/validator.js'

const here = dirname(fileURLToPath(import.meta.url))
const fixtureRoot = join(here, '..', 'fixtures', 'v1')

async function fixtureFiles(kind: 'valid' | 'invalid') {
  const directory = join(fixtureRoot, kind)
  return (await readdir(directory))
    .filter(name => name.endsWith('.json'))
    .sort()
    .map(name => join(directory, name))
}

async function readFixture(path: string): Promise<unknown> {
  return JSON.parse(await readFile(path, 'utf8'))
}

test('all v1 valid fixtures satisfy the canonical envelope schema', async () => {
  const files = await fixtureFiles('valid')
  assert.equal(files.length, 14, 'every v1 message type must have a valid fixture')
  const fixtureTypes: string[] = []

  for (const path of files) {
    const fixture = await readFixture(path)
    const result = validateEnvelope(fixture)
    assert.equal(result.ok, true, `${basename(path)}: ${result.errors.join('; ')}`)
    if (result.ok) fixtureTypes.push(result.value.type)
  }

  assert.deepEqual(fixtureTypes.sort(), [...MESSAGE_TYPES].sort())
})

test('v1 invalid fixtures are rejected with useful schema errors', async () => {
  const files = await fixtureFiles('invalid')
  assert.ok(files.length >= 7)

  for (const path of files) {
    const result = validateEnvelope(await readFixture(path))
    assert.equal(result.ok, false, `${basename(path)} unexpectedly passed`)
    assert.ok(result.errors.length > 0, `${basename(path)} returned no validation errors`)
    assert.ok(result.errors.every(error => error.startsWith('$')), 'errors identify a schema path')
  }
})

test('v1 exposes only the stable documented error codes', () => {
  assert.deepEqual(ERROR_CODES, [
    'UNAUTHORIZED',
    'VERSION_MISMATCH',
    'INVALID_MESSAGE',
    'OUT_OF_ORDER',
    'DUPLICATE',
    'UNSAFE_ACTION',
    'STT_FAILED',
    'FOCUS_CHANGED',
    'INTERNAL_ERROR',
  ])
})
