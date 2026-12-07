import type { ErrorObject, ValidateFunction } from 'ajv'
import Ajv2020Import from 'ajv/dist/2020.js'
import addFormatsImport from 'ajv-formats'

import schema from '../../schema/v1/envelope.schema.json' with { type: 'json' }
import type { EnvelopeV1 } from './types.js'

interface AjvLike {
  compile<T>(candidateSchema: object): ValidateFunction<T>
}

type AjvConstructor = new (options: { allErrors: boolean; strict: boolean }) => AjvLike
type AddFormats = (ajv: AjvLike) => AjvLike

function defaultExport<T>(module: unknown): T {
  if (typeof module === 'object' && module !== null && 'default' in module) {
    return (module as { default: T }).default
  }
  return module as T
}

const Ajv2020 = defaultExport<AjvConstructor>(Ajv2020Import)
const addFormats = defaultExport<AddFormats>(addFormatsImport)
const ajv = new Ajv2020({ allErrors: true, strict: true })
addFormats(ajv)
const validate = ajv.compile<EnvelopeV1>(schema)

export type ValidationResult =
  | { ok: true; value: EnvelopeV1; errors: [] }
  | { ok: false; errors: string[] }

function describeError(error: ErrorObject) {
  const path = error.instancePath || ''
  return `$${path} ${error.message ?? 'is invalid'}`
}

export function validateEnvelope(value: unknown): ValidationResult {
  if (validate(value)) {
    return { ok: true, value: value as EnvelopeV1, errors: [] }
  }

  return {
    ok: false,
    errors: (validate.errors ?? []).map(describeError),
  }
}
