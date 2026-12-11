// DVD Screensaver for Windows 10/11 — native port of https://github.com/mabenj/dvd-screensaver
// Targets .NET Framework 4.x (built into Windows 10/11). Args: /s run, /p <hwnd> preview, /c settings.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("DVD Screensaver")]
[assembly: AssemblyDescription("Bouncing DVD logo screensaver")]
[assembly: AssemblyProduct("DVD Screensaver")]
[assembly: AssemblyVersion("1.1.0.0")]
[assembly: AssemblyFileVersion("1.1.0.0")]

namespace DvdSaver
{
    static class Program
    {
        internal static volatile bool Quit;
        internal static readonly string LogPath = Path.Combine(Path.GetTempPath(), "DVDScreensaver.log");
        static readonly object LogLock = new object();

        internal static void Log(string msg)
        {
            try
            {
                string line = string.Format("{0:HH:mm:ss.fff} {1}{2}", DateTime.Now, msg, Environment.NewLine);
                lock (LogLock)
                {
                    File.AppendAllText(LogPath, line);
                }
            }
            catch { }
        }

        static void Crash(string why, Exception ex)
        {
            string details = ex != null ? ex.ToString() : "(no exception details)";
            Log("CRASH [" + why + "]: " + details);
            try
            {
                MessageBox.Show(
                    "DVD Screensaver error (" + why + "):\n" + (ex != null ? ex.Message : "") + "\n\nLog: " + LogPath,
                    "DVD Screensaver",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
            catch { }
        }

        [STAThread]
        static void Main(string[] args)
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => Crash("UI", e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Crash("Domain", e.ExceptionObject as Exception);

            Native.EnableDpiAwareness();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            string mode = "c";
            IntPtr hwnd = IntPtr.Zero;
            if (args != null && args.Length > 0)
            {
                string a = args[0].Trim().ToLowerInvariant();
                string rest = null;
                if (a.Length >= 2 && (a[0] == '/' || a[0] == '-'))
                {
                    mode = a.Substring(1, 1);
                    if (a.Length > 2) rest = a.Substring(2).TrimStart(':');
                }
                if (string.IsNullOrEmpty(rest) && args.Length > 1) rest = args[1];
                long v;
                if (!string.IsNullOrEmpty(rest) && long.TryParse(rest, out v)) hwnd = new IntPtr(v);
            }

            Settings s = Settings.Load();
            Log(string.Format("Start mode={0} hwnd={1} speed={2:0.00} size={3}% corner={4} bg=#{5:X2}{6:X2}{7:X2} logos={8}",
                mode, hwnd, s.Speed, s.SizePercent, s.CornerAssist,
                s.Background.R, s.Background.G, s.Background.B, s.Logos.Count));

            if (mode == "s") RunSaver(s);
            else if (mode == "p") { if (hwnd != IntPtr.Zero) RunPreview(s, hwnd); }
            else Application.Run(new SettingsForm(s));
        }

        static void RunSaver(Settings s)
        {
            var forms = new List<SaverForm>();
            foreach (Screen sc in Screen.AllScreens)
                forms.Add(new SaverForm(s, sc.Bounds, Native.DpiScaleFor(sc.Bounds)));
            Cursor.Hide();
            try
            {
                RunLoop(forms, IntPtr.Zero);
            }
            finally
            {
                Cursor.Show();
            }
        }

        static void RunPreview(Settings s, IntPtr parent)
        {
            Rectangle r = Native.ClientRect(parent);
            if (r.Width <= 0 || r.Height <= 0) return;
            double scale = (double)r.Width / Math.Max(1, Screen.PrimaryScreen.Bounds.Width)
                           * Native.DpiScaleFor(Screen.PrimaryScreen.Bounds);
            var f = new SaverForm(s, r, scale, parent);
            RunLoop(new List<SaverForm> { f }, parent);
        }

        static void RunLoop(List<SaverForm> forms, IntPtr previewParent)
        {
            foreach (var f in forms) f.Show();
            if (previewParent == IntPtr.Zero && forms.Count > 0) forms[0].Activate();

            var sw = Stopwatch.StartNew();
            double frameMs = 1000.0 / Native.RefreshRate();
            double last = 0;
            while (!Quit)
            {
                Application.DoEvents();
                if (Quit) break;
                if (previewParent != IntPtr.Zero && !Native.IsWindow(previewParent)) break;
                bool anyAlive = false;
                double now = sw.Elapsed.TotalMilliseconds;
                foreach (var f in forms)
                {
                    if (f.IsDisposed || !f.IsHandleCreated) continue;
                    anyAlive = true;
                    f.Step(now);
                }
                if (!anyAlive) break;

                if (!Native.WaitForVBlank())
                {
                    double el = sw.Elapsed.TotalMilliseconds - last;
                    int ms = (int)(frameMs - el);
                    Thread.Sleep(ms > 0 ? ms : 1);
                }
                else if (sw.Elapsed.TotalMilliseconds - last < 2.0)
                {
                    Thread.Sleep(1);
                }
                last = sw.Elapsed.TotalMilliseconds;
            }
            foreach (var f in forms) if (!f.IsDisposed) f.Close();
            Log("Loop end, quit=" + Quit);
        }
    }

    // ---------------------------------------------------------------- colour filter (CSS spec, sRGB, clamped per step)
    static class CssFilter
    {
        static double C(double x) { return x < 0 ? 0 : (x > 1 ? 1 : x); }

        static void Mat(double[] m, ref double r, ref double g, ref double b)
        {
            double nr = m[0] * r + m[1] * g + m[2] * b;
            double ng = m[3] * r + m[4] * g + m[5] * b;
            double nb = m[6] * r + m[7] * g + m[8] * b;
            r = C(nr); g = C(ng); b = C(nb);
        }

        public static Color LogoColor(double hueDeg)
        {
            double r = 0, g = 0, b = 0;
            double a = 0.42; // invert
            r = C(a + r * (1 - 2 * a)); g = C(a + g * (1 - 2 * a)); b = C(a + b * (1 - 2 * a));
            double i = 1 - 0.93; // sepia
            Mat(new[] {
                0.393 + 0.607 * i, 0.769 - 0.769 * i, 0.189 - 0.189 * i,
                0.349 - 0.349 * i, 0.686 + 0.314 * i, 0.168 - 0.168 * i,
                0.272 - 0.272 * i, 0.534 - 0.534 * i, 0.131 + 0.869 * i }, ref r, ref g, ref b);
            double s = 13.52; // saturate
            Mat(new[] {
                0.213 + 0.787 * s, 0.715 - 0.715 * s, 0.072 - 0.072 * s,
                0.213 - 0.213 * s, 0.715 + 0.285 * s, 0.072 - 0.072 * s,
                0.213 - 0.213 * s, 0.715 - 0.715 * s, 0.072 + 0.928 * s }, ref r, ref g, ref b);
            double rad = hueDeg * Math.PI / 180.0, co = Math.Cos(rad), si = Math.Sin(rad); // hue-rotate
            Mat(new[] {
                0.213 + co * 0.787 - si * 0.213, 0.715 - co * 0.715 - si * 0.715, 0.072 - co * 0.072 + si * 0.928,
                0.213 - co * 0.213 + si * 0.143, 0.715 + co * 0.285 + si * 0.140, 0.072 - co * 0.072 - si * 0.283,
                0.213 - co * 0.213 - si * 0.787, 0.715 - co * 0.715 + si * 0.715, 0.072 + co * 0.928 + si * 0.072 }, ref r, ref g, ref b);
            r = C(r * 1.99); g = C(g * 1.99); b = C(b * 1.99); // brightness
            double k = 1.19, o = 0.5 - 0.5 * k; // contrast
            r = C(r * k + o); g = C(g * k + o); b = C(b * k + o);
            return Color.FromArgb((int)Math.Round(r * 255), (int)Math.Round(g * 255), (int)Math.Round(b * 255));
        }
    }

    // ---------------------------------------------------------------- one bouncing logo on one surface
    class Bouncer
    {
        const double FPS_INTERVAL = 1000.0 / 144;
        const double MAX_ASSIST_RAD = 0.95 * Math.PI / 180.0; // strictly < 1 deg per README
        static readonly Random Rnd = new Random();

        readonly int W, H;
        readonly double baseSpeed;
        readonly int cornerAssist; // 0..10
        readonly Bitmap mask;
        readonly List<Bitmap> custom;
        int customIndex;

        public Bitmap Current;
        public int LogoW, LogoH;
        public double X, Y;
        double vx, vy;
        double currentHueRotate = 0;
        double lastUpdate;

        public Bouncer(int w, int h, double pxScale, Settings s)
        {
            W = w;
            H = h;
            baseSpeed = s.Speed * pxScale;
            cornerAssist = Math.Max(0, Math.Min(10, s.CornerAssist));
            double ratio = Math.Max(0.05, Math.Min(0.50, s.SizePercent / 100.0));
            LogoW = Math.Max(1, (int)Math.Round(w * ratio));

            custom = new List<Bitmap>();
            foreach (string p in s.Logos)
            {
                try
                {
                    using (var src = LoadUnlocked(p))
                    {
                        int lh = Math.Max(1, (int)Math.Round((double)LogoW * src.Height / Math.Max(1, src.Width)));
                        custom.Add(Scale(src, LogoW, lh));
                    }
                }
                catch (Exception ex)
                {
                    Program.Log("Skip custom logo '" + p + "': " + ex.Message);
                }
            }

            if (custom.Count > 0)
            {
                SetImage(custom[0]);
            }
            else
            {
                using (Stream st = Assembly.GetExecutingAssembly().GetManifestResourceStream("logo.png"))
                using (var src = new Bitmap(st))
                {
                    LogoH = Math.Max(1, (int)Math.Round(LogoW * 300.0 / 500.0));
                    mask = Scale(src, LogoW, LogoH);
                }
            }

            double dirX = Rnd.NextDouble() < 0.5 ? 1.0 : -1.0;
            double dirY = Rnd.NextDouble() < 0.5 ? 1.0 : -1.0;
            vx = dirX * baseSpeed;
            vy = dirY * baseSpeed;

            X = Rnd.NextDouble() * Math.Max(0, W - LogoW);
            Y = Rnd.NextDouble() * Math.Max(0, H - LogoH);
            if (custom.Count == 0) SetHue(180);
            lastUpdate = 0;
        }

        public bool Step(double now)
        {
            double elapsed = now - lastUpdate;
            if (elapsed <= FPS_INTERVAL) return false;

            double maxX = Math.Max(0, W - LogoW);
            double maxY = Math.Max(0, H - LogoH);
            bool hit = false;

            if (X >= maxX && vx > 0) { X = maxX; vx = -Math.Abs(vx); hit = true; }
            else if (X <= 0 && vx < 0) { X = 0; vx = Math.Abs(vx); hit = true; }

            if (Y >= maxY && vy > 0) { Y = maxY; vy = -Math.Abs(vy); hit = true; }
            else if (Y <= 0 && vy < 0) { Y = 0; vy = Math.Abs(vy); hit = true; }

            if (hit) OnBorderHit();
            if (cornerAssist > 0) ApplyCornerAssist(maxX, maxY);

            X += vx;
            Y += vy;
            lastUpdate = now - (elapsed % FPS_INTERVAL);
            return true;
        }

        // Subtle (< 1 deg) trajectory nudge toward nearest corner when approaching borders.
        void ApplyCornerAssist(double maxX, double maxY)
        {
            if (maxX <= 0 || maxY <= 0) return;
            double distX = vx > 0 ? (maxX - X) : X;
            double distY = vy > 0 ? (maxY - Y) : Y;
            double zone = Math.Min(W, H) * 0.22;
            if (distX > zone && distY > zone) return;

            double targetX = vx > 0 ? maxX : 0.0;
            double targetY = vy > 0 ? maxY : 0.0;
            double toCornerAngle = Math.Atan2(targetY - Y, targetX - X);
            double curAngle = Math.Atan2(vy, vx);
            double diff = Math.Atan2(Math.Sin(toCornerAngle - curAngle), Math.Cos(toCornerAngle - curAngle));

            double strength = cornerAssist / 10.0; // 0.1 .. 1.0
            double proximity = 1.0 - Math.Min(1.0, Math.Min(distX, distY) / Math.Max(1.0, zone));
            double maxStep = MAX_ASSIST_RAD * strength * (0.25 + 0.75 * proximity);
            double delta = Math.Max(-maxStep, Math.Min(maxStep, diff));

            double speedMag = Math.Sqrt(vx * vx + vy * vy);
            double nextAngle = curAngle + delta;
            vx = Math.Cos(nextAngle) * speedMag;
            vy = Math.Sin(nextAngle) * speedMag;
        }

        void OnBorderHit()
        {
            if (custom.Count > 0)
            {
                SetImage(custom[++customIndex % custom.Count]);
                return;
            }
            double newHue = Rnd.NextDouble() * 360.0;
            if (Math.Abs(currentHueRotate - newHue) < 90.0) newHue = (currentHueRotate + 180.0) % 360.0;
            SetHue(newHue);
            currentHueRotate = newHue;
        }

        void SetImage(Bitmap b) { Current = b; LogoW = b.Width; LogoH = b.Height; }

        void SetHue(double hue)
        {
            if (mask == null) return;
            Color c = CssFilter.LogoColor(hue);
            var bmp = new Bitmap(mask.Width, mask.Height, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bmp))
            using (var ia = new ImageAttributes())
            {
                var cm = new ColorMatrix(new float[][] {
                    new float[] { 0, 0, 0, 0, 0 },
                    new float[] { 0, 0, 0, 0, 0 },
                    new float[] { 0, 0, 0, 0, 0 },
                    new float[] { 0, 0, 0, 1, 0 },
                    new float[] { c.R / 255f, c.G / 255f, c.B / 255f, 0, 1 } });
                ia.SetColorMatrix(cm);
                g.Clear(Color.Transparent);
                g.DrawImage(mask, new Rectangle(0, 0, mask.Width, mask.Height), 0, 0, mask.Width, mask.Height, GraphicsUnit.Pixel, ia);
            }
            Bitmap old = Current;
            Current = bmp;
            if (old != null) old.Dispose();
        }

        static Bitmap LoadUnlocked(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var img = Image.FromStream(fs))
                return new Bitmap(img);
        }

        static Bitmap Scale(Image src, int w, int h)
        {
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bmp))
            using (var ia = new ImageAttributes())
            {
                ia.SetWrapMode(WrapMode.TileFlipXY);
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.Clear(Color.Transparent);
                g.DrawImage(src, new Rectangle(0, 0, w, h), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, ia);
            }
            return bmp;
        }
    }

    // ---------------------------------------------------------------- full-screen (or preview) surface
    class SaverForm : Form
    {
        readonly Bouncer b;
        readonly Color bg;
        readonly IntPtr previewParent;
        readonly Rectangle area;
        Point? mouseStart;
        RectangleF prev = RectangleF.Empty;
        Bitmap off;
        Graphics screenG;

        public SaverForm(Settings s, Rectangle bounds, double pxScale, IntPtr previewParent = default(IntPtr))
        {
            this.previewParent = previewParent;
            area = bounds;
            bg = s.Background;
            b = new Bouncer(bounds.Width, bounds.Height, pxScale, s);

            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.Opaque, true);
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = bg;
            Text = "DVD Screensaver";
            if (previewParent == IntPtr.Zero)
            {
                Bounds = bounds;
                TopMost = true;
                KeyPreview = true;
            }
            else
            {
                Location = Point.Empty;
                Size = bounds.Size;
            }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                if (previewParent != IntPtr.Zero)
                {
                    cp.Parent = previewParent;
                    cp.Style = unchecked((int)(0x40000000 | 0x10000000 | 0x04000000));
                    cp.ExStyle = 0;
                    cp.X = 0; cp.Y = 0; cp.Width = area.Width; cp.Height = area.Height;
                }
                return cp;
            }
        }

        public void Step(double now)
        {
            if (!b.Step(now)) return;
            Render();
        }

        void Render()
        {
            var nr = new RectangleF((float)b.X, (float)b.Y, b.LogoW, b.LogoH);
            Rectangle dirty = Rectangle.Round(prev.IsEmpty ? nr : RectangleF.Union(prev, nr));
            dirty.Inflate(3, 3);
            dirty.Intersect(ClientRectangle);
            if (dirty.Width <= 0 || dirty.Height <= 0) { prev = nr; return; }

            if (off == null || off.Width < dirty.Width || off.Height < dirty.Height)
            {
                if (off != null) off.Dispose();
                off = new Bitmap(Math.Max(dirty.Width, b.LogoW * 2 + 16), Math.Max(dirty.Height, b.LogoH * 2 + 16), PixelFormat.Format32bppPArgb);
            }
            using (var g = Graphics.FromImage(off))
            {
                g.Clear(bg);
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                if (b.Current != null)
                    g.DrawImage(b.Current, new RectangleF(nr.X - dirty.X, nr.Y - dirty.Y, b.LogoW, b.LogoH));
            }
            if (screenG == null) screenG = CreateGraphics();
            screenG.CompositingMode = CompositingMode.SourceCopy;
            screenG.InterpolationMode = InterpolationMode.NearestNeighbor;
            screenG.DrawImage(off, dirty, new Rectangle(0, 0, dirty.Width, dirty.Height), GraphicsUnit.Pixel);
            prev = nr;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(bg);
            if (b.Current != null)
            {
                e.Graphics.InterpolationMode = InterpolationMode.Bilinear;
                e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
                e.Graphics.DrawImage(b.Current, new RectangleF((float)b.X, (float)b.Y, b.LogoW, b.LogoH));
            }
        }

        bool IsSaver { get { return previewParent == IntPtr.Zero; } }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!IsSaver) return;
            Point p = Cursor.Position;
            if (mouseStart == null) { mouseStart = p; return; }
            if (Math.Abs(p.X - mouseStart.Value.X) > 6 || Math.Abs(p.Y - mouseStart.Value.Y) > 6) Program.Quit = true;
        }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (IsSaver) Program.Quit = true; }
        protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); if (IsSaver) Program.Quit = true; }
        protected override void OnKeyDown(KeyEventArgs e) { base.OnKeyDown(e); if (IsSaver) Program.Quit = true; }
        protected override bool ProcessDialogKey(Keys keyData) { if (IsSaver) { Program.Quit = true; return true; } return base.ProcessDialogKey(keyData); }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (screenG != null) screenG.Dispose();
                if (off != null) off.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // ---------------------------------------------------------------- settings (HKCU\Software\DVDScreensaver)
    class Settings
    {
        const string KeyPath = @"Software\DVDScreensaver";
        public double Speed = 1.25;
        public int SizePercent = 15;
        public int CornerAssist = 2;
        public Color Background = Color.Black;
        public List<string> Logos = new List<string>();

        public static string LogoDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DVDScreensaver", "logos"); }
        }

        public static Settings Load()
        {
            var s = new Settings();
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(KeyPath))
                {
                    if (k == null) return s;
                    double d;
                    if (double.TryParse(Convert.ToString(k.GetValue("Speed", "1.25")), NumberStyles.Float, CultureInfo.InvariantCulture, out d))
                        s.Speed = Math.Max(1.0, Math.Min(10.0, d));

                    int sz;
                    if (int.TryParse(Convert.ToString(k.GetValue("Size", "15")), NumberStyles.Integer, CultureInfo.InvariantCulture, out sz))
                        s.SizePercent = Math.Max(5, Math.Min(50, sz));

                    int ca;
                    if (int.TryParse(Convert.ToString(k.GetValue("CornerAssist", "2")), NumberStyles.Integer, CultureInfo.InvariantCulture, out ca))
                        s.CornerAssist = Math.Max(0, Math.Min(10, ca));

                    try { s.Background = ColorTranslator.FromHtml(Convert.ToString(k.GetValue("Background", "#000000"))); } catch { }
                    var arr = k.GetValue("Logos") as string[];
                    if (arr != null) foreach (var p in arr) if (File.Exists(p)) s.Logos.Add(p);
                }
            }
            catch { }
            return s;
        }

        public void Save()
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(KeyPath))
            {
                k.SetValue("Speed", Speed.ToString("0.##", CultureInfo.InvariantCulture));
                k.SetValue("Size", SizePercent, RegistryValueKind.DWord);
                k.SetValue("CornerAssist", CornerAssist, RegistryValueKind.DWord);
                k.SetValue("Background", string.Format("#{0:X2}{1:X2}{2:X2}", Background.R, Background.G, Background.B));
                k.SetValue("Logos", Logos.ToArray(), RegistryValueKind.MultiString);
            }
        }
    }

    class SettingsForm : Form
    {
        readonly Settings s;
        readonly TrackBar speed;
        readonly Label speedVal;
        readonly TrackBar sizeBar;
        readonly Label sizeVal;
        readonly TrackBar cornerBar;
        readonly Label cornerVal;
        readonly Button bgBtn;
        readonly ListBox list;
        Color bg;
        readonly List<string> pendingDelete = new List<string>();

        public SettingsForm(Settings settings)
        {
            s = settings;
            bg = s.Background;
            Text = "DVD Screensaver — параметры";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96f, 96f);
            Font = new Font("Segoe UI", 9f);
            ClientSize = new Size(430, 485);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            var lblSpeed = new Label { Text = "Скорость", Location = new Point(16, 20), AutoSize = true };
            speed = new TrackBar { Minimum = 4, Maximum = 40, TickFrequency = 4, SmallChange = 1, LargeChange = 2,
                                   Location = new Point(120, 12), Width = 240,
                                   Value = Math.Max(4, Math.Min(40, (int)Math.Round(s.Speed * 4))) };
            speedVal = new Label { Location = new Point(366, 20), AutoSize = true };
            speed.ValueChanged += (o, e) => UpdateSpeedLabel();
            UpdateSpeedLabel();

            var lblSize = new Label { Text = "Размер логотипа", Location = new Point(16, 62), AutoSize = true };
            sizeBar = new TrackBar { Minimum = 5, Maximum = 50, TickFrequency = 5, SmallChange = 1, LargeChange = 5,
                                     Location = new Point(120, 54), Width = 240,
                                     Value = Math.Max(5, Math.Min(50, s.SizePercent)) };
            sizeVal = new Label { Location = new Point(366, 62), AutoSize = true };
            sizeBar.ValueChanged += (o, e) => UpdateSizeLabel();
            UpdateSizeLabel();

            var lblCorner = new Label { Text = "Тяга к углам", Location = new Point(16, 104), AutoSize = true };
            cornerBar = new TrackBar { Minimum = 0, Maximum = 10, TickFrequency = 1, SmallChange = 1, LargeChange = 2,
                                       Location = new Point(120, 96), Width = 240,
                                       Value = Math.Max(0, Math.Min(10, s.CornerAssist)) };
            cornerVal = new Label { Location = new Point(366, 104), AutoSize = true };
            cornerBar.ValueChanged += (o, e) => UpdateCornerLabel();
            UpdateCornerLabel();

            var lblBg = new Label { Text = "Фон", Location = new Point(16, 152), AutoSize = true };
            bgBtn = new Button { Location = new Point(120, 146), Size = new Size(120, 28), FlatStyle = FlatStyle.Flat };
            bgBtn.Click += (o, e) =>
            {
                using (var cd = new ColorDialog { Color = bg, FullOpen = true })
                    if (cd.ShowDialog(this) == DialogResult.OK) { bg = cd.Color; UpdateBgButton(); }
            };
            var bgReset = new Button { Text = "Чёрный", Location = new Point(248, 146), Size = new Size(80, 28) };
            bgReset.Click += (o, e) => { bg = Color.Black; UpdateBgButton(); };
            UpdateBgButton();

            var grp = new GroupBox { Text = "Свои логотипы (PNG / JPG)", Location = new Point(12, 188), Size = new Size(406, 215) };
            list = new ListBox { Location = new Point(12, 24), Size = new Size(270, 145), HorizontalScrollbar = true };
            foreach (var p in s.Logos) list.Items.Add(new LogoItem(p));
            var add = new Button { Text = "Добавить…", Location = new Point(292, 24), Size = new Size(100, 28) };
            var rem = new Button { Text = "Удалить", Location = new Point(292, 58), Size = new Size(100, 28) };
            var clr = new Button { Text = "Очистить", Location = new Point(292, 92), Size = new Size(100, 28) };
            var hint = new Label { Text = "Пусто — классический логотип DVD, меняющий цвет.\nСвои картинки чередуются при каждом ударе о край.",
                                   Location = new Point(12, 174), Size = new Size(382, 34) };
            add.Click += (o, e) => AddLogos();
            rem.Click += (o, e) => { if (list.SelectedItem != null) { pendingDelete.Add(((LogoItem)list.SelectedItem).Path); list.Items.Remove(list.SelectedItem); } };
            clr.Click += (o, e) => { foreach (LogoItem it in list.Items) pendingDelete.Add(it.Path); list.Items.Clear(); };
            grp.Controls.AddRange(new Control[] { list, add, rem, clr, hint });

            var credit = new LinkLabel { Text = "по мотивам github.com/mabenj/dvd-screensaver", Location = new Point(14, 412), AutoSize = true };
            credit.LinkClicked += (o, e) => { try { Process.Start("https://github.com/mabenj/dvd-screensaver"); } catch { } };

            var preview = new Button { Text = "Просмотр", Location = new Point(12, 442), Size = new Size(100, 28) };
            preview.Click += (o, e) => { Apply(); try { Process.Start(Application.ExecutablePath, "/s"); } catch { } };
            var ok = new Button { Text = "ОК", Location = new Point(232, 442), Size = new Size(90, 28), DialogResult = DialogResult.OK };
            var cancel = new Button { Text = "Отмена", Location = new Point(328, 442), Size = new Size(90, 28), DialogResult = DialogResult.Cancel };
            ok.Click += (o, e) => { Apply(); Close(); };
            cancel.Click += (o, e) => Close();
            AcceptButton = ok; CancelButton = cancel;

            Controls.AddRange(new Control[] {
                lblSpeed, speed, speedVal,
                lblSize, sizeBar, sizeVal,
                lblCorner, cornerBar, cornerVal,
                lblBg, bgBtn, bgReset,
                grp, credit, preview, ok, cancel
            });
        }

        void UpdateSpeedLabel() { speedVal.Text = (speed.Value / 4.0).ToString("0.00", CultureInfo.InvariantCulture); }
        void UpdateSizeLabel() { sizeVal.Text = sizeBar.Value + "%"; }
        void UpdateCornerLabel() { cornerVal.Text = cornerBar.Value.ToString(CultureInfo.InvariantCulture); }

        void UpdateBgButton()
        {
            bgBtn.BackColor = bg;
            bgBtn.ForeColor = (bg.R * 0.299 + bg.G * 0.587 + bg.B * 0.114) > 140 ? Color.Black : Color.White;
            bgBtn.Text = string.Format("#{0:X2}{1:X2}{2:X2}", bg.R, bg.G, bg.B);
        }

        void AddLogos()
        {
            using (var ofd = new OpenFileDialog { Multiselect = true, Title = "Выберите логотипы",
                                                  Filter = "Изображения|*.png;*.jpg;*.jpeg;*.bmp;*.gif|Все файлы|*.*" })
            {
                if (ofd.ShowDialog(this) != DialogResult.OK) return;
                Directory.CreateDirectory(Settings.LogoDir);
                foreach (var src in ofd.FileNames)
                {
                    try
                    {
                        using (var test = Image.FromFile(src)) { }
                        string dst = Path.Combine(Settings.LogoDir, Guid.NewGuid().ToString("N").Substring(0, 8) + "_" + Path.GetFileName(src));
                        File.Copy(src, dst);
                        list.Items.Add(new LogoItem(dst));
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(this, "Не удалось добавить " + Path.GetFileName(src) + ":\n" + ex.Message, Text,
                                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                }
            }
        }

        void Apply()
        {
            s.Speed = speed.Value / 4.0;
            s.SizePercent = sizeBar.Value;
            s.CornerAssist = cornerBar.Value;
            s.Background = bg;
            s.Logos.Clear();
            foreach (LogoItem it in list.Items) s.Logos.Add(it.Path);
            try { s.Save(); }
            catch (Exception ex) { MessageBox.Show(this, "Не удалось сохранить настройки: " + ex.Message, Text); }
            foreach (var p in pendingDelete) { if (!s.Logos.Contains(p)) try { File.Delete(p); } catch { } }
            pendingDelete.Clear();
        }

        class LogoItem
        {
            public readonly string Path;
            public LogoItem(string p) { Path = p; }
            public override string ToString()
            {
                string n = System.IO.Path.GetFileName(Path);
                int i = n.IndexOf('_');
                return i == 8 ? n.Substring(9) : n;
            }
        }
    }

    // ---------------------------------------------------------------- Win32 helpers
    static class Native
    {
        [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr v);
        [DllImport("shcore.dll")] static extern int SetProcessDpiAwareness(int v);
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        [DllImport("dwmapi.dll")] static extern int DwmFlush();
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
        [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr mon, int type, out uint x, out uint y);
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")] static extern int GetDeviceCaps(IntPtr dc, int idx);

        [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
        [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }

        static bool dwmOk = true;
        static bool IsWin { get { return Environment.OSVersion.Platform == PlatformID.Win32NT; } }

        public static void EnableDpiAwareness()
        {
            if (!IsWin) return;
            try { if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return; } catch { }
            try { if (SetProcessDpiAwareness(2) == 0) return; } catch { }
            try { SetProcessDPIAware(); } catch { }
        }

        public static bool WaitForVBlank()
        {
            if (!IsWin || !dwmOk) return false;
            try { return DwmFlush() == 0; }
            catch { dwmOk = false; return false; }
        }

        public static double RefreshRate()
        {
            if (!IsWin) return 60;
            try
            {
                IntPtr dc = GetDC(IntPtr.Zero);
                int hz = GetDeviceCaps(dc, 116);
                ReleaseDC(IntPtr.Zero, dc);
                return hz > 1 ? hz : 60;
            }
            catch { return 60; }
        }

        public static double DpiScaleFor(Rectangle r)
        {
            if (!IsWin) return 1;
            try
            {
                var pt = new POINT { X = r.Left + r.Width / 2, Y = r.Top + r.Height / 2 };
                IntPtr mon = MonitorFromPoint(pt, 2);
                uint x, y;
                if (GetDpiForMonitor(mon, 0, out x, out y) == 0 && x > 0) return x / 96.0;
            }
            catch { }
            try { using (var g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX / 96.0; } catch { return 1; }
        }

        public static Rectangle ClientRect(IntPtr h)
        {
            try { RECT r; if (GetClientRect(h, out r)) return new Rectangle(0, 0, r.R - r.L, r.B - r.T); } catch { }
            return Rectangle.Empty;
        }
    }
}
