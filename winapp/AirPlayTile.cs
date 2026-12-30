using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace DucConView
{
    public class AirPlayTile : Panel
    {
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern IntPtr SetParent(IntPtr hWndChild, IntPtr hWndNewParent);
        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
        [DllImport("user32.dll")]
        private static extern bool MoveWindow(IntPtr hWnd, int X, int Y, int nWidth, int nHeight, bool bRepaint);
        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        private const int GWL_STYLE = -16;
        private const int WS_CAPTION = 0x00C00000;
        private const int WS_THICKFRAME = 0x00040000;
        private const int WS_CHILD = 0x40000000;

        // Serialize writing arguments.txt so spawning multiple AirPlay tiles never overwrites another slot's name/MAC
        private static readonly object _spawnLock = new object();

        public int SlotIndex { get; private set; }
        public string ReceiverName { get; private set; }
        public event Action<AirPlayTile> CloseClicked;

        private readonly Panel _header;
        private readonly Panel _host;
        private readonly Label _lblWait;
        private readonly Label _lblHint;
        private readonly ContextMenuStrip _menu;
        private readonly System.Windows.Forms.Timer _watchTimer;

        private Process _proc;
        private IntPtr _childHwnd = IntPtr.Zero;
        private IntPtr _seenHwnd = IntPtr.Zero;
        private int _seenTick;
        private int _origStyle;
        private bool _detached;
        private bool _hoverDots;
        private volatile bool _disposed;
        private int _tileWidth = 220;

        public AirPlayTile(int slotIndex, int width)
        {
            SlotIndex = slotIndex;
            ReceiverName = "DucConView-AP" + slotIndex;
            _tileWidth = width;

            Padding = new Padding(3);
            Margin = new Padding(5);
            BackColor = Color.FromArgb(148, 108, 255);
            SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer, true);

            _menu = new ContextMenuStrip { BackColor = Theme.Surface, ForeColor = Theme.Text };
            _menu.Items.Add("⤢  Tách ra cửa sổ riêng", null, (s, e) => DetachWindow());
            _menu.Items.Add("⟳  Khởi động lại " + ReceiverName, null, (s, e) => RestartEngine());
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add("✕  Đóng ô AirPlay này", null, (s, e) => { if (CloseClicked != null) CloseClicked(this); });

            _header = new Panel { Dock = DockStyle.Top, Height = 28, BackColor = Theme.Card, Cursor = Cursors.Hand };
            _header.Paint += OnHeaderPaint;
            _header.MouseMove += (s, e) =>
            {
                bool h = e.X >= _header.Width - 42;
                if (h != _hoverDots) { _hoverDots = h; _header.Invalidate(); }
            };
            _header.MouseLeave += (s, e) => { if (_hoverDots) { _hoverDots = false; _header.Invalidate(); } };
            _header.MouseDown += (s, e) =>
            {
                if (e.Button == MouseButtons.Right || (e.Button == MouseButtons.Left && e.X >= _header.Width - 42))
                    _menu.Show(_header, new Point(Math.Max(0, _header.Width - 170), _header.Height));
            };

            _lblHint = new Label
            {
                Dock = DockStyle.Bottom,
                Height = 24,
                BackColor = Theme.Card,
                ForeColor = Theme.Muted,
                Font = new Font("Segoe UI", 7.3f),
                TextAlign = ContentAlignment.MiddleCenter,
                Text = "Phản chiếu → " + ReceiverName
            };

            _host = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(15, 20, 28) };
            _host.Resize += (s, e) => ResizeEmbedded();

            _lblWait = new Label
            {
                Dock = DockStyle.Fill,
                ForeColor = Theme.Muted,
                BackColor = Color.FromArgb(15, 20, 28),
                Font = new Font("Segoe UI", 8.4f),
                TextAlign = ContentAlignment.MiddleCenter,
                Text = "Đang khởi tạo...\n" + ReceiverName
            };
            _host.Controls.Add(_lblWait);

            Controls.Add(_host);
            Controls.Add(_lblHint);
            Controls.Add(_header);

            _watchTimer = new System.Windows.Forms.Timer { Interval = 350 };
            _watchTimer.Tick += WatchForVideoWindow;

            ApplySize(width);
            StartEngineAsync();
        }

        private void OnHeaderPaint(object sender, PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Theme.Card);

            var badgeRect = new Rectangle(6, 6, 48, 15);
            using (var p = Theme.RoundRect(badgeRect, 4))
            using (var br = new SolidBrush(Color.FromArgb(138, 92, 246)))
                g.FillPath(br, p);
            var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            using (var fB = new Font("Segoe UI", 7.2f, FontStyle.Bold))
            using (var brW = new SolidBrush(Color.White))
                g.DrawString("AirPlay", fB, brW, badgeRect, sfC);

            var sfL = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            using (var fT = new Font("Segoe UI", 8.5f, FontStyle.Bold))
            using (var brT = new SolidBrush(Theme.Text))
                g.DrawString(ReceiverName, fT, brT, new Rectangle(58, 3, Math.Max(20, _header.Width - 102), 22), sfL);

            var dotsRect = new Rectangle(_header.Width - 38, 4, 30, 20);
            if (_hoverDots)
            {
                using (var p = Theme.RoundRect(dotsRect, 5))
                using (var brH = new SolidBrush(Theme.CardHover))
                    g.FillPath(brH, p);
            }
            using (var fD = new Font("Segoe UI", 10f, FontStyle.Bold))
            using (var brM = new SolidBrush(_hoverDots ? Theme.Text : Theme.Muted))
                g.DrawString("•••", fD, brM, dotsRect, sfC);
            sfC.Dispose();
            sfL.Dispose();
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
            int innerW = width - 6;
            int screenH = (int)Math.Round(innerW * 669.0 / 376.0);
            var target = new Size(width, screenH + _header.Height + _lblHint.Height + 6);
            if (Size != target) Size = target;
            ResizeEmbedded();
        }

        private void ResizeEmbedded()
        {
            if (_childHwnd != IntPtr.Zero && !_detached && _host.IsHandleCreated && IsWindow(_childHwnd))
                MoveWindow(_childHwnd, 0, 0, _host.Width, _host.Height, true);
        }

        // Background-serialized startup: UI never freezes even when adding 10 AirPlay tiles at once
        private void StartEngineAsync()
        {
            StopEngine();
            _detached = false;
            _seenHwnd = IntPtr.Zero;
            string uxDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "uxplay");
            string exe = Path.Combine(uxDir, "uxplay-windows.exe");
            if (!File.Exists(exe))
            {
                _lblWait.ForeColor = Theme.Warn;
                _lblWait.Text = "Thiếu uxplay\\uxplay-windows.exe";
                return;
            }

            string realCfgDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "leapbtw", "uxplay-windows");
            string mac = "02:DC:00:00:00:" + (SlotIndex & 0xFF).ToString("X2");
            // Video-only (-a) avoids audio conflicts across 10 devices; -reset 0 prevents idle timeout
            string args = "-n " + ReceiverName + " -nh -m " + mac + " -a -reset 0";

            ThreadPool.QueueUserWorkItem(_ =>
            {
                Process started = null;
                string err = null;
                lock (_spawnLock)
                {
                    if (_disposed) return;
                    try
                    {
                        Directory.CreateDirectory(realCfgDir);
                        File.WriteAllText(Path.Combine(realCfgDir, "arguments.txt"), args, Encoding.ASCII);
                        started = Process.Start(new ProcessStartInfo
                        {
                            FileName = exe,
                            WorkingDirectory = uxDir,
                            UseShellExecute = false
                        });
                        // Give uxplay-windows enough time to read arguments.txt before next slot overwrites it
                        Thread.Sleep(1200);
                    }
                    catch (Exception ex) { err = ex.Message; }
                }

                if (_disposed)
                {
                    if (started != null) { try { if (!started.HasExited) started.Kill(); started.Dispose(); } catch { } }
                    return;
                }

                try
                {
                    BeginInvoke((Action)(() =>
                    {
                        if (_disposed || IsDisposed)
                        {
                            if (started != null) { try { if (!started.HasExited) started.Kill(); started.Dispose(); } catch { } }
                            return;
                        }
                        if (err != null)
                        {
                            _lblWait.ForeColor = Theme.Warn;
                            _lblWait.Text = "Lỗi khởi chạy:\n" + err;
                            return;
                        }
                        _proc = started;
                        _lblWait.ForeColor = Theme.Muted;
                        _lblWait.Text = "Sẵn sàng AirPlay\n\nTrên iPhone mở\nPhản chiếu màn hình\nchọn:\n" + ReceiverName;
                        _watchTimer.Start();
                    }));
                }
                catch { }
            });
        }

        private void WatchForVideoWindow(object sender, EventArgs e)
        {
            if (_proc == null || _proc.HasExited || IsDisposed || !_host.IsHandleCreated) return;

            if (_childHwnd != IntPtr.Zero)
            {
                if (!IsWindow(_childHwnd))
                {
                    _childHwnd = IntPtr.Zero;
                    _seenHwnd = IntPtr.Zero;
                    _detached = false;
                    _lblWait.Visible = true;
                    _lblHint.ForeColor = Theme.Muted;
                    _lblHint.Text = "Phản chiếu → " + ReceiverName;
                }
                else if (!_detached)
                {
                    ResizeEmbedded();
                }
                return;
            }

            uint targetPid = (uint)_proc.Id;
            IntPtr found = IntPtr.Zero;
            EnumWindows((hWnd, lParam) =>
            {
                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                if (pid == targetPid && IsWindowVisible(hWnd))
                {
                    found = hWnd;
                    return false;
                }
                return true;
            }, IntPtr.Zero);

            if (found != IntPtr.Zero)
            {
                // Wait ~350ms after window first appears so D3D11 SwapChain finishes initializing before SetParent
                if (_seenHwnd != found)
                {
                    _seenHwnd = found;
                    _seenTick = Environment.TickCount;
                    return;
                }
                if ((uint)(Environment.TickCount - _seenTick) < 350) return;

                _childHwnd = found;
                _origStyle = GetWindowLong(found, GWL_STYLE);
                int newStyle = (_origStyle & ~(WS_CAPTION | WS_THICKFRAME)) | WS_CHILD;
                SetWindowLong(found, GWL_STYLE, newStyle);
                SetParent(found, _host.Handle);
                _lblWait.Visible = false;
                ResizeEmbedded();
                ShowWindow(found, 5);
                _lblHint.ForeColor = Theme.Mint;
                _lblHint.Text = "● Đang chiếu · " + ReceiverName;
            }
        }

        private void DetachWindow()
        {
            if (_childHwnd == IntPtr.Zero || _detached || !IsWindow(_childHwnd)) return;
            _detached = true;
            SetParent(_childHwnd, IntPtr.Zero);
            SetWindowLong(_childHwnd, GWL_STYLE, _origStyle);
            MoveWindow(_childHwnd, 120 + SlotIndex * 24, 80 + SlotIndex * 24, 420, 740, true);
            ShowWindow(_childHwnd, 5);
            _lblHint.ForeColor = Theme.Muted;
            _lblHint.Text = "Đang mở ở cửa sổ riêng";
        }

        private void RestartEngine()
        {
            _lblWait.Visible = true;
            _lblWait.ForeColor = Theme.Muted;
            _lblWait.Text = "Đang khởi động lại...\n" + ReceiverName;
            _lblHint.ForeColor = Theme.Muted;
            _lblHint.Text = "Phản chiếu → " + ReceiverName;
            StartEngineAsync();
        }

        private void StopEngine()
        {
            _watchTimer.Stop();
            _childHwnd = IntPtr.Zero;
            _seenHwnd = IntPtr.Zero;
            var p = _proc;
            _proc = null;
            if (p != null)
            {
                try { if (!p.HasExited) p.Kill(); } catch { }
                try { p.Dispose(); } catch { }
            }
        }

        protected override void Dispose(bool disposing)
        {
            _disposed = true;
            if (disposing)
            {
                StopEngine();
                _watchTimer.Dispose();
                _menu.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
