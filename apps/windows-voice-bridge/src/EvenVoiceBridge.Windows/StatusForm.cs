using System.Drawing;
using EvenVoiceBridge.Core;

namespace EvenVoiceBridge.Windows;

internal sealed class StatusForm : Form
{
    private const int PauseHotKeyId = 0x4556;
    private const int WmHotKey = 0x0312;
    private const uint ModifierAlt = 0x0001;
    private const uint ModifierControl = 0x0002;
    private const uint ModifierShift = 0x0004;
    private readonly BridgeController _controller;
    private readonly SafeTestTargetRegistry _safeTarget;
    private readonly NotifyIcon _trayIcon;
    private readonly Label _status = ValueLabel();
    private readonly Label _lastError = ValueLabel("—");
    private readonly Label _addresses = ValueLabel();
    private readonly Label _privateAddresses = ValueLabel();
    private readonly Label _phone = ValueLabel();
    private readonly Label _heartbeat = ValueLabel();
    private readonly Label _protocol = ValueLabel("1");
    private readonly Label _final = ValueLabel("—");
    private readonly Label _targetApplication = ValueLabel("—");
    private readonly Label _inputSafety = ValueLabel("安全测试模式");
    private readonly TextBox _pairingCode = new() { ReadOnly = true, Dock = DockStyle.Fill };
    private readonly Label _pairingExpiry = ValueLabel("—");
    private readonly NumericUpDown _port = new() { Minimum = 1024, Maximum = 65535, Value = 43127, Width = 110 };
    private readonly CheckBox _allowLan = new() { Text = "允许同一私有局域网中的手机连接", AutoSize = true };
    private readonly CheckBox _firewallConfirmed = new() { Text = "我已阅读并确认下方最小防火墙说明", AutoSize = true };
    private readonly CheckBox _safeTestMode = new() { Text = "安全测试模式（只允许写入下方测试框）", AutoSize = true, Checked = true };
    private readonly CheckBox _allowMultiline = new() { Text = "高级：允许原始多行文字（可能触发目标应用提交）", AutoSize = true };
    private readonly ComboBox _injectionStrategy = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 250 };
    private readonly NumericUpDown _deleteWindow = new() { Minimum = 5, Maximum = 300, Value = 30, Width = 110 };
    private readonly TextBox _safeTestInput = new() { Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, Height = 85 };
    private readonly Button _saveInputSettings = new() { Text = "保存输入安全设置", AutoSize = true };
    private readonly Button _pauseInput = new() { Text = "紧急暂停输入", AutoSize = true };
    private readonly Button _start = new() { Text = "启动服务", AutoSize = true };
    private readonly Button _stop = new() { Text = "停止服务", AutoSize = true, Enabled = false };
    private readonly Button _newCode = new() { Text = "生成 5 分钟一次性配对码", AutoSize = true, Enabled = false };
    private readonly System.Windows.Forms.Timer _pairingTimer = new() { Interval = 1000 };
    private DateTimeOffset? _pairingExpiryUtc;

    public StatusForm(BridgeController controller, SafeTestTargetRegistry safeTarget)
    {
        _controller = controller;
        _safeTarget = safeTarget;
        Text = "Even Voice Bridge 状态与设置";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(720, 590);
        Size = new Size(760, 640);
        Font = new Font("Microsoft YaHei UI", 9F);
        Icon = SystemIcons.Application;

        _allowLan.Checked = controller.Settings.AllowLanConnections;
        _firewallConfirmed.Checked = controller.Settings.FirewallNoticeConfirmed;
        _port.Value = controller.Settings.Port;
        _safeTestMode.Checked = controller.Settings.SafeTestMode;
        _allowMultiline.Checked = controller.Settings.AllowMultiline;
        _deleteWindow.Value = controller.Settings.DeleteWindowSeconds;
        _injectionStrategy.Items.AddRange(["Unicode（推荐，KEYEVENTF_UNICODE）", "剪贴板粘贴（兼容回退）"]);
        _injectionStrategy.SelectedIndex = controller.Settings.InjectionStrategy == TextInjectionStrategy.UnicodeSendInput ? 0 : 1;
        _safeTestInput.HandleCreated += (_, _) => _safeTarget.Set(_safeTestInput.Handle);

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(20),
            AutoScroll = true,
            ColumnCount = 2,
            RowCount = 0
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 180));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        AddRow(layout, "当前状态", _status);
        AddRow(layout, "最后错误", _lastError);
        AddRow(layout, "手机连接", _phone);
        AddRow(layout, "监听地址", _addresses);
        AddRow(layout, "Private IPv4", _privateAddresses);
        AddRow(layout, "端口", _port);
        AddRow(layout, "协议版本", _protocol);
        AddRow(layout, "最后心跳（UTC）", _heartbeat);
        AddRow(layout, "最终文字", _final);
        AddRow(layout, "动作目标应用", _targetApplication);
        AddRow(layout, "输入安全状态", _inputSafety);
        AddRow(layout, "短期配对码", _pairingCode);
        AddRow(layout, "配对码到期（UTC）", _pairingExpiry);

        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        actions.Controls.AddRange([_start, _stop, _newCode]);
        AddRow(layout, "服务操作", actions);

        var options = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Dock = DockStyle.Fill };
        options.Controls.Add(_allowLan);
        options.Controls.Add(_firewallConfirmed);
        AddRow(layout, "局域网授权", options);

        var notice = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(500, 0),
            Text = "防火墙需由你手动批准：仅允许 EvenVoiceBridge.exe 的 TCP 43127（或上方自定义端口），仅 Private 配置文件、仅 LocalSubnet。不要允许 Public，不要建入站 Any/Any 规则。程序不会自动改防火墙、UPnP 或端口转发。"
        };
        AddRow(layout, "防火墙说明", notice);

        var inputOptions = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Dock = DockStyle.Fill };
        inputOptions.Controls.Add(_safeTestMode);
        inputOptions.Controls.Add(_allowMultiline);
        inputOptions.Controls.Add(new Label { Text = "注入策略", AutoSize = true });
        inputOptions.Controls.Add(_injectionStrategy);
        inputOptions.Controls.Add(new Label { Text = "删除有效期（秒）", AutoSize = true });
        inputOptions.Controls.Add(_deleteWindow);
        var inputButtons = new FlowLayoutPanel { AutoSize = true };
        inputButtons.Controls.AddRange([_saveInputSettings, _pauseInput]);
        inputOptions.Controls.Add(inputButtons);
        AddRow(layout, "输入安全设置", inputOptions);
        AddRow(layout, "项目安全测试输入框", _safeTestInput);

        var inputNotice = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(500, 0),
            Text = "默认只向上方测试框写字。运行带 --focus-delay 5 的模拟客户端，在倒计时内点击此框。紧急暂停快捷键：Ctrl+Alt+Shift+P。关闭安全测试模式前，请先完成自动测试；正文不会进入日志。"
        };
        AddRow(layout, "输入说明", inputNotice);

        var openLogs = new Button { Text = "打开日志目录", AutoSize = true };
        openLogs.Click += (_, _) => BridgeController.OpenLogDirectory();
        AddRow(layout, "日志", openLogs);
        Controls.Add(layout);

        _start.Click += async (_, _) => await StartServiceAsync();
        _stop.Click += async (_, _) => await StopServiceAsync();
        _newCode.Click += (_, _) => GeneratePairingCode();
        _saveInputSettings.Click += (_, _) => SaveInputSettings();
        _pauseInput.Click += (_, _) => TogglePause();
        _pairingTimer.Tick += (_, _) => ClearExpiredPairingCode();
        _pairingTimer.Start();
        _controller.State.Changed += StateChanged;

        var trayMenu = new ContextMenuStrip();
        trayMenu.Items.Add("打开状态与设置", null, (_, _) => ShowAndActivate());
        trayMenu.Items.Add("启动服务", null, async (_, _) => await StartServiceAsync());
        trayMenu.Items.Add("停止服务", null, async (_, _) => await StopServiceAsync());
        trayMenu.Items.Add("紧急暂停/恢复输入", null, (_, _) => TogglePause());
        trayMenu.Items.Add("打开日志目录", null, (_, _) => BridgeController.OpenLogDirectory());
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("退出", null, (_, _) => CloseForExit());
        _trayIcon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "Even Voice Bridge：未启动",
            Visible = true,
            ContextMenuStrip = trayMenu
        };
        _trayIcon.DoubleClick += (_, _) => ShowAndActivate();
        FormClosing += OnFormClosing;
        Render(controller.State.Current);
    }

    private bool _exitRequested;

    public void ActivateFromSecondInstance()
    {
        if (IsDisposed) return;
        if (InvokeRequired) BeginInvoke(ShowAndActivate);
        else ShowAndActivate();
    }

    private async Task StartServiceAsync()
    {
        SetButtonsBusy(true);
        try
        {
            await _controller.StartAsync(CurrentSettings());
        }
        catch (BridgeStartException exception)
        {
            _controller.ReportError("service_start_blocked", exception.Code);
            _controller.State.Update(current => current with { Status = BridgeStatus.Error, ErrorCode = exception.Code });
            MessageBox.Show(ErrorText(exception.Code), "无法启动局域网服务", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (Exception)
        {
            _controller.ReportError("service_start_failed", "INTERNAL_ERROR");
            _controller.State.Update(current => current with { Status = BridgeStatus.Error, ErrorCode = "INTERNAL_ERROR" });
            MessageBox.Show("服务启动失败。请检查端口是否占用，并查看脱敏日志。", "Even Voice Bridge", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { SetButtonsBusy(false); }
    }

    private async Task StopServiceAsync()
    {
        SetButtonsBusy(true);
        try { await _controller.StopAsync(); }
        finally { SetButtonsBusy(false); }
    }

    private void GeneratePairingCode()
    {
        try
        {
            var code = _controller.GeneratePairingCode();
            _pairingCode.Text = code.Value;
            _pairingExpiryUtc = code.ExpiresAtUtc;
            _pairingExpiry.Text = code.ExpiresAtUtc.ToString("u");
        }
        catch (InvalidOperationException exception)
        {
            MessageBox.Show(exception.Message, "Even Voice Bridge", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    private void StateChanged(object? sender, BridgeSnapshot snapshot)
    {
        if (IsDisposed) return;
        if (InvokeRequired) BeginInvoke(() => Render(snapshot));
        else Render(snapshot);
    }

    private void ClearExpiredPairingCode()
    {
        if (_pairingExpiryUtc is null || _pairingExpiryUtc > DateTimeOffset.UtcNow) return;
        _pairingCode.Clear();
        _pairingExpiry.Text = "已过期，请重新生成";
        _pairingExpiryUtc = null;
    }

    private void Render(BridgeSnapshot snapshot)
    {
        _status.Text = StatusText(snapshot.Status, snapshot.ErrorCode);
        _lastError.Text = snapshot.ErrorCode is null
            ? "—"
            : $"{snapshot.ErrorCode} / {snapshot.ErrorReason ?? "未提供安全原因"}";
        _phone.Text = snapshot.PhoneConnected ? "已连接并认证" : "未连接";
        _addresses.Text = snapshot.Addresses.Count == 0
            ? "未监听"
            : string.Join(", ", snapshot.Addresses.Select(address => $"ws://{address}:{snapshot.Port}/voice-bridge/v1"));
        var privateAddresses = _controller.GetPrivateLanAddresses();
        _privateAddresses.Text = privateAddresses.Count == 0 ? "未检测到" : string.Join(", ", privateAddresses);
        _heartbeat.Text = snapshot.LastHeartbeatUtc?.ToString("u") ?? "—";
        _final.Text = snapshot.FinalTextLength is int length ? $"收到最终文字（长度 {length}）" : "—";
        _targetApplication.Text = snapshot.TargetApplication ?? "—";
        _inputSafety.Text = snapshot.InputPaused ? "已紧急暂停" : snapshot.SafeTestMode ? "安全测试模式" : "全局输入已启用";
        _pauseInput.Text = snapshot.InputPaused ? "恢复输入" : "紧急暂停输入";
        _port.Enabled = !snapshot.ServiceRunning;
        _allowLan.Enabled = !snapshot.ServiceRunning;
        _firewallConfirmed.Enabled = !snapshot.ServiceRunning;
        _start.Enabled = !snapshot.ServiceRunning;
        _stop.Enabled = snapshot.ServiceRunning;
        _newCode.Enabled = snapshot.ServiceRunning;
        var trayText = $"Even Voice Bridge：{StatusText(snapshot.Status, snapshot.ErrorCode)}";
        _trayIcon.Text = trayText.Length > 63 ? trayText[..63] : trayText;
    }

    private void SetButtonsBusy(bool busy)
    {
        if (busy)
        {
            _start.Enabled = false;
            _stop.Enabled = false;
            _newCode.Enabled = false;
        }
        else Render(_controller.State.Current);
    }

    private void ShowAndActivate()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
    }

    private BridgeSettings CurrentSettings() => new(
        _allowLan.Checked,
        _firewallConfirmed.Checked,
        (int)_port.Value,
        _safeTestMode.Checked,
        _allowMultiline.Checked,
        _injectionStrategy.SelectedIndex == 1 ? TextInjectionStrategy.ClipboardPaste : TextInjectionStrategy.UnicodeSendInput,
        (int)_deleteWindow.Value);

    private void SaveInputSettings()
    {
        if (!_safeTestMode.Checked && _controller.Settings.SafeTestMode)
        {
            var confirmed = MessageBox.Show(
                "关闭后，经过认证的最终文字和固定动作会写入当前焦点应用。请先完成安全测试。是否继续？",
                "关闭安全测试模式",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);
            if (confirmed != DialogResult.Yes)
            {
                _safeTestMode.Checked = true;
                return;
            }
        }
        _controller.SaveInputSettings(CurrentSettings());
        Render(_controller.State.Current);
    }

    private void TogglePause()
    {
        var paused = _controller.TogglePaused();
        _trayIcon.ShowBalloonTip(2000, "Even Voice Bridge", paused ? "输入动作已暂停；连接仍保持。" : "输入动作已恢复。", ToolTipIcon.Info);
    }

    protected override void OnHandleCreated(EventArgs eventArgs)
    {
        base.OnHandleCreated(eventArgs);
        NativeMethods.RegisterHotKey(Handle, PauseHotKeyId, ModifierControl | ModifierAlt | ModifierShift, (uint)Keys.P);
    }

    protected override void OnHandleDestroyed(EventArgs eventArgs)
    {
        NativeMethods.UnregisterHotKey(Handle, PauseHotKeyId);
        base.OnHandleDestroyed(eventArgs);
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == WmHotKey && message.WParam.ToInt32() == PauseHotKeyId) TogglePause();
        base.WndProc(ref message);
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs eventArgs)
    {
        if (_exitRequested || eventArgs.CloseReason != CloseReason.UserClosing) return;
        eventArgs.Cancel = true;
        Hide();
    }

    private void CloseForExit()
    {
        _exitRequested = true;
        _trayIcon.Visible = false;
        Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _controller.State.Changed -= StateChanged;
            _pairingTimer.Dispose();
            _trayIcon.Dispose();
        }
        base.Dispose(disposing);
    }

    private static void AddRow(TableLayoutPanel panel, string label, Control value)
    {
        var row = panel.RowCount++;
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.Controls.Add(new Label { Text = label, AutoSize = true, Padding = new Padding(0, 7, 0, 0) }, 0, row);
        panel.Controls.Add(value, 1, row);
    }

    private static Label ValueLabel(string text = "—") => new() { Text = text, AutoSize = true, Padding = new Padding(0, 7, 0, 7) };

    private static string StatusText(BridgeStatus status, string? errorCode) => status switch
    {
        BridgeStatus.NotStarted => "未启动",
        BridgeStatus.WaitingForPairing => "等待配对",
        BridgeStatus.Connected => "已连接",
        BridgeStatus.Recording => "正在录音",
        BridgeStatus.Recognizing => "正在识别",
        BridgeStatus.FinalTextReceived => "收到最终文字",
        BridgeStatus.Inserting => "正在插入",
        BridgeStatus.Inserted => "已插入",
        BridgeStatus.ExecutingEnter => "正在执行 Enter",
        BridgeStatus.EnterExecuted => "已执行 Enter",
        BridgeStatus.Deleting => "正在安全删除",
        BridgeStatus.Deleted => "已删除上次语音插入",
        BridgeStatus.Error => $"错误（{errorCode ?? "INTERNAL_ERROR"}）",
        _ => "未知"
    };

    private static string ErrorText(string code) => code switch
    {
        "FIREWALL_CONFIRMATION_REQUIRED" => "开启局域网连接前，请先阅读并勾选防火墙确认。程序不会自动创建规则。",
        "PRIVATE_NETWORK_REQUIRED" => "没有找到 Windows 标记为“专用/Private”的 RFC1918 IPv4。请先把可信 Wi-Fi 设置为专用网络。",
        _ => "局域网监听被安全策略阻止。"
    };
}
