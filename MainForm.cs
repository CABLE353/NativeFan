using System.Diagnostics;
using Microsoft.Win32;

namespace NativeFan;

public sealed class MainForm : Form
{
    private const string StartupTaskName = "NativeFan_AutoStart";

    // Native Win32 power notifications for sleep & hibernation
    private const int WM_POWERBROADCAST = 0x0218;
    private const long PBT_APMSUSPEND = 0x0004;
    private const long PBT_APMRESUMESUSPEND = 0x0007;
    private const long PBT_APMRESUMEAUTOMATIC = 0x0012;

    // Staggered post-wake delays: 1.5s, 4s, 8s, 15s
    private static readonly int[] WakeStepIntervalsMs = { 1500, 2500, 4000, 7000 };

    private readonly FanEngine _engine;
    private readonly bool _startMinimizedArg;
    private readonly System.Windows.Forms.Timer _pollTimer;
    private readonly System.Windows.Forms.Timer _wakeTimer;
    private readonly FlowLayoutPanel _cardsPanel;
    private readonly Label _lblHeaderInfo;
    private readonly ToolStripStatusLabel _lblStatus;
    private readonly CheckBox _chkStartup;
    private readonly CheckBox _chkStartMin;
    private readonly CheckBox _chkHideUnused;
    private readonly NotifyIcon _trayIcon;
    private readonly Icon _appIcon;
    private readonly List<FanCard> _cards = new();

    private DateTime _lastTickUtc = DateTime.UtcNow;
    private int _wakeStepIndex = -1;
    private bool _reopenOnNextWakeStep = false;
    private string _wakeReason = "";
    private bool _isInitializingUi = true;
    private bool _allowExit = false;

    public MainForm(FanEngine engine, bool startMinimizedArg)
    {
        _engine = engine;
        _startMinimizedArg = startMinimizedArg;
        _appIcon = CreateTrayIcon();

        Text = "NativeFan";
        Icon = _appIcon;
        Size = new Size(780, 560);
        MinimumSize = new Size(740, 420);
        StartPosition = FormStartPosition.CenterScreen;
        Font = SystemFonts.MessageBoxFont;

        // Top Toolbar
        var topPanel = new Panel
        {
            Dock = DockStyle.Top,
            Height = 76,
            Padding = new Padding(10, 8, 10, 6),
            BackColor = SystemColors.ControlLight
        };

        _lblHeaderInfo = new Label
        {
            AutoSize = true,
            Location = new Point(10, 8),
            Font = new Font(Font, FontStyle.Bold),
            Text = $"{_engine.BoardName}  |  Super I/O: {_engine.SuperIoName}"
        };

        var btnSave = new Button { Text = "Save Config", Width = 92, Height = 28, Location = new Point(10, 36) };
        btnSave.Click += (_, _) => SaveNow();

        var btnAllBios = new Button { Text = "All BIOS Auto", Width = 98, Height = 28, Location = new Point(108, 36) };
        btnAllBios.Click += (_, _) =>
        {
            _engine.SetAllModesToBiosAuto();
            foreach (FanCard card in _cards) card.SyncFromConfig();
            UpdateCardVisibility();
            SetStatus("All headers restored to BIOS Auto.");
        };

        _chkStartup = new CheckBox
        {
            Text = "Start with Windows (No UAC)",
            AutoSize = true,
            Location = new Point(216, 41)
        };
        _chkStartup.CheckedChanged += (_, _) =>
        {
            if (!_isInitializingUi) ToggleStartupTask(_chkStartup.Checked);
        };

        _chkStartMin = new CheckBox
        {
            Text = "Start Minimized",
            AutoSize = true,
            Location = new Point(414, 41)
        };
        _chkStartMin.CheckedChanged += (_, _) =>
        {
            if (!_isInitializingUi)
            {
                _engine.Config.StartMinimized = _chkStartMin.Checked;
                SaveNow();
            }
        };

        _chkHideUnused = new CheckBox
        {
            Text = "Hide 0 RPM",
            AutoSize = true,
            Location = new Point(536, 41)
        };
        _chkHideUnused.CheckedChanged += (_, _) =>
        {
            if (!_isInitializingUi)
            {
                _engine.Config.HideUnusedFans = _chkHideUnused.Checked;
                UpdateCardVisibility();
                SaveNow();
            }
        };

        topPanel.Controls.AddRange(new Control[]
        {
            _lblHeaderInfo, btnSave, btnAllBios, _chkStartup, _chkStartMin, _chkHideUnused
        });

        // Scrollable Fan Cards Container
        _cardsPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Padding = new Padding(8)
        };
        _cardsPanel.Resize += (_, _) => ResizeCards();

        // Status Bar
        var statusStrip = new StatusStrip();
        _lblStatus = new ToolStripStatusLabel("Ready  •  Minimize hides to tray  •  Close exits & restores BIOS");
        statusStrip.Items.Add(_lblStatus);

        Controls.Add(_cardsPanel);
        Controls.Add(topPanel);
        Controls.Add(statusStrip);

        // System Tray
        var trayMenu = new ContextMenuStrip();
        trayMenu.Items.Add("Open NativeFan", null, (_, _) => RestoreFromTray());
        trayMenu.Items.Add("Re-Apply Fan Settings Now", null, (_, _) =>
        {
            _engine.ReopenHardware();
            RefreshTick(forceReapply: true);
            SetStatus($"Reopened hardware & re-applied settings ({DateTime.Now:HH:mm:ss}).");
        });
        trayMenu.Items.Add("Restore All to BIOS Auto", null, (_, _) =>
        {
            _engine.SetAllModesToBiosAuto();
            foreach (FanCard card in _cards) card.SyncFromConfig();
            UpdateCardVisibility();
            SetStatus("Restored all headers to BIOS Auto.");
        });
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("Exit (Restore BIOS)", null, (_, _) =>
        {
            _allowExit = true;
            Close();
        });

        _trayIcon = new NotifyIcon
        {
            Icon = _appIcon,
            Text = "NativeFan",
            Visible = true,
            ContextMenuStrip = trayMenu
        };
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();

        BuildCards();
        _chkStartMin.Checked = _engine.Config.StartMinimized;
        _chkHideUnused.Checked = _engine.Config.HideUnusedFans;
        _chkStartup.Checked = IsStartupTaskInstalled();
        _isInitializingUi = false;

        // Power, Lock/Unlock, and Shutdown hooks
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.SessionEnding += OnSessionEnding;

        // Staggered wake re-apply timer (always runs on UI thread)
        _wakeTimer = new System.Windows.Forms.Timer();
        _wakeTimer.Tick += OnWakeTimerTick;

        // Main polling timer (never stopped on suspend)
        int pollMs = Math.Clamp(_engine.Config.PollIntervalMs, 500, 10000);
        _pollTimer = new System.Windows.Forms.Timer { Interval = pollMs };
        _pollTimer.Tick += (_, _) => OnPollTick();
        _pollTimer.Start();

        // Apply immediately and again after logon/startup settles
        RefreshTick(forceReapply: true);
        UpdateCardVisibility();
        ScheduleWakeReapply("startup", reopenHardware: false);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_POWERBROADCAST)
        {
            long evt = m.WParam.ToInt64();
            if (evt == PBT_APMSUSPEND)
            {
                _engine.RestoreAllDefaults();
            }
            else if (evt == PBT_APMRESUMEAUTOMATIC || evt == PBT_APMRESUMESUSPEND)
            {
                ScheduleWakeReapply("sleep/hibernation wake", reopenHardware: true);
            }
        }
        base.WndProc(ref m);
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed) return;
                if (e.Mode == PowerModes.Suspend)
                {
                    _engine.RestoreAllDefaults();
                }
                else if (e.Mode == PowerModes.Resume)
                {
                    ScheduleWakeReapply("power resume", reopenHardware: true);
                }
            });
        }
        catch { }
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (e.Reason == SessionSwitchReason.SessionUnlock ||
            e.Reason == SessionSwitchReason.SessionLogon)
        {
            try
            {
                BeginInvoke(() =>
                {
                    if (!IsDisposed)
                        ScheduleWakeReapply("session logon/unlock", reopenHardware: true);
                });
            }
            catch { }
        }
    }

    private void OnSessionEnding(object sender, SessionEndingEventArgs e)
    {
        _engine.RestoreAllDefaults();
    }

    private void ScheduleWakeReapply(string reason, bool reopenHardware)
    {
        if (IsDisposed) return;
        _lastTickUtc = DateTime.UtcNow;
        _wakeReason = reason;
        _wakeStepIndex = 0;
        _reopenOnNextWakeStep = reopenHardware;
        _wakeTimer.Stop();
        _wakeTimer.Interval = WakeStepIntervalsMs[0];
        _wakeTimer.Start();
    }

    private void OnWakeTimerTick(object? sender, EventArgs e)
    {
        _wakeTimer.Stop();
        if (IsDisposed) return;

        try
        {
            // Always reopen PawnIO / Super I/O cleanly on first pass after sleep/hibernate/unlock
            if (_reopenOnNextWakeStep)
            {
                _reopenOnNextWakeStep = false;
                _engine.ReopenHardware();
            }

            _engine.InvalidateAppliedState();
            RefreshTick(forceReapply: true);
            SetStatus($"Re-applied ({_wakeReason}, pass {_wakeStepIndex + 1}/{WakeStepIntervalsMs.Length}) at {DateTime.Now:HH:mm:ss}.");
        }
        catch (Exception ex)
        {
            _reopenOnNextWakeStep = true;
            SetStatus($"Wake retry ({_wakeReason}): {ex.Message}");
        }

        _wakeStepIndex++;
        if (_wakeStepIndex < WakeStepIntervalsMs.Length)
        {
            _wakeTimer.Interval = WakeStepIntervalsMs[_wakeStepIndex];
            _wakeTimer.Start();
        }
    }

    private void OnPollTick()
    {
        DateTime now = DateTime.UtcNow;
        double gapSec = (now - _lastTickUtc).TotalSeconds;
        _lastTickUtc = now;

        // Wall-clock gap watchdog catches S3/S4 sleep even if Windows dropped broadcast messages
        double thresholdSec = Math.Max(6.0, (_pollTimer.Interval / 1000.0) * 3.5);
        if (gapSec >= thresholdSec)
        {
            ScheduleWakeReapply($"resume detected ({gapSec:0}s pause)", reopenHardware: true);
            return;
        }

        RefreshTick(forceReapply: false);
    }

    private void BuildCards()
    {
        _cardsPanel.Controls.Clear();
        _cards.Clear();

        if (_engine.Controls.Count == 0)
        {
            _cardsPanel.Controls.Add(new Label
            {
                AutoSize = true,
                ForeColor = Color.DarkRed,
                Padding = new Padding(8),
                Text = "No motherboard fan controls were detected.\r\nVerify PawnIO is running (sc query PawnIO) and that you launched as Administrator."
            });
            return;
        }

        foreach (ControlChannel ch in _engine.Controls)
        {
            var card = new FanCard(_engine, ch, () =>
            {
                _engine.ApplyChannel(ch, forceReapply: true);
                UpdateCardVisibility();
                SetStatus($"Updated {_engine.Config.Channels[ch.Id].CustomName}.");
            });
            _cards.Add(card);
            _cardsPanel.Controls.Add(card);
        }
        ResizeCards();
    }

    private void UpdateCardVisibility()
    {
        bool hideUnused = _engine.Config.HideUnusedFans;
        bool anyChanged = false;
        int hiddenCount = 0;

        foreach (FanCard card in _cards)
        {
            bool show = card.ShouldBeVisible(hideUnused);
            if (!show) hiddenCount++;
            if (card.Visible != show)
            {
                card.Visible = show;
                anyChanged = true;
            }
        }

        if (anyChanged)
            ResizeCards();

        if (hideUnused && hiddenCount == _cards.Count && _cards.Count > 0)
            SetStatus("All cards are hidden (0 RPM & BIOS Auto). Uncheck 'Hide 0 RPM' to view them.");
    }

    private void ResizeCards()
    {
        int targetWidth = Math.Max(660, _cardsPanel.ClientSize.Width - 26);
        foreach (FanCard card in _cards)
            card.Width = targetWidth;
    }

    private void RefreshTick(bool forceReapply)
    {
        try
        {
            if (_engine.HasStaleSensors())
                _engine.ReopenHardware();

            _engine.UpdateAndApply(forceReapply);
            foreach (FanCard card in _cards)
                card.RefreshReadings();

            UpdateCardVisibility();

            SensorEntry? cpuTemp = _engine.TempSensors.FirstOrDefault(t =>
                t.DisplayName.Contains("Package", StringComparison.OrdinalIgnoreCase) ||
                t.DisplayName.StartsWith("CPU:", StringComparison.OrdinalIgnoreCase));
            string cpuText = cpuTemp?.Sensor.Value is float v ? $"{v:0.0} °C" : "N/A";
            _trayIcon.Text = $"NativeFan | CPU: {cpuText}";
        }
        catch (Exception ex)
        {
            SetStatus($"Sensor error: {ex.Message}");
        }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (_startMinimizedArg || _engine.Config.StartMinimized)
        {
            WindowState = FormWindowState.Minimized;
            Hide();
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (WindowState == FormWindowState.Minimized)
            Hide();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_allowExit && e.CloseReason == CloseReason.UserClosing)
        {
            _engine.SaveConfig();
        }
        _pollTimer.Stop();
        _wakeTimer.Stop();
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.SessionEnding -= OnSessionEnding;
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _pollTimer.Dispose();
        _wakeTimer.Dispose();
        _engine.Dispose();
        base.OnFormClosing(e);
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
        UpdateCardVisibility();
        ResizeCards();
    }

    private void SaveNow()
    {
        _engine.SaveConfig();
        SetStatus($"Saved config to {_engine.ConfigPath} ({DateTime.Now:HH:mm:ss})");
    }

    private void SetStatus(string msg) => _lblStatus.Text = msg;

    private static bool IsStartupTaskInstalled()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("schtasks.exe", $"/Query /TN \"{StartupTaskName}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false
            });
            p?.WaitForExit(3000);
            return p?.ExitCode == 0;
        }
        catch { return false; }
    }

    private void ToggleStartupTask(bool enable)
    {
        try
        {
            string exe = Environment.ProcessPath ?? Application.ExecutablePath;
            string args = enable
                ? $"/Create /TN \"{StartupTaskName}\" /TR \"\\\"{exe}\\\" --minimized\" /SC ONLOGON /RL HIGHEST /F"
                : $"/Delete /TN \"{StartupTaskName}\" /F";

            using var p = Process.Start(new ProcessStartInfo("schtasks.exe", args)
            {
                CreateNoWindow = true,
                UseShellExecute = false
            });
            p?.WaitForExit(4000);
            SetStatus(enable ? "Added Windows logon task (elevated, no UAC)." : "Removed Windows logon task.");
        }
        catch (Exception ex)
        {
            SetStatus($"Startup task error: {ex.Message}");
        }
    }

    private static Icon CreateTrayIcon()
    {
        using var bmp = new Bitmap(16, 16);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);
        using var pen = new Pen(Color.SteelBlue, 2f);
        g.DrawEllipse(pen, 2, 2, 11, 11);
        using var brush = new SolidBrush(Color.SteelBlue);
        g.FillEllipse(brush, 6, 6, 4, 4);
        g.DrawLine(pen, 8, 2, 8, 13);
        g.DrawLine(pen, 2, 8, 13, 8);
        IntPtr hIcon = bmp.GetHicon();
        return Icon.FromHandle(hIcon);
    }

    private sealed class FanCard : GroupBox
    {
        private readonly FanEngine _engine;
        private readonly ControlChannel _channel;
        private readonly FanChannelConfig _cfg;
        private readonly Action _onChanged;

        private readonly TextBox _txtName;
        private readonly Label _lblRpm;
        private readonly Label _lblDuty;
        private readonly ComboBox _cmbRpm;
        private readonly ComboBox _cmbMode;

        private readonly Panel _pnlFixed;
        private readonly TrackBar _trkFixed;
        private readonly NumericUpDown _nudFixed;

        private readonly Panel _pnlCurve;
        private readonly ComboBox _cmbTemp;
        private readonly NumericUpDown _nudMinTemp;
        private readonly NumericUpDown _nudMinPct;
        private readonly NumericUpDown _nudMaxTemp;
        private readonly NumericUpDown _nudMaxPct;
        private readonly Label _lblTempNow;

        private bool _updating;

        public FanCard(FanEngine engine, ControlChannel channel, Action onChanged)
        {
            _engine = engine;
            _channel = channel;
            _cfg = engine.Config.Channels[channel.Id];
            _onChanged = onChanged;

            Height = 122;
            Margin = new Padding(4, 4, 4, 6);
            Text = $"{channel.DefaultName}  [{channel.Id}]";

            _txtName = new TextBox { Location = new Point(12, 22), Width = 170 };
            _txtName.TextChanged += (_, _) => { if (!_updating) _cfg.CustomName = _txtName.Text.Trim(); };

            _lblRpm = new Label
            {
                Location = new Point(194, 25),
                Width = 115,
                Font = new Font(Font, FontStyle.Bold),
                Text = "---- RPM"
            };

            _lblDuty = new Label
            {
                Location = new Point(315, 25),
                Width = 115,
                ForeColor = Color.DarkGreen,
                Font = new Font(Font, FontStyle.Bold),
                Text = "PWM: --%"
            };

            var lblMode = new Label { Text = "Mode:", AutoSize = true, Location = new Point(445, 25) };
            _cmbMode = new ComboBox
            {
                Location = new Point(490, 22),
                Width = 135,
                DropDownStyle = ComboBoxStyle.DropDownList
            };
            _cmbMode.Items.AddRange(new object[] { "BIOS Auto", "Fixed %", "Temp Curve" });
            _cmbMode.SelectedIndexChanged += (_, _) =>
            {
                if (_updating) return;
                _cfg.Mode = (FanMode)_cmbMode.SelectedIndex;
                UpdateModePanels();
                _onChanged();
            };

            var lblPair = new Label { Text = "RPM Sensor:", AutoSize = true, Location = new Point(12, 55) };
            _cmbRpm = new ComboBox
            {
                Location = new Point(92, 51),
                Width = 220,
                DropDownStyle = ComboBoxStyle.DropDownList
            };
            _cmbRpm.Items.Add(new SensorEntry("", "(None / Unpaired)", _channel.Sensor));
            foreach (SensorEntry r in _engine.RpmSensors) _cmbRpm.Items.Add(r);
            _cmbRpm.SelectedIndexChanged += (_, _) =>
            {
                if (_updating || _cmbRpm.SelectedItem is not SensorEntry sel) return;
                _cfg.LinkedRpmId = sel.Id;
                RefreshReadings();
            };

            _pnlFixed = new Panel { Location = new Point(12, 80), Size = new Size(630, 34) };
            var lblFixed = new Label { Text = "Speed %:", AutoSize = true, Location = new Point(0, 7) };
            _trkFixed = new TrackBar
            {
                Location = new Point(62, 0),
                Width = 420,
                Minimum = 0,
                Maximum = 100,
                TickFrequency = 10,
                AutoSize = false,
                Height = 30
            };
            _nudFixed = new NumericUpDown { Location = new Point(492, 4), Width = 62, Minimum = 0, Maximum = 100 };

            _trkFixed.Scroll += (_, _) =>
            {
                if (_updating) return;
                _updating = true;
                _nudFixed.Value = _trkFixed.Value;
                _cfg.FixedPercent = _trkFixed.Value;
                _updating = false;
                _onChanged();
            };
            _nudFixed.ValueChanged += (_, _) =>
            {
                if (_updating) return;
                _updating = true;
                _trkFixed.Value = (int)_nudFixed.Value;
                _cfg.FixedPercent = (int)_nudFixed.Value;
                _updating = false;
                _onChanged();
            };
            _pnlFixed.Controls.AddRange(new Control[] { lblFixed, _trkFixed, _nudFixed });

            _pnlCurve = new Panel { Location = new Point(12, 80), Size = new Size(650, 34) };
            _cmbTemp = new ComboBox
            {
                Location = new Point(0, 4),
                Width = 170,
                DropDownStyle = ComboBoxStyle.DropDownList
            };
            foreach (SensorEntry t in _engine.TempSensors) _cmbTemp.Items.Add(t);
            _cmbTemp.SelectedIndexChanged += (_, _) =>
            {
                if (_updating || _cmbTemp.SelectedItem is not SensorEntry sel) return;
                _cfg.TempSensorId = sel.Id;
                _onChanged();
            };

            var lblMin = new Label { Text = "Min:", AutoSize = true, Location = new Point(176, 8) };
            _nudMinTemp = new NumericUpDown { Location = new Point(208, 4), Width = 48, Minimum = 20, Maximum = 90 };
            var lblC1 = new Label { Text = "°C→", AutoSize = true, Location = new Point(257, 8) };
            _nudMinPct = new NumericUpDown { Location = new Point(284, 4), Width = 48, Minimum = 0, Maximum = 100 };
            var lblP1 = new Label { Text = "%", AutoSize = true, Location = new Point(333, 8) };

            var lblMax = new Label { Text = "Max:", AutoSize = true, Location = new Point(352, 8) };
            _nudMaxTemp = new NumericUpDown { Location = new Point(386, 4), Width = 48, Minimum = 30, Maximum = 105 };
            var lblC2 = new Label { Text = "°C→", AutoSize = true, Location = new Point(435, 8) };
            _nudMaxPct = new NumericUpDown { Location = new Point(462, 4), Width = 48, Minimum = 0, Maximum = 100 };
            var lblP2 = new Label { Text = "%", AutoSize = true, Location = new Point(511, 8) };

            _lblTempNow = new Label { Location = new Point(534, 8), Width = 95, ForeColor = Color.DimGray, Text = "Now: -- °C" };

            EventHandler curveChanged = (_, _) =>
            {
                if (_updating) return;
                _cfg.MinTemp = (int)_nudMinTemp.Value;
                _cfg.MinPercent = (int)_nudMinPct.Value;
                _cfg.MaxTemp = (int)_nudMaxTemp.Value;
                _cfg.MaxPercent = (int)_nudMaxPct.Value;
                _onChanged();
            };
            _nudMinTemp.ValueChanged += curveChanged;
            _nudMinPct.ValueChanged += curveChanged;
            _nudMaxTemp.ValueChanged += curveChanged;
            _nudMaxPct.ValueChanged += curveChanged;

            _pnlCurve.Controls.AddRange(new Control[]
            {
                _cmbTemp, lblMin, _nudMinTemp, lblC1, _nudMinPct, lblP1,
                lblMax, _nudMaxTemp, lblC2, _nudMaxPct, lblP2, _lblTempNow
            });

            Controls.AddRange(new Control[]
            {
                _txtName, _lblRpm, _lblDuty, lblMode, _cmbMode,
                lblPair, _cmbRpm, _pnlFixed, _pnlCurve
            });

            SyncFromConfig();
        }

        public bool ShouldBeVisible(bool hideUnused)
        {
            if (!hideUnused) return true;
            if (_cfg.Mode != FanMode.BiosAuto) return true;

            float? rpm = string.IsNullOrEmpty(_cfg.LinkedRpmId) ? null : _engine.GetRpmValue(_cfg.LinkedRpmId);
            return rpm is float r && r > 0.5f;
        }

        public void SyncFromConfig()
        {
            _updating = true;
            _txtName.Text = _cfg.CustomName;
            _cmbMode.SelectedIndex = (int)_cfg.Mode;

            int rpmIdx = 0;
            for (int i = 0; i < _cmbRpm.Items.Count; i++)
            {
                if (_cmbRpm.Items[i] is SensorEntry s && s.Id == _cfg.LinkedRpmId) { rpmIdx = i; break; }
            }
            _cmbRpm.SelectedIndex = rpmIdx;

            int fixedVal = Math.Clamp(_cfg.FixedPercent, 0, 100);
            _trkFixed.Value = fixedVal;
            _nudFixed.Value = fixedVal;

            int tempIdx = 0;
            for (int i = 0; i < _cmbTemp.Items.Count; i++)
            {
                if (_cmbTemp.Items[i] is SensorEntry s && s.Id == _cfg.TempSensorId) { tempIdx = i; break; }
            }
            if (_cmbTemp.Items.Count > 0) _cmbTemp.SelectedIndex = tempIdx;

            _nudMinTemp.Value = Math.Clamp(_cfg.MinTemp, 20, 90);
            _nudMinPct.Value = Math.Clamp(_cfg.MinPercent, 0, 100);
            _nudMaxTemp.Value = Math.Clamp(_cfg.MaxTemp, 30, 105);
            _nudMaxPct.Value = Math.Clamp(_cfg.MaxPercent, 0, 100);

            UpdateModePanels();
            _updating = false;
        }

        private void UpdateModePanels()
        {
            _pnlFixed.Visible = _cfg.Mode == FanMode.Fixed;
            _pnlCurve.Visible = _cfg.Mode == FanMode.Curve;
            Height = _cfg.Mode == FanMode.BiosAuto ? 86 : 122;
        }

        public void RefreshReadings()
        {
            float? rpm = string.IsNullOrEmpty(_cfg.LinkedRpmId) ? null : _engine.GetRpmValue(_cfg.LinkedRpmId);
            _lblRpm.Text = rpm is float r ? $"{Math.Round(r)} RPM" : "Unpaired";

            float? duty = _channel.Sensor.Value;
            _lblDuty.Text = duty is float d ? $"PWM: {d:0.#}%" : "PWM: --%";

            if (_cfg.Mode == FanMode.Curve)
            {
                float? t = _engine.GetTempValue(_cfg.TempSensorId);
                _lblTempNow.Text = t is float tv ? $"Now: {tv:0.0} °C" : "Now: -- °C";
            }
        }
    }
}