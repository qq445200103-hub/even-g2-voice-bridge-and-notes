import { spawnSync } from 'node:child_process'
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import { dirname, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const host = process.argv[2]
const port = Number(process.argv[3] ?? 43127)
const asrGateway = process.argv[4]
const parts = host?.split('.').map(Number) ?? []
const validPrivateHost = parts.length === 4 &&
  parts.every(part => Number.isInteger(part) && part >= 0 && part <= 255) &&
  (parts[0] === 10 || parts[0] === 127 ||
    (parts[0] === 172 && parts[1]! >= 16 && parts[1]! <= 31) ||
    (parts[0] === 192 && parts[1] === 168))
if (!validPrivateHost) {
  throw new Error('Usage: npm run pack:lan -- <private-ipv4> [port]')
}
if (!Number.isInteger(port) || port < 1024 || port > 65_535) throw new Error('Invalid port.')

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..')
const temporaryDirectory = resolve(root, '.evenhub-build')
mkdirSync(temporaryDirectory, { recursive: true })
const manifest = JSON.parse(readFileSync(resolve(root, 'app.json'), 'utf8')) as {
  permissions: Array<{ name: string; whitelist?: string[] }>
}
const network = manifest.permissions.find(permission => permission.name === 'network')
if (!network) throw new Error('app.json has no network permission.')
network.whitelist = [`ws://${host}:${port}`]
if (asrGateway) {
  const parsed = new URL(asrGateway)
  if (parsed.protocol !== 'wss:' || parsed.username || parsed.password || parsed.search || parsed.hash || parsed.pathname !== '/asr') {
    throw new Error('ASR Gateway must be an approved wss:// URL ending in /asr, without credentials or query parameters.')
  }
  network.whitelist.push(parsed.origin)
}
const temporaryManifest = resolve(temporaryDirectory, 'app.lan.json')
writeFileSync(temporaryManifest, `${JSON.stringify(manifest, null, 2)}\n`, 'utf8')

const build = spawnSync('npm run build', { cwd: root, shell: true, stdio: 'inherit' })
if (build.status !== 0) process.exit(build.status ?? 1)
const packCommand = `npx evenhub pack "${temporaryManifest}" "${resolve(root, 'dist')}"`
const pack = spawnSync(packCommand, {
  cwd: root,
  shell: true,
  stdio: 'inherit',
})
process.exit(pack.status ?? 1)
