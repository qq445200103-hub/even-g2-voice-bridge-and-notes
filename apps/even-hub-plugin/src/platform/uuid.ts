export type RandomValuesProvider = (values: Uint8Array) => Uint8Array

/**
 * Generates a protocol UUID without crypto.randomUUID(). Android WebView only
 * exposes randomUUID in a secure context, while Even Hub LAN development uses
 * a private http:// origin. getRandomValues remains available in that context.
 */
export function createUuidV4(
  getRandomValues: RandomValuesProvider = values => globalThis.crypto.getRandomValues(values),
) {
  const bytes = getRandomValues(new Uint8Array(16))
  bytes[6] = (bytes[6]! & 0x0f) | 0x40
  bytes[8] = (bytes[8]! & 0x3f) | 0x80
  const hex = Array.from(bytes, byte => byte.toString(16).padStart(2, '0'))
  return `${hex.slice(0, 4).join('')}-${hex.slice(4, 6).join('')}-${hex.slice(6, 8).join('')}-${hex.slice(8, 10).join('')}-${hex.slice(10).join('')}`
}
