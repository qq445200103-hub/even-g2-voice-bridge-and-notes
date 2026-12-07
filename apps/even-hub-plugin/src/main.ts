import {
  waitForEvenAppBridge,
  type EvenAppBridge,
} from '@evenrealities/even_hub_sdk'

import {
  createAsrVerificationSession,
  type AsrVerificationSession,
} from './asr/asr-verification-session.js'
import { GlassesStatusRenderer, type GlassesStatus } from './even/glasses-status.js'
import { OfficialEvenGestureAdapter } from './even/official-event-adapter.js'
import { GestureArbiter } from './gesture/gesture-arbiter.js'
import { createUuidV4 } from './platform/uuid.js'
import {
  VoiceBridgeWebSocketClient,
  type ConnectionPhase,
} from './protocol/websocket-client.js'
import {
  EvenHubCredentialStore,
  MutableCredentialStore,
  SessionCredentialStore,
  type CredentialStore,
} from './storage/credential-store.js'
import './styles.css'

function element<T extends HTMLElement>(id: string) {
  const found = document.getElementById(id)
  if (!found) throw new Error(`Missing UI element: ${id}`)
  return found as T
}

const hostInput = element<HTMLInputElement>('host')
const portInput = element<HTMLInputElement>('port')
const tokenInput = element<HTMLInputElement>('token')
const pairingCodeInput = element<HTMLInputElement>('pairing-code')
const autoReconnectInput = element<HTMLInputElement>('auto-reconnect')
const connectButton = element<HTMLButtonElement>('connect')
const disconnectButton = element<HTMLButtonElement>('disconnect')
const forgetTokenButton = element<HTMLButtonElement>('forget-token')
const connectionDot = element<HTMLSpanElement>('connection-dot')
const connectionStatus = element<HTMLSpanElement>('connection-status')
const credentialState = element<HTMLParagraphElement>('credential-state')
const lastError = element<HTMLSpanElement>('last-error')
const experimentalLongPressInput = element<HTMLInputElement>('experimental-long-press-ms')
const experimentalHoldInput = element<HTMLInputElement>('experimental-hold-enabled')
const experimentalHoldStartButton = element<HTMLButtonElement>('hold-start')
const experimentalHoldReleaseButton = element<HTMLButtonElement>('hold-release')
const doublePressInput = element<HTMLInputElement>('double-press-ms')
const fakeTextInput = element<HTMLInputElement>('fake-text')
const actionStatus = element<HTMLElement>('action-status')
const lastAck = element<HTMLElement>('last-ack')
const finalRetry = element<HTMLElement>('final-retry')
const asrVerificationEnabled = element<HTMLInputElement>('asr-verification-enabled')
const asrGatewayUrl = element<HTMLInputElement>('asr-gateway-url')
const asrClientToken = element<HTMLInputElement>('asr-client-token')
const asrState = element<HTMLElement>('asr-state')
const asrPreview = element<HTMLElement>('asr-preview')
const asrProfile = element<HTMLElement>('asr-profile')

const savedHost = localStorage.getItem('even-voice-bridge.host')
const savedPort = localStorage.getItem('even-voice-bridge.port')
if (savedHost) hostInput.value = savedHost
if (savedPort) portInput.value = savedPort

let bridge: EvenAppBridge | null = null
let glasses: GlassesStatusRenderer | null = null
let credentialStore: CredentialStore = new SessionCredentialStore()
const mutableCredentialStore = new MutableCredentialStore(credentialStore)
let currentUtteranceId: string | null = null
let asrVerification: AsrVerificationSession | null = null
let previewTimer: ReturnType<typeof setTimeout> | null = null

function clearPreviewLater() {
  if (previewTimer) clearTimeout(previewTimer)
  previewTimer = setTimeout(() => {
    asrPreview.textContent = '—'
    previewTimer = null
  }, 15_000)
}

function cancelAsrVerification() {
  const active = asrVerification
  asrVerification = null
  if (active) void active.cancel()
}

function reportAsrError(errorCode: string) {
  asrState.textContent = `错误 · ${errorCode}`
  lastError.textContent = `${errorCode}：真实 ASR 验证已安全停止，未向 Windows 发送文字。`
  actionStatus.textContent = '真实 ASR 已安全停止'
  showGlasses('网络错误')
  if (currentUtteranceId && client.isAuthenticated && arbiter.state === 'recording') {
    client.sendRecordingStopped(currentUtteranceId, 'capture_error')
  }
  currentUtteranceId = null
  arbiter.cancel()
}

function prepareAsrVerification(utteranceId: string) {
  if (!asrVerificationEnabled.checked) return null
  if (!bridge) throw new Error('G2_BRIDGE_REQUIRED')
  const allowLoopbackWs = ['127.0.0.1', 'localhost'].includes(window.location.hostname)
  return createAsrVerificationSession({
    bridge,
    gatewayUrl: asrGatewayUrl.value.trim(),
    clientToken: asrClientToken.value,
    utteranceId,
    allowLoopbackWs,
    callbacks: {
      onState: state => { asrState.textContent = state },
      onPartial: text => {
        asrPreview.textContent = `partial · ${text.slice(0, 80)}`
        clearPreviewLater()
      },
      onFinal: text => {
        // STEP 06 boundary: this callback is deliberately memory/UI only.
        // It must not call VoiceBridgeWebSocketClient.sendFinal().
        asrPreview.textContent = `Tencent final · ${text.slice(0, 80)}`
        asrState.textContent = `真实 final 已收到 · ${text.length} 字`
        actionStatus.textContent = `真实 final 已收到（${text.length} 字；未发送到 Windows）`
        showGlasses('真实识别完成')
        clearPreviewLater()
        arbiter.finalAbandoned()
        currentUtteranceId = null
        asrVerification = null
      },
      onProfile: profile => {
        const p50 = profile.intervalP50Ms === null ? '—' : `${Math.round(profile.intervalP50Ms)} ms`
        const p95 = profile.intervalP95Ms === null ? '—' : `${Math.round(profile.intervalP95Ms)} ms`
        asrProfile.textContent = `frames ${profile.frameCount} · P50 ${p50} · P95 ${p95}`
      },
      onError: reportAsrError,
    },
  })
}

function showGlasses(status: GlassesStatus) {
  glasses?.show(status)
}

function showError(code: string, message: string) {
  lastError.textContent = `${code}：${message}`
  const safelyRejected = code === 'UNSAFE_ACTION' || code === 'FOCUS_CHANGED'
  actionStatus.textContent = safelyRejected ? '安全拒绝 · 请聚焦 Windows 测试框' : '网络错误'
  showGlasses(safelyRejected ? '安全拒绝' : '网络错误')
}

function setPhase(phase: ConnectionPhase) {
  const labels: Record<ConnectionPhase, string> = {
    disconnected: '未连接',
    connecting: '正在连接',
    authenticating: '正在认证',
    pairing: '正在配对',
    connected: '已连接',
    reconnecting: '正在重连',
    error: '连接错误',
  }
  connectionStatus.textContent = labels[phase]
  connectionDot.className = `dot ${phase === 'connected' ? 'connected' : phase === 'error' ? 'error' : ''}`
  connectButton.disabled = phase !== 'disconnected' && phase !== 'error'
  disconnectButton.disabled = phase === 'disconnected'
  if (phase === 'connected') {
    arbiter.setConnected(true)
    actionStatus.textContent = '单击开始输入'
    showGlasses('单击开始输入')
  }
  if (phase === 'disconnected' || phase === 'reconnecting' || phase === 'error') {
    cancelAsrVerification()
    arbiter.setConnected(false)
    currentUtteranceId = null
    actionStatus.textContent = phase === 'disconnected' ? '电脑未连接' : labels[phase]
    showGlasses(phase === 'error' ? '网络错误' : '电脑未连接')
  }
}

const client = new VoiceBridgeWebSocketClient(mutableCredentialStore, {
  onPhase: setPhase,
  onError: showError,
  onPaired: () => {
    credentialState.textContent = '配对成功：长期令牌已写入 Even Hub SDK 应用存储，页面不显示明文。'
    tokenInput.value = ''
    pairingCodeInput.checked = false
  },
  onFinalRetry: pending => { finalRetry.textContent = pending ? '有（最多安全重试一次）' : '无' },
  onAck: (type, status, effect) => {
    lastAck.textContent = `${type} · ${status} · ${effect}`
    if (type === 'text.final' && (effect === 'text_inserted' || status === 'ignored_duplicate')) {
      arbiter.finalInserted()
      currentUtteranceId = null
      actionStatus.textContent = '已输入 · 双击发送'
      showGlasses('已输入 · 双击发送')
    } else if (type === 'command.delete_last' && effect === 'delete_executed') {
      actionStatus.textContent = '已删除'
      showGlasses('已删除')
    } else if (type === 'command.enter' && effect === 'enter_executed') {
      actionStatus.textContent = '双击 Enter 已执行'
    }
  },
})

const arbiter = new GestureArbiter({
  recordingStarted: () => {
    if (!client.isAuthenticated) {
      arbiter.setConnected(false)
      return
    }
    const utteranceId = createUuidV4()
    let verification: AsrVerificationSession | null = null
    try {
      verification = prepareAsrVerification(utteranceId)
    } catch (error) {
      reportAsrError(error instanceof Error ? error.message : 'ASR_VERIFICATION_CONFIG_INVALID')
      return
    }
    currentUtteranceId = utteranceId
    client.sendRecordingStarted(currentUtteranceId)
    actionStatus.textContent = '正在听… 再单击结束'
    showGlasses('正在听… 再单击结束')
    if (verification) {
      asrVerification = verification
      void verification.start().catch(() => undefined)
    }
  },
  recordingStopped: () => {
    if (!client.isAuthenticated || !currentUtteranceId) {
      arbiter.setConnected(false)
      return
    }
    // V1 invariant: the second confirmed click sends stopped only. final is separate and never implies Enter.
    client.sendRecordingStopped(currentUtteranceId, 'user_stopped')
    actionStatus.textContent = '正在识别…'
    showGlasses('正在识别…')
    if (asrVerification) void asrVerification.stop()
  },
  enterConfirmed: gestureId => {
    if (!client.isAuthenticated) {
      arbiter.setConnected(false)
      return
    }
    if (asrVerificationEnabled.checked) {
      actionStatus.textContent = 'STEP 06 验证模式不执行 Enter'
      return
    }
    client.sendEnter(gestureId)
    actionStatus.textContent = '双击已确认，等待 Enter ACK'
  },
  stateChanged: state => {
    if (state === 'idle' && client.isAuthenticated) actionStatus.textContent = '单击开始输入'
    if (state === 'recording') actionStatus.textContent = '正在听… 再单击结束'
    if (state === 'waitingFinal') actionStatus.textContent = '正在识别…'
  },
})

async function initializeOfficialBridge() {
  try {
    const candidate = await Promise.race<EvenAppBridge | null>([
      waitForEvenAppBridge(),
      new Promise<null>(resolve => setTimeout(() => resolve(null), 1_500)),
    ])
    if (!candidate) {
      credentialState.textContent = '开发浏览器模式：长期令牌只保存在本次页面内存，关闭页面即清除。'
      return
    }
    bridge = candidate
    credentialStore = new EvenHubCredentialStore(candidate)
    mutableCredentialStore.use(credentialStore)
    glasses = new GlassesStatusRenderer(candidate)
    await glasses.initialize()
    showGlasses('电脑未连接')
    const stored = await credentialStore.getPairedToken()
    credentialState.textContent = stored
      ? '已找到保存在 Even Hub SDK 应用存储中的长期令牌；无需再次输入配对码。'
      : '尚未保存长期令牌；请粘贴 Windows 的短期配对码。'
    const adapter = new OfficialEvenGestureAdapter(arbiter)
    candidate.onEvenHubEvent(event => adapter.handle(event))
  } catch {
    credentialState.textContent = '开发浏览器模式：未连接官方 Even Hub Bridge，长期令牌只保存在本次页面内存。'
    actionStatus.textContent = '安全空闲'
  }
}

connectButton.addEventListener('click', async () => {
  lastError.textContent = '—'
  const typedToken = tokenInput.value.trim()
  const storedToken = typedToken ? null : await credentialStore.getPairedToken()
  const token = typedToken || storedToken
  if (!token) {
    showError('UNAUTHORIZED', '请输入短期配对码，或先完成一次配对。')
    return
  }
  const method = typedToken && pairingCodeInput.checked ? 'pairing-token' : 'paired-token'
  const port = Number(portInput.value)
  try {
    client.connect({
      host: hostInput.value.trim(),
      port,
      credential: { method, token },
      autoReconnect: autoReconnectInput.checked,
    })
    localStorage.setItem('even-voice-bridge.host', hostInput.value.trim())
    localStorage.setItem('even-voice-bridge.port', String(port))
    tokenInput.value = ''
  } catch (error) {
    showError('INVALID_MESSAGE', (error as Error).message)
  }
})

disconnectButton.addEventListener('click', () => client.disconnect())
forgetTokenButton.addEventListener('click', async () => {
  await credentialStore.clearPairedToken()
  credentialState.textContent = '长期令牌已清除；下次需要新的短期配对码。'
})

element<HTMLButtonElement>('apply-thresholds').addEventListener('click', () => {
  try {
    arbiter.configure({
      experimentalLongPressMs: Number(experimentalLongPressInput.value),
      doubleClickWindowMs: Number(doublePressInput.value),
    })
    actionStatus.textContent = `双击窗口 ${doublePressInput.value} ms；实验长按 ${experimentalLongPressInput.value} ms`
  } catch (error) {
    showError('INVALID_MESSAGE', (error as Error).message)
  }
})

experimentalHoldInput.addEventListener('change', () => {
  arbiter.setExperimentalHoldEnabled(experimentalHoldInput.checked)
  experimentalHoldStartButton.disabled = !experimentalHoldInput.checked
  experimentalHoldReleaseButton.disabled = !experimentalHoldInput.checked
  actionStatus.textContent = experimentalHoldInput.checked
    ? '实验长按已开启（仅 Simulator）'
    : '生产 V1：实验长按关闭'
})
experimentalHoldStartButton.addEventListener('click', () => arbiter.pointerDown())
experimentalHoldReleaseButton.addEventListener('click', () => arbiter.pointerUp())
element<HTMLButtonElement>('short-press').addEventListener('click', () => arbiter.sdkClick())
element<HTMLButtonElement>('double-press').addEventListener('click', () => arbiter.sdkDoubleClick())
element<HTMLButtonElement>('drop-connection').addEventListener('click', () => {
  cancelAsrVerification()
  arbiter.setConnected(false)
  currentUtteranceId = null
  client.simulateNetworkDrop()
})
element<HTMLButtonElement>('fake-partial').addEventListener('click', () => {
  if (!client.isAuthenticated) return
  if (!currentUtteranceId || arbiter.state === 'idle') {
    showError('INVALID_MESSAGE', '请先用确认单击开始语音状态。')
    return
  }
  client.sendPartial(currentUtteranceId, fakeTextInput.value.slice(0, 20), 'zh-CN', 1)
  actionStatus.textContent = '假 partial 已发送（Windows 只预览）'
})
element<HTMLButtonElement>('fake-final').addEventListener('click', () => {
  if (!client.isAuthenticated) return
  if (!currentUtteranceId || arbiter.state !== 'waitingFinal') {
    showError('INVALID_MESSAGE', '请先完成“单击开始、再次单击停止”。')
    return
  }
  if (asrVerificationEnabled.checked) {
    showError('UNSAFE_ACTION', '真实 ASR 验证模式不会向 Windows 发送 fake/real final。')
    return
  }
  client.sendFinal(currentUtteranceId, fakeTextInput.value, 'zh-CN')
  actionStatus.textContent = '假 final 已发送，等待插入 ACK'
})

asrVerificationEnabled.addEventListener('change', () => {
  if (!asrVerificationEnabled.checked) {
    cancelAsrVerification()
    asrState.textContent = '未启用'
    asrPreview.textContent = '—'
  } else {
    asrState.textContent = '等待确认单击'
  }
})

window.addEventListener('beforeunload', () => {
  cancelAsrVerification()
  if (previewTimer) clearTimeout(previewTimer)
  asrClientToken.value = ''
  client.disconnect()
})
void initializeOfficialBridge()
