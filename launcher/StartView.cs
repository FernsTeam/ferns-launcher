// StartView.cs - the prod launcher's window contents: the Ferns lips, one heading, one line of detail and the
// buttons. The picture (lips.png) is a resource of the exe.
//
//   Busy    a gleam slides over the lips (with Windows animations off they brighten and dim instead); Cancel
//   Failed  the lips go dark, the message gets the full width; Try again and Close
//   Crashed the same, for a game that stopped while it was being played; Reopen and Close

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace FernsLauncher
{
    class StartView : Control
    {
        public enum Mode { Busy, Failed, Crashed }

        public const int W = 520, H = 320;
        const float LipsX = 172, LipsY = 26, LipsW = 420, TextX = 32;
        const float HeadY = 200, DetailY = 235, ButtonY = 266, ButtonW = 88, ButtonH = 32, CapW = 46, CapH = 32;
        const double Sweep = 1.9, Rest = 0.7, Breath = 3.2;
        static readonly Color Plum = Color.FromArgb(0x3A, 0x18, 0x58), Indigo = Color.FromArgb(0x18, 0x1A, 0x48);
        static readonly Color Lilac = Color.FromArgb(0xF3, 0xEC, 0xFC), Soft = Color.FromArgb(0xC9, 0xBC, 0xDF);
        static readonly Color CloseRed = Color.FromArgb(0xC4, 0x31, 0x4B);

        const int Main = 0, Second = 1, Min = 2, Exit = 3, None = -1;

        // Main = Try again / Reopen, or Cancel while busy. The window's X is ExitClicked, like Close.
        public event Action PlayClicked, CancelClicked, ExitClicked, MinimizeClicked;

        float s;
        readonly bool animate;
        readonly Timer timer;
        readonly DateTime start = DateTime.UtcNow;
        Font head, body;
        int w, h;
        int[] still, dim, frame;              // background + lips, the same with dark lips, the frame being drawn
        byte[] mask;                          // lips coverage
        Bitmap canvas;
        Mode mode = Mode.Busy;
        string detail = "";
        int hot = None, down = None, focus = None;

        public StartView(float scale)
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.Selectable | ControlStyles.Opaque, true);
            bool on = true;
            try { SystemParametersInfoW(0x1042 /*SPI_GETCLIENTAREAANIMATION*/, 0, ref on, 0); } catch { }
            animate = on;

            SetScale(scale);

            timer = new Timer { Interval = animate ? 15 : 50 };
            timer.Tick += (o, e) => Invalidate();
            AccessibleRole = AccessibleRole.Pane;
            Describe();
        }

        // everything that depends on the monitor's scale (1 = 96 dpi)
        public void SetScale(float scale)
        {
            if (scale == s) return;
            DropScaled();
            s = scale;
            w = (int)Math.Round(W * s); h = (int)Math.Round(H * s);
            head = new Font("Segoe UI", 26 * s, FontStyle.Bold, GraphicsUnit.Pixel);
            body = new Font("Segoe UI", 14 * s, FontStyle.Regular, GraphicsUnit.Pixel);
            still = new int[w * h]; dim = new int[w * h]; frame = new int[w * h]; mask = new byte[w * h];
            canvas = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            BuildStill();
            Size = new Size(w, h);
            Invalidate();
        }

        void DropScaled()
        {
            if (canvas == null) return;
            canvas.Dispose(); head.Dispose(); body.Dispose();
        }

        public void Set(Mode m) { mode = m; hot = down = focus = None; timer.Enabled = m == Mode.Busy; Describe(); Invalidate(); }
        public void SetDetail(string text) { detail = text ?? ""; Describe(); Invalidate(); }

        string Heading { get { return mode == Mode.Busy ? "Starting Ferns" : mode == Mode.Failed ? "Ferns didn't start" : "Ferns crashed"; } }
        void Describe() { AccessibleName = Heading + ". " + detail; }

        // ---- resources
        static byte[] Resource(string name)
        {
            using (var r = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)) {
                if (r == null) return null;
                using (var ms = new MemoryStream()) { r.CopyTo(ms); return ms.ToArray(); }
            }
        }

        // ---- the picture
        void BuildStill()
        {
            // diagonal gradient with an ordered dither: at these dark colours plain 8-bit steps band
            int[] bayer = { 0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5 };
            for (int y = 0; y < h; ++y)
                for (int x = 0; x < w; ++x) {
                    float t = 0.45f * x / w + 0.55f * y / h, d = (bayer[(y & 3) * 4 + (x & 3)] + 0.5f) / 16;
                    still[y * w + x] = Rgb((int)(Plum.R + (Indigo.R - Plum.R) * t + d), (int)(Plum.G + (Indigo.G - Plum.G) * t + d),
                                           (int)(Plum.B + (Indigo.B - Plum.B) * t + d));
                }
            var layer = new int[w * h];
            try {
                byte[] png = Resource("lips.png");
                if (png != null)
                    using (var ms = new MemoryStream(png))
                    using (var lips = new Bitmap(ms))
                    using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb)) {
                        using (var g = Graphics.FromImage(bmp)) {
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            g.DrawImage(lips, new RectangleF(LipsX * s, LipsY * s, LipsW * s, LipsW * s * lips.Height / lips.Width));
                        }
                        Copy(bmp, layer, false);
                    }
            } catch (Exception ex) { Log.Line("no window art: " + ex.Message); }
            for (int i = 0; i < layer.Length; ++i) {
                int bg = still[i], px = layer[i], a = (px >> 24) & 255;
                mask[i] = (byte)a;
                if (a != 0)
                    still[i] = Rgb(((px >> 16) & 255) + ((bg >> 16) & 255) * (255 - a) / 255, ((px >> 8) & 255) + ((bg >> 8) & 255) * (255 - a) / 255,
                                   (px & 255) + (bg & 255) * (255 - a) / 255);
                int st = still[i];
                dim[i] = Rgb((((st >> 16) & 255) + 3 * ((bg >> 16) & 255)) / 4, (((st >> 8) & 255) + 3 * ((bg >> 8) & 255)) / 4, ((st & 255) + 3 * (bg & 255)) / 4);
            }
        }

        static int Rgb(int r, int g, int b)
        {
            return unchecked((int)0xFF000000) | (Math.Min(255, r) << 16) | (Math.Min(255, g) << 8) | Math.Min(255, b);
        }

        void Copy(Bitmap bmp, int[] px, bool toBitmap)
        {
            var d = bmp.LockBits(new Rectangle(0, 0, w, h), toBitmap ? ImageLockMode.WriteOnly : ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try { if (toBitmap) Marshal.Copy(px, 0, d.Scan0, px.Length); else Marshal.Copy(d.Scan0, px, 0, px.Length); }
            finally { bmp.UnlockBits(d); }
        }

        // light scales the colour that is there, so the gloss flares and the open mouth stays dark
        static int Lit(int px, float amount)
        {
            float r = (px >> 16) & 255, g = (px >> 8) & 255, b = px & 255;
            r += (255 - r) * Math.Min(1f, r / 130) * amount;
            g += (255 - g) * Math.Min(1f, g / 130) * amount;
            b += (255 - b) * Math.Min(1f, b / 130) * amount;
            return Rgb((int)(r + 0.5f), (int)(g + 0.5f), (int)(b + 0.5f));
        }

        void AddLight()
        {
            double now = (DateTime.UtcNow - start).TotalSeconds;
            if (!animate) {
                float k = (float)(0.5 - 0.5 * Math.Cos(now / Breath * 2 * Math.PI)) * 0.22f / 255;
                for (int i = 0; i < frame.Length; ++i) if (mask[i] != 0) frame[i] = Lit(frame[i], k * mask[i]);
                return;
            }
            double t = now % (Sweep + Rest) / Sweep;
            if (t >= 1) return;
            float e = (float)(t * t * (3 - 2 * t)), slant = 0.45f, half = 62 * s;
            float from = LipsX * s - half, to = w + slant * h + half, centre = from + (to - from) * e;
            for (int y = 0; y < h; ++y) {
                int x0 = Math.Max(0, (int)(centre - slant * y - half)), x1 = Math.Min(w - 1, (int)(centre - slant * y + half));
                for (int x = x0; x <= x1; ++x) {
                    int i = y * w + x;
                    if (mask[i] == 0) continue;
                    float d = 1 - Math.Abs(x + slant * y - centre) / half;
                    if (d > 0) frame[i] = Lit(frame[i], 0.55f * d * d * (3 - 2 * d) * mask[i] / 255);
                }
            }
        }

        // ---- layout and painting
        bool Has(int b) { return b != Second || mode != Mode.Busy; }

        RectangleF Box(int b)
        {
            switch (b) {
                case Main: return new RectangleF(TextX * s, ButtonY * s, ButtonW * s, ButtonH * s);
                case Second: return new RectangleF((TextX + ButtonW + 10) * s, ButtonY * s, ButtonW * s, ButtonH * s);
                case Min: return new RectangleF(w - 2 * CapW * s, 0, CapW * s, CapH * s);
                default: return new RectangleF(w - CapW * s, 0, CapW * s, CapH * s);
            }
        }

        int Hit(Point p)
        {
            for (int b = Main; b <= Exit; ++b) if (Has(b) && Box(b).Contains(p)) return b;
            return None;
        }

        protected override void OnPaint(PaintEventArgs pe)
        {
            Array.Copy(mode != Mode.Busy ? dim : still, frame, frame.Length);
            if (mode == Mode.Busy) AddLight();
            Copy(canvas, frame, true);
            using (var g = Graphics.FromImage(canvas)) {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAlias;
                using (var fmt = new StringFormat(StringFormat.GenericTypographic) { Trimming = StringTrimming.EllipsisWord })
                using (var strong = new SolidBrush(Lilac))
                using (var soft = new SolidBrush(Soft)) {
                    // one line of detail normally; a failure message wraps and pushes the heading up
                    float width = (W - 2 * TextX) * s, line = 20 * s, high = line;
                    Font f = body;
                    if (mode != Mode.Busy) high = Math.Min(6 * line, Math.Max(line, g.MeasureString(detail, f, (int)width, fmt).Height + 2 * s));
                    float bottom = (DetailY + 20) * s;
                    g.DrawString(Heading, head, strong, TextX * s, bottom - high - (DetailY - HeadY) * s, fmt);
                    g.DrawString(detail, f, mode != Mode.Busy ? strong : soft, new RectangleF(TextX * s, bottom - high, width, high), fmt);
                }
                PaintButton(g, Main, mode == Mode.Busy ? "Cancel" : mode == Mode.Failed ? "Try again" : "Reopen", mode != Mode.Busy);
                if (Has(Second)) PaintButton(g, Second, "Close", false);
                PaintCaption(g, Min);
                PaintCaption(g, Exit);
            }
            pe.Graphics.CompositingMode = CompositingMode.SourceCopy;
            pe.Graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            pe.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
            pe.Graphics.DrawImage(canvas, new Rectangle(0, 0, w, h), 0, 0, w, h, GraphicsUnit.Pixel);
        }

        void PaintButton(Graphics g, int b, string text, bool primary)
        {
            RectangleF r = Box(b);
            float d = 12 * s;
            using (var p = new GraphicsPath()) {
                p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
                p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
                p.CloseFigure();
                Color fill = primary ? Color.FromArgb(down == b ? 200 : hot == b ? 255 : 232, Lilac) : Color.FromArgb(down == b ? 22 : hot == b ? 60 : 36, Color.White);
                using (var brush = new SolidBrush(fill)) g.FillPath(brush, p);
                if (focus == b) {
                    RectangleF o = RectangleF.Inflate(r, 3 * s, 3 * s);
                    using (var pen = new Pen(Lilac, 2 * s)) g.DrawRectangle(pen, o.X, o.Y, o.Width, o.Height);
                }
            }
            using (var fmt = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            using (var brush = new SolidBrush(primary ? Plum : Lilac)) g.DrawString(text, body, brush, r, fmt);
        }

        void PaintCaption(Graphics g, int b)
        {
            RectangleF r = Box(b);
            if (hot == b) using (var brush = new SolidBrush(b == Exit ? CloseRed : Color.FromArgb(36, Color.White))) g.FillRectangle(brush, r);
            float x = r.X + r.Width / 2, y = r.Y + r.Height / 2, a = 5 * s;
            using (var pen = new Pen(Lilac, Math.Max(1f, 1.1f * s))) {
                if (b == Min) { g.DrawLine(pen, x - a, y, x + a, y); return; }
                g.DrawLine(pen, x - a, y - a, x + a, y + a);
                g.DrawLine(pen, x - a, y + a, x + a, y - a);
            }
        }

        // ---- input
        void Press(int b)
        {
            Action a = b == Min ? MinimizeClicked : b == Main ? (mode == Mode.Busy ? CancelClicked : PlayClicked) : b == None ? null : ExitClicked;
            if (a != null) a();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int b = Hit(e.Location);
            if (down != None && b != down) b = None;
            if (b != hot) { hot = b; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e) { if (hot != None) { hot = None; Invalidate(); } }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            Focus();
            focus = None;
            down = Hit(e.Location);
            Invalidate();
            if (down != None) return;
            Capture = false;   // anywhere else drags the window
            SendMessageW(FindForm().Handle, 0xA1 /*WM_NCLBUTTONDOWN*/, (IntPtr)2 /*HTCAPTION*/, IntPtr.Zero);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            int was = down;
            down = None;
            Invalidate();
            if (e.Button == MouseButtons.Left && was != None && Hit(e.Location) == was) Press(was);
        }

        protected override bool ProcessDialogKey(Keys key)
        {
            switch (key) {
                case Keys.Escape: Press(mode == Mode.Busy ? Main : Exit); return true;
                case Keys.Tab:
                case Keys.Shift | Keys.Tab: focus = focus == Main && Has(Second) ? Second : Main; Invalidate(); return true;
                case Keys.Enter:
                case Keys.Space:
                    // Enter starts the game, as it always did; Cancel needs to be reached with Tab first
                    if (focus != None) Press(focus);
                    else if (key == Keys.Enter && mode != Mode.Busy) Press(Main);
                    return true;
            }
            return base.ProcessDialogKey(key);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) {
                timer.Dispose(); DropScaled();
            }
            base.Dispose(disposing);
        }

        [DllImport("user32.dll")] static extern IntPtr SendMessageW(IntPtr h, uint msg, IntPtr wp, IntPtr lp);
        [DllImport("user32.dll")] static extern bool SystemParametersInfoW(uint action, uint p, [MarshalAs(UnmanagedType.Bool)] ref bool v, uint f);
    }
}
