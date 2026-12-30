using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace DucConView
{
    public static class Theme
    {
        public static readonly Color Bg = Color.FromArgb(13, 17, 23);           // #0D1117
        public static readonly Color Surface = Color.FromArgb(19, 25, 34);      // #131922
        public static readonly Color Card = Color.FromArgb(22, 30, 41);         // #161E29
        public static readonly Color CardHover = Color.FromArgb(30, 41, 56);    // #1E2938
        public static readonly Color Border = Color.FromArgb(39, 51, 68);       // #273344
        public static readonly Color Mint = Color.FromArgb(86, 227, 159);       // #56E39F
        public static readonly Color MintDark = Color.FromArgb(62, 198, 134);
        public static readonly Color MintText = Color.FromArgb(10, 24, 18);
        public static readonly Color UsbBlue = Color.FromArgb(43, 127, 255);    // #2B7FFF
        public static readonly Color WifiMint = Color.FromArgb(79, 214, 156);   // #4FD69C
        public static readonly Color Text = Color.FromArgb(238, 244, 250);
        public static readonly Color Muted = Color.FromArgb(139, 155, 180);
        public static readonly Color Warn = Color.FromArgb(245, 190, 65);

        public static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            var path = new GraphicsPath();
            int d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            if (d <= 1) { path.AddRectangle(r); return path; }
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    public class RoundBox : Panel
    {
        public int Radius = 8;
        public Color FillColor = Theme.Card;
        public Color BorderColor = Theme.Border;

        public RoundBox()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Surface;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var p = Theme.RoundRect(r, Radius))
            {
                using (var br = new SolidBrush(FillColor)) e.Graphics.FillPath(br, p);
                using (var pen = new Pen(BorderColor, 1)) e.Graphics.DrawPath(pen, p);
            }
        }
    }

    public class RoundButton : Control
    {
        public int Radius = 8;
        public Color FillColor = Theme.Card;
        public Color HoverColor = Theme.CardHover;
        public Color BorderColor = Theme.Border;
        public int BorderWidth = 1;
        public string SubText = "";
        private bool _hover;

        public RoundButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            ForeColor = Theme.Text;
            Font = new Font("Segoe UI", 8.8f, FontStyle.Bold);
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var p = Theme.RoundRect(r, Radius))
            {
                using (var br = new SolidBrush(_hover ? HoverColor : FillColor))
                    e.Graphics.FillPath(br, p);
                if (BorderWidth > 0)
                    using (var pen = new Pen(BorderColor, BorderWidth))
                        e.Graphics.DrawPath(pen, p);
            }
            var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            if (!string.IsNullOrEmpty(SubText))
            {
                var rTop = new Rectangle(2, 4, Width - 4, Height / 2 - 2);
                var rBot = new Rectangle(2, Height / 2 - 1, Width - 4, Height / 2 - 2);
                using (var fIcon = new Font("Segoe UI Symbol", 11f))
                using (var br = new SolidBrush(ForeColor))
                {
                    e.Graphics.DrawString(Text, fIcon, br, rTop, sf);
                    e.Graphics.DrawString(SubText, Font, br, rBot, sf);
                }
            }
            else
            {
                using (var br = new SolidBrush(ForeColor))
                    e.Graphics.DrawString(Text, Font, br, ClientRectangle, sf);
            }
            sf.Dispose();
        }
    }

    public class PillToggle : Control
    {
        private bool _checked;
        public bool Checked { get { return _checked; } set { if (_checked != value) { _checked = value; Invalidate(); if (CheckedChanged != null) CheckedChanged(this, EventArgs.Empty); } } }
        public event EventHandler CheckedChanged;

        public PillToggle()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            Size = new Size(38, 20);
            Cursor = Cursors.Hand;
        }

        protected override void OnClick(EventArgs e) { Checked = !Checked; base.OnClick(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var p = Theme.RoundRect(r, Height / 2))
            using (var br = new SolidBrush(_checked ? Theme.Mint : Color.FromArgb(46, 58, 76)))
                e.Graphics.FillPath(br, p);
            int d = Height - 6;
            int kx = _checked ? Width - d - 3 : 3;
            using (var br = new SolidBrush(Color.White))
                e.Graphics.FillEllipse(br, kx, 3, d, d);
        }
    }

    public class DarkSlider : Control
    {
        private int _min = 0, _max = 100, _val = 50;
        private bool _drag;
        public int Minimum { get { return _min; } set { _min = value; Invalidate(); } }
        public int Maximum { get { return _max; } set { _max = value; Invalidate(); } }
        public int Value
        {
            get { return _val; }
            set
            {
                int v = Math.Max(_min, Math.Min(_max, value));
                if (_val != v) { _val = v; Invalidate(); }
            }
        }
        public event EventHandler ValueChanged;

        public DarkSlider()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            Height = 20;
            Cursor = Cursors.Hand;
        }

        private void UpdateFromX(int x)
        {
            int pad = 7;
            double frac = Math.Max(0, Math.Min(1, (double)(x - pad) / Math.Max(1, Width - pad * 2)));
            int next = _min + (int)Math.Round(frac * (_max - _min));
            if (next != _val)
            {
                _val = next;
                Invalidate();
                if (ValueChanged != null) ValueChanged(this, EventArgs.Empty);
            }
        }

        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { _drag = true; Capture = true; UpdateFromX(e.X); } base.OnMouseDown(e); }
        protected override void OnMouseMove(MouseEventArgs e) { if (_drag) UpdateFromX(e.X); base.OnMouseMove(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _drag = false; Capture = false; base.OnMouseUp(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            int pad = 7, cy = Height / 2, trackH = 4;
            int trackW = Math.Max(1, Width - pad * 2);
            double frac = _max > _min ? (double)(_val - _min) / (_max - _min) : 0;
            int kx = pad + (int)Math.Round(frac * trackW);

            using (var pBg = Theme.RoundRect(new Rectangle(pad, cy - trackH / 2, trackW, trackH), 2))
            using (var brBg = new SolidBrush(Color.FromArgb(46, 58, 76)))
                e.Graphics.FillPath(brBg, pBg);

            if (kx > pad)
            {
                using (var pFg = Theme.RoundRect(new Rectangle(pad, cy - trackH / 2, kx - pad, trackH), 2))
                using (var brFg = new SolidBrush(Theme.Mint))
                    e.Graphics.FillPath(brFg, pFg);
            }

            using (var brK = new SolidBrush(Theme.Mint))
                e.Graphics.FillEllipse(brK, kx - 6, cy - 6, 12, 12);
        }
    }
}
