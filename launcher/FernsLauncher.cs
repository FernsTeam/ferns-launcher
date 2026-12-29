// FernsLauncher.cs - the program's entry point and window logic. One source for two builds:
//   FernsLauncher.exe     /define:PROD  -> ferns.club, the launcher players use
//   FernsLauncherDev.exe  (no define)   -> ferns.rest, a test server; shows a plainer window with test settings
//
// What a start does, in this order:
//   1. replace this exe with a newer signed one, if there is one (Updater.cs)
//   2. register the ferns2026:// link the website's Play button uses, for this Windows user only
//   3. write the server address into the client folder's AppSettings.xml
//   4. close a Ferns client that is still running, then bring the client files up to date (ClientUpdate.cs)
//   5. start the game (GameClient.cs), name its window (GameWindow.cs) and hide until it ends

using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

// The version comes from version.txt (build.ps1); Updater.cs compares against it.

namespace FernsLauncher
{
    static class Env
    {
#if PROD
        public const string Domain = "ferns.club";
        public const string Title = "Ferns";
        public const string Tag = "prod";
        // players log in inside the game; picking a name and avatar here exists on the test server only
        public const bool PickIdentity = false;
#else
        public const string Domain = "ferns.rest";
        public const string Title = "Ferns (dev)";
        public const string Tag = "dev";
        public const bool PickIdentity = true;
#endif
        public const string OtherDomain = Domain == "ferns.club" ? "ferns.rest" : "ferns.club";
        public static string PrefsUrl { get { return "https://gamejoin." + Domain + "/v1/join-prefs.php"; } }
        public static string BaseUrl { get { return "http://www." + Domain; } }
        // FERNS_REPORT_URL sends a test run's reports and telemetry somewhere else
        public static string ReportBase { get {
            string o = Environment.GetEnvironmentVariable("FERNS_REPORT_URL");
            return !string.IsNullOrEmpty(o) ? o.TrimEnd('/') + "/" : "https://gamejoin." + Domain + "/v1/";
        } }
        // the website launch scheme 
        public const string Scheme = Domain == "ferns.club" ? "ferns2026" : "ferns2026dev";
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; // Tls12
            // one log per launcher run, from the start, so a launcher crash has something to report
            Log.Init();
            // a newer signed launcher replaces this exe and is started in its place (Updater.cs)
            if (Updater.Run(args)) return;
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => Crashed(e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Crashed(e.ExceptionObject as Exception);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            RegisterWebsiteScheme();
            // the website's Play button opens ferns2026://play/<placeid>; anything else, or no argument, starts the client without a place
            // older links carry a login ticket after the place. It is not used: the player logs in inside the game.
            long placeId = 0;
            if (args.Length > 0) {
                var m = Regex.Match(args[0].Trim(), "^" + Env.Scheme + "://play/([1-9][0-9]{0,17})(?:/[A-Za-z0-9_-]{16,200})?/?$",
                                    RegexOptions.IgnoreCase);
                if (m.Success) placeId = long.Parse(m.Groups[1].Value);
            }
            Application.Run(new MainForm(placeId));
        }

        // an exception nothing caught, on any thread: log it, report it, tell the player, leave
        static int crashed;
        static void Crashed(Exception ex)
        {
            if (Interlocked.Exchange(ref crashed, 1) != 0) return;
            Log.Line("[err] launcher crashed: " + ex);
            string id = Log.Report("launcher crashed: " + (ex == null ? "(no exception object)" : ex.GetType().Name + ": " + ex.Message));
            try { MessageBox.Show("The launcher crashed" + Log.ReportNote(id) + ".", Env.Title + " Launcher", MessageBoxButtons.OK, MessageBoxIcon.Error); } catch { }
            Environment.Exit(1);
        }

        // HKCU\Software\Classes\<scheme> -> this exe, rewritten on every start so a moved install keeps working.
        // Its own scheme, not the older launcher's, so both can stay installed side by side.
        static void RegisterWebsiteScheme()
        {
            try {
                string exe = Application.ExecutablePath;
                using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + Env.Scheme)) {
                    k.SetValue("", "URL:" + Env.Title + " Protocol");
                    k.SetValue("URL Protocol", "");
                    using (var i = k.CreateSubKey("DefaultIcon")) i.SetValue("", "\"" + exe + "\",0");
                    using (var c = k.CreateSubKey(@"shell\open\command")) c.SetValue("", "\"" + exe + "\" \"%1\"");
                }
            } catch { }
        }
    }

    class MainForm : Form
    {
        static readonly Color Bg = Color.FromArgb(15, 17, 23);
        static readonly Color Field = Color.FromArgb(33, 38, 45);
        static readonly Color Border = Color.FromArgb(48, 54, 61);
        static readonly Color Text1 = Color.FromArgb(230, 237, 243);
        static readonly Color Text2 = Color.FromArgb(125, 133, 144);
        static readonly Color Accent = Color.FromArgb(56, 139, 253);

        readonly string clientDir = AppDomain.CurrentDomain.BaseDirectory;
        readonly string settingsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Ferns", "launcher_" + Env.Tag + ".txt");

        TextBox nameBox, avatarBox, serverBox, portBox;
        Button playBtn, closeBtn;
        Label status;
        StartView view;                 // prod: the whole window; null in the dev build
        Panel barBack, barFill;
        System.Windows.Forms.Timer anim;
        int barPos; bool barRight = true;
        Point dragFrom;

        // One start of the client. Each launch has its own, so a late exit of the previous client cannot end this one.
        class ClientRun
        {
            public volatile bool Failed;       // could not be started, or died right away
            public volatile bool Exited;       // set by GameClient when the client process ends
            public volatile bool WaitDone;     // StartShared stopped watching: a death after this is reported by onExit
            public uint Code; public double Secs;   // valid once Exited is set
            public string ReportId = "";
            public volatile bool Reported;     // the exit has been reported, the window may react to it
        }
        ClientRun run;                  // the current launch
        Stopwatch launchClock;          // since the current launch began
        volatile bool busy;             // Launch is running
        volatile bool cancelled;        // Cancel was pressed, this process is on its way out
        bool handedOff;                 // UI thread only: the window is hidden and waits for the client to exit
        readonly long websitePlaceId;   // > 0: started from the website, join this place without asking

        public MainForm(long websitePlaceId)
        {
            this.websitePlaceId = websitePlaceId;
            Text = Env.Title + " Launcher";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            if (!Env.PickIdentity) { BuildStartView(); return; }
            // the server IP/port row: everything below it moves down by dy
            const int dy = 54, w = 400, cw = w - 2;
            ClientSize = new Size(w, 330 + dy);
            BackColor = Border;            // 1 px frame around the inner panel
            Padding = new Padding(1);

            var main = new Panel { Dock = DockStyle.Fill, BackColor = Bg };
            Controls.Add(main);
            main.MouseDown += (s, e) => dragFrom = e.Location;
            main.MouseMove += (s, e) => { if (e.Button == MouseButtons.Left) Location = new Point(Left + e.X - dragFrom.X, Top + e.Y - dragFrom.Y); };

            const int logoSize = 48;
            var logo = new PictureBox { Location = new Point((cw - logoSize) / 2, 18), Size = new Size(logoSize, logoSize),
                                        SizeMode = PictureBoxSizeMode.Zoom };
            if (Icon != null) { try { logo.Image = new Icon(Icon, 256, 256).ToBitmap(); } catch { } }
            main.Controls.Add(logo);

            main.Controls.Add(new Label {
                Text = Env.Title, Font = new Font("Segoe UI Semibold", 12f), ForeColor = Text1,
                Location = new Point(0, 70), Size = new Size(cw, 30), TextAlign = ContentAlignment.MiddleCenter });

            nameBox = MakeBox(122); avatarBox = MakeBox(172);
            main.Controls.Add(MakeLabel("In-game name (3-20 letters, digits, _; empty = automatic)", 104));
            main.Controls.Add(nameBox);
            main.Controls.Add(MakeLabel("Wear the avatar of this Roblox username (empty = default)", 154));
            main.Controls.Add(avatarBox);
            main.Controls.Add(MakeLabel("Server IP and port (empty = the default Ferns server)", 204));
            serverBox = MakeBox(222); serverBox.Width = 240;
            portBox = MakeBox(222); portBox.Left = 280; portBox.Width = 90; portBox.Text = "53640";
            main.Controls.Add(serverBox); main.Controls.Add(portBox);

            status = new Label {
                Text = "Ready", Font = new Font("Segoe UI", 9f), ForeColor = Text2,
                Location = new Point(10, 208 + dy), Size = new Size(cw - 20, 20), TextAlign = ContentAlignment.MiddleCenter,
                AutoEllipsis = true };
            main.Controls.Add(status);

            const int barW = 278;
            barBack = new Panel { BackColor = Field, Location = new Point((cw - barW) / 2, 234 + dy), Size = new Size(barW, 3), Visible = false };
            barFill = new Panel { BackColor = Accent, Location = new Point(0, 0), Size = new Size(barW / 3, 3) };
            barBack.Controls.Add(barFill);
            main.Controls.Add(barBack);

            int bx = (cw - (2 * 114 + 12)) / 2, by = 252 + dy;
            playBtn = MakeButton("Play", new Point(bx, by), true);
            playBtn.Click += (s, e) => StartPlay();
            closeBtn = MakeButton("Close", new Point(bx + 126, by), false);
            closeBtn.Click += (s, e) => Close();
            main.Controls.Add(playBtn); main.Controls.Add(closeBtn);
            AcceptButton = playBtn;
            if (websitePlaceId > 0) Shown += (s, e) => StartPlay();

            main.Controls.Add(new Label {
                Text = "https://" + Env.Domain + "/", Font = new Font("Segoe UI", 8f), ForeColor = Color.FromArgb(72, 79, 88),
                Location = new Point(0, 302 + dy), Size = new Size(cw, 18), TextAlign = ContentAlignment.MiddleCenter });

            anim = new System.Windows.Forms.Timer { Interval = 10 };
            anim.Tick += (s, e) => {
                int max = barBack.Width - barFill.Width;
                barPos += barRight ? 2 : -2;
                if (barPos >= max) { barPos = max; barRight = false; }
                if (barPos <= 0) { barPos = 0; barRight = true; }
                barFill.Left = barPos;
            };

            LoadSettings();
        }

        void BuildStartView()
        {
            // The middle of the monitor the mouse is on, at that monitor's own scale. Left to Windows, a launcher opened on
            // a monitor with another scale than the main one was shrunk after it had been placed, so it sat off centre.
            var screen = Screen.FromPoint(Cursor.Position);
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.Manual;
            Padding = Padding.Empty;
            view = new StartView(ScaleOf(screen)) { Location = Point.Empty };
            ClientSize = view.Size;
            Rectangle area = screen.WorkingArea;
            Location = new Point(area.X + (area.Width - Width) / 2, area.Y + (area.Height - Height) / 2);
            Controls.Add(view);
            view.PlayClicked += StartPlay;
            view.CancelClicked += CancelLaunch;
            view.ExitClicked += Close;
            view.MinimizeClicked += () => WindowState = FormWindowState.Minimized;
            // straight into the game, with or without a place
            Shown += (s, e) => { if (!busy) StartPlay(); };
        }

        static float ScaleOf(Screen screen)
        {
            try {
                uint x, y;
                var middle = new Point(screen.Bounds.X + screen.Bounds.Width / 2, screen.Bounds.Y + screen.Bounds.Height / 2);
                if (GetDpiForMonitor(MonitorFromPoint(middle, 2), 0, out x, out y) == 0 && x > 0) return x / 96f;
            } catch { }   // before Windows 8.1 there is one scale for all monitors
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX / 96f;
        }

        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(Point p, uint flags);
        [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);

        [StructLayout(LayoutKind.Sequential)] struct WinRect { public int Left, Top, Right, Bottom; }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x2E0 /*WM_DPICHANGED*/ && view != null) {
                // moved to a monitor with another scale: draw at that scale, in the place Windows suggests
                var to = (WinRect)Marshal.PtrToStructure(m.LParam, typeof(WinRect));
                view.SetScale((m.WParam.ToInt64() & 0xFFFF) / 96f);
                SetBounds(to.Left, to.Top, view.Width, view.Height);
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        // A borderless window has no taskbar minimize and no shadow of its own.
        protected override CreateParams CreateParams
        {
            get {
                var p = base.CreateParams;
                p.Style |= 0x20000;        // WS_MINIMIZEBOX
                p.ClassStyle |= 0x20000;   // CS_DROPSHADOW
                return p;
            }
        }

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int round = 2;   // DWMWA_WINDOW_CORNER_PREFERENCE = DWMWCP_ROUND; an error before Windows 11
            if (!Env.PickIdentity) try { DwmSetWindowAttribute(Handle, 33, ref round, 4); } catch { }
        }

        // Closing the window while a launch runs is a cancel too (Alt+F4, the taskbar, Task Manager).
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (view != null && busy && !handedOff && e.CloseReason != CloseReason.WindowsShutDown) { e.Cancel = true; CancelLaunch(); }
            base.OnFormClosing(e);
        }

        // Stops a launch: closes a client that was already started, then leaves. Holding ClientUpdate.Gate means no
        // game file is half replaced and no client is being started at that moment.
        void CancelLaunch()
        {
            if (cancelled) return;
            cancelled = true;
            Hide();
            Log.Line("cancelled by the player");
            double secs = launchClock.Elapsed.TotalSeconds;
            var t = new Thread(() => {
                Monitor.Enter(ClientUpdate.Gate);
                CloseOwnClient();
                Telemetry.Send("launch", "cancelled", 0, secs);
                Environment.Exit(0);
            });
            t.IsBackground = false;
            t.Start();
        }

        void CloseOwnClient()
        {
            // only OUR client: a real Roblox install also runs as RobloxPlayerBeta.exe and must survive this.
            // laucnher.exe is what older builds of this launcher started; one may still be watching a client.
            foreach (var pname in new[] { "RobloxPlayerBeta", "laucnher" }) {
                foreach (var p in Process.GetProcessesByName(pname)) {
                    try {
                        string path = p.MainModule.FileName;
                        if (path.StartsWith(clientDir, StringComparison.OrdinalIgnoreCase)) { p.Kill(); p.WaitForExit(3000); }
                    } catch { }
                }
            }
        }

        Label MakeLabel(string text, int y)
        {
            return new Label { Text = text, Font = new Font("Segoe UI", 8.5f), ForeColor = Text2,
                Location = new Point(30, y), Size = new Size(340, 16) };
        }

        TextBox MakeBox(int y)
        {
            return new TextBox { Location = new Point(30, y), Width = 340, BackColor = Field, ForeColor = Text1,
                BorderStyle = BorderStyle.FixedSingle, Font = new Font("Segoe UI", 10f) };
        }

        Button MakeButton(string text, Point at, bool primary)
        {
            var b = new Button { Text = text, Location = at, Size = new Size(114, 36), FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI Semibold", 9f), Cursor = Cursors.Hand,
                BackColor = primary ? Accent : Field, ForeColor = primary ? Color.White : Color.FromArgb(201, 209, 217) };
            b.FlatAppearance.BorderColor = primary ? Accent : Border;
            return b;
        }

        void LoadSettings()
        {
            try {
                if (!File.Exists(settingsPath)) return;
                var lines = File.ReadAllLines(settingsPath);
                if (lines.Length > 0) nameBox.Text = lines[0];
                if (lines.Length > 1) avatarBox.Text = lines[1];
                if (serverBox != null && lines.Length > 2) serverBox.Text = lines[2];
                if (portBox != null && lines.Length > 3 && lines[3].Length > 0) portBox.Text = lines[3];
            } catch { }
        }

        void SaveSettings(string name, string avatar, string server, string port)
        {
            try {
                Directory.CreateDirectory(Path.GetDirectoryName(settingsPath));
                File.WriteAllLines(settingsPath, new[] { name, avatar, server, port });
            } catch { }
        }

        void SetStatus(string text)
        {
            if (InvokeRequired) { BeginInvoke(new Action<string>(SetStatus), text); return; }
            if (view != null) view.SetDetail(text); else status.Text = text;
        }

        void SetBusy(bool busy)
        {
            if (InvokeRequired) { BeginInvoke(new Action<bool>(SetBusy), busy); return; }
            this.busy = busy;
            // the only way back out of busy is a launch that failed
            if (view != null) {
                view.Set(busy ? StartView.Mode.Busy : StartView.Mode.Failed);
                if (!busy && !cancelled && !Visible) { Show(); Activate(); }   // the game got a window, then died
                return;
            }
            playBtn.Enabled = !busy; nameBox.Enabled = !busy; avatarBox.Enabled = !busy;
            // only the status line and the bar while launching; the buttons come back if the launch fails
            playBtn.Visible = !busy; closeBtn.Visible = !busy;
            if (serverBox != null) { serverBox.Enabled = !busy; portBox.Enabled = !busy; }
            barBack.Visible = busy;
            if (busy) anim.Start(); else anim.Stop();
        }

        void StartPlay()
        {
            string name = nameBox != null ? nameBox.Text.Trim() : "", avatar = avatarBox != null ? avatarBox.Text.Trim() : "";
            if (name.Length > 0 && !Regex.IsMatch(name, "^[A-Za-z0-9_]{3,20}$")) {
                SetStatus("Name must be 3-20 letters, digits or underscores");
                return;
            }
            string server = serverBox != null ? serverBox.Text.Trim() : "";
            string portText = portBox != null ? portBox.Text.Trim() : "";
            int port = 0;
            if (server.Length > 0 && (!int.TryParse(portText, out port) || port < 1 || port > 65535)) {
                SetStatus("Port must be a number from 1 to 65535");
                return;
            }
            if (view == null) SaveSettings(name, avatar, server, portText);
            SetBusy(true);
            handedOff = false;
            launchClock = Stopwatch.StartNew();
            Log.NewLaunch();
            var mine = run = new ClientRun();
            var t = new Thread(() => {
                bool started = false;
                try { started = Launch(mine, name, avatar, server, port); }
                catch (Exception ex) {
                    Log.Line("[err] launch failed: " + ex);
                    SetStatus("Error: " + ex.Message + Log.ReportNote(Log.Report("launch threw " + ex.GetType().Name + ": " + ex.Message)));
                }
                // hide, do not close: this process waits for the game to end, to report a crash
                if (started) { Thread.Sleep(2500); BeginInvoke(new Action(HandOff)); return; }
                SetBusy(false);
                if (!cancelled && !mine.Failed) Telemetry.Send("launch", "failed", 0, launchClock.Elapsed.TotalSeconds);
            });
            t.IsBackground = true;
            t.Start();
        }

        bool Launch(ClientRun mine, string name, string avatar, string server, int port)
        {
            long avatarId = 0;
            if (Env.PickIdentity && avatar.Length > 0) {
                SetStatus("Looking up avatar...");
                try { avatarId = ResolveUserId(avatar); } catch { }
            }

            // The server takes an IPv4 address only, so a host name is resolved here.
            string serverIp = "";
            if (Env.PickIdentity && server.Length > 0) {
                IPAddress lit;
                if (IPAddress.TryParse(server, out lit) && lit.AddressFamily == AddressFamily.InterNetwork) serverIp = lit.ToString();
                else {
                    SetStatus("Looking up " + server + "...");
                    try {
                        foreach (var a in Dns.GetHostAddresses(server))
                            if (a.AddressFamily == AddressFamily.InterNetwork) { serverIp = a.ToString(); break; }
                    } catch { }
                }
                if (serverIp.Length == 0) { SetStatus("Server must be an IPv4 address or a host name with one"); return false; }
            }

            if (Env.PickIdentity) {
                SetStatus("Saving join settings...");
                int ok = SendPrefs(name, avatarId, serverIp, serverIp.Length > 0 ? port : 0);
                if (ok == 0 && serverIp.Length > 0) { SetStatus("Could not save the server choice - try again"); return false; }
                SetStatus(ok > 0 ? (serverIp.Length > 0 ? "Joining " + serverIp + ":" + port : "Name and avatar saved")
                                 : "Could not save name/avatar, joining with defaults");
                Thread.Sleep(600);
            }

            SetStatus("Preparing client for " + Env.Domain + "...");
            WriteAppSettings();

            CloseOwnClient();

            // the client is closed now, so its files can be replaced (ClientUpdate.cs; never blocks the launch)
            ClientUpdate.Run(clientDir, SetStatus);
            if (!File.Exists(Path.Combine(clientDir, "RobloxPlayerBeta.exe"))) {
                SetStatus("Client update did not install RobloxPlayerBeta.exe");
                return false;
            }

            SetStatus("Launching...");
            StartShared(mine, websitePlaceId);
            if (mine.Failed) return false;   // keep the window open on the failure message
            SetStatus("Game starting - if nothing happens, the server may be down");
            return true;
        }

        static long ResolveUserId(string username)
        {
            string body = "{\"usernames\":[\"" + username.Replace("\\", "").Replace("\"", "") + "\"],\"excludeBannedUsers\":false}";
            var req = (HttpWebRequest)WebRequest.Create("https://users.roblox.com/v1/usernames/users");
            req.Method = "POST"; req.ContentType = "application/json"; req.Timeout = 10000;
            byte[] b = Encoding.UTF8.GetBytes(body);
            using (var s = req.GetRequestStream()) s.Write(b, 0, b.Length);
            using (var resp = req.GetResponse())
            using (var r = new StreamReader(resp.GetResponseStream())) {
                var m = Regex.Match(r.ReadToEnd(), "\"id\"\\s*:\\s*(\\d+)");
                return m.Success ? long.Parse(m.Groups[1].Value) : 0;
            }
        }

        // The client may reach Cloudflare over either address
        // family, so post over both with curl.exe (ships with Windows 10 1803+). Returns how many took.
        static int SendPrefs(string name, long avatarId, string serverIp, int serverPort)
        {
            string json = "{\"username\":\"" + name + "\",\"avatarUserId\":" + avatarId +
                          ",\"serverAddress\":\"" + serverIp + "\",\"serverPort\":" + serverPort + "}";
            string tmp = Path.GetTempFileName();
            int ok = 0;
            try {
                File.WriteAllText(tmp, json);
                string curl = Path.Combine(Environment.SystemDirectory, "curl.exe");
                if (File.Exists(curl)) {
                    foreach (var fam in new[] { "-4", "-6" }) {
                        var psi = new ProcessStartInfo(curl,
                            "-s " + fam + " --max-time 8 -H \"Content-Type: application/json\" --data-binary \"@" + tmp + "\" " + Env.PrefsUrl) {
                            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
                        using (var p = Process.Start(psi)) {
                            string outp = p.StandardOutput.ReadToEnd();
                            p.WaitForExit(10000);
                            if (outp.Contains("\"ok\":true")) ok++;
                        }
                    }
                } else {
                    var req = (HttpWebRequest)WebRequest.Create(Env.PrefsUrl);
                    req.Method = "POST"; req.ContentType = "application/json"; req.Timeout = 8000;
                    byte[] b = Encoding.UTF8.GetBytes(json);
                    using (var s = req.GetRequestStream()) s.Write(b, 0, b.Length);
                    using (var resp = req.GetResponse())
                    using (var r = new StreamReader(resp.GetResponseStream()))
                        if (r.ReadToEnd().Contains("\"ok\":true")) ok++;
                }
            } catch { }
            try { File.Delete(tmp); } catch { }
            return ok;
        }

        void WriteAppSettings()
        {
            string xml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n<Settings>\r\n\t<ContentFolder>content</ContentFolder>\r\n" +
                         "\t<BaseUrl>" + Env.BaseUrl + "</BaseUrl>\r\n</Settings>\r\n";
            string path = Path.Combine(clientDir, "AppSettings.xml");
            if (File.Exists(path) && File.ReadAllText(path) == xml) return;
            File.WriteAllText(path, xml, new UTF8Encoding(false));
        }

        // On exit the client can start "Roblox in systray mode", and the exe it starts is the player's real Roblox install,
        // which then waits for a player that never comes. Turning that setting off in the Ferns client's own
        // <domain>_appStorage.json prevents it; the real Roblox keeps its settings in another file.
        // Returns the path it wrote ("" on failure).
        static string DisableTrayOnExit(string robloxDataDir)
        {
            try {
                string dir = Path.Combine(robloxDataDir, "LocalStorage");
                string path = Path.Combine(dir, Env.Domain + "_appStorage.json");
                const string kv = "\"MinimizeToTray\":\"false\"";
                string json = File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8).Trim() : "";
                if (json.Length < 2 || json[0] != '{') json = "{}";
                var existing = new Regex("\"MinimizeToTray\"\\s*:\\s*\"[^\"]*\"");
                if (existing.IsMatch(json)) json = existing.Replace(json, kv, 1);
                else json = json == "{}" ? "{" + kv + "}" : "{" + kv + "," + json.Substring(1);
                Directory.CreateDirectory(dir);
                File.WriteAllText(path, json, new UTF8Encoding(false));
                return path;
            } catch { return ""; }
        }

        // The client uses the normal %LOCALAPPDATA%\Roblox folder. It puts its domain in front of its file names there, so
        // it keeps ferns.club_* files and never opens the real Roblox's cookies.
        const string ShellFoldersKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders";

        // An older launcher that died between flip and restore left "Local AppData" on a Ferns folder, which moves
        // every app's local data. Put it back to the Windows default.
        static void RepairShellFolder()
        {
            try {
                using (var k = Registry.CurrentUser.OpenSubKey(ShellFoldersKey, true)) {
                    string cur = k == null ? null : (string)k.GetValue("Local AppData", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    if (cur != null && cur.IndexOf(@"\Ferns", StringComparison.OrdinalIgnoreCase) >= 0) {
                        k.SetValue("Local AppData", @"%USERPROFILE%\AppData\Local", RegistryValueKind.ExpandString);
                        Log.Line("restored User Shell Folders\\Local AppData (was " + cur + ")");
                    }
                }
            } catch (Exception ex) { Log.Line("could not check User Shell Folders: " + ex.Message); }
        }

        void StartShared(ClientRun mine, long placeId)
        {
            RepairShellFolder();
            string target = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox");
            Directory.CreateDirectory(target);
            DisableTrayOnExit(target);

            string error;
            int pid;
            lock (ClientUpdate.Gate) pid = GameClient.Start(clientDir, placeId, (code, secs) => {
                mine.Code = code; mine.Secs = secs;
                mine.Exited = true;
                Thread.MemoryBarrier();
                if (mine.WaitDone && !cancelled) {
                    if (Telemetry.IsCrash(code)) mine.ReportId = Log.Report(string.Format("client crashed {0:0} s after launch, code 0x{1:X8} = {2}", secs, code, Log.NtStatusName(code)));
                    else if (DiedDuringStartup(code, secs)) Log.Report(StartupDeath(code, secs));
                }
                if (!cancelled) Telemetry.Send("exit", Telemetry.ExitResult(code), code, secs);
                mine.Reported = true;
                try { BeginInvoke(new Action(() => OnClientExit(mine))); } catch { }   // the window may already be gone
            }, out error);
            if (pid == 0) {
                mine.Failed = true;
                SetStatus(error + Log.ReportNote(Log.Report("client start failed: " + error)));
                Telemetry.Send("launch", "failed", 0, launchClock.Elapsed.TotalSeconds);
                return;
            }
            GameWindow.Watch(pid, () => mine.Exited);
            double shownAfter = 0;
            // give an immediate death a chance to surface in this window before handing off
            DateTime deadline = DateTime.UtcNow.AddSeconds(8);
            bool gameShown = false;
            while (DateTime.UtcNow < deadline && !mine.Exited) {
                Thread.Sleep(250);
                // out of the way once the game is on screen: closing this window now would cancel it
                if (view != null && !gameShown && HasWindow(pid)) { gameShown = true; shownAfter = launchClock.Elapsed.TotalSeconds; BeginInvoke(new Action(Hide)); }
            }
            mine.WaitDone = true;
            Thread.MemoryBarrier();
            // whichever side sees the other's flag reports; Log.Report sends at most once per run
            string id = mine.Exited && DiedDuringStartup(mine.Code, mine.Secs) ? Log.Report(StartupDeath(mine.Code, mine.Secs)) : "";
            bool died = mine.Exited && mine.Code != 0;
            if (died) {
                mine.Failed = true;
                SetStatus(string.Format("Game closed during startup (0x{0:X8})", mine.Code) + Log.ReportNote(id));
            }
            if (cancelled) return;
            double took = shownAfter > 0 ? shownAfter : launchClock.Elapsed.TotalSeconds;
            if (died) Telemetry.Send("launch", "died", mine.Code, took);
            else ThreadPool.QueueUserWorkItem(o => Telemetry.Send("launch", "started", 0, took));
        }

        static bool HasWindow(int pid)
        {
            try { using (var p = Process.GetProcessById(pid)) return p.MainWindowHandle != IntPtr.Zero; }
            catch { return false; }
        }

        // A client that dies within 30 s of the launch is the launcher's business (blocked by antivirus,
        // broken files). Exit code 1 (Task Manager) and 0xFFFFFFFF (TerminateProcess(-1):
        // the next launch of this launcher replacing the client) are kills, not failures, and are not reported.
        static bool DiedDuringStartup(uint code, double secs)
        {
            return code != 0 && code != 1 && code != 0xFFFFFFFF && secs < 30;
        }

        static string StartupDeath(uint code, double secs)
        {
            return string.Format("client died {0:0} s after launch, code 0x{1:X8} = {2}", secs, code, Log.NtStatusName(code));
        }

        // the launch went through: get out of the way, and leave once the client is gone
        void HandOff()
        {
            handedOff = true;
            Hide();
            if (run.Reported) OnClientExit(run);
        }

        void OnClientExit(ClientRun ended)
        {
            if (ended != run || !handedOff) return;
            if (view == null || !Telemetry.IsCrash(ended.Code)) { Close(); return; }
            // it crashed: say so and offer to go back in
            handedOff = false;
            busy = false;
            int min = (int)(ended.Secs / 60);
            view.SetDetail("The game stopped working after " + (min < 1 ? "less than a minute" : min == 1 ? "1 minute" : min + " minutes") + Log.ReportNote(ended.ReportId));
            view.Set(StartView.Mode.Crashed);
            WindowState = FormWindowState.Normal;
            Show();
            Activate();
        }
    }
}
