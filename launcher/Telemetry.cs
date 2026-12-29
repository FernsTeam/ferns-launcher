// Telemetry.cs - one anonymous event per launch and per game exit, so launch failures and crashes can be counted.
//
// POSTs {"event","result","code","version","seconds"} to gamejoin.<domain>/v1/launcher-event.php. No account, computer name, path, place or id of any kind is in it.
//   launch  started | cancelled | failed | died (the game closed right after it was started)
//   exit    normal | crash | killed | other
// Sending waits at most a few seconds and never fails a launch. FERNS_NO_TELEMETRY=1 turns it off.

using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;

namespace FernsLauncher
{
    static class Telemetry
    {
        // blocks for up to 4 s: call it from a background thread
        public static void Send(string ev, string result, uint code, double seconds)
        {
            if (Environment.GetEnvironmentVariable("FERNS_NO_TELEMETRY") == "1") return;
            try {
                string version = typeof(Telemetry).Assembly.GetName().Version.ToString();
                byte[] data = Encoding.ASCII.GetBytes("{\"event\":\"" + ev + "\",\"result\":\"" + result + "\",\"code\":\"" +
                    string.Format("0x{0:X8}", code) + "\",\"version\":\"" + version + "\",\"seconds\":" +
                    Math.Max(0, seconds).ToString("0.0", CultureInfo.InvariantCulture) + "}");
                var req = (HttpWebRequest)WebRequest.Create(Env.ReportBase + "launcher-event.php");
                req.Method = "POST";
                req.ContentType = "text/plain";
                req.UserAgent = "FernsLauncher/" + version + " (" + Env.Tag + ")";
                req.Timeout = 4000; req.ReadWriteTimeout = 4000;
                req.ContentLength = data.Length;
                using (var s = req.GetRequestStream()) s.Write(data, 0, data.Length);
                using (req.GetResponse()) { }
            } catch (Exception ex) { Log.Line("[telemetry] not sent: " + ex.Message); }
        }

        // A real crash, as opposed to a normal exit (0) or somebody ending the process. Measured on 96 launcher logs:
        // the client always exits with 0 when the player closes it.
        public static bool IsCrash(uint code)
        {
            return code == 0x80000003 || code == 0x40000015 || code == 0xE06D7363
                || (code >= 0xC0000000 && code < 0xD0000000 && code != 0xC000013A);
        }

        public static string ExitResult(uint code)
        {
            if (code == 0) return "normal";
            if (IsCrash(code)) return "crash";
            return code == 1 || code == 0xFFFFFFFF || code == 0xC000013A || code == 0x40010004 ? "killed" : "other";
        }
    }
}
