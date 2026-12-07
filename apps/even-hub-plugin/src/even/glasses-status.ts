import {
  CreateStartUpPageContainer,
  TextContainerProperty,
  TextContainerUpgrade,
  type EvenAppBridge,
} from '@evenrealities/even_hub_sdk'

export type GlassesStatus =
  | '电脑未连接'
  | '已连接'
  | '单击开始输入'
  | '正在听… 再单击结束'
  | '正在识别…'
  | '真实识别完成'
  | '已输入 · 双击发送'
  | '已删除'
  | '无法删除'
  | '安全拒绝'
  | '网络错误'

export class GlassesStatusRenderer {
  private initialized = false
  private pending: GlassesStatus | null = null
  private last: GlassesStatus | null = null
  private renderTimer: ReturnType<typeof setTimeout> | null = null

  constructor(private readonly bridge: Pick<EvenAppBridge, 'createStartUpPageContainer' | 'textContainerUpgrade'>) {}

  async initialize() {
    const status = new TextContainerProperty({
      xPosition: 0,
      yPosition: 0,
      width: 576,
      height: 288,
      borderWidth: 0,
      borderColor: 5,
      paddingLength: 4,
      containerID: 1,
      containerName: 'voice-status',
      content: '电脑未连接',
      isEventCapture: 1,
    })
    const result = await this.bridge.createStartUpPageContainer(
      new CreateStartUpPageContainer({ containerTotalNum: 1, textObject: [status] }),
    )
    if (result !== 0) throw new Error(`createStartUpPageContainer failed: ${result}`)
    this.initialized = true
    this.last = '电脑未连接'
  }

  show(status: GlassesStatus) {
    if (!this.initialized || status === this.last) return
    this.pending = status
    if (this.renderTimer) return
    this.renderTimer = setTimeout(() => void this.flush(), 120)
  }

  private async flush() {
    this.renderTimer = null
    const status = this.pending
    this.pending = null
    if (!status || status === this.last) return
    const updated = await this.bridge.textContainerUpgrade(new TextContainerUpgrade({
      containerID: 1,
      containerName: 'voice-status',
      content: status,
    }))
    if (updated) this.last = status
  }
}
