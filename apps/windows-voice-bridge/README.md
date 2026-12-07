# Windows Voice Bridge

这是 Windows 常驻 Voice Bridge：WinForms 托盘程序负责状态和安全设置，ASP.NET Core/Kestrel 提供协议 v1 WebSocket。第 4 步加入了焦点输入动作层，但默认“安全测试模式”只允许向本程序自带测试框写入。

固定语义不变：`text.final` 只插入文字；只有 `command.enter` 才按一次 Enter；`command.delete_last` 只尝试删除仍满足安全条件的最近一次插入。`recording.stopped` 不插入，也不发送。

## 开发启动

需要 .NET 8 SDK。在仓库根目录执行：

```powershell
dotnet run --project apps/windows-voice-bridge/src/EvenVoiceBridge.Windows
```

程序打开“Even Voice Bridge 状态与设置”窗口，并常驻 Windows 通知区域。关闭窗口只会隐藏；要彻底退出，请右键托盘图标选择“退出”。再次启动程序不会占用第二个端口，而会激活已经运行实例的设置窗口。

当前工作区也提供仓库根目录的 `start-even-voice-bridge.cmd`。在已经准备好本项目本地 .NET 8 运行环境的电脑上，双击它即可启动；脚本会优先使用 `%LOCALAPPDATA%\EvenVoiceBridgeDev\dotnet8`，避免直接运行框架依赖的 EXE 时被 Windows 错误带到运行时下载网页。脚本不会联网安装组件、修改防火墙或自动开启局域网。

## 输入安全设置

- 默认策略：Windows `SendInput` + `KEYEVENTF_UNICODE`，直接发送 Unicode 文本单元，不经过剪贴板。
- 兼容回退：设置页可改为“剪贴板粘贴”。它在专用 STA 线程快照剪贴板，最多重试 5 次锁竞争，临时放入文字、发送一次固定 `Ctrl+V`，等待约 180 ms 后尽力恢复；不会无限重试。
- 默认把 `CR/LF` 变为空格。只有在高级设置中明确打开多行，才保留换行。
- 默认安全测试模式只允许写入设置页的“项目安全测试输入框”。先通过自动测试并完成该输入框手工测试，再关闭安全模式。
- `Ctrl+Alt+Shift+P` 或托盘“紧急暂停/恢复输入”可立即暂停动作；连接和心跳仍保持。
- 默认进程黑名单包含常见密码管理器、凭据 UI 和登录/锁屏进程。协议没有任意键码、脚本或快捷键接口。

删除只在同一前台窗口、30 秒内、记录未删除且未失效、目标 `messageId` 匹配、此后没有 Voice Bridge 的新插入或 Enter、程序没有重启时尝试。它按 Unicode grapheme cluster 数发送固定 Backspace，永远不用 `Ctrl+Z`。真实应用必须先进入[兼容性表](../../docs/windows-input-compatibility.md)的“已验证自动删除”名单；目前真实应用均只建议手动 `Ctrl+Z`。

首次启动会生成 256 位随机长期配对令牌，用 Windows DPAPI `CurrentUser` 保护后写入当前用户的 `%LOCALAPPDATA%\EvenVoiceBridge\pairing-token.dat`。令牌不在仓库、`appsettings.json`、命令行或日志中，设置页也不会显示它。

## 开启服务和局域网

默认端口是 `43127`，WebSocket 路径是 `/voice-bridge/v1`。

1. 默认不允许局域网，只在 `127.0.0.1` 上提供本机测试。
2. 手机接入前，确认手机和电脑在可信的同一 Wi-Fi，并把 Windows 网络配置为“专用/Private”。
3. 勾选“允许同一私有局域网中的手机连接”。
4. 阅读并勾选防火墙确认，再点“启动服务”。
5. 设置页只会列出并绑定被 Windows 识别为 Private 的具体 RFC1918 IPv4；不会监听 `0.0.0.0`、Public 网络或公网地址。
6. 点“生成 5 分钟一次性配对码”。该码只能成功使用一次；配对成功后手机收到长期令牌并自行安全保存。

程序不会自动创建防火墙规则。用户需要手动批准的最小规则是：仅当前程序、仅 TCP 当前端口、仅 Private 配置文件、仅 LocalSubnet。不要允许 Public 或 Any/Any，也不要配置 UPnP、端口转发、反向代理或公网隧道。

## 本地模拟客户端

先启动 Windows 服务并生成短期配对码，然后在另一个终端执行：

```powershell
dotnet run --project apps/windows-voice-bridge/tools/EvenVoiceBridge.Simulator -- --uri ws://localhost:43127/voice-bridge/v1 --pairing-code
```

模拟器会用隐藏输入提示读取短期码；不会要求把令牌写进命令行。由于敲命令会把焦点切到终端，最简单的安全验收请加 `--focus-delay 5`：

```powershell
dotnet run --project apps/windows-voice-bridge/tools/EvenVoiceBridge.Simulator -c Release -- --uri ws://localhost:43127/voice-bridge/v1 --pairing-code --focus-delay 5
```

粘贴短期码并回车后，等终端显示倒计时，再点击项目自带测试输入框。倒计时前已经完成 `recording.stopped`，此时测试框必须为空；倒计时结束才单独发送 `text.final`，终稿应只进入这个框且不能自动按 Enter。Simulator 会显示服务端返回的明确 error code 和安全原因，不会打印 `pair.accept` 返回的长期令牌。

完成上述安全测试后，可在命令末尾加 `--exercise-actions`：模拟器会先用 delete-last 删除第一段终稿，再插入第二段终稿，最后单独发送一次 Enter。该选项只能在项目安全测试框获得焦点时使用。

只验证本机协议栈和模拟客户端、不打开 UI 时，可执行：

```powershell
dotnet run --project apps/windows-voice-bridge/tools/EvenVoiceBridge.Simulator -- --self-test
```

自测使用回环随机端口和仅存在于进程内的随机短期码，并用纯内存动作接收器验证协议；不读取或覆盖真实配对数据，也不会操作真实输入框。

## 数据和日志

当前用户目录：`%LOCALAPPDATA%\EvenVoiceBridge\`

- `settings.json`：包含局域网、端口和输入安全选项，不含令牌或转写正文。
- `pairing-token.dat`：DPAPI 当前用户保护的长期令牌。
- `logs\`：JSON Lines 脱敏日志，单文件 1 MiB，最多保留 5 个。

日志只记录事件名、`messageId`、错误码、文字长度、耗时、目标进程名和端点哈希。不会记录完整转写、partial 内容、窗口标题、令牌、原始音频、完整 IP、剪贴板或个人路径。`LastVoiceInsertion` 的正文只在进程内存，退出即消失。设置页和托盘菜单都有“打开日志目录”。

## 验证

```powershell
dotnet restore apps/windows-voice-bridge/EvenVoiceBridge.Windows.sln --locked-mode
dotnet test apps/windows-voice-bridge/EvenVoiceBridge.Windows.sln -c Release --no-restore
```

依赖使用 `packages.lock.json` 固定。测试包含纯逻辑策略测试，以及仅向测试进程自建 WinForms 文本框注入的安全回归；不会向其他桌面程序注入。真实应用测试步骤见[手工日志](../../docs/manual-test-log.md)，不能用自动测试冒充。
