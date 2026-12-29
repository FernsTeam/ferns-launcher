// Log.cs - the launcher's log file, and the report that is sent when a launch fails or something crashes.
//
// Log: %LOCALAPPDATA%\Ferns\launcher_logs\launcher_<yyyymmdd_hhmmss>_<pid>.log

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace FernsLauncher
{
    static class Log
    {
        static readonly object gate = new object();
        static StreamWriter w;
        public static string PathName = "";

        public static void Init()
        {
            // from the environment: older launchers pointed the shell folder elsewhere while the client started
            string local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (string.IsNullOrEmpty(local)) local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string name = "launcher_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Process.GetCurrentProcess().Id + ".log";
            foreach (var dir in new[] { Path.Combine(local, @"Ferns\launcher_logs"),
                                        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "launcher_logs") }) {
                try {
                    Directory.CreateDirectory(dir);
                    w = new StreamWriter(Path.Combine(dir, name), false, new UTF8Encoding(false));
                    w.AutoFlush = true;
                    PathName = Path.Combine(dir, name);
                    break;
                } catch { w = null; }
            }
        }

        public static void Line(string s)
        {
            lock (gate) {
                if (w == null) return;
                try { w.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff ") + s); } catch { }
            }
        }

        // after a failed Win32 call
        public static void Fail(string what, int err)
        {
            Line("[err] FAILED: " + what + ": error " + err + " (" + new Win32Exception(err).Message + ")");
            if (err == 5) Line("[err]   hint: access denied - antivirus or another security tool is blocking this launcher");
            if (err == 225 || err == 226) Line("[err]   hint: Windows flagged the file - check Windows Security > Protection history");
        }

        // ---- failure report -------------------------------------------------------------------------
        // POSTs the END of this log to gamejoin.<domain>/v1/launcher-report.php (64 KiB cap, first line must be the magic, 3 an hour / 10 a day per caller).
        // At most one per launch, so a failure loop cannot spam. The Windows user name is replaced
        // with <user> (it is in every path).
        // Returns the server's report id, "" when nothing was sent.
        const int kReportMaxBytes = 60000;
        static int reported;

        // at most one report per launch
        public static void NewLaunch() { reported = 0; }

        public static string Report(string reason)
        {
            if (Interlocked.Exchange(ref reported, 1) != 0) return "";
            Line("[report] " + reason);
            try {
                string log = "";
                if (PathName.Length > 0)
                    using (var fs = new FileStream(PathName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var rd = new StreamReader(fs, Encoding.UTF8)) log = rd.ReadToEnd();
                string user = Environment.UserName ?? "";
                if (user.Length >= 2) log = Regex.Replace(log, Regex.Escape(user), "<user>", RegexOptions.IgnoreCase);

                string head = "ferns-launcher-report 1\nbuild: " + Env.Tag + " " + typeof(Log).Assembly.GetName().Version +
                              "\nwindows: " + Environment.OSVersion.VersionString + "\nreason: " + reason.Replace('\n', ' ').Replace('\r', ' ') + "\n\n";
                byte[] lb = Encoding.UTF8.GetBytes(log);
                int room = kReportMaxBytes - Encoding.UTF8.GetByteCount(head);
                if (lb.Length > room) {
                    // keep the tail, where the failure is; start it on a line boundary ('\n' is never inside a UTF-8 sequence)
                    int from = lb.Length - room;
                    while (from < lb.Length && lb[from - 1] != (byte)'\n') from++;
                    log = "[... earlier lines cut ...]\n" + Encoding.UTF8.GetString(lb, from, lb.Length - from);
                }
                // the server refuses control characters other than tab / CR / LF
                string body = Regex.Replace(head + log, "[\\x00-\\x08\\x0B\\x0C\\x0E-\\x1F\\x7F]", "?");
                byte[] data = Encoding.UTF8.GetBytes(body);

                var req = (HttpWebRequest)WebRequest.Create(Env.ReportBase + "launcher-report.php");
                req.Method = "POST";
                req.ContentType = "text/plain; charset=utf-8";
                req.UserAgent = "FernsLauncher/" + typeof(Log).Assembly.GetName().Version + " (" + Env.Tag + ")";
                req.Timeout = 10000; req.ReadWriteTimeout = 10000;
                req.ContentLength = data.Length;
                using (var s = req.GetRequestStream()) s.Write(data, 0, data.Length);
                using (var resp = req.GetResponse())
                using (var rd = new StreamReader(resp.GetResponseStream())) {
                    var m = Regex.Match(rd.ReadToEnd(), "\"id\"\\s*:\\s*\"([0-9a-f]{16})\"");
                    string id = m.Success ? m.Groups[1].Value : "";
                    Line("[report] sent, id " + (id.Length > 0 ? id : "(none in reply)"));
                    return id;
                }
            } catch (Exception ex) {
                Line("[report] not sent: " + ex.Message);
                return "";
            }
        }

        // what to tell the player after a failure
        public static string ReportNote(string id)
        {
            return id.Length > 0 ? " - a report was sent (id " + id + ")" : " - send %LOCALAPPDATA%\\Ferns\\launcher_logs";
        }

        public static string NtStatusName(uint code)
        {
            switch (code) {
            case 0x00000000: return "normal exit";
            case 0xC0000005: return "STATUS_ACCESS_VIOLATION (crash)";
            case 0xC0000409: return "STATUS_STACK_BUFFER_OVERRUN / fail-fast (crash)";
            case 0xC000001D: return "STATUS_ILLEGAL_INSTRUCTION (crash)";
            case 0xC00000FD: return "STATUS_STACK_OVERFLOW (crash)";
            case 0xC0000135: return "STATUS_DLL_NOT_FOUND (missing DLL)";
            case 0xC0000142: return "STATUS_DLL_INIT_FAILED";
            case 0xC000013A: return "STATUS_CONTROL_C_EXIT (closed)";
            case 0xC0000417: return "STATUS_INVALID_CRUNTIME_PARAMETER (crash)";
            case 0xC0000374: return "STATUS_HEAP_CORRUPTION (crash)";
            case 0x80000003: return "STATUS_BREAKPOINT (crash)";
            case 0x40010004: return "DBG_TERMINATE_PROCESS (killed by another process)";
            case 0x00000001: return "exit code 1 (killed by Task Manager / TerminateProcess, or a normal error exit)";
            default: return "unknown";
            }
        }
    }
}
