using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading;
using System.Windows.Forms;

namespace DucConView
{
    internal class ScreenCanvas : Control
    {
        public VncClient Client;
        public bool DimOverlay;
        public bool ShowOverlayStat;
        public bool HighQualityScale;
        public string StatText = "";

        private static readonly Font FontMsg = new Font("Segoe UI", 8.5f, FontStyle.Bold);
        private static readonly Font FontConn = new Font("Segoe UI", 8.5f);
        private static readonly Font FontStat = new Font("Consolas", 7.5f, FontStyle.Bold);
        private static readonly SolidBrush BrushDim = new SolidBrush(Color.FromArgb(110, 10, 14, 20));
        private static readonly SolidBrush BrushWarn = new SolidBrush(Color.FromArgb(245, 200, 90));
        private static readonly SolidBrush BrushStatBg = new SolidBrush(Color.FromArgb(185, 13, 17, 23));
        private static readonly SolidBrush BrushStatFg = new SolidBrush(Theme.Mint);
        private static readonly SolidBrush BrushConn = new SolidBrush(Theme.Muted);
        private static readonly StringFormat SfCenter = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

        public ScreenCanvas()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Opaque, true);
            BackColor = Color.Black;
            TabStop = true;
        }

        protected override void OnPaintBackground(PaintEventArgs pevent) { }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Client != null && Client.FbWidth > 0 && Client.FbHeight > 0)
            {
                bool drew = false;
                IntPtr hdc = e.Graphics.GetHdc();
                try { drew = Client.DrawToHdc(hdc, Width, Height, HighQualityScale); }
                finally { e.Graphics.ReleaseHdc(hdc); }
                if (!drew) { e.Graphics.Clear(Color.Black); return; }

                if (DimOverlay)
                {
                    e.Graphics.FillRectangle(BrushDim, ClientRectangle);
                    e.Graphics.DrawString("Đang nối lại...", FontMsg, BrushWarn, ClientRectangle, SfCenter);
                }

                if (ShowOverlayStat && !string.IsNullOrEmpty(StatText))
                {
                    int h = 18;
                    var r = new Rectangle(6, Height - h - 5, Width - 12, h);
                    e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var p = Theme.RoundRect(r, 9))
                        e.Graphics.FillPath(BrushStatBg, p);
                    e.Graphics.DrawString(StatText, FontStat, BrushStatFg, r, SfCenter);
                }
            }
            else
            {
                e.Graphics.Clear(Color.FromArgb(15, 20, 28));
                e.Graphics.DrawString("Đang kết nối...", FontConn, BrushConn, ClientRectangle, SfCenter);
            }
        }
    }

    internal class TileHeader : Control
    {
        public string Title = "";
        public bool IsSelected;
        public bool IsUsb = true;
        public bool IsOnline;
        private bool _hoverDots;
        public event Action ToggleSelected;
        public event Action MenuClicked;

        private static readonly Font FontTitle = new Font("Segoe UI", 8.8f, FontStyle.Bold);
        private static readonly Font FontBadge = new Font("Segoe UI", 7.2f, FontStyle.Bold);
        private static readonly Font FontDots = new Font("Segoe UI", 10f, FontStyle.Bold);
        private static readonly StringFormat SfCenter = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        private static readonly StringFormat SfLeft = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };

        public TileHeader()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Height = 28;
            BackColor = Theme.Card;
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            bool h = e.X >= Width - 42;
            if (h != _hoverDots) { _hoverDots = h; Invalidate(); }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            if (_hoverDots) { _hoverDots = false; Invalidate(); }
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right) { if (MenuClicked != null) MenuClicked(); return; }
            if (e.Button != MouseButtons.Left) return;
            if (e.X >= Width - 42) { if (MenuClicked != null) MenuClicked(); return; }
            if (e.X <= 26) { if (ToggleSelected != null) ToggleSelected(); return; }
            base.OnMouseDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Theme.Card);

            // Single compact row: Checkbox + USB/Wi-Fi pill + Title + "..."
            var cbRect = new Rectangle(6, 6, 13, 13);
            using (var p = Theme.RoundRect(cbRect, 3))
            {
                if (IsSelected)
                {
                    using (var br = new SolidBrush(Theme.Mint)) g.FillPath(br, p);
                    using (var pen = new Pen(Theme.MintText, 1.7f))
                    {
                        g.DrawLine(pen, cbRect.X + 3, cbRect.Y + 6, cbRect.X + 5, cbRect.Y + 9);
                        g.DrawLine(pen, cbRect.X + 5, cbRect.Y + 9, cbRect.X + 10, cbRect.Y + 4);
                    }
                }
                else
                {
                    using (var pen = new Pen(Theme.Muted, 1.2f)) g.DrawPath(pen, p);
                }
            }

            // Compact USB / Wi-Fi pill inline
            var badgeRect = new Rectangle(24, 5, 34, 15);
            Color badgeBg = IsUsb ? Theme.UsbBlue : Theme.WifiMint;
            Color badgeFg = IsUsb ? Color.White : Theme.MintText;
            using (var p = Theme.RoundRect(badgeRect, 4))
            using (var br = new SolidBrush(badgeBg))
                g.FillPath(br, p);
            using (var br = new SolidBrush(badgeFg))
                g.DrawString(IsUsb ? "USB" : "Wi-Fi", FontBadge, br, badgeRect, SfCenter);

            // Title
            var titleRect = new Rectangle(62, 3, Math.Max(20, Width - 104), 22);
            using (var br = new SolidBrush(IsOnline ? Theme.Text : Theme.Muted))
                g.DrawString(Title, FontTitle, br, titleRect, SfLeft);

            // "..." button shifted inside rounded corner with hover highlight
            var dotsRect = new Rectangle(Width - 38, 4, 30, 20);
            if (_hoverDots)
            {
                using (var p = Theme.RoundRect(dotsRect, 5))
                using (var brH = new SolidBrush(Theme.CardHover))
                    g.FillPath(brH, p);
            }
            using (var br = new SolidBrush(_hoverDots ? Theme.Text : Theme.Muted))
                g.DrawString("•••", FontDots, br, dotsRect, SfCenter);
        }
    }

    public class DeviceTile : Panel
    {
        public VncClient Client { get; private set; }
        public DeviceConfig Config { get { return Client.Config; } }
        private bool _selected = true;
        public bool IsSelected
        {
            get { return _selected; }
            set
            {
                if (_selected != value)
                {
                    _selected = value;
                    _header.IsSelected = value;
                    _header.Invalidate();
                    UpdateBorder();
                    if (SelectionOrStatusChanged != null) SelectionOrStatusChanged();
                }
            }
        }
        public int LastFps { get; private set; }
        public long LastKBps { get; private set; }

        public event Action<DeviceTile, double, double, int, bool> SyncPointer;
        public event Action<DeviceTile, uint> SyncKeyTap;
        public event Action<DeviceTile> TileFocused;
        public event Action<DeviceTile, string> NavClicked;
        public event Action<DeviceTile> ZoomClicked;
        public event Action<DeviceTile> EditClicked;
        public event Action<DeviceTile> RemoveClicked;
        public event Action SelectionOrStatusChanged;

        public Func<bool> IsViewOnly;
        public Func<bool> IsClickToZoom;

        private readonly TileHeader _header;
        private readonly ScreenCanvas _canvas;
        private readonly Panel _nav;
        private readonly ContextMenuStrip _menu;

        private bool _dragging;
        private int _dragMask;
        private bool _isOnline;
        private int _tileWidth = 208;
        private readonly System.Windows.Forms.Timer _offlineGraceTimer;

        public DeviceTile(DeviceConfig cfg, int width, int quality, bool showStat)
        {
            _tileWidth = width;
            Client = new VncClient(cfg);
            Client.SetQuality(quality);

            Padding = new Padding(3);
            Margin = new Padding(5);
            BackColor = Theme.Border;
            SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer, true);

            // Context menu for "..." button
            _menu = new ContextMenuStrip();
            _menu.BackColor = Theme.Surface;
            _menu.ForeColor = Theme.Text;
            _menu.Items.Add("⤢  Phóng to máy này", null, (s, e) => { if (ZoomClicked != null) ZoomClicked(this); });
            _menu.Items.Add("⟳  Kết nối lại", null, (s, e) => Client.ReconnectNow());
            _menu.Items.Add("✎  Sửa tên / nhãn / IP", null, (s, e) => { if (EditClicked != null) EditClicked(this); });
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add("✕  Xoá thiết bị", null, (s, e) => { if (RemoveClicked != null) RemoveClicked(this); });

            // Top header
            _header = new TileHeader { Dock = DockStyle.Top, IsSelected = _selected, IsUsb = cfg.Type == "usb", Title = cfg.Name };
            _header.ToggleSelected += () => IsSelected = !IsSelected;
            _header.MenuClicked += () => _menu.Show(_header, new Point(_header.Width - 130, 22));

            // Bottom 3-button nav bar
            _nav = new Panel { Dock = DockStyle.Bottom, Height = 28, BackColor = Theme.Card };
            var navLine = new Panel { Dock = DockStyle.Top, Height = 1, BackColor = Theme.Border };
            var tbl = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = new Padding(0), BackColor = Theme.Card };
            tbl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
            tbl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.34f));
            tbl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
            tbl.Controls.Add(MakeNavBtn("←", "back"), 0, 0);
            tbl.Controls.Add(MakeNavBtn("○", "home"), 1, 0);
            tbl.Controls.Add(MakeNavBtn("≡", "switcher"), 2, 0);
            _nav.Controls.Add(tbl);
            _nav.Controls.Add(navLine);

            // Screen canvas
            _canvas = new ScreenCanvas { Dock = DockStyle.Fill, Client = Client, ShowOverlayStat = showStat };
            _canvas.MouseDown += OnCanvasMouseDown;
            _canvas.MouseMove += OnCanvasMouseMove;
            _canvas.MouseUp += OnCanvasMouseUp;
            _canvas.MouseCaptureChanged += (s, e) => { if (!_canvas.Capture && _dragging) { _dragging = false; _dragMask = 0; } };
            _canvas.MouseWheel += OnCanvasMouseWheel;
            _canvas.KeyPress += OnCanvasKeyPress;
            _canvas.KeyDown += OnCanvasKeyDown;

            Controls.Add(_canvas);
            Controls.Add(_nav);
            Controls.Add(_header);

            _offlineGraceTimer = new System.Windows.Forms.Timer { Interval = 2500 };
            _offlineGraceTimer.Tick += (s, e) =>
            {
                _offlineGraceTimer.Stop();
                if (!_isOnline && !IsDisposed)
                {
                    _canvas.DimOverlay = true;
                    _canvas.Invalidate();
                    UpdateBorder();
                }
            };

            Client.StatusChanged += OnClientStatusChanged;

            ApplySize(width);
            UpdateBorder();
            Client.Start();
        }

        private Button MakeNavBtn(string text, string cmd)
        {
            var b = new Button
            {
                Text = text,
                Dock = DockStyle.Fill,
                FlatStyle = FlatStyle.Flat,
                ForeColor = Theme.Muted,
                BackColor = Theme.Card,
                Font = new Font("Segoe UI Symbol", 10.5f),
                Cursor = Cursors.Hand,
                TabStop = false,
                Margin = new Padding(0)
            };
            b.FlatAppearance.BorderSize = 0;
            b.FlatAppearance.MouseOverBackColor = Theme.CardHover;
            b.MouseEnter += (s, e) => b.ForeColor = Theme.Text;
            b.MouseLeave += (s, e) => b.ForeColor = Theme.Muted;
            b.Click += (s, e) => { if (NavClicked != null) NavClicked(this, cmd); };
            return b;
        }

        public void RefreshTitle()
        {
            _header.Title = string.IsNullOrEmpty(Config.Tag) ? Config.Name : Config.Name + " · " + Config.Tag;
            _header.Invalidate();
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            if (Width > 10 && Height > 10)
            {
                using (var p = Theme.RoundRect(new Rectangle(0, 0, Width, Height), 12))
                {
                    var old = Region;
                    Region = new Region(p);
                    if (old != null) old.Dispose();
                }
            }
        }

        public void ApplySize(int width)
        {
            _tileWidth = width;
            int fbW = Client.FbWidth > 0 ? Client.FbWidth : 376;
            int fbH = Client.FbHeight > 0 ? Client.FbHeight : 669;
            int innerW = width - 6;
            int screenH = (int)Math.Round(innerW * (double)fbH / fbW);
            var target = new Size(width, screenH + _header.Height + _nav.Height + 6);
            if (Size != target) Size = target;
        }

        public void SetShowStat(bool show)
        {
            _canvas.ShowOverlayStat = show;
            _canvas.Invalidate();
        }

        public void UpdateStatsTick()
        {
            LastFps = Interlocked.Exchange(ref Client.FrameCount, 0);
            LastKBps = Interlocked.Exchange(ref Client.ByteCount, 0) / 1024;
            if (_canvas.ShowOverlayStat)
            {
                _canvas.StatText = LastFps + " fps · " + LastKBps + " KB/s";
                _canvas.Invalidate();
            }
        }

        private void UpdateBorder()
        {
            if (_selected && _isOnline) BackColor = Theme.Mint;
            else if (_selected && !_isOnline) BackColor = Theme.Warn;
            else BackColor = Theme.Border;
        }

        private void OnClientStatusChanged(string text, bool ok)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke((Action)(() =>
                {
                    if (IsDisposed) return;
                    _isOnline = ok;
                    _header.IsOnline = ok;
                    _header.IsUsb = (Client.ActiveTransport ?? Config.Type) == "usb";
                    _header.Invalidate();
                    if (ok)
                    {
                        _offlineGraceTimer.Stop();
                        if (_canvas.DimOverlay) { _canvas.DimOverlay = false; _canvas.Invalidate(); }
                        UpdateBorder();
                        ApplySize(_tileWidth);
                    }
                    else
                    {
                        if (!_offlineGraceTimer.Enabled && Client.FbWidth > 0) _offlineGraceTimer.Start();
                        else if (Client.FbWidth <= 0) UpdateBorder();
                    }
                    if (SelectionOrStatusChanged != null) SelectionOrStatusChanged();
                }));
            }
            catch { }
        }

        public void RepaintIfDirty()
        {
            if (!IsDisposed && Visible && Client.ConsumeDirty()) _canvas.Invalidate();
        }

        private bool ViewOnly() { return IsViewOnly != null && IsViewOnly(); }

        private void MapCoords(Point p, out double fx, out double fy, out int x, out int y)
        {
            int cw = Math.Max(1, _canvas.Width), ch = Math.Max(1, _canvas.Height);
            fx = Math.Min(1.0, Math.Max(0.0, (double)p.X / cw));
            fy = Math.Min(1.0, Math.Max(0.0, (double)p.Y / ch));
            int fw = Client.FbWidth > 0 ? Client.FbWidth : 376;
            int fh = Client.FbHeight > 0 ? Client.FbHeight : 669;
            x = (int)Math.Round(fx * (fw - 1));
            y = (int)Math.Round(fy * (fh - 1));
        }

        private void OnCanvasMouseDown(object sender, MouseEventArgs e)
        {
            _canvas.Focus();
            if (TileFocused != null) TileFocused(this);
            if ((Control.ModifierKeys & Keys.Control) != 0) return;
            if (e.Button == MouseButtons.Left && IsClickToZoom != null && IsClickToZoom())
            {
                if (ZoomClicked != null) ZoomClicked(this);
                return;
            }
            if (ViewOnly()) return;
            int mask = e.Button == MouseButtons.Left ? 1 : (e.Button == MouseButtons.Right ? 4 : (e.Button == MouseButtons.Middle ? 2 : 0));
            if (mask == 0) return;

            double fx, fy; int x, y;
            MapCoords(e.Location, out fx, out fy, out x, out y);
            _dragging = true;
            _dragMask = mask;
            _canvas.Capture = true;

            Client.SendPointer(0, x, y, false);
            Client.SendPointer(mask, x, y, false);
            if (SyncPointer != null)
            {
                SyncPointer(this, fx, fy, 0, false);
                SyncPointer(this, fx, fy, mask, false);
            }
        }

        private void OnCanvasMouseMove(object sender, MouseEventArgs e)
        {
            if (!_dragging || ViewOnly()) return;
            double fx, fy; int x, y;
            MapCoords(e.Location, out fx, out fy, out x, out y);
            Client.SendPointer(_dragMask, x, y, true);
            if (SyncPointer != null) SyncPointer(this, fx, fy, _dragMask, true);
        }

        private void OnCanvasMouseUp(object sender, MouseEventArgs e)
        {
            if (!_dragging) return;
            _dragging = false;
            _canvas.Capture = false;
            double fx, fy; int x, y;
            MapCoords(e.Location, out fx, out fy, out x, out y);
            _dragMask = 0;
            Client.SendPointer(0, x, y, false);
            if (SyncPointer != null) SyncPointer(this, fx, fy, 0, false);
        }

        private void OnCanvasMouseWheel(object sender, MouseEventArgs e)
        {
            if (ViewOnly() || (Control.ModifierKeys & Keys.Control) != 0) return;
            double fx, fy; int x, y;
            MapCoords(e.Location, out fx, out fy, out x, out y);
            int mask = e.Delta > 0 ? 8 : 16;
            Client.SendPointer(mask, x, y, false);
            Client.SendPointer(0, x, y, false);
            if (SyncPointer != null)
            {
                SyncPointer(this, fx, fy, mask, false);
                SyncPointer(this, fx, fy, 0, false);
            }
        }

        private void OnCanvasKeyPress(object sender, KeyPressEventArgs e)
        {
            if (ViewOnly() || char.IsControl(e.KeyChar)) return;
            if ((Control.ModifierKeys & Keys.Control) != 0) return;
            uint code = e.KeyChar;
            uint ks = code < 0x100 ? code : 0x01000000u + code;
            Client.SendKeyTap(ks);
            if (SyncKeyTap != null) SyncKeyTap(this, ks);
        }

        private void OnCanvasKeyDown(object sender, KeyEventArgs e)
        {
            if (ViewOnly()) return;
            // Ctrl+C / Ctrl+V / Ctrl+X / Ctrl+A are handled globally by MainForm.ProcessCmdKey
            if (e.Control && !e.Alt) return;
            uint ks = 0;
            if (e.KeyCode == Keys.Back) ks = 0xff08;
            else if (e.KeyCode == Keys.Delete) ks = 0xffff;
            else if (e.KeyCode == Keys.Enter) ks = 0xff0d;
            else if (e.KeyCode == Keys.Escape) ks = 0xff1b;
            else if (e.KeyCode == Keys.Tab) ks = 0xff09;
            else if (e.KeyCode == Keys.Left) ks = 0xff51;
            else if (e.KeyCode == Keys.Up) ks = 0xff52;
            else if (e.KeyCode == Keys.Right) ks = 0xff53;
            else if (e.KeyCode == Keys.Down) ks = 0xff54;
            if (ks != 0)
            {
                Client.SendKeyTap(ks);
                if (SyncKeyTap != null) SyncKeyTap(this, ks);
                e.Handled = true;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _offlineGraceTimer.Stop();
                _offlineGraceTimer.Dispose();
                _menu.Dispose();
                Client.StatusChanged -= OnClientStatusChanged;
                Client.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
