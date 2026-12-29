// GameClient.cs - starts RobloxPlayerBeta.exe and waits for it to end.
//
// The game is started like any other program. The launcher does not read or change its memory: which servers it talks
// to is decided by the files in the client folder.

using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace FernsLauncher
{
    static class GameClient
    {
        const uint INFINITE = 0xFFFFFFFF;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct STARTUPINFO {
            public int cb; public string lpReserved, lpDesktop, lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CreateProcessW(string app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags,
                                          IntPtr env, string cwd, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)] static extern uint WaitForSingleObject(IntPtr h, uint ms);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetExitCodeProcess(IntPtr h, out uint code);

        static string CommandLine(string playerPath, long placeId)
        {
            return "\"" + playerPath + "\" \"roblox://experiences/start?placeId=" + (placeId > 0 ? placeId : 1) + "\"";
        }

        // Removes RUNASADMIN from the per-user compatibility layers of `exe` (what the Compatibility tab's "Run this
        // program as an administrator" box writes). Returns true if a mark was removed.
        static bool ClearRunAsAdmin(string exe)
        {
            const string key = @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";
            try {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key, true)) {
                    if (k == null) return false;
                    foreach (string name in k.GetValueNames()) {
                        if (!string.Equals(Path.GetFullPath(name), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase)) continue;
                        string v = k.GetValue(name) as string ?? "";
                        var kept = new System.Collections.Generic.List<string>();
                        foreach (string t in v.Split(' '))
                            if (t.Length > 0 && !string.Equals(t, "RUNASADMIN", StringComparison.OrdinalIgnoreCase)) kept.Add(t);
                        if (kept.Count == (v.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)).Length) return false;
                        // a lone "~" is only the layer-list prefix; nothing is left to apply
                        if (kept.Count == 0 || (kept.Count == 1 && kept[0] == "~")) k.DeleteValue(name, false);
                        else k.SetValue(name, string.Join(" ", kept.ToArray()));
                        Log.Line("removed the per-user \"Run as administrator\" mark from " + name);
                        return true;
                    }
                }
            } catch (Exception ex) { Log.Line("could not clear the run-as-administrator mark: " + ex.Message); }
            return false;
        }

        // Starts the client. Returns its pid (0 = failed; the reason is in the log and in error). onExit(exitCode,
        // secondsAlive) is called on its own thread when the client ends.
        public static int Start(string clientDir, long placeId, Action<uint, double> onExit, out string error)
        {
            error = "";
            string player = Path.Combine(clientDir, "RobloxPlayerBeta.exe");
            Log.Line("windows " + Environment.OSVersion.VersionString + ", cpus=" + Environment.ProcessorCount +
                     ", 64-bit=" + Environment.Is64BitProcess);
            Log.Line("exe: " + Process.GetCurrentProcess().MainModule.FileName);
            try { Log.Line("client: " + player + " " + new FileInfo(player).Length + " bytes"); }
            catch { Log.Line("client: " + player + " MISSING"); }

            var cmd = new StringBuilder(CommandLine(player, placeId));
            Log.Line("client command line: " + cmd);
            var si = new STARTUPINFO { cb = Marshal.SizeOf(typeof(STARTUPINFO)) };
            PROCESS_INFORMATION pi;
            DateTime launched = DateTime.UtcNow;
            bool started = CreateProcessW(null, cmd, IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, clientDir, ref si, out pi);
            int e = started ? 0 : Marshal.GetLastWin32Error();
            // 740 = ERROR_ELEVATION_REQUIRED: the client exe is marked "Run this program as an administrator"
            // (Compatibility tab), which CreateProcess cannot honour. Seen on prod 2026-10-05. The per-user mark is
            // removed and the start retried once; a machine-wide mark needs the player to untick it.
            if (!started && e == 740 && ClearRunAsAdmin(player)) {
                cmd = new StringBuilder(CommandLine(player, placeId));
                started = CreateProcessW(null, cmd, IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, clientDir, ref si, out pi);
                e = started ? 0 : Marshal.GetLastWin32Error();
            }
            if (!started) {
                Log.Fail("CreateProcess(RobloxPlayerBeta.exe)", e);
                error = e == 5 ? "Blocked by antivirus or a security tool"
                      : e == 740 ? "Windows is set to run the game as administrator: right-click RobloxPlayerBeta.exe in the Ferns folder, Properties > Compatibility, untick \"Run this program as an administrator\""
                      : "Could not start the game (error " + e + ")";
                return 0;
            }
            CloseHandle(pi.hThread);
            int pid = pi.dwProcessId;
            Log.Line("client started, pid " + pid);

            IntPtr hProc = pi.hProcess;
            var t = new Thread(() => {
                WaitForSingleObject(hProc, INFINITE);
                uint code; GetExitCodeProcess(hProc, out code);
                CloseHandle(hProc);
                double secs = (DateTime.UtcNow - launched).TotalSeconds;
                Log.Line(string.Format("client exited after {0:0} s with code 0x{1:X8} = {2}", secs, code, Log.NtStatusName(code)));
                if (code != 0 && secs < 30)
                    Log.Line("  the client died during startup - send this file plus the newest log in the client's logs folder");
                if (onExit != null) onExit(code, secs);
            });
            t.IsBackground = true;
            t.Start();
            return pid;
        }
    }
}
