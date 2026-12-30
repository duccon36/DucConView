using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace DucConView
{
    public class ZoomForm : Form
    {
        private readonly VncClient _client;
        private readonly ScreenCanvas _canvas;
        private readonly System.Windows.Forms.Timer _paintTimer;
        private readonly Action _onClosedRestore;
        private readonly Action _onPasteTriggered;
        private bool _dragging;
        private int _dragMask;

        public ZoomForm(VncClient client, int largeQuality, Action onClosedRestore, Action onPasteTriggered = null)
        {
            _client = client;
            _onClosedRestore = onClosedRestore;
            _onPasteTriggered = onPasteTriggered;

            Text = client.Config.Name + " — Màn hình lớn (" + (client.ActiveTransport ?? client.Config.Type).ToUpper() + ")";
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Theme.Bg;

            int fw = client.FbWidth > 0 ? client.FbWidth : 376;
            int fh = client.FbHeight > 0 ? client.FbHeight : 669;
            int targetH = Math.Min(780, Screen.PrimaryScreen.WorkingArea.Height - 120);
            int targetW = (int)Math.Round(targetH * (double)fw / fh);
            ClientSize = new Size(Math.Max(340, targetW), targetH + 74);
            MinimumSize = new Size(300, 500);

            // Top quick action bar
            var top = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 38,
                BackColor = Theme.Surface,
                Padding = new Padding(8, 6, 8, 4),
                WrapContents = false
            };
            top.Controls.Add(MakeBtn("Khóa", () => _client.SendHardwareAction("lock")));
            top.Controls.Add(MakeBtn("Vol -", () => _client.SendHardwareAction("voldown")));
            top.Controls.Add(MakeBtn("Vol +", () => _client.SendHardwareAction("volup")));
            top.Controls.Add(MakeBtn("Dán", () =>
            {
                try { if (Clipboard.ContainsText()) { if (_onPasteTriggered != null) _onPasteTriggered(); _client.SendText(Clipboard.GetText(), false); } } catch { }
            }));
            top.Controls.Add(MakeBtn("Chụp", () =>
            {
                string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "screenshots");
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, Sanitize(_client.Config.Name) + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".png");
                if (_client.SaveScreenshot(file)) Text = _client.Config.Name + " — Đã lưu ảnh!";
            }));

            // Bottom 3 nav buttons
            var nav = new Panel { Dock = DockStyle.Bottom, Height = 36, BackColor = Theme.Surface };
            var tbl = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, BackColor = Theme.Surface };
            tbl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
            tbl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.34f));
            tbl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
            tbl.Controls.Add(MakeNav("←", "back"), 0, 0);
            tbl.Controls.Add(MakeNav("○", "home"), 1, 0);
            tbl.Controls.Add(MakeNav("≡", "switcher"), 2, 0);
            nav.Controls.Add(tbl);

            _canvas = new ScreenCanvas { Dock = DockStyle.Fill, Client = _client, HighQualityScale = true };
            _canvas.MouseDown += OnMouseDown;
            _canvas.MouseMove += OnMouseMove;
            _canvas.MouseUp += OnMouseUp;
            _canvas.KeyPress += OnKeyPress;
            _canvas.KeyDown += OnKeyDown;

            Controls.Add(_canvas);
            Controls.Add(nav);
            Controls.Add(top);

            // Switch this single phone to high quality while zoomed
            _client.SetQuality(largeQuality);

            _paintTimer = new System.Windows.Forms.Timer { Interval = 16 };
            _paintTimer.Tick += (s, e) => { if (!IsDisposed) _canvas.Invalidate(); };
            _paintTimer.Start();
        }

        private Button MakeBtn(string text, Action onClick)
        {
            var b = new Button
            {
                Text = text,
                AutoSize = true,
                FlatStyle = FlatStyle.Flat,
                BackColor = Theme.Card,
                ForeColor = Theme.Text,
                Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
                Padding = new Padding(5, 1, 5, 1),
                Margin = new Padding(0, 0, 6, 0),
                Cursor = Cursors.Hand
            };
            b.FlatAppearance.BorderColor = Theme.Border;
            b.FlatAppearance.BorderSize = 1;
            b.FlatAppearance.MouseOverBackColor = Theme.CardHover;
            b.Click += (s, e) => onClick();
            return b;
        }

        private Button MakeNav(string text, string cmd)
        {
            var b = new Button
            {
                Text = text,
                Dock = DockStyle.Fill,
                FlatStyle = FlatStyle.Flat,
                ForeColor = Theme.Muted,
                BackColor = Theme.Surface,
                Font = new Font("Segoe UI Symbol", 13f),
                Cursor = Cursors.Hand
            };
            b.FlatAppearance.BorderSize = 0;
            b.FlatAppearance.MouseOverBackColor = Theme.CardHover;
            b.Click += (s, e) => _client.SendNavCommand(cmd);
            return b;
        }

        private void MapCoords(Point p, out int x, out int y)
        {
            int cw = Math.Max(1, _canvas.Width), ch = Math.Max(1, _canvas.Height);
            double fx = Math.Min(1.0, Math.Max(0.0, (double)p.X / cw));
            double fy = Math.Min(1.0, Math.Max(0.0, (double)p.Y / ch));
            int fw = _client.FbWidth > 0 ? _client.FbWidth : 376;
            int fh = _client.FbHeight > 0 ? _client.FbHeight : 669;
            x = (int)Math.Round(fx * (fw - 1));
            y = (int)Math.Round(fy * (fh - 1));
        }

        private void OnMouseDown(object s, MouseEventArgs e)
        {
            _canvas.Focus();
            int mask = e.Button == MouseButtons.Left ? 1 : (e.Button == MouseButtons.Right ? 4 : (e.Button == MouseButtons.Middle ? 2 : 0));
            if (mask == 0) return;
            int x, y; MapCoords(e.Location, out x, out y);
            _dragging = true; _dragMask = mask; _canvas.Capture = true;
            _client.SendPointer(0, x, y, false);
            _client.SendPointer(mask, x, y, false);
        }

        private void OnMouseMove(object s, MouseEventArgs e)
        {
            if (!_dragging) return;
            int x, y; MapCoords(e.Location, out x, out y);
            _client.SendPointer(_dragMask, x, y, true);
        }

        private void OnMouseUp(object s, MouseEventArgs e)
        {
            if (!_dragging) return;
            _dragging = false; _canvas.Capture = false;
            int x, y; MapCoords(e.Location, out x, out y);
            _dragMask = 0;
            _client.SendPointer(0, x, y, false);
        }

        private void OnKeyPress(object s, KeyPressEventArgs e)
        {
            if (char.IsControl(e.KeyChar) || (Control.ModifierKeys & Keys.Control) != 0) return;
            uint code = e.KeyChar;
            uint ks = code < 0x100 ? code : 0x01000000u + code;
            _client.SendKeyTap(ks);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == (Keys.Control | Keys.V))
            {
                try { if (Clipboard.ContainsText()) { if (_onPasteTriggered != null) _onPasteTriggered(); _client.SendText(Clipboard.GetText(), false); } } catch { }
                return true;
            }
            if (keyData == (Keys.Control | Keys.C) || keyData == (Keys.Control | Keys.X))
            {
                _client.SendShortcut(keyData == (Keys.Control | Keys.C) ? 'c' : 'x');
                return true;
            }
            if (keyData == (Keys.Control | Keys.A))
            {
                _client.SendShortcut('a');
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void OnKeyDown(object s, KeyEventArgs e)
        {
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
            if (ks != 0) { _client.SendKeyTap(ks); e.Handled = true; }
        }

        private static string Sanitize(string s)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            return s;
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _paintTimer.Stop();
            _paintTimer.Dispose();
            if (_onClosedRestore != null) _onClosedRestore();
            base.OnFormClosed(e);
        }
    }
}
