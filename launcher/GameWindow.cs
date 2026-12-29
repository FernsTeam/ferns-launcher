// GameWindow.cs - gives the running client's window our name and icon.
//
// The client calls its window "Roblox" and draws the Roblox icon. Both are set from outside with the ordinary window
// messages; no game file or game memory is touched. The icons belong to this process, which lives until the client exits.

using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace FernsLauncher
{
    static class GameWindow
    {
        const uint WM_SETTEXT = 0x0C, WM_GETICON = 0x7F, WM_SETICON = 0x80;
        const string Stock = "Roblox", Name = "Ferns";
        static Icon big, small;

        // Runs on its own thread until exited() is true. The client can make or rename its window again at any time
        // (joining a game does), so this keeps looking.
        public static void Watch(int pid, Func<bool> exited)
        {
            var t = new Thread(() => {
                try {
                    big = Load(GetSystemMetrics(11)); small = Load(GetSystemMetrics(49));   // SM_CXICON, SM_CXSMICON
                    bool logged = false;
                    var since = DateTime.UtcNow;
                    while (!exited()) {
                        if (Apply(pid) && !logged) { logged = true; Log.Line("game window named"); }
                        Thread.Sleep((DateTime.UtcNow - since).TotalSeconds < 60 ? 100 : 1000);
                    }
                } catch (Exception ex) { Log.Line("could not name the game window: " + ex.Message); }
            });
            t.IsBackground = true;
            t.Start();
        }

        static Icon Load(int size)
        {
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("ferns.ico"))
                return new Icon(s, size, size);
        }

        // true = a window was changed
        static bool Apply(int pid)
        {
            bool changed = false;
            EnumWindows((h, l) => {
                uint owner;
                GetWindowThreadProcessId(h, out owner);
                if (owner != pid || !IsWindowVisible(h) || GetWindow(h, 4 /*GW_OWNER*/) != IntPtr.Zero) return true;
                var text = new StringBuilder(64);
                GetWindowTextW(h, text, text.Capacity);
                string now = text.ToString();
                if (now != Stock && now != Name) return true;   // some other window of the client
                IntPtr r;
                if (now == Stock) { SendMessageTimeoutW(h, WM_SETTEXT, IntPtr.Zero, Name, 2, 500, out r); changed = true; }
                changed |= SetIcon(h, 1, big.Handle) | SetIcon(h, 0, small.Handle);
                return true;
            }, IntPtr.Zero);
            return changed;
        }

        static bool SetIcon(IntPtr h, int which, IntPtr icon)
        {
            IntPtr now, r;
            if (SendMessageTimeoutW(h, WM_GETICON, (IntPtr)which, IntPtr.Zero, 2 /*SMTO_ABORTIFHUNG*/, 500, out now) == IntPtr.Zero || now == icon) return false;
            SendMessageTimeoutW(h, WM_SETICON, (IntPtr)which, icon, 2, 500, out r);
            return true;
        }

        delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc f, IntPtr l);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageTimeoutW(IntPtr h, uint msg, IntPtr w, string l, uint flags, uint ms, out IntPtr r);
        [DllImport("user32.dll")] static extern IntPtr SendMessageTimeoutW(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint ms, out IntPtr r);
    }
}
