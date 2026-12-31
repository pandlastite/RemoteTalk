using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace RemoteTalk
{
    public sealed class SettingsForm : Form
    {
        private sealed class CardPanel : Panel
        {
            public Color FillColor = Color.White;
            public Color BorderColor = Color.FromArgb(226, 232, 240);
            public int CornerRadius = 12;

            public CardPanel()
            {
                SetStyle(
                    ControlStyles.AllPaintingInWmPaint
                    | ControlStyles.UserPaint
                    | ControlStyles.OptimizedDoubleBuffer
                    | ControlStyles.ResizeRedraw,
                    true);
                BackColor = Color.FromArgb(244, 246, 250);
                Padding = new Padding(16);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                RectangleF rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
                float d = CornerRadius * 2f;
                using (GraphicsPath path = new GraphicsPath())
                {
                    path.AddArc(rect.X, rect.Y, d, d, 180, 90);
                    path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
                    path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
                    path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
                    path.CloseFigure();

                    using (SolidBrush fill = new SolidBrush(FillColor))
                    {
                        g.FillPath(fill, path);
                    }
                    using (Pen pen = new Pen(BorderColor, 1f))
                    {
                        g.DrawPath(pen, path);
                    }
                }
            }
        }

        private sealed class ActionComboItem
        {
            public RemoteActionKind Kind;
            public string Title;
            public override string ToString()
            {
                return Title;
            }
        }

        private readonly KeyBridge _bridge;
        private readonly AtvvVoiceEngine _voiceEngine;
        private readonly AudioMuteGuard _muteGuard;
        private readonly WeTypeVoiceDetector _voiceDetector;
        private readonly string _exePath;
        private readonly Timer _meterTimer;
        private WeTypeVoiceConfiguration _voiceConfig;
        private RemoteButton _selectedButton = RemoteButton.Back;
        private bool _allowClose = false;
        private bool _suppressUiEvents = false;
        private string _statusMessage = "";

        private Panel _scrollHost;
        private CardPanel _statusBanner;
        private Label _statusIcon;
        private Label _statusTitleLabel;
        private Label _statusDetailLabel;
        private Label _lastHidLabel;

        private CheckBox _mappingEnabledCheck;
        private CheckBox _autoStartCheck;
        private CheckBox _keepMusicCheck;

        private CardPanel _captureBanner;
        private Label _captureDetailLabel;

        private RemoteDiagramControl _diagram;
        private Label _editorButtonTitle;
        private ComboBox _actionCombo;
        private Panel _hotkeyPanel;
        private Label _hotkeyValueLabel;
        private Button _recordBtn;
        private Button _useWinHBtn;
        private Button _useWeChatBtn;
        private Label _actionDescLabel;
        private CardPanel _compatNotePanel;
        private Label _compatNoteLabel;
        private Button _testSelectedBtn;
        private Button _restoreDefaultBtn;

        private CheckBox _voiceMicEnabledCheck;
        private Label _atvvStatusLabel;
        private ComboBox _outputDeviceCombo;
        private ComboBox _gainCombo;
        private ProgressBar _levelMeter;
        private Label _voiceKeyValueLabel;
        private Label _voiceModeValueLabel;
        private Label _voiceMsgLabel;
        private Button _testWeChatBtn;

        private Label _rawInputStatusLabel;
        private Label _hookStatusLabel;
        private Label _adminStatusLabel;
        private Button _elevateBtn;

        private Label _footerStatusLabel;
        private Image _headerIconImage;

        public SettingsForm(KeyBridge bridge, AtvvVoiceEngine voiceEngine, AudioMuteGuard muteGuard, string exePath)
        {
            _bridge = bridge;
            _voiceEngine = voiceEngine;
            _muteGuard = muteGuard;
            _exePath = exePath;
            _voiceDetector = new WeTypeVoiceDetector();
            _voiceConfig = _voiceDetector.Detect();

            _meterTimer = new Timer();
            _meterTimer.Interval = 66;
            _meterTimer.Tick += delegate
            {
                if (!Visible || _voiceEngine == null || _levelMeter == null)
                {
                    return;
                }
                int pct = (int)Math.Round(_voiceEngine.AudioLevel * 100f);
                if (pct < 0) pct = 0;
                if (pct > 100) pct = 100;
                _levelMeter.Value = pct;
                if (_voiceEngine.IsStreaming)
                {
                    _atvvStatusLabel.Text = string.Format("● 正在收音 · {0} 包 · 保活 {1} 次", _voiceEngine.PacketsReceived, _voiceEngine.KeepaliveCount);
                    _atvvStatusLabel.ForeColor = Color.FromArgb(21, 128, 61);
                }
            };
            _meterTimer.Start();

            RemoteButton parsed;
            if (RemoteButtonInfo.TryParseId(_bridge.SelectedButtonId, out parsed))
            {
                _selectedButton = parsed;
            }

            Icon appIcon = EmbeddedResources.LoadIcon("AppIcon.ico");
            if (appIcon != null)
            {
                Icon = appIcon;
            }
            _headerIconImage = EmbeddedResources.LoadImage("AppIcon-preview.png");

            InitializeLayout();
            RefreshAll();

            _bridge.OnStateChanged += OnBridgeStateChanged;
            _bridge.OnButtonsChanged += OnBridgeButtonsChanged;
            _bridge.OnHotkeyCaptured += OnBridgeHotkeyCaptured;
            _bridge.OnError += OnBridgeError;
            if (_voiceEngine != null)
            {
                _voiceEngine.OnStateChanged += OnBridgeStateChanged;
            }
        }

        public void AllowExit()
        {
            _allowClose = true;
        }

        public void ShowAndActivate()
        {
            if (!Visible)
            {
                Show();
            }
            if (WindowState == FormWindowState.Minimized)
            {
                WindowState = FormWindowState.Normal;
            }
            RefreshAll();
            Activate();
            BringToFront();
        }

        private void OnBridgeStateChanged()
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action(RefreshAll));
            }
            else
            {
                RefreshAll();
            }
        }

        private void OnBridgeButtonsChanged()
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action(delegate
                {
                    _diagram.Invalidate();
                    _lastHidLabel.Text = "最近信号：" + _bridge.LastHidEvent;
                }));
            }
            else
            {
                _diagram.Invalidate();
                _lastHidLabel.Text = "最近信号：" + _bridge.LastHidEvent;
            }
        }

        private void OnBridgeHotkeyCaptured(Hotkey hotkey)
        {
            Action apply = delegate
            {
                RemoteAction action = _bridge.GetAction(_selectedButton);
                if (!RemoteActionKindHelper.NeedsHotkey(action.Kind))
                {
                    action.Kind = RemoteActionKind.HoldShortcut;
                }
                action.Hotkey = hotkey;
                _bridge.SetAction(_selectedButton, action);
                _statusMessage = string.Format("“{0}”已保存为 {1}。", RemoteButtonInfo.Get(_selectedButton).Title, action.Summary());
                RefreshAll();
            };

            if (IsDisposed) return;
            if (InvokeRequired)
            {
                BeginInvoke(apply);
            }
            else
            {
                apply();
            }
        }

        private void OnBridgeError(string message)
        {
            Action apply = delegate
            {
                _statusMessage = message;
                RefreshAll();
            };

            if (IsDisposed) return;
            if (InvokeRequired)
            {
                BeginInvoke(apply);
            }
            else
            {
                apply();
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_allowClose && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            _bridge.OnStateChanged -= OnBridgeStateChanged;
            _bridge.OnButtonsChanged -= OnBridgeButtonsChanged;
            _bridge.OnHotkeyCaptured -= OnBridgeHotkeyCaptured;
            _bridge.OnError -= OnBridgeError;
            if (_voiceEngine != null)
            {
                _voiceEngine.OnStateChanged -= OnBridgeStateChanged;
            }
            _meterTimer.Stop();
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _meterTimer.Dispose();
                if (_headerIconImage != null)
                {
                    _headerIconImage.Dispose();
                    _headerIconImage = null;
                }
            }
            base.Dispose(disposing);
        }

        private void InitializeLayout()
        {
            Text = "RemoteTalk 设置 — Windows";
            Font = new Font("Microsoft YaHei UI", 9f);
            BackColor = Color.FromArgb(244, 246, 250);
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(780, 945);
            MinimumSize = new Size(740, 680);
            AutoScaleMode = AutoScaleMode.Font;

            _scrollHost = new Panel();
            _scrollHost.Dock = DockStyle.Fill;
            _scrollHost.AutoScroll = true;
            _scrollHost.BackColor = BackColor;
            Controls.Add(_scrollHost);

            int pad = 22;
            int contentW = 716;
            int y = 18;

            // --- Header ---
            Panel header = new Panel();
            header.Location = new Point(pad, y);
            header.Size = new Size(contentW, 60);
            header.BackColor = Color.Transparent;

            PictureBox iconBox = new PictureBox();
            iconBox.Location = new Point(0, 4);
            iconBox.Size = new Size(52, 52);
            iconBox.SizeMode = PictureBoxSizeMode.Zoom;
            if (_headerIconImage != null)
            {
                iconBox.Image = _headerIconImage;
            }
            header.Controls.Add(iconBox);

            Label titleLbl = new Label();
            titleLbl.Text = "RemoteTalk";
            titleLbl.Font = new Font("Segoe UI", 18f, FontStyle.Bold);
            titleLbl.ForeColor = Color.FromArgb(15, 23, 42);
            titleLbl.AutoSize = true;
            titleLbl.Location = new Point(66, 2);
            header.Controls.Add(titleLbl);

            Label subLbl = new Label();
            subLbl.Text = "Chromecast G9N9N · Windows 按键动作映射";
            subLbl.Font = new Font("Microsoft YaHei UI", 9.5f);
            subLbl.ForeColor = Color.FromArgb(100, 116, 139);
            subLbl.AutoSize = true;
            subLbl.Location = new Point(68, 35);
            header.Controls.Add(subLbl);

            Label verLbl = new Label();
            verLbl.Text = "v1.4.1-win";
            verLbl.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
            verLbl.ForeColor = Color.FromArgb(100, 116, 139);
            verLbl.TextAlign = ContentAlignment.MiddleRight;
            verLbl.Size = new Size(100, 24);
            verLbl.Location = new Point(contentW - 100, 18);
            header.Controls.Add(verLbl);

            _scrollHost.Controls.Add(header);
            y += header.Height + 12;

            // --- Status Banner ---
            _statusBanner = new CardPanel();
            _statusBanner.Location = new Point(pad, y);
            _statusBanner.Size = new Size(contentW, 74);

            _statusIcon = new Label();
            _statusIcon.Font = new Font("Segoe UI Symbol", 15f, FontStyle.Bold);
            _statusIcon.TextAlign = ContentAlignment.MiddleCenter;
            _statusIcon.Location = new Point(14, 14);
            _statusIcon.Size = new Size(32, 32);
            _statusIcon.BackColor = Color.Transparent;
            _statusBanner.Controls.Add(_statusIcon);

            _statusTitleLabel = new Label();
            _statusTitleLabel.Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold);
            _statusTitleLabel.Location = new Point(52, 11);
            _statusTitleLabel.Size = new Size(540, 22);
            _statusTitleLabel.BackColor = Color.Transparent;
            _statusBanner.Controls.Add(_statusTitleLabel);

            _statusDetailLabel = new Label();
            _statusDetailLabel.Font = new Font("Microsoft YaHei UI", 8.5f);
            _statusDetailLabel.ForeColor = Color.FromArgb(71, 85, 105);
            _statusDetailLabel.Location = new Point(52, 33);
            _statusDetailLabel.Size = new Size(540, 18);
            _statusDetailLabel.BackColor = Color.Transparent;
            _statusBanner.Controls.Add(_statusDetailLabel);

            _lastHidLabel = new Label();
            _lastHidLabel.Font = new Font("Microsoft YaHei UI", 8f);
            _lastHidLabel.ForeColor = Color.FromArgb(100, 116, 139);
            _lastHidLabel.Location = new Point(52, 51);
            _lastHidLabel.Size = new Size(560, 16);
            _lastHidLabel.BackColor = Color.Transparent;
            _statusBanner.Controls.Add(_lastHidLabel);

            Button refreshDevBtn = CreateSecondaryButton("刷新设备");
            refreshDevBtn.Size = new Size(88, 30);
            refreshDevBtn.Location = new Point(contentW - 104, 22);
            refreshDevBtn.Click += delegate
            {
                _bridge.RefreshDevices();
                bool atvvConn = _voiceEngine != null && _voiceEngine.IsConnected;
                bool anyConn = _bridge.HidConnected || atvvConn;
                if (anyConn)
                {
                    string etwText = _bridge.EtwHidActive ? " · BthPort ETW 已就绪" : "";
                    string atvvText = atvvConn
                        ? (_voiceEngine.IsHandshakeReady ? "ATVV 已握手" : "ATVV 已连接")
                        : "ATVV 未连接";
                    _statusMessage = string.Format("已连接 G9N9N（HID {0} 个接口{1} · {2}）。", _bridge.ConnectedDeviceCount, etwText, atvvText);
                }
                else
                {
                    _statusMessage = "暂未检测到 G9N9N，请先在 Windows 蓝牙设置中配对 Chromecast 遥控器。";
                    if (_voiceEngine != null && _bridge.VoiceMicEnabled)
                    {
                        _voiceEngine.Reconnect();
                    }
                }
                RefreshAll();
            };
            _statusBanner.Controls.Add(refreshDevBtn);

            _scrollHost.Controls.Add(_statusBanner);
            y += _statusBanner.Height + 12;

            // --- Capture Banner (collapsible) ---
            _captureBanner = new CardPanel();
            _captureBanner.Location = new Point(pad, y);
            _captureBanner.Size = new Size(contentW, 56);
            _captureBanner.FillColor = Color.FromArgb(239, 246, 255);
            _captureBanner.BorderColor = Color.FromArgb(147, 197, 253);
            _captureBanner.Visible = false;

            Label capTitle = new Label();
            capTitle.Text = "● 正在录入目标快捷键";
            capTitle.Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
            capTitle.ForeColor = Color.FromArgb(29, 78, 216);
            capTitle.Location = new Point(16, 9);
            capTitle.Size = new Size(560, 20);
            capTitle.BackColor = Color.Transparent;
            _captureBanner.Controls.Add(capTitle);

            _captureDetailLabel = new Label();
            _captureDetailLabel.Font = new Font("Microsoft YaHei UI", 8.2f);
            _captureDetailLabel.ForeColor = Color.FromArgb(51, 65, 85);
            _captureDetailLabel.Location = new Point(16, 30);
            _captureDetailLabel.Size = new Size(580, 18);
            _captureDetailLabel.BackColor = Color.Transparent;
            _captureBanner.Controls.Add(_captureDetailLabel);

            Button cancelCapBtn = CreateSecondaryButton("取消录入");
            cancelCapBtn.Size = new Size(88, 30);
            cancelCapBtn.Location = new Point(contentW - 104, 13);
            cancelCapBtn.Click += delegate
            {
                _bridge.CancelCapture();
                _statusMessage = "已取消快捷键录入。";
                RefreshAll();
            };
            _captureBanner.Controls.Add(cancelCapBtn);
            _scrollHost.Controls.Add(_captureBanner);

            // --- Mapping Settings Card ---
            CardPanel mappingCard = new CardPanel();
            mappingCard.Location = new Point(pad, y);
            mappingCard.Size = new Size(contentW, 54);
            mappingCard.Tag = "shiftable";

            _mappingEnabledCheck = new CheckBox();
            _mappingEnabledCheck.Text = "启用按键映射";
            _mappingEnabledCheck.Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
            _mappingEnabledCheck.ForeColor = Color.FromArgb(15, 23, 42);
            _mappingEnabledCheck.AutoSize = true;
            _mappingEnabledCheck.Location = new Point(18, 16);
            _mappingEnabledCheck.BackColor = Color.Transparent;
            _mappingEnabledCheck.CheckedChanged += delegate
            {
                if (_suppressUiEvents) return;
                _bridge.MappingEnabled = _mappingEnabledCheck.Checked;
            };
            mappingCard.Controls.Add(_mappingEnabledCheck);

            _autoStartCheck = new CheckBox();
            _autoStartCheck.Text = "开机自启动（最小化到托盘）";
            _autoStartCheck.Font = new Font("Microsoft YaHei UI", 8.8f);
            _autoStartCheck.ForeColor = Color.FromArgb(51, 65, 85);
            _autoStartCheck.AutoSize = true;
            _autoStartCheck.Location = new Point(168, 17);
            _autoStartCheck.BackColor = Color.Transparent;
            _autoStartCheck.CheckedChanged += delegate
            {
                if (_suppressUiEvents) return;
                bool ok = NativeMethods.SetAutoStart(_autoStartCheck.Checked, _exePath);
                _statusMessage = ok
                    ? (_autoStartCheck.Checked ? "已开启开机自启动。" : "已关闭开机自启动。")
                    : "修改开机自启动失败。";
                RefreshFooter();
            };
            mappingCard.Controls.Add(_autoStartCheck);

            _keepMusicCheck = new CheckBox();
            _keepMusicCheck.Text = "语音时保持音乐不被静音";
            _keepMusicCheck.Font = new Font("Microsoft YaHei UI", 8.8f);
            _keepMusicCheck.ForeColor = Color.FromArgb(51, 65, 85);
            _keepMusicCheck.AutoSize = true;
            _keepMusicCheck.Location = new Point(450, 17);
            _keepMusicCheck.BackColor = Color.Transparent;
            _keepMusicCheck.CheckedChanged += delegate
            {
                if (_suppressUiEvents) return;
                _bridge.KeepMusicUnmuted = _keepMusicCheck.Checked;
                if (_muteGuard != null)
                {
                    _muteGuard.Enabled = _keepMusicCheck.Checked;
                }
                _statusMessage = _keepMusicCheck.Checked
                    ? "已开启：按住语音输入时自动阻止微信输入法静音音乐播放器。"
                    : "已关闭：允许微信输入法在语音输入时静音其他应用。";
                RefreshFooter();
            };
            mappingCard.Controls.Add(_keepMusicCheck);

            _scrollHost.Controls.Add(mappingCard);
            y += mappingCard.Height + 12;

            // --- Remote Buttons Card ---
            CardPanel remoteCard = new CardPanel();
            remoteCard.Location = new Point(pad, y);
            remoteCard.Size = new Size(contentW, 438);
            remoteCard.Tag = "shiftable";

            Label remoteHeading = new Label();
            remoteHeading.Text = "遥控器按键";
            remoteHeading.Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
            remoteHeading.ForeColor = Color.FromArgb(15, 23, 42);
            remoteHeading.Location = new Point(18, 12);
            remoteHeading.Size = new Size(200, 22);
            remoteHeading.BackColor = Color.Transparent;
            remoteCard.Controls.Add(remoteHeading);

            _diagram = new RemoteDiagramControl(_bridge);
            _diagram.Location = new Point(16, 38);
            _diagram.Size = new Size(382, 382);
            _diagram.SelectedButton = _selectedButton;
            _diagram.ButtonSelected += delegate(RemoteButton btn)
            {
                _selectedButton = btn;
                _bridge.SelectedButtonId = RemoteButtonInfo.Get(btn).Id;
                _statusMessage = string.Format("已选择“{0}”，可在右侧设置动作。", RemoteButtonInfo.Get(btn).Title);
                RefreshAll();
            };
            remoteCard.Controls.Add(_diagram);

            // Right-side Editor
            int edX = 414;
            int edW = contentW - edX - 18;
            int ey = 42;

            Label cfgHint = new Label();
            cfgHint.Text = "正在配置";
            cfgHint.Font = new Font("Microsoft YaHei UI", 8.2f);
            cfgHint.ForeColor = Color.FromArgb(100, 116, 139);
            cfgHint.Location = new Point(edX, ey);
            cfgHint.Size = new Size(edW, 16);
            cfgHint.BackColor = Color.Transparent;
            remoteCard.Controls.Add(cfgHint);
            ey += 18;

            _editorButtonTitle = new Label();
            _editorButtonTitle.Font = new Font("Microsoft YaHei UI", 14f, FontStyle.Bold);
            _editorButtonTitle.ForeColor = Color.FromArgb(15, 23, 42);
            _editorButtonTitle.Location = new Point(edX, ey);
            _editorButtonTitle.Size = new Size(edW, 28);
            _editorButtonTitle.BackColor = Color.Transparent;
            remoteCard.Controls.Add(_editorButtonTitle);
            ey += 36;

            Label actionLbl = new Label();
            actionLbl.Text = "按钮动作";
            actionLbl.Font = new Font("Microsoft YaHei UI", 8.5f);
            actionLbl.ForeColor = Color.FromArgb(71, 85, 105);
            actionLbl.Location = new Point(edX, ey);
            actionLbl.Size = new Size(edW, 18);
            actionLbl.BackColor = Color.Transparent;
            remoteCard.Controls.Add(actionLbl);
            ey += 20;

            _actionCombo = new ComboBox();
            _actionCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            _actionCombo.Font = new Font("Microsoft YaHei UI", 9.5f);
            _actionCombo.Location = new Point(edX, ey);
            _actionCombo.Size = new Size(edW, 28);
            for (int i = 0; i < RemoteActionKindHelper.All.Length; i++)
            {
                RemoteActionKind k = RemoteActionKindHelper.All[i];
                _actionCombo.Items.Add(new ActionComboItem { Kind = k, Title = RemoteActionKindHelper.GetTitle(k) });
            }
            _actionCombo.SelectedIndexChanged += delegate
            {
                if (_suppressUiEvents) return;
                ActionComboItem item = _actionCombo.SelectedItem as ActionComboItem;
                if (item == null) return;
                RemoteAction act = _bridge.GetAction(_selectedButton);
                act.Kind = item.Kind;
                if (RemoteActionKindHelper.NeedsHotkey(item.Kind))
                {
                    if (act.Hotkey == null && _voiceConfig != null && _voiceConfig.Shortcut != null)
                    {
                        act.Hotkey = _voiceConfig.Shortcut.Clone();
                    }
                }
                else
                {
                    act.Hotkey = null;
                }
                _bridge.SetAction(_selectedButton, act);
                RefreshAll();
            };
            remoteCard.Controls.Add(_actionCombo);
            ey += 38;

            // Hotkey section
            _hotkeyPanel = new Panel();
            _hotkeyPanel.Location = new Point(edX, ey);
            _hotkeyPanel.Size = new Size(edW, 126);
            _hotkeyPanel.BackColor = Color.Transparent;

            Label hkTitle = new Label();
            hkTitle.Text = "目标快捷键";
            hkTitle.Font = new Font("Microsoft YaHei UI", 8.5f);
            hkTitle.ForeColor = Color.FromArgb(71, 85, 105);
            hkTitle.Location = new Point(0, 0);
            hkTitle.Size = new Size(edW, 18);
            _hotkeyPanel.Controls.Add(hkTitle);

            _hotkeyValueLabel = new Label();
            _hotkeyValueLabel.Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
            _hotkeyValueLabel.ForeColor = Color.FromArgb(29, 78, 216);
            _hotkeyValueLabel.BackColor = Color.FromArgb(239, 246, 255);
            _hotkeyValueLabel.TextAlign = ContentAlignment.MiddleLeft;
            _hotkeyValueLabel.Padding = new Padding(8, 0, 8, 0);
            _hotkeyValueLabel.Location = new Point(0, 21);
            _hotkeyValueLabel.Size = new Size(edW - 84, 30);
            _hotkeyPanel.Controls.Add(_hotkeyValueLabel);

            _recordBtn = CreateSecondaryButton("录入");
            _recordBtn.Size = new Size(76, 30);
            _recordBtn.Location = new Point(edW - 76, 21);
            _recordBtn.Click += delegate
            {
                if (!_bridge.KeyboardHookActive)
                {
                    _statusMessage = "全局键盘钩子未启动，请尝试以管理员身份重启。";
                    RefreshFooter();
                    return;
                }
                _statusMessage = string.Format("请为“{0}”按下目标快捷键组合，或单独按一个键。", RemoteButtonInfo.Get(_selectedButton).Title);
                _bridge.BeginCapture();
            };
            _hotkeyPanel.Controls.Add(_recordBtn);

            _useWinHBtn = CreateSecondaryButton("使用 Win + H");
            _useWinHBtn.Size = new Size(118, 28);
            _useWinHBtn.Location = new Point(0, 58);
            _useWinHBtn.Click += delegate
            {
                RemoteAction act = _bridge.GetAction(_selectedButton);
                if (!RemoteActionKindHelper.NeedsHotkey(act.Kind))
                {
                    act.Kind = RemoteActionKind.TapShortcut;
                }
                act.Hotkey = Hotkey.WinH();
                _bridge.SetAction(_selectedButton, act);
                _statusMessage = string.Format("“{0}”已设为系统语音听写 (Win + H)。", RemoteButtonInfo.Get(_selectedButton).Title);
                RefreshAll();
            };
            _hotkeyPanel.Controls.Add(_useWinHBtn);

            _useWeChatBtn = CreateSecondaryButton("使用微信快捷键");
            _useWeChatBtn.Size = new Size(124, 28);
            _useWeChatBtn.Location = new Point(126, 58);
            _useWeChatBtn.Click += delegate
            {
                if (_voiceConfig == null || _voiceConfig.Shortcut == null)
                {
                    _statusMessage = _voiceConfig != null ? _voiceConfig.Message : "未识别到微信输入法快捷键。";
                    RefreshFooter();
                    return;
                }
                RemoteAction act = _bridge.GetAction(_selectedButton);
                act.Kind = (_voiceConfig.Mode == WeTypeVoiceMode.Toggle)
                    ? RemoteActionKind.TapShortcut
                    : RemoteActionKind.HoldShortcut;
                act.Hotkey = _voiceConfig.Shortcut.Clone();
                _bridge.SetAction(_selectedButton, act);
                _statusMessage = string.Format("“{0}”已使用微信语音快捷键 {1}。", RemoteButtonInfo.Get(_selectedButton).Title, act.Hotkey.DisplayName());
                RefreshAll();
            };
            _hotkeyPanel.Controls.Add(_useWeChatBtn);

            Label hkHint = new Label();
            hkHint.Text = "这里录入的是发送给微信、豆包或系统的快捷键，不是遥控器键。";
            hkHint.Font = new Font("Microsoft YaHei UI", 7.8f);
            hkHint.ForeColor = Color.FromArgb(100, 116, 139);
            hkHint.Location = new Point(0, 90);
            hkHint.Size = new Size(edW, 34);
            _hotkeyPanel.Controls.Add(hkHint);

            remoteCard.Controls.Add(_hotkeyPanel);

            // Description (shown when no hotkey needed)
            _actionDescLabel = new Label();
            _actionDescLabel.Font = new Font("Microsoft YaHei UI", 8.8f);
            _actionDescLabel.ForeColor = Color.FromArgb(100, 116, 139);
            _actionDescLabel.Location = new Point(edX, ey);
            _actionDescLabel.Size = new Size(edW, 64);
            _actionDescLabel.BackColor = Color.Transparent;
            remoteCard.Controls.Add(_actionDescLabel);

            ey += 132;

            // Compatibility note
            _compatNotePanel = new CardPanel();
            _compatNotePanel.FillColor = Color.FromArgb(255, 247, 237);
            _compatNotePanel.BorderColor = Color.FromArgb(253, 186, 116);
            _compatNotePanel.CornerRadius = 8;
            _compatNotePanel.Location = new Point(edX, ey);
            _compatNotePanel.Size = new Size(edW, 72);
            _compatNotePanel.Visible = false;

            _compatNoteLabel = new Label();
            _compatNoteLabel.Font = new Font("Microsoft YaHei UI", 7.8f);
            _compatNoteLabel.ForeColor = Color.FromArgb(154, 52, 18);
            _compatNoteLabel.Location = new Point(10, 7);
            _compatNoteLabel.Size = new Size(edW - 20, 58);
            _compatNoteLabel.BackColor = Color.Transparent;
            _compatNotePanel.Controls.Add(_compatNoteLabel);
            remoteCard.Controls.Add(_compatNotePanel);

            // Test & Restore buttons anchored near bottom of editor
            int btnY = 382;
            _testSelectedBtn = CreatePrimaryButton("测试所选动作");
            _testSelectedBtn.Size = new Size(124, 34);
            _testSelectedBtn.Location = new Point(edX, btnY);
            _testSelectedBtn.Click += delegate
            {
                _bridge.TestAction(_selectedButton);
                _statusMessage = string.Format("已测试“{0}”的动作。", RemoteButtonInfo.Get(_selectedButton).Title);
                RefreshFooter();
            };
            remoteCard.Controls.Add(_testSelectedBtn);

            _restoreDefaultBtn = CreateSecondaryButton("恢复系统默认");
            _restoreDefaultBtn.Size = new Size(116, 34);
            _restoreDefaultBtn.Location = new Point(edX + 132, btnY);
            _restoreDefaultBtn.Click += delegate
            {
                _bridge.SetAction(_selectedButton, new RemoteAction(RemoteActionKind.Passthrough, null));
                _statusMessage = string.Format("“{0}”已恢复为系统默认行为。", RemoteButtonInfo.Get(_selectedButton).Title);
                RefreshAll();
            };
            remoteCard.Controls.Add(_restoreDefaultBtn);

            _scrollHost.Controls.Add(remoteCard);
            y += remoteCard.Height + 12;

            // --- Voice Input & Virtual Mic Card ---
            CardPanel voiceCard = new CardPanel();
            voiceCard.Location = new Point(pad, y);
            voiceCard.Size = new Size(contentW, 258);
            voiceCard.Tag = "shiftable";

            Label voiceHeading = new Label();
            voiceHeading.Text = "遥控器内置麦克风与虚拟声卡（BLE ATVV → VB-Cable）";
            voiceHeading.Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
            voiceHeading.ForeColor = Color.FromArgb(15, 23, 42);
            voiceHeading.Location = new Point(18, 12);
            voiceHeading.Size = new Size(480, 22);
            voiceHeading.BackColor = Color.Transparent;
            voiceCard.Controls.Add(voiceHeading);

            _voiceMicEnabledCheck = new CheckBox();
            _voiceMicEnabledCheck.Text = "启用遥控器麦克风（BLE ATVV → 虚拟声卡）";
            _voiceMicEnabledCheck.Font = new Font("Microsoft YaHei UI", 8.8f, FontStyle.Bold);
            _voiceMicEnabledCheck.ForeColor = Color.FromArgb(30, 41, 59);
            _voiceMicEnabledCheck.AutoSize = true;
            _voiceMicEnabledCheck.Location = new Point(18, 39);
            _voiceMicEnabledCheck.BackColor = Color.Transparent;
            _voiceMicEnabledCheck.CheckedChanged += delegate
            {
                if (_suppressUiEvents) return;
                _bridge.VoiceMicEnabled = _voiceMicEnabledCheck.Checked;
                if (_voiceEngine != null)
                {
                    _voiceEngine.Enabled = _voiceMicEnabledCheck.Checked;
                }
                RefreshAll();
            };
            voiceCard.Controls.Add(_voiceMicEnabledCheck);

            _atvvStatusLabel = new Label();
            _atvvStatusLabel.Font = new Font("Microsoft YaHei UI", 8.5f);
            _atvvStatusLabel.ForeColor = Color.FromArgb(71, 85, 105);
            _atvvStatusLabel.Location = new Point(316, 40);
            _atvvStatusLabel.Size = new Size(288, 20);
            _atvvStatusLabel.TextAlign = ContentAlignment.MiddleRight;
            _atvvStatusLabel.BackColor = Color.Transparent;
            voiceCard.Controls.Add(_atvvStatusLabel);

            Button reconnectVoiceBtn = CreateSecondaryButton("重连语音");
            reconnectVoiceBtn.Size = new Size(88, 26);
            reconnectVoiceBtn.Location = new Point(contentW - 106, 36);
            reconnectVoiceBtn.Click += delegate
            {
                if (_voiceEngine != null)
                {
                    _voiceEngine.Reconnect();
                    _statusMessage = "已触发 BLE ATVV 语音服务重连。";
                    RefreshFooter();
                }
            };
            voiceCard.Controls.Add(reconnectVoiceBtn);

            Label outDevLbl = new Label();
            outDevLbl.Text = "输出设备：";
            outDevLbl.ForeColor = Color.FromArgb(71, 85, 105);
            outDevLbl.Location = new Point(18, 70);
            outDevLbl.Size = new Size(72, 22);
            outDevLbl.BackColor = Color.Transparent;
            voiceCard.Controls.Add(outDevLbl);

            _outputDeviceCombo = new ComboBox();
            _outputDeviceCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            _outputDeviceCombo.Font = new Font("Microsoft YaHei UI", 8.6f);
            _outputDeviceCombo.Location = new Point(92, 67);
            _outputDeviceCombo.Size = new Size(292, 26);
            PopulateOutputDevices();
            _outputDeviceCombo.SelectedIndexChanged += delegate
            {
                if (_suppressUiEvents) return;
                WaveOutDeviceInfo dev = _outputDeviceCombo.SelectedItem as WaveOutDeviceInfo;
                if (dev != null)
                {
                    _bridge.AudioOutputDeviceName = dev.Name;
                    if (_voiceEngine != null)
                    {
                        _voiceEngine.OutputDeviceName = dev.Name;
                    }
                    _statusMessage = "语音输出设备已设为：" + dev.Name;
                    RefreshFooter();
                }
            };
            voiceCard.Controls.Add(_outputDeviceCombo);

            Label gainLbl = new Label();
            gainLbl.Text = "增益：";
            gainLbl.ForeColor = Color.FromArgb(71, 85, 105);
            gainLbl.Location = new Point(394, 70);
            gainLbl.Size = new Size(46, 22);
            gainLbl.BackColor = Color.Transparent;
            voiceCard.Controls.Add(gainLbl);

            _gainCombo = new ComboBox();
            _gainCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            _gainCombo.Font = new Font("Microsoft YaHei UI", 8.6f);
            _gainCombo.Location = new Point(440, 67);
            _gainCombo.Size = new Size(64, 26);
            string[] gainOpts = new string[] { "1x", "2x", "3x", "4x", "6x", "8x" };
            for (int i = 0; i < gainOpts.Length; i++)
            {
                _gainCombo.Items.Add(gainOpts[i]);
            }
            _gainCombo.SelectedIndexChanged += delegate
            {
                if (_suppressUiEvents) return;
                string txt = _gainCombo.SelectedItem as string;
                if (!string.IsNullOrEmpty(txt))
                {
                    float g;
                    if (float.TryParse(txt.TrimEnd('x'), out g))
                    {
                        _bridge.VoiceGain = g;
                        if (_voiceEngine != null)
                        {
                            _voiceEngine.Gain = g;
                        }
                    }
                }
            };
            voiceCard.Controls.Add(_gainCombo);

            Button openSoundBtn = CreateSecondaryButton("打开声音设置");
            openSoundBtn.Size = new Size(104, 26);
            openSoundBtn.Location = new Point(contentW - 122, 66);
            openSoundBtn.Click += delegate
            {
                try
                {
                    System.Diagnostics.Process.Start("ms-settings:sound");
                }
                catch (Exception ex)
                {
                    _statusMessage = "无法打开系统声音设置：" + ex.Message;
                    RefreshFooter();
                }
            };
            voiceCard.Controls.Add(openSoundBtn);

            Label meterLbl = new Label();
            meterLbl.Text = "实时电平：";
            meterLbl.ForeColor = Color.FromArgb(71, 85, 105);
            meterLbl.Location = new Point(18, 101);
            meterLbl.Size = new Size(72, 18);
            meterLbl.BackColor = Color.Transparent;
            voiceCard.Controls.Add(meterLbl);

            _levelMeter = new ProgressBar();
            _levelMeter.Minimum = 0;
            _levelMeter.Maximum = 100;
            _levelMeter.Value = 0;
            _levelMeter.Location = new Point(92, 102);
            _levelMeter.Size = new Size(292, 14);
            voiceCard.Controls.Add(_levelMeter);

            Label micHintLbl = new Label();
            micHintLbl.Text = "请在系统声音设置或微信输入法中选择「CABLE Output (VB-Audio Virtual Cable)」作为麦克风。";
            micHintLbl.Font = new Font("Microsoft YaHei UI", 8f);
            micHintLbl.ForeColor = Color.FromArgb(37, 99, 235);
            micHintLbl.Location = new Point(18, 124);
            micHintLbl.Size = new Size(contentW - 36, 18);
            micHintLbl.BackColor = Color.Transparent;
            voiceCard.Controls.Add(micHintLbl);

            Label sepLine = new Label();
            sepLine.BackColor = Color.FromArgb(226, 232, 240);
            sepLine.Location = new Point(18, 147);
            sepLine.Size = new Size(contentW - 36, 1);
            voiceCard.Controls.Add(sepLine);

            Label vkTitle = new Label();
            vkTitle.Text = "已识别的微信输入法快捷键：";
            vkTitle.ForeColor = Color.FromArgb(71, 85, 105);
            vkTitle.Location = new Point(18, 156);
            vkTitle.Size = new Size(190, 20);
            vkTitle.BackColor = Color.Transparent;
            voiceCard.Controls.Add(vkTitle);

            _voiceKeyValueLabel = new Label();
            _voiceKeyValueLabel.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            _voiceKeyValueLabel.ForeColor = Color.FromArgb(15, 23, 42);
            _voiceKeyValueLabel.Location = new Point(210, 156);
            _voiceKeyValueLabel.Size = new Size(170, 20);
            _voiceKeyValueLabel.BackColor = Color.Transparent;
            voiceCard.Controls.Add(_voiceKeyValueLabel);

            Label vmTitle = new Label();
            vmTitle.Text = "方式：";
            vmTitle.ForeColor = Color.FromArgb(71, 85, 105);
            vmTitle.Location = new Point(392, 156);
            vmTitle.Size = new Size(46, 20);
            vmTitle.BackColor = Color.Transparent;
            voiceCard.Controls.Add(vmTitle);

            _voiceModeValueLabel = new Label();
            _voiceModeValueLabel.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            _voiceModeValueLabel.ForeColor = Color.FromArgb(15, 23, 42);
            _voiceModeValueLabel.Location = new Point(438, 156);
            _voiceModeValueLabel.Size = new Size(160, 20);
            _voiceModeValueLabel.BackColor = Color.Transparent;
            voiceCard.Controls.Add(_voiceModeValueLabel);

            Button refreshVoiceBtn = CreateSecondaryButton("刷新识别");
            refreshVoiceBtn.Size = new Size(88, 26);
            refreshVoiceBtn.Location = new Point(contentW - 106, 153);
            refreshVoiceBtn.Click += delegate
            {
                _voiceConfig = _voiceDetector.Detect();
                _statusMessage = _voiceConfig.Shortcut != null
                    ? string.Format("识别已刷新：{0} · {1}。", _voiceConfig.Shortcut.DisplayName(), _voiceConfig.ModeTitle())
                    : _voiceConfig.Message;
                RefreshAll();
            };
            voiceCard.Controls.Add(refreshVoiceBtn);

            _voiceMsgLabel = new Label();
            _voiceMsgLabel.Font = new Font("Microsoft YaHei UI", 8f);
            _voiceMsgLabel.ForeColor = Color.FromArgb(100, 116, 139);
            _voiceMsgLabel.Location = new Point(18, 179);
            _voiceMsgLabel.Size = new Size(contentW - 36, 34);
            _voiceMsgLabel.BackColor = Color.Transparent;
            voiceCard.Controls.Add(_voiceMsgLabel);

            Button testWinHBtn = CreatePrimaryButton("测试 Win + H（系统听写）");
            testWinHBtn.Size = new Size(182, 30);
            testWinHBtn.Location = new Point(18, 217);
            testWinHBtn.Click += delegate
            {
                _bridge.TestHotkey(Hotkey.WinH(), 60);
                _statusMessage = "已发送 Win + H 触发 Windows 系统语音听写。";
                RefreshFooter();
            };
            voiceCard.Controls.Add(testWinHBtn);

            _testWeChatBtn = CreateSecondaryButton("测试微信按住说话（0.8 秒）");
            _testWeChatBtn.Size = new Size(194, 30);
            _testWeChatBtn.Location = new Point(210, 217);
            _testWeChatBtn.Click += delegate
            {
                if (_voiceConfig != null && _voiceConfig.Shortcut != null)
                {
                    _bridge.TestHotkey(_voiceConfig.Shortcut, 800);
                    _statusMessage = "已发送 0.8 秒微信语音快捷键 " + _voiceConfig.Shortcut.DisplayName() + "。";
                    RefreshFooter();
                }
            };
            voiceCard.Controls.Add(_testWeChatBtn);

            Label schemeBLbl = new Label();
            schemeBLbl.Text = "方案 B：G9N9N 内置麦克风经 VB-Cable 转系统录音";
            schemeBLbl.Font = new Font("Microsoft YaHei UI", 7.8f);
            schemeBLbl.ForeColor = Color.FromArgb(100, 116, 139);
            schemeBLbl.TextAlign = ContentAlignment.MiddleRight;
            schemeBLbl.Location = new Point(412, 222);
            schemeBLbl.Size = new Size(contentW - 430, 20);
            schemeBLbl.BackColor = Color.Transparent;
            voiceCard.Controls.Add(schemeBLbl);

            _scrollHost.Controls.Add(voiceCard);
            y += voiceCard.Height + 12;

            // --- Windows Status & Permissions Card ---
            CardPanel permCard = new CardPanel();
            permCard.Location = new Point(pad, y);
            permCard.Size = new Size(contentW, 92);
            permCard.Tag = "shiftable";

            Label permHeading = new Label();
            permHeading.Text = "Windows 运行状态与权限";
            permHeading.Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
            permHeading.ForeColor = Color.FromArgb(15, 23, 42);
            permHeading.Location = new Point(18, 12);
            permHeading.Size = new Size(260, 22);
            permHeading.BackColor = Color.Transparent;
            permCard.Controls.Add(permHeading);

            _rawInputStatusLabel = new Label();
            _rawInputStatusLabel.Location = new Point(18, 40);
            _rawInputStatusLabel.Size = new Size(195, 20);
            _rawInputStatusLabel.BackColor = Color.Transparent;
            permCard.Controls.Add(_rawInputStatusLabel);

            _hookStatusLabel = new Label();
            _hookStatusLabel.Location = new Point(220, 40);
            _hookStatusLabel.Size = new Size(195, 20);
            _hookStatusLabel.BackColor = Color.Transparent;
            permCard.Controls.Add(_hookStatusLabel);

            _adminStatusLabel = new Label();
            _adminStatusLabel.Location = new Point(18, 63);
            _adminStatusLabel.Size = new Size(490, 20);
            _adminStatusLabel.Font = new Font("Microsoft YaHei UI", 8.2f);
            _adminStatusLabel.ForeColor = Color.FromArgb(100, 116, 139);
            _adminStatusLabel.BackColor = Color.Transparent;
            permCard.Controls.Add(_adminStatusLabel);

            _elevateBtn = CreateSecondaryButton("以管理员身份重启");
            _elevateBtn.Size = new Size(134, 32);
            _elevateBtn.Location = new Point(contentW - 152, 34);
            _elevateBtn.Click += delegate
            {
                if (NativeMethods.RestartAsAdmin(_exePath))
                {
                    _allowClose = true;
                    Application.Exit();
                }
                else
                {
                    _statusMessage = "未能以管理员身份重启（可能已取消 UAC 授权）。";
                    RefreshFooter();
                }
            };
            permCard.Controls.Add(_elevateBtn);

            _scrollHost.Controls.Add(permCard);
            y += permCard.Height + 10;

            // --- Footer ---
            _footerStatusLabel = new Label();
            _footerStatusLabel.Font = new Font("Microsoft YaHei UI", 8.3f);
            _footerStatusLabel.ForeColor = Color.FromArgb(71, 85, 105);
            _footerStatusLabel.Location = new Point(pad, y);
            _footerStatusLabel.Size = new Size(contentW, 20);
            _footerStatusLabel.Tag = "shiftable";
            _scrollHost.Controls.Add(_footerStatusLabel);
            y += 20;

            Label legend = new Label();
            legend.Text = "图例：橙色圆圈表示已自定义；绿色表示当前按下；灰色虚线表示公开 HID 预设默认未包含该键。关闭窗口将隐藏到系统托盘。";
            legend.Font = new Font("Microsoft YaHei UI", 8f);
            legend.ForeColor = Color.FromArgb(100, 116, 139);
            legend.Location = new Point(pad, y);
            legend.Size = new Size(contentW, 20);
            legend.Tag = "shiftable";
            _scrollHost.Controls.Add(legend);
            y += 30;

            _scrollHost.AutoScrollMinSize = new Size(contentW + pad * 2, y);
        }

        private void PopulateOutputDevices()
        {
            _outputDeviceCombo.Items.Clear();
            System.Collections.Generic.List<WaveOutDeviceInfo> devices = WaveOutSink.ListDevices();
            int resolvedId = WaveOutSink.ResolveDeviceId(devices, _bridge.AudioOutputDeviceName);
            int selectIdx = -1;
            for (int i = 0; i < devices.Count; i++)
            {
                _outputDeviceCombo.Items.Add(devices[i]);
                if (devices[i].DeviceId == resolvedId)
                {
                    selectIdx = i;
                }
            }
            if (selectIdx >= 0)
            {
                _outputDeviceCombo.SelectedIndex = selectIdx;
            }
        }

        private void RefreshAll()
        {
            _suppressUiEvents = true;
            try
            {
                bool atvvConnected = _voiceEngine != null && _voiceEngine.IsConnected;
                bool anyConnected = _bridge.HidConnected || atvvConnected;
                if (anyConnected && _statusMessage.StartsWith("暂未检测到 G9N9N", StringComparison.Ordinal))
                {
                    _statusMessage = "";
                }

                // Banner state
                bool allGood = _bridge.IsRunning && _bridge.MappingEnabled && anyConnected;
                if (!_bridge.RawInputActive && !_bridge.KeyboardHookActive)
                {
                    _statusTitleLabel.Text = "按键监听未启动";
                    _statusTitleLabel.ForeColor = Color.FromArgb(180, 83, 9);
                    _statusIcon.Text = "!";
                    _statusIcon.ForeColor = Color.FromArgb(217, 119, 6);
                }
                else if (_bridge.IsCapturing)
                {
                    _statusTitleLabel.Text = "正在录入目标快捷键";
                    _statusTitleLabel.ForeColor = Color.FromArgb(29, 78, 216);
                    _statusIcon.Text = "●";
                    _statusIcon.ForeColor = Color.FromArgb(37, 99, 235);
                }
                else if (!_bridge.MappingEnabled)
                {
                    _statusTitleLabel.Text = "按键映射已暂停";
                    _statusTitleLabel.ForeColor = Color.FromArgb(180, 83, 9);
                    _statusIcon.Text = "⏸";
                    _statusIcon.ForeColor = Color.FromArgb(217, 119, 6);
                }
                else if (!anyConnected)
                {
                    _statusTitleLabel.Text = "遥控器未连接";
                    _statusTitleLabel.ForeColor = Color.FromArgb(180, 83, 9);
                    _statusIcon.Text = "!";
                    _statusIcon.ForeColor = Color.FromArgb(217, 119, 6);
                }
                else
                {
                    _statusTitleLabel.Text = (_bridge.ConfiguredMappingCount == 0 && !atvvConnected)
                        ? "遥控器已连接，请设置按钮动作"
                        : "遥控器已连接，按键与语音服务就绪";
                    _statusTitleLabel.ForeColor = Color.FromArgb(21, 128, 61);
                    _statusIcon.Text = "✓";
                    _statusIcon.ForeColor = Color.FromArgb(22, 163, 74);
                }

                _statusBanner.FillColor = allGood ? Color.FromArgb(240, 253, 244) : Color.FromArgb(255, 251, 235);
                _statusBanner.BorderColor = allGood ? Color.FromArgb(134, 239, 172) : Color.FromArgb(253, 230, 138);
                _statusBanner.Invalidate();

                if (!anyConnected)
                {
                    _statusDetailLabel.Text = "G9N9N · 未连接 · 请在 Windows“设置 → 蓝牙和其他设备”中配对 Chromecast 遥控器";
                }
                else
                {
                    string etwPart = _bridge.EtwHidActive ? " · BthPort ETW 已就绪" : "";
                    string atvvPart = atvvConnected
                        ? (_voiceEngine.IsHandshakeReady ? "ATVV 已握手" : "ATVV 已连接")
                        : "ATVV 未连接";
                    _statusDetailLabel.Text = string.Format("G9N9N · HID {0} 个接口{1} · {2} · {3} 个按钮已配置", _bridge.ConnectedDeviceCount, etwPart, atvvPart, _bridge.ConfiguredMappingCount);
                }
                _lastHidLabel.Text = "最近信号：" + _bridge.LastHidEvent;

                // Capture banner visibility & shift cards cleanly
                bool showCap = _bridge.IsCapturing;
                if (_captureBanner.Visible != showCap)
                {
                    int delta = showCap ? (_captureBanner.Height + 12) : -(_captureBanner.Height + 12);
                    _captureBanner.Visible = showCap;
                    foreach (Control c in _scrollHost.Controls)
                    {
                        if (object.Equals(c.Tag, "shiftable"))
                        {
                            c.Top += delta;
                        }
                    }
                }
                if (showCap)
                {
                    _captureDetailLabel.Text = string.Format("将保存到“{0}”。支持多修饰键组合（如 Ctrl + Win、Ctrl + Win + Shift）或普通组合键，松开即完成录入。", RemoteButtonInfo.Get(_selectedButton).Title);
                }

                // Mapping checkboxes
                _mappingEnabledCheck.Checked = _bridge.MappingEnabled;
                _autoStartCheck.Checked = NativeMethods.IsAutoStartEnabled();
                _keepMusicCheck.Checked = _bridge.KeepMusicUnmuted;

                // Diagram & Editor
                _diagram.SelectedButton = _selectedButton;
                _diagram.Invalidate();

                RemoteButtonInfo info = RemoteButtonInfo.Get(_selectedButton);
                RemoteAction action = _bridge.GetAction(_selectedButton);
                _editorButtonTitle.Text = info.Title;

                for (int i = 0; i < _actionCombo.Items.Count; i++)
                {
                    ActionComboItem item = _actionCombo.Items[i] as ActionComboItem;
                    if (item != null && item.Kind == action.Kind)
                    {
                        _actionCombo.SelectedIndex = i;
                        break;
                    }
                }
                _actionCombo.Enabled = !_bridge.IsCapturing;

                bool needsHotkey = RemoteActionKindHelper.NeedsHotkey(action.Kind);
                _hotkeyPanel.Visible = needsHotkey;
                _actionDescLabel.Visible = !needsHotkey;
                if (needsHotkey)
                {
                    _hotkeyValueLabel.Text = action.Hotkey != null ? action.Hotkey.DisplayName() : "未录入";
                    _recordBtn.Text = _bridge.IsCapturing ? "等待按键…" : "录入";
                    _recordBtn.Enabled = !_bridge.IsCapturing && _bridge.KeyboardHookActive;
                    _useWinHBtn.Enabled = !_bridge.IsCapturing;
                    _useWeChatBtn.Enabled = !_bridge.IsCapturing && _voiceConfig != null && _voiceConfig.Shortcut != null;
                }
                else
                {
                    if (action.Kind == RemoteActionKind.Passthrough)
                    {
                        _actionDescLabel.Text = "保留 Windows 原本的按键行为（共享监听，不重复发送）。选择“不执行动作”可屏蔽该按钮。";
                    }
                    else if (action.Kind == RemoteActionKind.None)
                    {
                        _actionDescLabel.Text = "收到这个遥控器按键时不发送任何动作，并在钩子层屏蔽其系统默认按键。";
                    }
                    else
                    {
                        _actionDescLabel.Text = "按下遥控器按键时向系统发送“" + RemoteActionKindHelper.GetTitle(action.Kind) + "”媒体按键。";
                    }
                }

                if (!string.IsNullOrEmpty(info.CompatibilityNote))
                {
                    _compatNotePanel.Visible = true;
                    _compatNoteLabel.Text = "提示：" + info.CompatibilityNote;
                }
                else
                {
                    _compatNotePanel.Visible = false;
                }

                bool canTest = action.Kind != RemoteActionKind.Passthrough
                    && action.Kind != RemoteActionKind.None
                    && (!needsHotkey || (action.Hotkey != null && action.Hotkey.IsValid()))
                    && !_bridge.IsCapturing;
                _testSelectedBtn.Enabled = canTest;
                _restoreDefaultBtn.Enabled = (action.Kind != RemoteActionKind.Passthrough) && !_bridge.IsCapturing;

                // Voice & ATVV section
                _voiceMicEnabledCheck.Checked = _bridge.VoiceMicEnabled;
                if (_voiceEngine != null)
                {
                    _atvvStatusLabel.Text = _voiceEngine.StatusText;
                    _atvvStatusLabel.ForeColor = (_voiceEngine.IsStreaming || _voiceEngine.IsHandshakeReady)
                        ? Color.FromArgb(21, 128, 61)
                        : Color.FromArgb(100, 116, 139);
                }
                else
                {
                    _atvvStatusLabel.Text = "等待连接 BLE ATVV";
                    _atvvStatusLabel.ForeColor = Color.FromArgb(100, 116, 139);
                }

                string targetGainStr = string.Format("{0:0}x", _bridge.VoiceGain);
                int gainIdx = _gainCombo.Items.IndexOf(targetGainStr);
                if (gainIdx >= 0)
                {
                    _gainCombo.SelectedIndex = gainIdx;
                }
                else if (_gainCombo.Items.Count > 3)
                {
                    _gainCombo.SelectedIndex = 3; // 4x
                }

                _voiceKeyValueLabel.Text = (_voiceConfig != null && _voiceConfig.Shortcut != null)
                    ? _voiceConfig.Shortcut.DisplayName()
                    : "未识别";
                _voiceModeValueLabel.Text = _voiceConfig != null ? _voiceConfig.ModeTitle() : "未识别";
                _voiceMsgLabel.Text = _voiceConfig != null ? _voiceConfig.Message : "";
                _testWeChatBtn.Enabled = _voiceConfig != null && _voiceConfig.Shortcut != null && !_bridge.IsCapturing;

                // Permissions card
                _rawInputStatusLabel.Text = _bridge.RawInputActive ? "✓ Raw Input 监听：已启用" : "✗ Raw Input 监听：未启用";
                _rawInputStatusLabel.ForeColor = _bridge.RawInputActive ? Color.FromArgb(21, 128, 61) : Color.FromArgb(185, 28, 28);

                _hookStatusLabel.Text = _bridge.KeyboardHookActive ? "✓ 全局键盘钩子：已启用" : "✗ 全局键盘钩子：未启用";
                _hookStatusLabel.ForeColor = _bridge.KeyboardHookActive ? Color.FromArgb(21, 128, 61) : Color.FromArgb(185, 28, 28);

                bool isAdmin = NativeMethods.IsRunAsAdmin();
                _adminStatusLabel.Text = isAdmin
                    ? (_bridge.EtwHidActive
                        ? "✓ 当前为管理员权限（BthPort ETW 已就绪），可向所有管理员窗口发送快捷键。"
                        : "✓ 当前为管理员权限，可向所有管理员窗口发送快捷键与屏蔽默认按键。")
                    : "普通权限运行：如需控制管理员权限窗口，可点击右侧“以管理员身份重启”。";
                _elevateBtn.Enabled = !isAdmin;
                _elevateBtn.Text = isAdmin ? "已是管理员权限" : "以管理员身份重启";

                RefreshFooter();
            }
            finally
            {
                _suppressUiEvents = false;
            }
        }

        private void RefreshFooter()
        {
            _footerStatusLabel.Text = string.IsNullOrEmpty(_statusMessage)
                ? ("配置文件：" + ConfigStore.ConfigFilePath)
                : _statusMessage;
        }

        private static Button CreatePrimaryButton(string text)
        {
            Button btn = new Button();
            btn.Text = text;
            btn.FlatStyle = FlatStyle.Flat;
            btn.FlatAppearance.BorderSize = 0;
            btn.BackColor = Color.FromArgb(37, 99, 235);
            btn.ForeColor = Color.White;
            btn.Font = new Font("Microsoft YaHei UI", 8.8f, FontStyle.Bold);
            btn.Cursor = Cursors.Hand;
            btn.EnabledChanged += delegate
            {
                btn.BackColor = btn.Enabled ? Color.FromArgb(37, 99, 235) : Color.FromArgb(191, 219, 254);
            };
            return btn;
        }

        private static Button CreateSecondaryButton(string text)
        {
            Button btn = new Button();
            btn.Text = text;
            btn.FlatStyle = FlatStyle.Flat;
            btn.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
            btn.FlatAppearance.BorderSize = 1;
            btn.BackColor = Color.White;
            btn.ForeColor = Color.FromArgb(30, 41, 59);
            btn.Font = new Font("Microsoft YaHei UI", 8.6f);
            btn.Cursor = Cursors.Hand;
            btn.EnabledChanged += delegate
            {
                btn.ForeColor = btn.Enabled ? Color.FromArgb(30, 41, 59) : Color.FromArgb(148, 163, 184);
            };
            return btn;
        }
    }
}
