# Even Hub 手机插件（第 5 步 · V1 单击 Toggle）

这是从 Even 官方 `evenhub-templates/asr` 当前模板结构演进的 Vite + TypeScript 插件。STEP 05 的假转写链路保持不变；修订版 STEP 06 新增默认关闭的真 G2 → Tencent ASR 验证模式。该模式只证明供应商 final：**不把 final 发给 Windows，不执行 Enter/Delete，原始 PCM 不进入 Windows**。

## V1 正式手势

- `Idle` 中收到官方 `CLICK_EVENT`：等待默认 300 ms 双击窗口，确认单击后发送一次 `recording.started`，进入 `Recording`。
- `Recording` 中再次确认单击：发送一次 `recording.stopped`，进入 `WaitingFinal`。这里绝不发送 Enter。
- `WaitingFinal` 中的 `text.final`：最多插入一次，ACK 后回 `Idle`。这里也绝不发送 Enter。
- 官方 `DOUBLE_CLICK_EVENT`：取消 pending single click，只发送一次 `command.enter`；不得同时开始或停止录音。
- V1 不把删除绑定到 G2。`command.delete_last` 客户端方法和 Windows 安全删除能力继续保留，等待以后明确批准的手势。

## 已实现

- Windows 私有 IPv4、端口、短期配对码/令牌、自动重连设置页；输入框可粘贴。
- 连接后的第一条消息是 `auth`，支持 `pair.request` / `pair.accept`、ACK、每方向 sequence、心跳、退避重连。
- Enter/删除命令断线即丢弃，绝不排队重放；有效的 `text.final` 最多用同一 `messageId` 安全重试一次。
- 过期或错误凭据收到 `UNAUTHORIZED` 后立即停止自动重连，要求用户重新配对；`UNSAFE_ACTION` / `FOCUS_CHANGED` 只显示安全拒绝并保持已认证连接，被拒绝的 final 或命令不会自动重试。
- 官方 `CLICK_EVENT` / `DOUBLE_CLICK_EVENT` 适配，300 ms 双击优先、40 ms SDK 抖动去重。
- 局域网 `http://` WebView 使用 `crypto.getRandomValues` 生成 UUID v4，不依赖仅在安全上下文可用的 `crypto.randomUUID()`。
- 开发模拟页可模拟 CLICK Toggle、DOUBLE_CLICK Enter、partial、final 和断线；默认假文字是“这是 Even G2 测试文字”。
- 眼镜状态使用官方 startup page 与 text container API；浏览器开发模式由手机页和 Windows 状态页补充。
- manifest 使用官方 `g2-microphone` 权限；验证模式在 Recording 才调用 `audioControl(true, AudioInputSource.Glasses)`，停止/取消/错误/60 秒上限可靠关闭。
- 直接复用现有 G2 capture、PCM packetizer、Gateway adapter 与 Tencent V2 adapter；1,280 bytes / 40 ms 只是 ASR 传输包，不是假定的 G2 原始帧。
- 远程 ASR 只接受 `wss://.../asr`。内存中的长期 Gateway token 先通过同域 HTTPS `Authorization` 换取 60 秒一次性 token，每次 WebSocket 重连都会重新领取；两者都不进 URL或日志。final 只在设置页短暂显示，15 秒后清除，不调用 Windows `sendFinal()`。

## 真实限制

SDK 0.0.13 没有公开 press-down、release、hold duration 或 long-press 事件。`pointerDown` / `pointerUp` 历史实现只标记为 **experimental / simulator-only**，生产默认关闭，官方真机事件适配器不会调用它。旧官方 BLE Demo 的 `0xF5/0x17`、`0xF5/0x18` 没有暴露给 Even Hub 插件，本项目不会绕过 SDK 接管 BLE。

因此 V1 已正式采用“单击开始、再次单击停止”。2026-08-23 首轮真机验收已观察到两次单击依次开始/停止，并用独立假 final 完成一次安全插入；这只证明首轮可行性，多轮可靠性、真机双击、断线和不同固件仍必须继续验证，不能用 Simulator 结果代替。

同轮真机观察中，长按显示 G2 系统退出 App 选项。该行为是现场观察而非 SDK 新事件，但进一步确认生产插件不得占用长按。STEP 05 默认模式仍没有真实 STT：第二次单击后会停在“正在识别”，可单独点击“假 final”。显式开启 STEP 06 验证模式后，第二次单击会停止 G2 采集、刷新尾包并等待 Gateway final；即使收到 final，也只显示“真实 final 已收到（N 字；未发送到 Windows）”。

官方 manifest 的 `network.whitelist` 必须是非空静态列表。仓库中的 `app.json` 只允许本机开发地址；真机包必须按 Windows 当前私有 IP 生成，动态私网白名单能力仍待官方确认。

## 本地开发模拟页

```powershell
cd apps/even-hub-plugin
npm install
npm run dev
```

打开 `http://localhost:5173/`。先启动 Windows Voice Bridge，保持“安全测试模式”，生成五分钟短期配对码并在本页粘贴。开发浏览器模式不会持久保存长期令牌，刷新后需重新配对。

模拟顺序：

1. 点击 Windows 程序的“项目安全测试输入框”。
2. 插件连接成功后，点一次“模拟 CLICK（Toggle）”；等待约 301 ms，状态变为 `Recording`。
3. 再点一次“模拟 CLICK（Toggle）”；等待约 301 ms，状态变为 `WaitingFinal`。测试框必须仍为空，没有 Enter。
4. 单独点“假 final”：测试文字只插入一次，仍没有 Enter。
5. 另行点“模拟 DOUBLE_CLICK（Enter）”：只执行一次 Enter，不切换录音。
6. 实验 pointerDown/pointerUp 按钮默认禁用；只有研究历史长按时才显式开启，结论不得写成真机能力。

## 测试与构建

```powershell
npm run check
```

为真机生成只允许指定私网 IP/端口的临时 manifest 并打包：

```powershell
npm run pack:lan -- 192.0.2.10 43127
```

若用户已经批准一个安全 WSS ASR 端点，可把它作为第三个参数加入临时白名单：

```powershell
npm run pack:lan -- 192.0.2.10 43127 wss://voice.example.com/asr
```

设置页中的 ASR 客户端令牌不进入 manifest、包、localStorage 或日志。没有用户批准的 WSS、精确 Origin 策略和服务端 Tencent 凭据时，Live 测试必须标记 **BLOCKED**，不能改用裸 `ws://8787` 绕过。

临时 manifest 写入被 Git 忽略的 `.evenhub-build/`，不会把配对令牌写入包、仓库或日志。`pack:lan` 只解决已知 IP 的静态白名单；路由器地址变化后需要重新打包。
