// FernsNativeSetup.cs - installs the launcher for this Windows user. No administrator rights are asked for.
//
//   - puts FernsLauncher.exe (carried inside this exe) in %LOCALAPPDATA%\Ferns\Player
//   - registers the ferns2026:// link for the website's Play button
//   - makes a desktop and a Start menu shortcut, and an entry in Windows' list of installed apps
// The launcher downloads the game itself on its first start. Uninstalling removes all of the above.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

static class Program
{
    const string Scheme = "ferns2026";
    const string AppName = "Ferns Player";
    const string ClientVersion = "0.742.0.7421053";
    const string LauncherResource = "FernsLauncher.exe";
    const string UninstallName = "FernsUninstall.exe";
    static readonly string DefaultDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ferns", "Player");

    [STAThread]
    static void Main(string[] args)
    {
        bool silent = Has(args, "--silent");
        bool uninstall = Has(args, "--uninstall");
        string dir = Value(args, "--dir") ?? DefaultDir;
        bool register = !Has(args, "--no-register");
        bool shortcuts = !Has(args, "--no-shortcuts");
        bool launch = !Has(args, "--no-launch");

        if (uninstall)
        {
            Uninstall(dir);
            return;
        }
        if (silent)
        {
            Install(dir, register, shortcuts, launch);
            return;
        }

        Application.EnableVisualStyles();
        var form = new Form
        {
            Text = "Ferns Setup",
            ClientSize = new Size(420, 190),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterScreen,
            BackColor = Color.FromArgb(15, 17, 23),
            ForeColor = Color.FromArgb(230, 237, 243),
            MaximizeBox = false,
            MinimizeBox = false,
            Font = new Font("Segoe UI", 9f),
        };
        var title = new Label
        {
            Text = "Ferns Player " + ClientVersion,
            Font = new Font("Segoe UI Semibold", 14f),
            ForeColor = Color.White,
            Location = new Point(20, 22),
            AutoSize = true,
        };
        var note = new Label
        {
            Text = "Installs the launcher. The 0.742 client assets download on first Play.\nURI scheme: ferns2026://",
            ForeColor = Color.FromArgb(160, 170, 185),
            Location = new Point(20, 62),
            Size = new Size(380, 44),
        };
        var status = new Label
        {
            Text = "Install folder: " + dir,
            ForeColor = Color.FromArgb(125, 133, 144),
            Location = new Point(20, 112),
            Size = new Size(380, 22),
            AutoEllipsis = true,
        };
        var install = new Button
        {
            Text = "Install",
            Location = new Point(220, 145),
            Size = new Size(90, 28),
            DialogResult = DialogResult.OK,
        };
        var cancel = new Button
        {
            Text = "Cancel",
            Location = new Point(316, 145),
            Size = new Size(84, 28),
            DialogResult = DialogResult.Cancel,
        };
        form.Controls.AddRange(new Control[] { title, note, status, install, cancel });
        form.AcceptButton = install;
        form.CancelButton = cancel;
        if (form.ShowDialog() != DialogResult.OK) return;

        try
        {
            Install(dir, register, shortcuts, launch);
            MessageBox.Show("Ferns Player installed.\n\n" + dir, "Ferns Setup",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show("Install failed: " + ex.Message, "Ferns Setup",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    static bool Has(string[] args, string name)
    {
        foreach (string a in args) if (string.Equals(a, name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    static string Value(string[] args, string name)
    {
        for (int i = 0; i + 1 < args.Length; i++)
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        return null;
    }

    static string LauncherPath(string dir) { return Path.Combine(dir, "FernsLauncher.exe"); }

    static void Install(string dir, bool register, bool shortcuts, bool launch)
    {
        dir = Path.GetFullPath(dir);
        Directory.CreateDirectory(dir);
        ExtractLauncher(LauncherPath(dir));
        string version = Path.Combine(dir, "ferns_client_version.txt");
        string player = Path.Combine(dir, "RobloxPlayerBeta.exe");
        // no game in the folder yet: forget the version an older install left, so the launcher downloads all of it
        if (!File.Exists(version) || !File.Exists(player)) File.WriteAllText(version, "0\n");
        if (register) RegisterProtocol(LauncherPath(dir));
        if (shortcuts) CreateShortcuts(LauncherPath(dir));
        CopyUninstaller(dir);
        WriteUninstallEntry(dir);
        if (launch) Process.Start(new ProcessStartInfo(LauncherPath(dir)) { WorkingDirectory = dir, UseShellExecute = true });
    }

    static void ExtractLauncher(string target)
    {
        using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(LauncherResource))
        {
            if (s == null) throw new InvalidOperationException("embedded launcher missing");
            using (FileStream o = File.Create(target)) s.CopyTo(o);
        }
    }

    static void RegisterProtocol(string launcher)
    {
        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + Scheme))
        {
            k.SetValue("", "URL:Ferns Player");
            k.SetValue("URL Protocol", "");
            using (RegistryKey c = k.CreateSubKey(@"shell\open\command"))
                c.SetValue("", "\"" + launcher + "\" \"%1\"");
        }
    }

    static void CreateShortcuts(string launcher)
    {
        CreateLink(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppName + ".lnk"), launcher);
        string start = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppName);
        Directory.CreateDirectory(start);
        CreateLink(Path.Combine(start, AppName + ".lnk"), launcher);
    }

    static void CreateLink(string link, string target)
    {
        try
        {
            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            object shell = Activator.CreateInstance(shellType);
            object shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { link });
            Type shortcutType = shortcut.GetType();
            shortcutType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { target });
            shortcutType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { Path.GetDirectoryName(target) });
            shortcutType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { AppName });
            shortcutType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
        }
        catch { }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool DeleteFileW(string name);

    static void CopyUninstaller(string dir)
    {
        string self = Application.ExecutablePath;
        string target = Path.Combine(dir, UninstallName);
        if (!string.Equals(self, target, StringComparison.OrdinalIgnoreCase)) File.Copy(self, target, true);
        // File.Copy carries the browser's Zone.Identifier ADS onto the copy; the
        // uninstaller is a local artifact, not a download, and must not be
        // re-prompted by SmartScreen when the user removes the app.
        DeleteFileW(target + ":Zone.Identifier");
    }

    static void WriteUninstallEntry(string dir)
    {
        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Uninstall\FernsPlayer"))
        {
            k.SetValue("DisplayName", AppName + " " + ClientVersion);
            k.SetValue("DisplayVersion", ClientVersion);
            k.SetValue("Publisher", "Ferns");
            k.SetValue("InstallLocation", dir);
            k.SetValue("DisplayIcon", LauncherPath(dir));
            k.SetValue("URLInfoAbout", "https://ferns.club");
            k.SetValue("HelpLink", "https://ferns.club/support");
            k.SetValue("UninstallString", "\"" + Path.Combine(dir, UninstallName) + "\" --uninstall");
            k.SetValue("NoModify", 1, RegistryValueKind.DWord);
            k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
    }

    static void Uninstall(string dir)
    {
        dir = Path.GetFullPath(dir);
        try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\" + Scheme, false); } catch { }
        try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\FernsPlayer", false); } catch { }
        try { File.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppName + ".lnk")); } catch { }
        try { Directory.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppName), true); } catch { }
        foreach (string name in new[] { "FernsLauncher", "RobloxPlayerBeta" })
        {
            foreach (Process p in Process.GetProcessesByName(name))
            {
                try
                {
                    if (p.MainModule.FileName.StartsWith(dir, StringComparison.OrdinalIgnoreCase)) p.Kill();
                }
                catch { }
            }
        }
        Process.Start(new ProcessStartInfo("cmd.exe",
            "/c timeout /t 2 /nobreak >nul & rmdir /s /q \"" + dir + "\"") {
            CreateNoWindow = true,
            UseShellExecute = false,
        });
    }
}
