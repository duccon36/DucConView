using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace DucConView
{
    public class AppSettings
    {
        public int TileSize = 208;
        public int SmallQuality = 3;
        public int LargeQuality = 8;
        public bool ShowStat = false;
        public bool ClickToZoom = false;
        public bool ViewOnly = false;
        public bool AutoScanUsb = true;
        public string GithubRepo = "duccon36/DucConView";
        public string GithubToken = "";
    }

    internal class SmoothFlowPanel : FlowLayoutPanel
    {
        public SmoothFlowPanel()
        {
            AutoScroll = true;
            WrapContents = true;
            FlowDirection = FlowDirection.LeftToRight;
            Padding = new Padding(10, 4, 10, 10);
            BackColor = Theme.Bg;
        }
        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.Style |= 0x02000000; // WS_CLIPCHILDREN
                return cp;
            }
        }
    }

    internal class MarqueeOverlay : Form
    {
        public MarqueeOverlay()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Theme.Mint;
            Opacity = 0.24;
            Enabled = false;
        }
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80 | 0x20 | 0x08000000;
                return cp;
            }
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var pen = new Pen(Theme.Mint, 2))
                e.Graphics.DrawRectangle(pen, 1, 1, Width - 3, Height - 3);
        }
    }

    public class MainForm : Form, IMessageFilter
    {
        [DllImport("winmm.dll")]
        private static extern uint timeBeginPeriod(uint uPeriod);
        [DllImport("winmm.dll")]
        private static extern uint timeEndPeriod(uint uPeriod);
        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
        private const int WM_SETREDRAW = 0x000B;
        private const uint RDW_INVALIDATE = 0x0001;
        private const uint RDW_ERASE = 0x0004;
        private const uint RDW_ALLCHILDREN = 0x0080;
        private const uint RDW_UPDATENOW = 0x0100;

        private readonly string _configPath;
        private readonly string _settingsPath;
        private AppSettings _settings = new AppSettings();
        private readonly List<DeviceConfig> _configs = new List<DeviceConfig>();
        private readonly List<DeviceTile> _tiles = new List<DeviceTile>();
        private readonly Dictionary<string, ZoomForm> _zoomForms = new Dictionary<string, ZoomForm>();

        private bool _syncOn = false;
        private string _activeFilter = "all";
        private string _activeTag = "";
        private string _searchQuery = "";

        // Layout
        private Panel _sidebar;
        private Panel _leftArea;
        private SmoothFlowPanel _grid;
        private Label _lblTopOnline, _lblFooterLeft, _lblFooterRight, _lblToast;
        private TextBox _txtSearch;
        private RoundButton _btnToggleSide;
        private System.Windows.Forms.Timer _toastTimer;

        // Filter bar pills
        private RoundButton _fltAll, _fltUsb, _fltWifi, _fltOff;

        // Sidebar tabs
        private RoundButton _tabBtnCtrl, _tabBtnConn, _tabBtnSet;
        private Panel _tabCtrl, _tabConn, _tabSet;

        // Control tab
        private Label _lblSelectedCount, _lblSizeVal, _lblSmallQVal;
        private RoundButton _btnSync;
        private TextBox _txtInput;
        private PillToggle _togClickZoom, _togShowStat, _togViewOnly, _togAutoUsb;
        private DarkSlider _slSize, _slSmallQ, _slLargeQ;
        private Label _lblLargeQVal;
        private ComboBox _cbTagFilter;

        // Connection tab + top quick scan
        private RoundButton _btnScanUsb, _btnScanWifi, _btnTopScanUsb, _btnTopScanWifi, _btnTopAirPlay, _btnTopUpdate;
        private ListView _lvDevices;
        private readonly List<AirPlayTile> _airPlayTiles = new List<AirPlayTile>();
        private int _nextAirPlaySlot = 1;

        // Updater controls in Settings tab
        private TextBox _txtGhRepo, _txtGhToken;
        private RoundButton _btnCheckUpdate;
        private Label _lblUpdateStatus;
        private ReleaseInfo _pendingRelease;

        private System.Windows.Forms.Timer _statTimer;
        private System.Windows.Forms.Timer _paintTimer;
        private System.Windows.Forms.Timer _saveSettingsTimer;

        // Ctrl+Click / Ctrl+Drag + Clipboard focus tracking
        private bool _ctrlSelecting, _ctrlDragging;
        private Point _ctrlStartScreen;
        private DeviceTile _ctrlStartTile;
        private DeviceTile _lastFocusedTile;
        private int _suppressEchoUntilTick;
        private readonly HashSet<string> _lastPastedTexts = new HashSet<string>();
        private MarqueeOverlay _marquee;

        public MainForm()
        {
            Text = "DucConView v" + Updater.CurrentVersion;
            Width = 1520;
            Height = 860;
            MinimumSize = new Size(1000, 620);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            Font = new Font("Segoe UI", 9f);

            _configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "winapp_devices.json");
            _settingsPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "winapp_settings.json");
            LoadSettings();

            BuildMainArea();
            BuildSidebar();
            BuildFooterBar();
            BuildTopBar();
            BuildToast();

            _statTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _statTimer.Tick += OnStatTick;
            _statTimer.Start();

            timeBeginPeriod(1);
            _paintTimer = new System.Windows.Forms.Timer { Interval = 25 };
            _paintTimer.Tick += (s, e) => { for (int i = 0; i < _tiles.Count; i++) _tiles[i].RepaintIfDirty(); };
            _paintTimer.Start();

            _saveSettingsTimer = new System.Windows.Forms.Timer { Interval = 400 };
            _saveSettingsTimer.Tick += (s, e) => { _saveSettingsTimer.Stop(); SaveSettings(); };

            Application.AddMessageFilter(this);

            Load += (s, e) =>
            {
                // Enable native Windows 10/11 Dark Title Bar (no white bar on top)
                try
                {
                    int dark = 1;
                    DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int));
                    DwmSetWindowAttribute(Handle, 19, ref dark, sizeof(int));
                }
                catch { }
                LoadConfigs();
                if (_configs.Count == 0 && _settings.AutoScanUsb) ScanUsbAsync();
                else RebuildTiles();
                // Silent background update check if GitHub repo is configured
                if (!string.IsNullOrWhiteSpace(_settings.GithubRepo))
                    CheckForUpdatesAsync(true);
            };
        }

        private void BuildTopBar()
        {
            var top = new Panel { Dock = DockStyle.Top, Height = 42, BackColor = Theme.Surface };
            var line = new Panel { Dock = DockStyle.Bottom, Height = 1, BackColor = Theme.Border };

            var lblBrand = new Label
            {
                Text = "DucConView",
                AutoSize = true,
                Left = 14,
                Top = 10,
                ForeColor = Theme.Text,
                Font = new Font("Segoe UI", 10.5f, FontStyle.Bold)
            };
            _lblTopOnline = new Label
            {
                Text = "● 0/0",
                AutoSize = true,
                Left = 110,
                Top = 12,
                ForeColor = Theme.Mint,
                Font = new Font("Segoe UI", 8.8f, FontStyle.Bold)
            };
            var lblPipe = new Label { Text = "|", AutoSize = true, Left = 160, Top = 12, ForeColor = Theme.Border };

            _fltAll = MakeFilterPill("Tất cả 0", "all", 174, 8, 78);
            _fltUsb = MakeFilterPill("USB 0", "usb", 258, 8, 68);
            _fltWifi = MakeFilterPill("Wi-Fi 0", "wifi", 332, 8, 72);
            _fltOff = MakeFilterPill("Mất KN 0", "offline", 410, 8, 84);

            var lblPipe2 = new Label { Text = "|", AutoSize = true, Left = 502, Top = 12, ForeColor = Theme.Border };
            _btnTopScanUsb = new RoundButton
            {
                Text = "Quét USB",
                Left = 516,
                Top = 8,
                Width = 78,
                Height = 25,
                Radius = 6,
                FillColor = Theme.UsbBlue,
                HoverColor = Color.FromArgb(30, 108, 230),
                BorderWidth = 0,
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 8.2f, FontStyle.Bold)
            };
            _btnTopScanUsb.Click += (s, e) => ScanUsbAsync();

            _btnTopScanWifi = new RoundButton
            {
                Text = "Quét Wi-Fi",
                Left = 600,
                Top = 8,
                Width = 84,
                Height = 25,
                Radius = 6,
                FillColor = Theme.Card,
                HoverColor = Theme.CardHover,
                BorderColor = Theme.Mint,
                ForeColor = Theme.Mint,
                Font = new Font("Segoe UI", 8.2f, FontStyle.Bold)
            };
            _btnTopScanWifi.Click += (s, e) => ScanWifiAsync();

            _btnTopAirPlay = new RoundButton
            {
                Text = "+ AirPlay",
                Left = 690,
                Top = 8,
                Width = 74,
                Height = 25,
                Radius = 6,
                FillColor = Color.FromArgb(138, 92, 246),
                HoverColor = Color.FromArgb(120, 74, 226),
                BorderWidth = 0,
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 8.2f, FontStyle.Bold)
            };
            _btnTopAirPlay.Click += (s, e) => AddAirPlayTile();

            _btnTopUpdate = new RoundButton
            {
                Text = "Cập nhật",
                Left = 770,
                Top = 8,
                Width = 84,
                Height = 25,
                Radius = 6,
                FillColor = Theme.Card,
                HoverColor = Theme.CardHover,
                BorderColor = Theme.Border,
                ForeColor = Theme.Text,
                Font = new Font("Segoe UI", 8.2f, FontStyle.Bold),
                Visible = true
            };
            _btnTopUpdate.Click += (s, e) =>
            {
                if (_pendingRelease != null) PromptAndApplyUpdate(_pendingRelease);
                else CheckForUpdatesAsync(false);
            };

            var rightFlow = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                Width = 280,
                FlowDirection = FlowDirection.RightToLeft,
                Padding = new Padding(0, 7, 12, 0),
                BackColor = Theme.Surface,
                WrapContents = false
            };

            _btnToggleSide = new RoundButton
            {
                Text = "☰",
                Width = 32,
                Height = 26,
                Radius = 6,
                FillColor = Theme.Card,
                HoverColor = Theme.CardHover,
                BorderColor = Theme.Mint,
                ForeColor = Theme.Text,
                Font = new Font("Segoe UI Symbol", 10.5f),
                Margin = new Padding(8, 0, 0, 0)
            };
            _btnToggleSide.Click += (s, e) =>
            {
                _sidebar.Visible = !_sidebar.Visible;
                _btnToggleSide.BorderColor = _sidebar.Visible ? Theme.Mint : Theme.Border;
                _btnToggleSide.Invalidate();
                if (_sidebar.Visible && _tabConn.Visible) RefreshConnListView();
            };

            var searchWrap = new RoundBox { Width = 200, Height = 26, Radius = 8, Padding = new Padding(9, 4, 9, 4) };
            _txtSearch = new TextBox
            {
                Dock = DockStyle.Fill,
                BorderStyle = BorderStyle.None,
                BackColor = Theme.Card,
                ForeColor = Theme.Text,
                Font = new Font("Segoe UI", 8.8f)
            };
            var lblSearchPh = new Label
            {
                Text = "Tìm thiết bị...",
                AutoSize = true,
                Left = 8,
                Top = 5,
                ForeColor = Theme.Muted,
                BackColor = Theme.Card,
                Cursor = Cursors.IBeam
            };
            lblSearchPh.Click += (s, e) => _txtSearch.Focus();
            _txtSearch.TextChanged += (s, e) =>
            {
                lblSearchPh.Visible = string.IsNullOrEmpty(_txtSearch.Text);
                _searchQuery = _txtSearch.Text.Trim().ToLowerInvariant();
                ApplyFilter();
            };
            searchWrap.Controls.Add(lblSearchPh);
            searchWrap.Controls.Add(_txtSearch);
            lblSearchPh.BringToFront();

            rightFlow.Controls.Add(_btnToggleSide);
            rightFlow.Controls.Add(searchWrap);

            top.Controls.AddRange(new Control[] { lblBrand, _lblTopOnline, lblPipe, _fltAll, _fltUsb, _fltWifi, _fltOff, lblPipe2, _btnTopScanUsb, _btnTopScanWifi, _btnTopAirPlay, _btnTopUpdate, rightFlow, line });
            Controls.Add(top);
            UpdateFilterPillStyles();
        }

        private void BuildFooterBar()
        {
            var foot = new Panel { Dock = DockStyle.Bottom, Height = 28, BackColor = Theme.Surface };
            var line = new Panel { Dock = DockStyle.Top, Height = 1, BackColor = Theme.Border };
            _lblFooterLeft = new Label
            {
                Text = "●  Kết nối ổn định   |   0/0 trực tuyến",
                Left = 14,
                Top = 6,
                AutoSize = true,
                ForeColor = Theme.Muted,
                Font = new Font("Segoe UI", 8.2f)
            };
            _lblFooterRight = new Label
            {
                Text = "↓ 0 KB/s",
                Dock = DockStyle.Right,
                Width = 180,
                TextAlign = ContentAlignment.MiddleRight,
                ForeColor = Theme.Muted,
                Font = new Font("Segoe UI", 8.2f),
                Padding = new Padding(0, 0, 14, 0)
            };
            foot.Controls.Add(_lblFooterLeft);
            foot.Controls.Add(_lblFooterRight);
            foot.Controls.Add(line);
            Controls.Add(foot);
        }

        private void BuildSidebar()
        {
            _sidebar = new Panel { Dock = DockStyle.Right, Width = 304, BackColor = Theme.Surface };
            var sep = new Panel { Dock = DockStyle.Left, Width = 1, BackColor = Theme.Border };
            _sidebar.Controls.Add(sep);

            // 3 Tabs header (explicit coordinates so they are 100% visible)
            var tabRow = new Panel { Dock = DockStyle.Top, Height = 42, BackColor = Theme.Surface };
            _tabBtnCtrl = MakeTabHeader("Điều khiển", 0, 12, 88);
            _tabBtnConn = MakeTabHeader("Kết nối", 1, 106, 88);
            _tabBtnSet = MakeTabHeader("Cài đặt", 2, 200, 88);
            tabRow.Controls.AddRange(new Control[] { _tabBtnCtrl, _tabBtnConn, _tabBtnSet });

            var tabLine = new Panel { Dock = DockStyle.Top, Height = 1, BackColor = Theme.Border };

            var host = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Surface };
            _tabCtrl = BuildCtrlTab();
            _tabConn = BuildConnTab();
            _tabSet = BuildSettingsTab();
            host.Controls.Add(_tabCtrl);
            host.Controls.Add(_tabConn);
            host.Controls.Add(_tabSet);

            _sidebar.Controls.Add(host);
            _sidebar.Controls.Add(tabLine);
            _sidebar.Controls.Add(tabRow);

            SwitchTab(0);
            Controls.Add(_sidebar);
        }

        private RoundButton MakeTabHeader(string text, int idx, int left, int width)
        {
            var b = new RoundButton
            {
                Text = text,
                Left = left,
                Top = 7,
                Width = width,
                Height = 28,
                Radius = 6,
                Font = new Font("Segoe UI", 8.5f, FontStyle.Bold)
            };
            b.Click += (s, e) => SwitchTab(idx);
            return b;
        }

        private void SwitchTab(int idx)
        {
            _tabCtrl.Visible = idx == 0;
            _tabConn.Visible = idx == 1;
            _tabSet.Visible = idx == 2;
            RoundButton[] btns = new[] { _tabBtnCtrl, _tabBtnConn, _tabBtnSet };
            for (int i = 0; i < 3; i++)
            {
                bool on = i == idx;
                btns[i].FillColor = on ? Theme.Mint : Theme.Card;
                btns[i].HoverColor = on ? Theme.MintDark : Theme.CardHover;
                btns[i].ForeColor = on ? Theme.MintText : Theme.Muted;
                btns[i].BorderColor = on ? Theme.Mint : Theme.Border;
                btns[i].Invalidate();
            }
            if (idx == 1) RefreshConnListView();
        }

        private Label MakeSectionHdr(string text, int top)
        {
            return new Label
            {
                Text = text,
                Left = 14,
                Top = top,
                AutoSize = true,
                ForeColor = Theme.Text,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold)
            };
        }

        private Panel BuildCtrlTab()
        {
            var p = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Theme.Surface };

            // Row 1: Đã chọn + Chọn tất cả / Bỏ chọn
            _lblSelectedCount = new Label { Text = "Đã chọn 0/0", Left = 14, Top = 16, AutoSize = true, ForeColor = Theme.Text, Font = new Font("Segoe UI", 9f, FontStyle.Bold) };
            var bAll = new RoundButton { Text = "☑ Chọn tất cả", Left = 124, Top = 11, Width = 92, Height = 26, Radius = 6, Font = new Font("Segoe UI", 8f) };
            bAll.Click += (s, e) => { SetAllSelected(true); ShowToast("Đã chọn tất cả " + VisibleTileCount() + " máy"); };
            var bNone = new RoundButton { Text = "☐ Bỏ chọn", Left = 220, Top = 11, Width = 68, Height = 26, Radius = 6, Font = new Font("Segoe UI", 8f) };
            bNone.Click += (s, e) => { SetAllSelected(false); ShowToast("Đã bỏ chọn tất cả"); };

            // Big Sync button
            _btnSync = new RoundButton
            {
                Text = "⟳  Đồng bộ thao tác",
                Left = 14,
                Top = 48,
                Width = 274,
                Height = 38,
                Radius = 8,
                FillColor = Theme.Card,
                HoverColor = Theme.CardHover,
                BorderColor = Theme.Border,
                ForeColor = Theme.Text,
                Font = new Font("Segoe UI", 10f, FontStyle.Bold)
            };
            _btnSync.Click += (s, e) => ToggleSync();

            // Thao tác nhanh (2x3 grid)
            var lFast = MakeSectionHdr("⚡  Thao tác nhanh", 102);
            int bw = 88, bh = 52, gap = 5, y1 = 128, y2 = 185;
            var bLock = MakeQuickBtn("🔒", "Khóa", 14, y1, bw, bh, () => RunHardwareOnSelected("lock", "Đã gửi lệnh Khóa"));
            var bVolD = MakeQuickBtn("🔉", "Âm lượng -", 14 + bw + gap, y1, bw, bh, () => RunHardwareOnSelected("voldown", "Giảm âm lượng"));
            var bVolU = MakeQuickBtn("🔊", "Âm lượng +", 14 + (bw + gap) * 2, y1, bw, bh, () => RunHardwareOnSelected("volup", "Tăng âm lượng"));
            var bPaste = MakeQuickBtn("📋", "Dán", 14, y2, bw, bh, PasteClipboardToSelected);
            var bClear = MakeQuickBtn("🗑", "Xóa", 14 + bw + gap, y2, bw, bh, () => RunHardwareOnSelected("clear", "Đã xoá ô nhập"));
            var bShot = MakeQuickBtn("📷", "Chụp", 14 + (bw + gap) * 2, y2, bw, bh, ScreenshotSelected);

            // Gửi văn bản
            var lTxt = MakeSectionHdr("💬  Gửi văn bản", 254);
            var txtWrap = new RoundBox { Left = 14, Top = 280, Width = 230, Height = 34, Radius = 8, Padding = new Padding(9, 8, 9, 6) };
            _txtInput = new TextBox { Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, BackColor = Theme.Card, ForeColor = Theme.Text, Font = new Font("Segoe UI", 9f) };
            var lblInPh = new Label { Text = "Nhập nội dung...", Left = 8, Top = 8, AutoSize = true, ForeColor = Theme.Muted, BackColor = Theme.Card, Cursor = Cursors.IBeam };
            lblInPh.Click += (s, e) => _txtInput.Focus();
            _txtInput.TextChanged += (s, e) => lblInPh.Visible = string.IsNullOrEmpty(_txtInput.Text);
            _txtInput.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; SendInputText(); } };
            txtWrap.Controls.Add(lblInPh);
            txtWrap.Controls.Add(_txtInput);
            lblInPh.BringToFront();

            var bSend = new RoundButton
            {
                Text = "➤",
                Left = 250,
                Top = 280,
                Width = 38,
                Height = 34,
                Radius = 8,
                FillColor = Theme.Mint,
                HoverColor = Theme.MintDark,
                BorderWidth = 0,
                ForeColor = Theme.MintText,
                Font = new Font("Segoe UI Symbol", 11f, FontStyle.Bold)
            };
            bSend.Click += (s, e) => SendInputText();

            // Hiển thị
            var lDisp = MakeSectionHdr("🖥  Hiển thị", 332);
            var lZoom = new Label { Text = "⤢  Nhấp để phóng to", Left = 14, Top = 362, AutoSize = true, ForeColor = Theme.Muted };
            _togClickZoom = new PillToggle { Left = 250, Top = 360, Checked = _settings.ClickToZoom };
            _togClickZoom.CheckedChanged += (s, e) => { _settings.ClickToZoom = _togClickZoom.Checked; ScheduleSaveSettings(); };

            var lFps = new Label { Text = "▤  Hiện FPS", Left = 14, Top = 392, AutoSize = true, ForeColor = Theme.Muted };
            _togShowStat = new PillToggle { Left = 250, Top = 390, Checked = _settings.ShowStat };
            _togShowStat.CheckedChanged += (s, e) =>
            {
                _settings.ShowStat = _togShowStat.Checked;
                ScheduleSaveSettings();
                foreach (var t in _tiles) t.SetShowStat(_settings.ShowStat);
            };

            var lSz = new Label { Text = "Kích thước", Left = 14, Top = 424, Width = 74, ForeColor = Theme.Muted };
            _slSize = new DarkSlider { Left = 90, Top = 422, Width = 160, Minimum = 140, Maximum = 420, Value = Clamp(_settings.TileSize, 140, 420) };
            _lblSizeVal = new Label { Text = _slSize.Value.ToString(), Left = 252, Top = 424, Width = 36, TextAlign = ContentAlignment.TopRight, ForeColor = Theme.Text, Font = new Font("Segoe UI", 8.8f, FontStyle.Bold) };
            _slSize.ValueChanged += (s, e) => ApplyTileSizeAll(_slSize.Value, false);

            var lQ = new Label { Text = "Độ nét", Left = 14, Top = 454, Width = 74, ForeColor = Theme.Muted };
            _slSmallQ = new DarkSlider { Left = 90, Top = 452, Width = 160, Minimum = 0, Maximum = 9, Value = Clamp(_settings.SmallQuality, 0, 9) };
            _lblSmallQVal = new Label { Text = _slSmallQ.Value.ToString(), Left = 252, Top = 454, Width = 36, TextAlign = ContentAlignment.TopRight, ForeColor = Theme.Text, Font = new Font("Segoe UI", 8.8f, FontStyle.Bold) };
            _slSmallQ.ValueChanged += (s, e) =>
            {
                _lblSmallQVal.Text = _slSmallQ.Value.ToString();
                _settings.SmallQuality = _slSmallQ.Value;
                ScheduleSaveSettings();
                foreach (var t in _tiles)
                    if (!_zoomForms.ContainsKey(t.Config.Id)) t.Client.SetQuality(_slSmallQ.Value);
            };

            // Nhãn thiết bị
            var lTag = MakeSectionHdr("🏷  Nhãn thiết bị", 494);
            _cbTagFilter = new ComboBox
            {
                Left = 14,
                Top = 522,
                Width = 200,
                DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = Theme.Card,
                ForeColor = Theme.Text,
                FlatStyle = FlatStyle.Flat
            };
            _cbTagFilter.SelectedIndexChanged += (s, e) =>
            {
                _activeTag = _cbTagFilter.SelectedIndex <= 0 ? "" : _cbTagFilter.SelectedItem.ToString();
                ApplyFilter();
            };
            var bAddTag = new RoundButton { Text = "+ Gán", Left = 220, Top = 520, Width = 68, Height = 26, Radius = 6, Font = new Font("Segoe UI", 8.2f, FontStyle.Bold) };
            bAddTag.Click += (s, e) => AssignTagToSelected();

            p.Controls.AddRange(new Control[]
            {
                _lblSelectedCount, bAll, bNone, _btnSync,
                lFast, bLock, bVolD, bVolU, bPaste, bClear, bShot,
                lTxt, txtWrap, bSend,
                lDisp, lZoom, _togClickZoom, lFps, _togShowStat, lSz, _slSize, _lblSizeVal, lQ, _slSmallQ, _lblSmallQVal,
                lTag, _cbTagFilter, bAddTag
            });
            return p;
        }

        private RoundButton MakeQuickBtn(string icon, string label, int left, int top, int w, int h, Action onClick)
        {
            var b = new RoundButton
            {
                Text = icon,
                SubText = label,
                Left = left,
                Top = top,
                Width = w,
                Height = h,
                Radius = 8,
                FillColor = Theme.Card,
                HoverColor = Theme.CardHover,
                BorderColor = Theme.Border,
                ForeColor = Theme.Text,
                Font = new Font("Segoe UI", 8f)
            };
            b.Click += (s, e) => onClick();
            return b;
        }

        private Panel BuildConnTab()
        {
            var p = new Panel { Dock = DockStyle.Fill, Padding = new Padding(14), BackColor = Theme.Surface };

            var topBox = new Panel { Dock = DockStyle.Top, Height = 166, BackColor = Theme.Surface };
            _btnScanUsb = new RoundButton { Text = "🔌 Quét USB", Left = 0, Top = 0, Width = 132, Height = 34, Radius = 8, FillColor = Theme.UsbBlue, HoverColor = Color.FromArgb(30, 108, 230), BorderWidth = 0, ForeColor = Color.White };
            _btnScanUsb.Click += (s, e) => ScanUsbAsync();

            _btnScanWifi = new RoundButton { Text = "🔍 Quét Wi-Fi", Left = 140, Top = 0, Width = 134, Height = 34, Radius = 8, FillColor = Theme.Mint, HoverColor = Theme.MintDark, BorderWidth = 0, ForeColor = Theme.MintText };
            _btnScanWifi.Click += (s, e) => ScanWifiAsync();

            var bAirPlay = new RoundButton { Text = "📡 +1 AirPlay", Left = 0, Top = 42, Width = 92, Height = 32, Radius = 8, FillColor = Color.FromArgb(138, 92, 246), HoverColor = Color.FromArgb(120, 74, 226), BorderWidth = 0, ForeColor = Color.White, Font = new Font("Segoe UI", 8.2f, FontStyle.Bold) };
            bAirPlay.Click += (s, e) => AddAirPlayTile();

            var bAirPlay5 = new RoundButton { Text = "+5 AirPlay", Left = 96, Top = 42, Width = 80, Height = 32, Radius = 8, FillColor = Color.FromArgb(110, 72, 210), HoverColor = Color.FromArgb(95, 58, 195), BorderWidth = 0, ForeColor = Color.White, Font = new Font("Segoe UI", 8.2f, FontStyle.Bold) };
            bAirPlay5.Click += (s, e) => { for (int i = 0; i < 5; i++) AddAirPlayTile(); };

            var bCloseAp = new RoundButton { Text = "✕ Đóng AP", Left = 180, Top = 42, Width = 94, Height = 32, Radius = 8, Font = new Font("Segoe UI", 8.2f) };
            bCloseAp.Click += (s, e) => CloseAllAirPlayTiles();

            var bAdd = new RoundButton { Text = "+ Thêm IP thủ công", Left = 0, Top = 82, Width = 274, Height = 32, Radius = 8 };
            bAdd.Click += (s, e) => AddManualDialog();

            var bRcAll = new RoundButton { Text = "⟳ Nối lại tất cả", Left = 0, Top = 122, Width = 132, Height = 30, Radius = 8, Font = new Font("Segoe UI", 8.2f) };
            bRcAll.Click += (s, e) => { foreach (var t in _tiles) t.Client.ReconnectNow(); ShowToast("Đang kết nối lại tất cả máy"); };

            var bRmOff = new RoundButton { Text = "🗑 Xoá máy offline", Left = 140, Top = 122, Width = 134, Height = 30, Radius = 8, Font = new Font("Segoe UI", 8.2f) };
            bRmOff.Click += (s, e) => RemoveOfflineDevices();

            topBox.Controls.AddRange(new Control[] { _btnScanUsb, _btnScanWifi, bAirPlay, bAirPlay5, bCloseAp, bAdd, bRcAll, bRmOff });

            _lvDevices = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = Theme.Card,
                ForeColor = Theme.Text,
                Font = new Font("Segoe UI", 8.2f)
            };
            _lvDevices.Columns.Add("Tên", 80);
            _lvDevices.Columns.Add("Kiểu", 48);
            _lvDevices.Columns.Add("Địa chỉ", 92);
            _lvDevices.Columns.Add("TT", 42);

            p.Controls.Add(_lvDevices);
            p.Controls.Add(topBox);
            return p;
        }

        private Panel BuildSettingsTab()
        {
            var p = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Surface };

            var l1 = new Label { Text = "Chỉ xem (khóa chạm & bàn phím)", Left = 14, Top = 18, AutoSize = true, ForeColor = Theme.Text };
            _togViewOnly = new PillToggle { Left = 250, Top = 16, Checked = _settings.ViewOnly };
            _togViewOnly.CheckedChanged += (s, e) => { _settings.ViewOnly = _togViewOnly.Checked; ScheduleSaveSettings(); };

            var l2 = new Label { Text = "Tự quét USB khi mở app", Left = 14, Top = 52, AutoSize = true, ForeColor = Theme.Text };
            _togAutoUsb = new PillToggle { Left = 250, Top = 50, Checked = _settings.AutoScanUsb };
            _togAutoUsb.CheckedChanged += (s, e) => { _settings.AutoScanUsb = _togAutoUsb.Checked; ScheduleSaveSettings(); };

            var lLq = new Label { Text = "Nét màn lớn", Left = 14, Top = 90, Width = 80, ForeColor = Theme.Muted };
            _slLargeQ = new DarkSlider { Left = 96, Top = 88, Width = 154, Minimum = 0, Maximum = 9, Value = Clamp(_settings.LargeQuality, 0, 9) };
            _lblLargeQVal = new Label { Text = _slLargeQ.Value.ToString(), Left = 252, Top = 90, Width = 36, TextAlign = ContentAlignment.TopRight, ForeColor = Theme.Text, Font = new Font("Segoe UI", 8.8f, FontStyle.Bold) };
            _slLargeQ.ValueChanged += (s, e) =>
            {
                _lblLargeQVal.Text = _slLargeQ.Value.ToString();
                _settings.LargeQuality = _slLargeQ.Value;
                ScheduleSaveSettings();
                foreach (var kv in _zoomForms)
                {
                    var tile = _tiles.Find(x => x.Config.Id == kv.Key);
                    if (tile != null) tile.Client.SetQuality(_slLargeQ.Value);
                }
            };

            var bShots = new RoundButton { Text = "📂  Mở thư mục ảnh chụp", Left = 14, Top = 134, Width = 274, Height = 34, Radius = 8 };
            bShots.Click += (s, e) =>
            {
                string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "screenshots");
                Directory.CreateDirectory(dir);
                Process.Start("explorer.exe", dir);
            };

            var bRen = new RoundButton { Text = "↻  Đánh lại số tên máy (01, 02...)", Left = 14, Top = 178, Width = 274, Height = 34, Radius = 8 };
            bRen.Click += (s, e) =>
            {
                for (int i = 0; i < _configs.Count; i++)
                {
                    _configs[i].Name = "iPhone " + (i + 1).ToString("D2");
                    if (i < _tiles.Count) _tiles[i].RefreshTitle();
                }
                SaveConfigs();
                ShowToast("Đã đánh lại số thứ tự " + _configs.Count + " máy");
            };

            // GitHub Auto-Updater section
            var lUpdHdr = MakeSectionHdr("☁  Cập nhật từ GitHub (v" + Updater.CurrentVersion + ")", 226);
            var lRepo = new Label { Text = "Repo (user/repo):", Left = 14, Top = 254, Width = 104, ForeColor = Theme.Muted, Font = new Font("Segoe UI", 8.2f) };
            _txtGhRepo = new TextBox { Left = 120, Top = 251, Width = 168, BackColor = Theme.Card, ForeColor = Theme.Text, BorderStyle = BorderStyle.FixedSingle, Text = _settings.GithubRepo ?? "" };
            _txtGhRepo.TextChanged += (s, e) => { _settings.GithubRepo = _txtGhRepo.Text.Trim(); ScheduleSaveSettings(); };

            var lTok = new Label { Text = "Token (nếu Private):", Left = 14, Top = 282, Width = 104, ForeColor = Theme.Muted, Font = new Font("Segoe UI", 8.2f) };
            _txtGhToken = new TextBox { Left = 120, Top = 279, Width = 168, BackColor = Theme.Card, ForeColor = Theme.Text, BorderStyle = BorderStyle.FixedSingle, UseSystemPasswordChar = true, Text = _settings.GithubToken ?? "" };
            _txtGhToken.TextChanged += (s, e) => { _settings.GithubToken = _txtGhToken.Text.Trim(); ScheduleSaveSettings(); };

            _btnCheckUpdate = new RoundButton
            {
                Text = "🔄  Kiểm tra cập nhật",
                Left = 14,
                Top = 310,
                Width = 274,
                Height = 34,
                Radius = 8,
                FillColor = Theme.Mint,
                HoverColor = Theme.MintDark,
                BorderWidth = 0,
                ForeColor = Theme.MintText,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold)
            };
            _btnCheckUpdate.Click += (s, e) => CheckForUpdatesAsync(false);

            _lblUpdateStatus = new Label
            {
                Text = "Nhập user/repo rồi bấm Kiểm tra cập nhật",
                Left = 14,
                Top = 350,
                Width = 274,
                Height = 36,
                ForeColor = Theme.Muted,
                Font = new Font("Segoe UI", 8f)
            };

            var lHint = new Label
            {
                Text = "Phím tắt nhanh:\n• Ctrl + A : Chọn tất cả & bật đồng bộ\n• Ctrl + Click : Chọn / bỏ chọn từng máy\n• Ctrl + Kéo chuột : Bôi vùng chọn nhóm máy\n• Ctrl + Lăn chuột : Phóng to / thu nhỏ ô\n• Click nền trống : Bỏ chọn tất cả",
                Left = 14,
                Top = 392,
                Width = 274,
                Height = 120,
                ForeColor = Theme.Muted,
                Font = new Font("Segoe UI", 8.2f)
            };

            p.AutoScroll = true;
            p.Controls.AddRange(new Control[] { l1, _togViewOnly, l2, _togAutoUsb, lLq, _slLargeQ, _lblLargeQVal, bShots, bRen, lUpdHdr, lRepo, _txtGhRepo, lTok, _txtGhToken, _btnCheckUpdate, _lblUpdateStatus, lHint });
            return p;
        }

        private void BuildMainArea()
        {
            _leftArea = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };

            _grid = new SmoothFlowPanel { Dock = DockStyle.Fill };

            _leftArea.Controls.Add(_grid);
            Controls.Add(_leftArea);
            _leftArea.BringToFront();
        }

        private RoundButton MakeFilterPill(string text, string key, int left, int top, int w)
        {
            var b = new RoundButton
            {
                Text = text,
                Left = left,
                Top = top,
                Width = w,
                Height = 25,
                Radius = 6,
                Font = new Font("Segoe UI", 8.2f, FontStyle.Bold)
            };
            b.Click += (s, e) => { _activeFilter = key; UpdateFilterPillStyles(); ApplyFilter(); };
            return b;
        }

        private void UpdateFilterPillStyles()
        {
            Action<RoundButton, string> style = (b, k) =>
            {
                bool on = _activeFilter == k;
                b.FillColor = on ? Theme.Mint : Theme.Card;
                b.HoverColor = on ? Theme.MintDark : Theme.CardHover;
                b.ForeColor = on ? Theme.MintText : Theme.Muted;
                b.BorderColor = on ? Theme.Mint : Theme.Border;
                b.Invalidate();
            };
            style(_fltAll, "all"); style(_fltUsb, "usb"); style(_fltWifi, "wifi"); style(_fltOff, "offline");
        }

        private void BuildToast()
        {
            _lblToast = new Label
            {
                AutoSize = true,
                BackColor = Color.FromArgb(26, 35, 48),
                ForeColor = Theme.Mint,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                Padding = new Padding(14, 7, 14, 7),
                Visible = false
            };
            Controls.Add(_lblToast);
            _lblToast.BringToFront();
            _toastTimer = new System.Windows.Forms.Timer { Interval = 2200 };
            _toastTimer.Tick += (s, e) => { _toastTimer.Stop(); _lblToast.Visible = false; };
        }

        private void ShowToast(string msg)
        {
            if (IsDisposed) return;
            _lblToast.Text = msg;
            _lblToast.Visible = true;
            _lblToast.BringToFront();
            using (var p = Theme.RoundRect(new Rectangle(0, 0, _lblToast.Width, _lblToast.Height), 14))
            {
                var old = _lblToast.Region;
                _lblToast.Region = new Region(p);
                if (old != null) old.Dispose();
            }
            int areaW = _leftArea.Width;
            _lblToast.Left = Math.Max(14, (areaW - _lblToast.Width) / 2);
            _lblToast.Top = Height - _lblToast.Height - 76;
            _toastTimer.Stop();
            _toastTimer.Start();
        }

        private void SetSync(bool on, bool toast)
        {
            _syncOn = on;
            if (_syncOn)
            {
                _btnSync.Text = "⟳  Đồng bộ thao tác (BẬT)";
                _btnSync.FillColor = Theme.Mint;
                _btnSync.HoverColor = Theme.MintDark;
                _btnSync.BorderWidth = 0;
                _btnSync.ForeColor = Theme.MintText;
                if (toast) ShowToast("Đã bật đồng bộ thao tác");
            }
            else
            {
                _btnSync.Text = "⟳  Đồng bộ thao tác";
                _btnSync.FillColor = Theme.Card;
                _btnSync.HoverColor = Theme.CardHover;
                _btnSync.BorderWidth = 1;
                _btnSync.BorderColor = Theme.Border;
                _btnSync.ForeColor = Theme.Text;
                if (toast) ShowToast("Đã tắt đồng bộ thao tác");
            }
            _btnSync.Invalidate();
        }

        private void ToggleSync() { SetSync(!_syncOn, true); }

        private void ScheduleSaveSettings()
        {
            _saveSettingsTimer.Stop();
            _saveSettingsTimer.Start();
        }

        private void ApplyTileSizeAll(int next, bool showToast)
        {
            _slSize.Value = next;
            _lblSizeVal.Text = next.ToString();
            _settings.TileSize = next;
            ScheduleSaveSettings();
            if (_grid.IsHandleCreated) SendMessage(_grid.Handle, WM_SETREDRAW, IntPtr.Zero, IntPtr.Zero);
            _grid.SuspendLayout();
            for (int i = 0; i < _tiles.Count; i++) _tiles[i].ApplySize(next);
            for (int i = 0; i < _airPlayTiles.Count; i++) if (!_airPlayTiles[i].IsDisposed) _airPlayTiles[i].ApplySize(next);
            _grid.ResumeLayout(true);
            if (_grid.IsHandleCreated) SendMessage(_grid.Handle, WM_SETREDRAW, (IntPtr)1, IntPtr.Zero);
            if (_grid.IsHandleCreated) RedrawWindow(_grid.Handle, IntPtr.Zero, IntPtr.Zero, RDW_INVALIDATE | RDW_ERASE | RDW_ALLCHILDREN | RDW_UPDATENOW);
            if (showToast) ShowToast("Kích thước: " + next + " px");
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            bool inText = (_txtInput != null && _txtInput.Focused) || (_txtSearch != null && _txtSearch.Focused)
                || (_txtGhRepo != null && _txtGhRepo.Focused) || (_txtGhToken != null && _txtGhToken.Focused);
            if (inText) return base.ProcessCmdKey(ref msg, keyData);

            if (keyData == (Keys.Control | Keys.A))
            {
                SetAllSelected(true);
                SetSync(true, false);
                ShowToast("Đã chọn tất cả " + VisibleTileCount() + " máy · Đồng bộ BẬT");
                return true;
            }
            if (keyData == (Keys.Control | Keys.V) && !_togViewOnly.Checked)
            {
                HandleGlobalPaste();
                return true;
            }
            if ((keyData == (Keys.Control | Keys.C) || keyData == (Keys.Control | Keys.X)) && !_togViewOnly.Checked)
            {
                HandleGlobalCopyOrCut(keyData == (Keys.Control | Keys.C) ? 'c' : 'x');
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private List<DeviceTile> ResolveShortcutTargets()
        {
            var targets = new List<DeviceTile>();
            if (_syncOn)
            {
                for (int i = 0; i < _tiles.Count; i++)
                {
                    var t = _tiles[i];
                    if (t.Visible && t.IsSelected && t.Client.IsConnected) targets.Add(t);
                }
            }
            else if (_lastFocusedTile != null && !_lastFocusedTile.IsDisposed && _lastFocusedTile.Visible && _lastFocusedTile.Client.IsConnected)
            {
                targets.Add(_lastFocusedTile);
            }
            else
            {
                for (int i = 0; i < _tiles.Count; i++)
                {
                    var t = _tiles[i];
                    if (t.Visible && t.IsSelected && t.Client.IsConnected) targets.Add(t);
                }
            }
            return targets;
        }

        private void MarkPastedEcho(params string[] texts)
        {
            lock (_lastPastedTexts)
            {
                _lastPastedTexts.Clear();
                if (texts != null)
                {
                    for (int i = 0; i < texts.Length; i++)
                    {
                        if (!string.IsNullOrEmpty(texts[i]))
                            _lastPastedTexts.Add(texts[i].Replace("\r\n", "\n").Replace('\r', '\n'));
                    }
                }
            }
            _suppressEchoUntilTick = Environment.TickCount + 2000;
        }

        private void HandleGlobalPaste()
        {
            string txt = "";
            try { if (Clipboard.ContainsText()) txt = Clipboard.GetText(); } catch { }
            if (string.IsNullOrEmpty(txt)) { ShowToast("Clipboard máy tính đang trống"); return; }
            var targets = ResolveShortcutTargets();
            if (targets.Count == 0) { ShowToast("Chưa chọn máy nào để dán"); return; }
            // Suppress ONLY exact echo of what we just pasted (never drops new text copied on iPhone)
            MarkPastedEcho(txt);
            for (int i = 0; i < targets.Count; i++) targets[i].Client.SendText(txt, false);
            ShowToast("Đã dán (Ctrl+V) vào " + targets.Count + " máy");
        }

        private void HandleGlobalCopyOrCut(char ch)
        {
            var targets = ResolveShortcutTargets();
            if (targets.Count == 0) { ShowToast("Chưa chọn máy nào để copy"); return; }
            _suppressEchoUntilTick = 0;
            DeviceTile primary = (_lastFocusedTile != null && targets.Contains(_lastFocusedTile)) ? _lastFocusedTile : targets[0];
            for (int i = 0; i < targets.Count; i++) targets[i].Client.SendShortcut(ch);
            ShowToast(ch == 'c'
                ? "Đang copy (Ctrl+C) từ " + primary.Config.Name + "..."
                : "Đã cắt (Ctrl+X) trên " + targets.Count + " máy");
        }

        private bool IsPointOnAirPlayTile(Point screenPt)
        {
            for (int i = 0; i < _airPlayTiles.Count; i++)
            {
                var t = _airPlayTiles[i];
                if (!t.Visible || !t.IsHandleCreated) continue;
                if (t.RectangleToScreen(t.ClientRectangle).Contains(screenPt)) return true;
            }
            return false;
        }

        private DeviceTile TileAtScreenPoint(Point screenPt)
        {
            for (int i = 0; i < _tiles.Count; i++)
            {
                var t = _tiles[i];
                if (!t.Visible || !t.IsHandleCreated) continue;
                if (t.RectangleToScreen(t.ClientRectangle).Contains(screenPt)) return t;
            }
            return null;
        }

        private void FinishCtrlSelection()
        {
            _ctrlSelecting = false;
            if (_marquee != null && !_marquee.IsDisposed) _marquee.Hide();

            if (_ctrlDragging)
            {
                _ctrlDragging = false;
                int selCount = 0;
                foreach (var t in _tiles) if (t.Visible && t.IsSelected) selCount++;
                SetSync(selCount > 0, false);
                UpdateCounts();
                ShowToast(selCount > 0 ? "Đã bôi chọn " + selCount + " máy · Đồng bộ BẬT" : "Đã bỏ chọn tất cả");
            }
            else if (_ctrlStartTile != null)
            {
                _ctrlStartTile.IsSelected = !_ctrlStartTile.IsSelected;
                int selCount = 0;
                foreach (var t in _tiles) if (t.Visible && t.IsSelected) selCount++;
                if (_ctrlStartTile.IsSelected) SetSync(true, false);
                else if (selCount == 0) SetSync(false, false);
                UpdateCounts();
                ShowToast(_ctrlStartTile.IsSelected
                    ? "Đã chọn " + _ctrlStartTile.Config.Name + " (" + selCount + " máy đồng bộ)"
                    : "Đã bỏ chọn " + _ctrlStartTile.Config.Name + " (còn " + selCount + " máy)");
            }
            else
            {
                // Plain left-click on empty background -> deselect all
                bool anySel = false;
                foreach (var t in _tiles) if (t.Visible && t.IsSelected) { anySel = true; break; }
                if (anySel)
                {
                    SetAllSelected(false);
                    SetSync(false, false);
                    ShowToast("Đã bỏ chọn tất cả máy");
                }
            }
            _ctrlStartTile = null;
        }

        public bool PreFilterMessage(ref Message m)
        {
            const int WM_LBUTTONDOWN = 0x0201;
            const int WM_MOUSEMOVE = 0x0200;
            const int WM_LBUTTONUP = 0x0202;
            const int WM_MOUSEWHEEL = 0x020A;

            if (m.Msg == WM_MOUSEWHEEL && (Control.ModifierKeys & Keys.Control) != 0)
            {
                if (!Visible || ActiveForm != this) return false;
                int delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
                int step = delta > 0 ? 15 : -15;
                int next = Clamp(_slSize.Value + step, _slSize.Minimum, _slSize.Maximum);
                if (next != _slSize.Value) ApplyTileSizeAll(next, true);
                return true;
            }

            if (m.Msg == WM_LBUTTONDOWN)
            {
                if (!Visible || ActiveForm != this) return false;
                Point sp = Cursor.Position;
                if (!_grid.RectangleToScreen(_grid.ClientRectangle).Contains(sp)) return false;

                bool ctrlHeld = (Control.ModifierKeys & Keys.Control) != 0;
                DeviceTile hit = TileAtScreenPoint(sp);
                // Don't swallow clicks on AirPlay tiles or regular tiles when Ctrl is not held
                if (!ctrlHeld && (hit != null || IsPointOnAirPlayTile(sp))) return false;

                _ctrlSelecting = true;
                _ctrlDragging = false;
                _ctrlStartScreen = sp;
                _ctrlStartTile = ctrlHeld ? hit : null;
                return true;
            }
            if (m.Msg == WM_MOUSEMOVE && _ctrlSelecting)
            {
                if ((Control.MouseButtons & MouseButtons.Left) == 0) { FinishCtrlSelection(); return false; }
                Point sp = Cursor.Position;
                if (!_ctrlDragging && (Math.Abs(sp.X - _ctrlStartScreen.X) > 6 || Math.Abs(sp.Y - _ctrlStartScreen.Y) > 6))
                {
                    _ctrlDragging = true;
                    if (_marquee == null || _marquee.IsDisposed) _marquee = new MarqueeOverlay { Owner = this };
                    _marquee.Show();
                }
                if (_ctrlDragging)
                {
                    var selRect = new Rectangle(
                        Math.Min(_ctrlStartScreen.X, sp.X), Math.Min(_ctrlStartScreen.Y, sp.Y),
                        Math.Max(4, Math.Abs(sp.X - _ctrlStartScreen.X)), Math.Max(4, Math.Abs(sp.Y - _ctrlStartScreen.Y)));
                    _marquee.Bounds = selRect;
                    for (int i = 0; i < _tiles.Count; i++)
                    {
                        var t = _tiles[i];
                        if (!t.Visible || !t.IsHandleCreated) continue;
                        t.IsSelected = t.RectangleToScreen(t.ClientRectangle).IntersectsWith(selRect);
                    }
                    UpdateCounts();
                }
                return true;
            }
            if (m.Msg == WM_LBUTTONUP && _ctrlSelecting)
            {
                FinishCtrlSelection();
                return true;
            }
            return false;
        }

        private void LoadSettings()
        {
            try
            {
                if (File.Exists(_settingsPath))
                {
                    var s = new JavaScriptSerializer().Deserialize<AppSettings>(File.ReadAllText(_settingsPath));
                    if (s != null) _settings = s;
                }
            }
            catch { }
        }

        private void SaveSettings()
        {
            try { File.WriteAllText(_settingsPath, new JavaScriptSerializer().Serialize(_settings)); } catch { }
        }

        private void LoadConfigs()
        {
            _configs.Clear();
            try
            {
                if (File.Exists(_configPath))
                {
                    var list = new JavaScriptSerializer().Deserialize<List<DeviceConfig>>(File.ReadAllText(_configPath));
                    if (list != null) _configs.AddRange(list);
                }
            }
            catch { }
        }

        private void SaveConfigs()
        {
            try { File.WriteAllText(_configPath, new JavaScriptSerializer().Serialize(_configs)); } catch { }
        }

        private void RebuildTiles()
        {
            _grid.SuspendLayout();
            foreach (var t in _tiles) { _grid.Controls.Remove(t); t.Dispose(); }
            _tiles.Clear();
            foreach (var cfg in _configs) AddTileForConfig(cfg);
            _grid.ResumeLayout();
            RefreshTagFilterChoices();
            ApplyFilter();
            UpdateCounts();
        }

        private void AddTileForConfig(DeviceConfig cfg)
        {
            var tile = new DeviceTile(cfg, _slSize.Value, _slSmallQ.Value, _togShowStat.Checked);
            tile.RefreshTitle();
            tile.IsViewOnly = () => _togViewOnly.Checked;
            tile.IsClickToZoom = () => _togClickZoom.Checked;
            tile.SyncPointer += OnSyncPointer;
            tile.SyncKeyTap += OnSyncKeyTap;
            tile.TileFocused += t => _lastFocusedTile = t;
            tile.Client.ClipboardReceived += txt => OnRemoteClipboard(tile.Client, txt);
            tile.NavClicked += OnNavClicked;
            tile.ZoomClicked += OnZoomClicked;
            tile.EditClicked += OnEditClicked;
            tile.RemoveClicked += OnRemoveClicked;
            tile.SelectionOrStatusChanged += UpdateCounts;
            _tiles.Add(tile);
            _grid.Controls.Add(tile);
        }

        private void OnZoomClicked(DeviceTile tile)
        {
            ZoomForm existing;
            if (_zoomForms.TryGetValue(tile.Config.Id, out existing) && !existing.IsDisposed) { existing.Focus(); return; }
            var zf = new ZoomForm(tile.Client, _slLargeQ.Value, () =>
            {
                _zoomForms.Remove(tile.Config.Id);
                if (!tile.IsDisposed) tile.Client.SetQuality(_slSmallQ.Value);
            }, () => { try { if (Clipboard.ContainsText()) MarkPastedEcho(Clipboard.GetText()); } catch { } });
            _zoomForms[tile.Config.Id] = zf;
            zf.Show(this);
        }

        private void OnEditClicked(DeviceTile tile)
        {
            var cfg = tile.Config;
            using (var f = new Form { Text = "Sửa thiết bị", Width = 320, Height = 250, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, MaximizeBox = false, MinimizeBox = false, BackColor = Theme.Surface, ForeColor = Theme.Text })
            {
                var l1 = new Label { Text = "Tên:", Left = 12, Top = 14, Width = 72 };
                var tName = new TextBox { Left = 88, Top = 11, Width = 200, Text = cfg.Name, BackColor = Theme.Card, ForeColor = Theme.Text };
                var l2 = new Label { Text = "Nhãn/Nhóm:", Left = 12, Top = 46, Width = 72 };
                var tTag = new TextBox { Left = 88, Top = 43, Width = 200, Text = cfg.Tag ?? "", BackColor = Theme.Card, ForeColor = Theme.Text };
                var l3 = new Label { Text = "IP Wi-Fi:", Left = 12, Top = 78, Width = 72 };
                var tHost = new TextBox { Left = 88, Top = 75, Width = 200, Text = cfg.Host ?? "", BackColor = Theme.Card, ForeColor = Theme.Text };
                var l4 = new Label { Text = "Cổng:", Left = 12, Top = 110, Width = 72 };
                var tPort = new TextBox { Left = 88, Top = 107, Width = 200, Text = cfg.Port.ToString(), BackColor = Theme.Card, ForeColor = Theme.Text };
                var l5 = new Label { Text = "Mật khẩu:", Left = 12, Top = 142, Width = 72 };
                var tPass = new TextBox { Left = 88, Top = 139, Width = 200, Text = cfg.Password ?? "", BackColor = Theme.Card, ForeColor = Theme.Text };
                var ok = new Button { Text = "Lưu", DialogResult = DialogResult.OK, Left = 132, Top = 174, Width = 75, BackColor = Theme.Mint, ForeColor = Theme.MintText, FlatStyle = FlatStyle.Flat };
                var cancel = new Button { Text = "Huỷ", DialogResult = DialogResult.Cancel, Left = 213, Top = 174, Width = 75, BackColor = Theme.Card, ForeColor = Theme.Text, FlatStyle = FlatStyle.Flat };
                f.Controls.AddRange(new Control[] { l1, tName, l2, tTag, l3, tHost, l4, tPort, l5, tPass, ok, cancel });
                f.AcceptButton = ok; f.CancelButton = cancel;
                if (f.ShowDialog(this) == DialogResult.OK)
                {
                    cfg.Name = string.IsNullOrWhiteSpace(tName.Text) ? cfg.Name : tName.Text.Trim();
                    cfg.Tag = tTag.Text.Trim();
                    cfg.Host = tHost.Text.Trim();
                    int p; if (int.TryParse(tPort.Text, out p)) cfg.Port = p;
                    cfg.Password = tPass.Text;
                    SaveConfigs();
                    tile.RefreshTitle();
                    RefreshTagFilterChoices();
                    ApplyFilter();
                    ShowToast("Đã lưu thông tin " + cfg.Name);
                }
            }
        }

        private void OnSyncPointer(DeviceTile src, double fx, double fy, int mask, bool coalesce)
        {
            if (!_syncOn || !src.IsSelected) return;
            for (int i = 0; i < _tiles.Count; i++)
            {
                var o = _tiles[i];
                if (o == src || !o.Visible || !o.IsSelected || !o.Client.IsConnected) continue;
                int fw = o.Client.FbWidth, fh = o.Client.FbHeight;
                if (fw <= 0 || fh <= 0) continue;
                o.Client.SendPointer(mask, (int)Math.Round(fx * (fw - 1)), (int)Math.Round(fy * (fh - 1)), coalesce);
            }
        }

        private void OnSyncKeyTap(DeviceTile src, uint keysym)
        {
            if (!_syncOn || !src.IsSelected) return;
            for (int i = 0; i < _tiles.Count; i++)
            {
                var o = _tiles[i];
                if (o == src || !o.Visible || !o.IsSelected || !o.Client.IsConnected) continue;
                o.Client.SendKeyTap(keysym);
            }
        }

        private void OnRemoteClipboard(VncClient src, string text)
        {
            if (IsDisposed || !IsHandleCreated || string.IsNullOrEmpty(text)) return;
            // Ignore initial clipboard dump right after connect/reconnect (600ms)
            if (unchecked(Environment.TickCount - src.ConnectedTick) < 600) return;
            // Ignore ONLY exact echo of text we just pasted from PC -> iPhone
            if ((int)(_suppressEchoUntilTick - Environment.TickCount) > 0)
            {
                string norm = text.Replace("\r\n", "\n").Replace('\r', '\n');
                lock (_lastPastedTexts)
                {
                    if (_lastPastedTexts.Contains(norm)) return;
                }
            }
            try
            {
                BeginInvoke((Action)(() =>
                {
                    try
                    {
                        Clipboard.SetDataObject(text, true, 10, 40);
                        ShowToast("Đã copy từ " + src.Config.Name + " → PC (" + text.Length + " ký tự)");
                    }
                    catch { }
                }));
            }
            catch { }
        }

        private void OnNavClicked(DeviceTile src, string cmd)
        {
            if (_syncOn && src.IsSelected)
            {
                foreach (var o in _tiles) if (o.Visible && o.IsSelected && o.Client.IsConnected) o.Client.SendNavCommand(cmd);
            }
            else if (src.Client.IsConnected) src.Client.SendNavCommand(cmd);
        }

        private void OnRemoveClicked(DeviceTile tile)
        {
            ZoomForm zf;
            if (_zoomForms.TryGetValue(tile.Config.Id, out zf) && !zf.IsDisposed) zf.Close();
            _configs.RemoveAll(c => c.Id == tile.Config.Id);
            SaveConfigs();
            _tiles.Remove(tile);
            _grid.Controls.Remove(tile);
            tile.Dispose();
            RefreshTagFilterChoices();
            UpdateCounts();
        }

        private void RemoveOfflineDevices()
        {
            var toRemove = _tiles.FindAll(t => !t.Client.IsConnected);
            foreach (var t in toRemove) OnRemoveClicked(t);
            ShowToast("Đã xoá " + toRemove.Count + " máy offline");
        }

        private void RunHardwareOnSelected(string action, string toastMsg)
        {
            int n = 0;
            foreach (var t in _tiles) if (t.Visible && t.IsSelected && t.Client.IsConnected) { t.Client.SendHardwareAction(action); n++; }
            ShowToast(toastMsg + " (" + n + " máy)");
        }

        private void PasteClipboardToSelected()
        {
            string txt = "";
            try { if (Clipboard.ContainsText()) txt = Clipboard.GetText(); } catch { }
            if (string.IsNullOrEmpty(txt)) { ShowToast("Clipboard đang trống"); return; }

            var targets = new List<DeviceTile>();
            for (int i = 0; i < _tiles.Count; i++)
            {
                var t = _tiles[i];
                if (t.Visible && t.IsSelected && t.Client.IsConnected) targets.Add(t);
            }
            if (targets.Count == 0) { ShowToast("Chưa chọn máy nào để dán"); return; }

            // Split into non-empty lines (handles Excel/Sheets trailing \r\n cleanly)
            var rawLines = txt.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var lines = new List<string>();
            for (int i = 0; i < rawLines.Length; i++)
            {
                string line = rawLines[i].Trim();
                if (line.Length > 0) lines.Add(line);
            }
            if (lines.Count == 0) { ShowToast("Clipboard không có nội dung"); return; }

            // Suppress ONLY exact echo of lines we are about to paste
            MarkPastedEcho(lines.ToArray());

            // Multi-line + multiple selected devices -> distribute 1 line per device in order (like iOSView)
            if (lines.Count > 1 && targets.Count > 1)
            {
                int count = Math.Min(lines.Count, targets.Count);
                for (int i = 0; i < count; i++)
                    targets[i].Client.SendText(lines[i], false);

                if (lines.Count < targets.Count)
                    ShowToast("Đã dán " + count + " dòng vào " + count + "/" + targets.Count + " máy đầu");
                else if (lines.Count > targets.Count)
                    ShowToast("Đã dán " + count + " dòng vào " + count + " máy (dư " + (lines.Count - count) + " dòng)");
                else
                    ShowToast("Đã dán theo thứ tự " + count + " dòng → " + count + " máy");
            }
            else
            {
                // Single line (e.g. 1 Excel cell) or single target -> paste directly
                string toSend = lines.Count == 1 ? lines[0] : txt;
                for (int i = 0; i < targets.Count; i++)
                    targets[i].Client.SendText(toSend, false);
                ShowToast("Đã dán chữ tới " + targets.Count + " máy");
            }
        }

        private void ScreenshotSelected()
        {
            string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "screenshots");
            Directory.CreateDirectory(dir);
            string ts = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            int ok = 0;
            foreach (var t in _tiles)
            {
                if (!t.Visible || !t.IsSelected || !t.Client.IsConnected) continue;
                string safe = t.Config.Name;
                foreach (char c in Path.GetInvalidFileNameChars()) safe = safe.Replace(c, '_');
                if (t.Client.SaveScreenshot(Path.Combine(dir, safe + "_" + ts + ".png"))) ok++;
            }
            ShowToast("Đã chụp " + ok + " ảnh vào screenshots/");
        }

        private void SendInputText()
        {
            string txt = _txtInput.Text;
            if (string.IsNullOrEmpty(txt)) return;
            _txtInput.Text = "";
            MarkPastedEcho(txt);
            int n = 0;
            foreach (var t in _tiles) if (t.Visible && t.IsSelected && t.Client.IsConnected) { t.Client.SendText(txt, true); n++; }
            ShowToast("Đã gửi văn bản tới " + n + " máy");
        }

        private void AssignTagToSelected()
        {
            using (var f = new Form { Text = "Gán nhãn cho máy đã chọn", Width = 290, Height = 130, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, MaximizeBox = false, MinimizeBox = false, BackColor = Theme.Surface, ForeColor = Theme.Text })
            {
                var l = new Label { Text = "Tên nhãn (để trống = xoá nhãn):", Left = 12, Top = 12, Width = 250 };
                var tb = new TextBox { Left = 12, Top = 34, Width = 250, BackColor = Theme.Card, ForeColor = Theme.Text };
                var ok = new Button { Text = "Áp dụng", DialogResult = DialogResult.OK, Left = 110, Top = 64, Width = 74, BackColor = Theme.Mint, ForeColor = Theme.MintText, FlatStyle = FlatStyle.Flat };
                var cancel = new Button { Text = "Huỷ", DialogResult = DialogResult.Cancel, Left = 188, Top = 64, Width = 74, BackColor = Theme.Card, ForeColor = Theme.Text, FlatStyle = FlatStyle.Flat };
                f.Controls.AddRange(new Control[] { l, tb, ok, cancel });
                f.AcceptButton = ok; f.CancelButton = cancel;
                if (f.ShowDialog(this) == DialogResult.OK)
                {
                    string tag = tb.Text.Trim();
                    int n = 0;
                    foreach (var t in _tiles) if (t.Visible && t.IsSelected) { t.Config.Tag = tag; t.RefreshTitle(); n++; }
                    SaveConfigs();
                    RefreshTagFilterChoices();
                    ApplyFilter();
                    ShowToast("Đã gán nhãn cho " + n + " máy");
                }
            }
        }

        private void RefreshTagFilterChoices()
        {
            string cur = _activeTag;
            var tags = new List<string> { "Tất cả nhãn" };
            foreach (var c in _configs) if (!string.IsNullOrEmpty(c.Tag) && !tags.Contains(c.Tag)) tags.Add(c.Tag);
            _cbTagFilter.Items.Clear();
            foreach (var t in tags) _cbTagFilter.Items.Add(t);
            int idx = string.IsNullOrEmpty(cur) ? 0 : tags.IndexOf(cur);
            _cbTagFilter.SelectedIndex = idx >= 0 ? idx : 0;
        }

        private void ApplyFilter()
        {
            _grid.SuspendLayout();
            foreach (var t in _tiles)
            {
                string tr = t.Client.ActiveTransport ?? t.Config.Type;
                bool okFilter = _activeFilter == "all"
                    || (_activeFilter == "usb" && tr == "usb")
                    || (_activeFilter == "wifi" && tr == "wifi")
                    || (_activeFilter == "offline" && !t.Client.IsConnected);
                bool okTag = string.IsNullOrEmpty(_activeTag) || string.Equals(t.Config.Tag, _activeTag, StringComparison.OrdinalIgnoreCase);
                bool okSearch = string.IsNullOrEmpty(_searchQuery)
                    || (t.Config.Name != null && t.Config.Name.ToLowerInvariant().Contains(_searchQuery))
                    || (t.Config.Host != null && t.Config.Host.ToLowerInvariant().Contains(_searchQuery))
                    || (t.Config.Tag != null && t.Config.Tag.ToLowerInvariant().Contains(_searchQuery));
                t.Visible = okFilter && okTag && okSearch;
            }
            _grid.ResumeLayout();
            UpdateCounts();
        }

        private int VisibleTileCount()
        {
            int n = 0;
            foreach (var t in _tiles) if (t.Visible) n++;
            return n;
        }

        private void SetAllSelected(bool sel)
        {
            foreach (var t in _tiles) if (t.Visible) t.IsSelected = sel;
            UpdateCounts();
        }

        private void UpdateCounts()
        {
            int total = _tiles.Count, on = 0, sel = 0, usb = 0, wifi = 0, off = 0;
            foreach (var t in _tiles)
            {
                string tr = t.Client.ActiveTransport ?? t.Config.Type;
                if (tr == "usb") usb++; else wifi++;
                if (t.Client.IsConnected) on++; else off++;
                if (t.Visible && t.IsSelected) sel++;
            }
            _lblTopOnline.Text = "● " + on + "/" + total;
            _lblSelectedCount.Text = "Đã chọn " + sel + "/" + total;
            _lblFooterLeft.Text = "●  Kết nối ổn định   |   " + on + "/" + total + " trực tuyến";
            _fltAll.Text = "Tất cả " + total; _fltAll.Invalidate();
            _fltUsb.Text = "USB " + usb; _fltUsb.Invalidate();
            _fltWifi.Text = "Wi-Fi " + wifi; _fltWifi.Invalidate();
            _fltOff.Text = "Mất KN " + off; _fltOff.Invalidate();
            if (_sidebar.Visible && _tabConn.Visible) RefreshConnListView();
        }

        private void RefreshConnListView()
        {
            _lvDevices.BeginUpdate();
            _lvDevices.Items.Clear();
            foreach (var t in _tiles)
            {
                var item = new ListViewItem(t.Config.Name);
                item.SubItems.Add((t.Client.ActiveTransport ?? t.Config.Type).ToUpper());
                item.SubItems.Add(t.Config.Host ?? "");
                item.SubItems.Add(t.Client.IsConnected ? "OK" : "OFF");
                _lvDevices.Items.Add(item);
            }
            _lvDevices.EndUpdate();
        }

        private void OnStatTick(object sender, EventArgs e)
        {
            long totalKB = 0;
            for (int i = 0; i < _tiles.Count; i++)
            {
                _tiles[i].UpdateStatsTick();
                totalKB += _tiles[i].LastKBps;
            }
            _lblFooterRight.Text = totalKB >= 1024
                ? "↓ " + (totalKB / 1024.0).ToString("0.0") + " MB/s"
                : "↓ " + totalKB + " KB/s";
        }

        private void SetUsbScanning(bool busy)
        {
            _btnScanUsb.Enabled = !busy;
            _btnScanUsb.Text = busy ? "Đang quét..." : "🔌 Quét USB";
            _btnScanUsb.Invalidate();
            if (_btnTopScanUsb != null) { _btnTopScanUsb.Enabled = !busy; _btnTopScanUsb.Text = busy ? "Đang quét..." : "Quét USB"; _btnTopScanUsb.Invalidate(); }
        }

        private void ScanUsbAsync()
        {
            SetUsbScanning(true);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var found = Usbmux.ListDevices();
                    BeginInvoke((Action)(() =>
                    {
                        int added = 0;
                        foreach (var u in found)
                        {
                            if (_configs.Exists(c => c.Udid == u.Udid)) continue;
                            var cfg = new DeviceConfig
                            {
                                Id = "usb-" + u.Udid,
                                Type = "usb",
                                Udid = u.Udid,
                                Name = "iPhone " + (_configs.Count + 1).ToString("D2"),
                                Host = "USB:" + u.Udid.Substring(Math.Max(0, u.Udid.Length - 6)),
                                Port = 5901
                            };
                            _configs.Add(cfg);
                            AddTileForConfig(cfg);
                            added++;
                        }
                        if (added > 0) SaveConfigs();
                        RefreshTagFilterChoices();
                        ApplyFilter();
                        ShowToast("USB: thấy " + found.Count + " máy, thêm mới " + added);
                        SetUsbScanning(false);
                    }));
                }
                catch (Exception ex)
                {
                    BeginInvoke((Action)(() =>
                    {
                        ShowToast(ex.Message == "USBMUX_OFFLINE" ? "Apple Mobile Device Service đang tắt" : "Lỗi USB: " + ex.Message);
                        SetUsbScanning(false);
                    }));
                }
            });
        }

        private static Dictionary<string, string> ReadArpTable()
        {
            var map = new Dictionary<string, string>();
            try
            {
                var psi = new ProcessStartInfo("arp", "-a") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
                using (var p = Process.Start(psi))
                {
                    string txt = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(2000);
                    foreach (Match m in Regex.Matches(txt, @"(\d+\.\d+\.\d+\.\d+)\s+([0-9a-fA-F]{2}(?:-[0-9a-fA-F]{2}){5})"))
                        map[m.Groups[1].Value] = m.Groups[2].Value.Replace('-', ':').ToLowerInvariant();
                }
            }
            catch { }
            return map;
        }

        private void SetWifiScanning(bool busy)
        {
            _btnScanWifi.Enabled = !busy;
            _btnScanWifi.Text = busy ? "Đang quét..." : "🔍 Quét Wi-Fi";
            _btnScanWifi.Invalidate();
            if (_btnTopScanWifi != null) { _btnTopScanWifi.Enabled = !busy; _btnTopScanWifi.Text = busy ? "Đang quét..." : "Quét Wi-Fi"; _btnTopScanWifi.Invalidate(); }
        }

        private void ScanWifiAsync()
        {
            SetWifiScanning(true);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var found = new List<string>();
                var lockObj = new object();
                var prefixes = new List<string>();
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    string n = ni.Name.ToLowerInvariant();
                    if (n.Contains("vmware") || n.Contains("virtual") || n.Contains("vbox") || n.Contains("wsl") || n.Contains("loopback")) continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        string ip = ua.Address.ToString();
                        if (ip.StartsWith("127.")) continue;
                        string pref = ip.Substring(0, ip.LastIndexOf('.'));
                        if (!prefixes.Contains(pref)) prefixes.Add(pref);
                    }
                }

                var jobs = new List<string>();
                foreach (var pref in prefixes)
                    for (int i = 1; i < 255; i++) jobs.Add(pref + "." + i);

                int idx = -1;
                var done = new CountdownEvent(Math.Min(64, Math.Max(1, jobs.Count)));
                for (int w = 0; w < done.InitialCount; w++)
                {
                    ThreadPool.QueueUserWorkItem(__ =>
                    {
                        try
                        {
                            for (;;)
                            {
                                int k = Interlocked.Increment(ref idx);
                                if (k >= jobs.Count) break;
                                string host = jobs[k];
                                if (ProbeVnc(host, 5901)) { lock (lockObj) found.Add(host); }
                            }
                        }
                        finally { done.Signal(); }
                    });
                }
                done.Wait(8000);

                var arp = ReadArpTable();
                var usbTiles = new List<DeviceTile>();
                Invoke((Action)(() => { foreach (var t in _tiles) if (!string.IsNullOrEmpty(t.Config.Udid)) usbTiles.Add(t); }));
                foreach (var t in usbTiles)
                    if (string.IsNullOrEmpty(t.Config.WifiMac)) t.Config.WifiMac = Usbmux.GetWifiMac(t.Config.Udid);

                var mergedList = new List<KeyValuePair<DeviceConfig, string>>();
                var trulyNew = new List<string>();
                var claimedTiles = new HashSet<DeviceTile>();
                foreach (var t in usbTiles)
                    if (!string.IsNullOrEmpty(t.Config.Host) && !t.Config.Host.StartsWith("USB:")) claimedTiles.Add(t);

                found.Sort((a, b) =>
                {
                    var pa = IPAddress.Parse(a).GetAddressBytes();
                    var pb = IPAddress.Parse(b).GetAddressBytes();
                    uint va = ((uint)pa[0] << 24) | ((uint)pa[1] << 16) | ((uint)pa[2] << 8) | pa[3];
                    uint vb = ((uint)pb[0] << 24) | ((uint)pb[1] << 16) | ((uint)pb[2] << 8) | pb[3];
                    return va.CompareTo(vb);
                });

                foreach (var host in found)
                {
                    bool already = false;
                    Invoke((Action)(() => { already = _configs.Exists(c => c.Host == host && c.Port == 5901); }));
                    if (already) continue;

                    DeviceTile match = null;
                    string mac;
                    if (arp.TryGetValue(host, out mac))
                    {
                        foreach (var t in usbTiles)
                        {
                            if (claimedTiles.Contains(t)) continue;
                            if (!string.IsNullOrEmpty(t.Config.WifiMac) && t.Config.WifiMac == mac) { match = t; break; }
                        }
                    }

                    if (match == null && usbTiles.Count > 0)
                    {
                        int fw;
                        byte[] strip = VncClient.GrabTopStrip(host, 5901, 32, out fw);
                        if (strip != null)
                        {
                            double best = 999.0, secondBest = 999.0;
                            DeviceTile bestTile = null;
                            foreach (var t in usbTiles)
                            {
                                if (claimedTiles.Contains(t) || !t.Client.IsConnected) continue;
                                double diff = t.Client.CompareTopStrip(strip, fw, 32);
                                if (diff < best) { secondBest = best; best = diff; bestTile = t; }
                                else if (diff < secondBest) { secondBest = diff; }
                            }
                            if (bestTile != null && best < 4.0 && (secondBest - best) > 2.0) match = bestTile;
                        }
                    }

                    if (match != null) { claimedTiles.Add(match); mergedList.Add(new KeyValuePair<DeviceConfig, string>(match.Config, host)); }
                    else trulyNew.Add(host);
                }

                BeginInvoke((Action)(() =>
                {
                    int merged = 0, added = 0;
                    foreach (var kv in mergedList) { kv.Key.Host = kv.Value; merged++; }
                    foreach (var host in trulyNew)
                    {
                        if (_configs.Exists(c => c.Host == host && c.Port == 5901)) continue;
                        string last = host.Substring(host.LastIndexOf('.') + 1);
                        var cfg = new DeviceConfig { Id = "wifi-" + host, Type = "wifi", Name = "iPhone " + (_configs.Count + 1).ToString("D2"), Host = host, Port = 5901 };
                        _configs.Add(cfg);
                        AddTileForConfig(cfg);
                        added++;
                    }
                    if (merged > 0 || added > 0) SaveConfigs();
                    RefreshTagFilterChoices();
                    ApplyFilter();
                    ShowToast("Wi-Fi: thấy " + found.Count + ", gộp USB " + merged + ", thêm mới " + added);
                    SetWifiScanning(false);
                }));
            });
        }

        private static bool ProbeVnc(string host, int port)
        {
            try
            {
                using (var c = new TcpClient())
                {
                    var ar = c.BeginConnect(host, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(500, false)) return false;
                    c.EndConnect(ar);
                    var ns = c.GetStream();
                    ns.ReadTimeout = 500;
                    byte[] b = new byte[4];
                    int n = ns.Read(b, 0, 4);
                    return n == 4 && b[0] == 'R' && b[1] == 'F' && b[2] == 'B' && b[3] == ' ';
                }
            }
            catch { return false; }
        }

        private void AddManualDialog()
        {
            using (var f = new Form { Text = "Thêm máy Wi-Fi", Width = 310, Height = 215, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, MaximizeBox = false, MinimizeBox = false, BackColor = Theme.Surface, ForeColor = Theme.Text })
            {
                var l1 = new Label { Text = "Tên:", Left = 12, Top = 14, Width = 65 };
                var tName = new TextBox { Left = 82, Top = 11, Width = 195, Text = "iPhone " + (_configs.Count + 1).ToString("D2"), BackColor = Theme.Card, ForeColor = Theme.Text };
                var l2 = new Label { Text = "IP:", Left = 12, Top = 46, Width = 65 };
                var tHost = new TextBox { Left = 82, Top = 43, Width = 195, Text = "192.168.1.", BackColor = Theme.Card, ForeColor = Theme.Text };
                var l3 = new Label { Text = "Cổng:", Left = 12, Top = 78, Width = 65 };
                var tPort = new TextBox { Left = 82, Top = 75, Width = 195, Text = "5901", BackColor = Theme.Card, ForeColor = Theme.Text };
                var l4 = new Label { Text = "Mật khẩu:", Left = 12, Top = 110, Width = 65 };
                var tPass = new TextBox { Left = 82, Top = 107, Width = 195, BackColor = Theme.Card, ForeColor = Theme.Text };
                var ok = new Button { Text = "Thêm", DialogResult = DialogResult.OK, Left = 120, Top = 140, Width = 75, BackColor = Theme.Mint, ForeColor = Theme.MintText, FlatStyle = FlatStyle.Flat };
                var cancel = new Button { Text = "Huỷ", DialogResult = DialogResult.Cancel, Left = 202, Top = 140, Width = 75, BackColor = Theme.Card, ForeColor = Theme.Text, FlatStyle = FlatStyle.Flat };
                f.Controls.AddRange(new Control[] { l1, tName, l2, tHost, l3, tPort, l4, tPass, ok, cancel });
                f.AcceptButton = ok; f.CancelButton = cancel;
                if (f.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(tHost.Text))
                {
                    string h = tHost.Text.Trim();
                    int p; if (!int.TryParse(tPort.Text, out p)) p = 5901;
                    if (_configs.Exists(c => c.Host == h && c.Port == p)) { ShowToast("IP này đã tồn tại"); return; }
                    var cfg = new DeviceConfig { Id = "wifi-" + h, Type = "wifi", Name = tName.Text.Trim(), Host = h, Port = p, Password = tPass.Text };
                    _configs.Add(cfg);
                    SaveConfigs();
                    AddTileForConfig(cfg);
                    ApplyFilter();
                    ShowToast("Đã thêm " + cfg.Name);
                }
            }
        }

        private void AddAirPlayTile()
        {
            int slot = _nextAirPlaySlot++;
            var tile = new AirPlayTile(slot, _slSize.Value);
            tile.CloseClicked += t =>
            {
                _airPlayTiles.Remove(t);
                _grid.Controls.Remove(t);
                t.Dispose();
                if (_airPlayTiles.Count == 0) _nextAirPlaySlot = 1;
                ShowToast("Đã đóng " + t.ReceiverName);
            };
            _airPlayTiles.Add(tile);
            _grid.Controls.Add(tile);
            _grid.ScrollControlIntoView(tile);
            ShowToast("Đã thêm " + tile.ReceiverName + " (" + _airPlayTiles.Count + " ô AirPlay)");
        }

        private void CloseAllAirPlayTiles()
        {
            int n = _airPlayTiles.Count;
            foreach (var t in new List<AirPlayTile>(_airPlayTiles))
            {
                _grid.Controls.Remove(t);
                t.Dispose();
            }
            _airPlayTiles.Clear();
            _nextAirPlaySlot = 1;
            ShowToast("Đã đóng " + n + " ô AirPlay");
        }

        private void CheckForUpdatesAsync(bool silent)
        {
            string repo = (_settings.GithubRepo ?? "").Trim();
            string token = (_settings.GithubToken ?? "").Trim();
            if (string.IsNullOrEmpty(repo))
            {
                if (!silent)
                {
                    _lblUpdateStatus.Text = "Chưa nhập GitHub Repo (vd: tenban/DucConView)";
                    ShowToast("Hãy nhập GitHub Repo trong mục Cài đặt");
                }
                return;
            }
            if (!silent)
            {
                _btnCheckUpdate.Enabled = false;
                _btnCheckUpdate.Text = "Đang kiểm tra...";
                _lblUpdateStatus.Text = "Đang kết nối GitHub...";
            }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var info = Updater.CheckLatest(repo, token);
                    BeginInvoke((Action)(() =>
                    {
                        _btnCheckUpdate.Enabled = true;
                        _btnCheckUpdate.Text = "🔄  Kiểm tra cập nhật";
                        if (info.IsNewer)
                        {
                            _pendingRelease = info;
                            _btnTopUpdate.Text = "⬆ " + info.TagName;
                            _btnTopUpdate.FillColor = Theme.Mint;
                            _btnTopUpdate.HoverColor = Theme.MintDark;
                            _btnTopUpdate.ForeColor = Theme.MintText;
                            _btnTopUpdate.BorderColor = Theme.Mint;
                            _btnTopUpdate.Invalidate();
                            _lblUpdateStatus.ForeColor = Theme.Mint;
                            _lblUpdateStatus.Text = "Có bản mới " + info.TagName + " (hiện tại v" + Updater.CurrentVersion + ")";
                            if (silent) ShowToast("Có bản cập nhật mới " + info.TagName + "!");
                            else PromptAndApplyUpdate(info);
                        }
                        else
                        {
                            _lblUpdateStatus.ForeColor = Theme.Muted;
                            _lblUpdateStatus.Text = "Đang dùng bản mới nhất (v" + Updater.CurrentVersion + ")";
                            if (!silent) ShowToast("Bạn đang dùng bản mới nhất (v" + Updater.CurrentVersion + ")");
                        }
                    }));
                }
                catch (Exception ex)
                {
                    BeginInvoke((Action)(() =>
                    {
                        _btnCheckUpdate.Enabled = true;
                        _btnCheckUpdate.Text = "🔄  Kiểm tra cập nhật";
                        if (!silent)
                        {
                            _lblUpdateStatus.ForeColor = Theme.Warn;
                            _lblUpdateStatus.Text = ex.Message;
                            ShowToast("Lỗi kiểm tra cập nhật");
                        }
                    }));
                }
            });
        }

        private void PromptAndApplyUpdate(ReleaseInfo info)
        {
            string msg = "Đã có phiên bản mới " + info.TagName + " (hiện tại: v" + Updater.CurrentVersion + ").\n\n";
            if (!string.IsNullOrEmpty(info.Notes))
                msg += "Nội dung cập nhật:\n" + (info.Notes.Length > 300 ? info.Notes.Substring(0, 300) + "..." : info.Notes) + "\n\n";
            msg += "Bạn có muốn tải và tự động cập nhật ngay không?\n(Danh sách máy & cài đặt sẽ được giữ nguyên)";
            if (MessageBox.Show(this, msg, "Cập nhật DucConView", MessageBoxButtons.YesNo, MessageBoxIcon.Information) != DialogResult.Yes)
                return;

            _btnCheckUpdate.Enabled = false;
            _btnTopUpdate.Enabled = false;
            _lblUpdateStatus.ForeColor = Theme.Mint;
            _lblUpdateStatus.Text = "Đang tải bản " + info.TagName + "...";
            ShowToast("Đang tải bản cập nhật " + info.TagName + "...");

            string token = (_settings.GithubToken ?? "").Trim();
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    Updater.DownloadAndApply(info, token, pct =>
                    {
                        try { BeginInvoke((Action)(() => { _lblUpdateStatus.Text = "Đang tải " + info.TagName + "... " + pct + "%"; })); } catch { }
                    });
                    BeginInvoke((Action)(() =>
                    {
                        _lblUpdateStatus.Text = "Đang khởi động lại bản mới...";
                        Close(); // exits cleanly so _ducconview_update.bat swaps exe & relaunches
                    }));
                }
                catch (Exception ex)
                {
                    BeginInvoke((Action)(() =>
                    {
                        _btnCheckUpdate.Enabled = true;
                        _btnTopUpdate.Enabled = true;
                        _lblUpdateStatus.ForeColor = Theme.Warn;
                        _lblUpdateStatus.Text = "Lỗi tải cập nhật: " + ex.Message;
                        MessageBox.Show(this, "Không thể cập nhật:\n" + ex.Message, "Lỗi cập nhật", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }));
                }
            });
        }

        private static int Clamp(int v, int min, int max) { return v < min ? min : (v > max ? max : v); }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            Application.RemoveMessageFilter(this);
            if (_marquee != null && !_marquee.IsDisposed) _marquee.Close();
            _paintTimer.Stop();
            _statTimer.Stop();
            _saveSettingsTimer.Stop();
            SaveSettings();
            timeEndPeriod(1);
            CloseAllAirPlayTiles();
            foreach (var zf in new List<ZoomForm>(_zoomForms.Values)) if (!zf.IsDisposed) zf.Close();
            foreach (var t in _tiles) t.Dispose();
            _tiles.Clear();
            base.OnFormClosing(e);
        }
    }
}
