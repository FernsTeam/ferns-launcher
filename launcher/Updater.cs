// Updater.cs - FernsLauncher self-update, run from Main before any window.
//
// gamejoin.<domain>/v1/launcher-update/ serves three files:
//   manifest.txt       "ferns-launcher-update 1\nchannel <prod|dev>\nversion <a.b.c.d>\nsize <n>\nsha256 <hex>\n"
//   manifest.sig       base64 RSA-3072 PKCS#1 v1.5 signature over the exact bytes of manifest.txt, SHA-256
//   FernsLauncher.exe  the new launcher
// The launcher replaces itself only when the signature verifies against PublicKeyXml below, the channel is its
// own, the version is strictly newer than its own (no rollback to an older signed build), and the download
// matches the manifest's size and SHA-256. The private key lives only on the publisher's PC
// (%USERPROFILE%\.ferns\launcher-update-key.xml), so whoever controls the server or the network can withhold an
// update but cannot push one.
//
// Swap: the running exe is renamed to <exe>.old (Windows allows renaming a running image), the verified download
// takes its name, and it is started with the same arguments plus FERNS_LAUNCHER_UPDATED=1 in its environment so
// it does not check again. Any failure -- no network, 404 (nothing published), bad signature -- logs one line and
// the launcher carries on as it is.

using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace FernsLauncher
{
    static class Updater
    {
        const string PublicKeyXml =
            "<RSAKeyValue><Modulus>t9OFV8MHU5wVEFRQS0A1Fk4uqG8iCledftXSgblsOiEOLLYKY+9depvKQ9IKoNOvKNLozwH1WbxvUGJWCVs6gLkVz0Rx" +
            "Mk+ow5iQaEjkBiM9JqRvoEoMIbhYDlcT/dTHY0K3VYh9MX8iTYW/Brns76py3EQHrENFvETV+MCMWsE0i+EJbnMhcgAtxoobiQ8MIy27ZApNktpd" +
            "qcd4hec7BY1mc8/flZkYvKFomtosI29ZKtq6Q+wyS6QDRCRc2HVd8LhK2RqCHeaLkOVOPw2b7jIeUvocpmRdvujye0KqQzSU8recEPLoYGTT0nsn" +
            "1eE6yg6I3yLqabKLHLbQ1G23YJ/U/TN2BjYwsho0h4lsMiZmE/9TWXCMZ/2og1kR+tR/0lry90XfL/j4B+yoGVNFGDDZGHEXjUbz3GB1IHovXuJA" +
            "q3pZJCEzxNu1wom11WJGaLxMzQUFTYv9tCWBt2oqB51+7/NrAV4ccESutjddzGxVvAc3DrUzUr/doUpACv5p</Modulus>" +
            "<Exponent>AQAB</Exponent></RSAKeyValue>";

        const string UpdatedEnv = "FERNS_LAUNCHER_UPDATED";
        const int MaxManifestBytes = 4096;
        const int MaxExeBytes = 64 * 1024 * 1024;

        static string BaseUrl { get { return "https://gamejoin." + Env.Domain + "/v1/launcher-update/"; } }

        // true = a newer launcher was started and this process should exit now
        public static bool Run(string[] args)
        {
            string self = Assembly.GetExecutingAssembly().Location;
            // the elevated copy step of InstallElevated (below): this process is the verified new launcher
            if (args.Length == 2 && args[0] == InstallArg) {
                Environment.ExitCode = InstallOver(self, args[1]) ? 0 : 1;
                return true;
            }
            TryDelete(self + ".old");
            TryDelete(self + ".new");
            if (Environment.GetEnvironmentVariable(UpdatedEnv) == "1") {
                Log.Line("[update] started by an update, version " + CurrentVersion());
                return false;
            }
            try {
                return Check(self, args);
            } catch (Exception ex) {
                Log.Line("[update] skipped: " + ex.GetType().Name + ": " + ex.Message);
                return false;
            }
        }

        static Version CurrentVersion() { return Assembly.GetExecutingAssembly().GetName().Version; }

        static bool Check(string self, string[] args)
        {
            byte[] manifest;
            try { manifest = Fetch(BaseUrl + "manifest.txt", MaxManifestBytes, 5000); }
            catch (WebException ex) {
                var r = ex.Response as HttpWebResponse;
                Log.Line("[update] no manifest (" + (r != null ? "HTTP " + (int)r.StatusCode : ex.Status.ToString()) + ")");
                return false;
            }
            byte[] sig = Convert.FromBase64String(Encoding.ASCII.GetString(Fetch(BaseUrl + "manifest.sig", MaxManifestBytes, 5000)).Trim());
            if (!Verify(manifest, sig)) { Log.Line("[update] manifest signature does NOT verify - ignored"); return false; }

            var m = Regex.Match(Encoding.UTF8.GetString(manifest),
                "\\Aferns-launcher-update 1\nchannel ([a-z]+)\nversion ([0-9]+\\.[0-9]+\\.[0-9]+\\.[0-9]+)\nsize ([0-9]{1,9})\nsha256 ([0-9a-f]{64})\n\\z");
            if (!m.Success) { Log.Line("[update] manifest format not understood - ignored"); return false; }
            string channel = m.Groups[1].Value;
            Version version = new Version(m.Groups[2].Value);
            long size = long.Parse(m.Groups[3].Value);
            string sha = m.Groups[4].Value;
            if (channel != Env.Tag) { Log.Line("[update] manifest is for channel " + channel + ", this is " + Env.Tag); return false; }
            if (version <= CurrentVersion()) { Log.Line("[update] up to date (" + CurrentVersion() + ", server " + version + ")"); return false; }
            if (size <= 0 || size > MaxExeBytes) { Log.Line("[update] manifest size out of range"); return false; }

            Log.Line("[update] " + CurrentVersion() + " -> " + version + ", downloading");
            // ?v=<sha256>: a CDN keys its cache on the full URL, so each release is a new URL and a cached older exe
            // (Cloudflare kept one for 4 h on ferns.rest, 2026-10-05) can never be served against a newer manifest
            byte[] exe = Fetch(BaseUrl + "FernsLauncher.exe?v=" + sha, (int)size, 60000);
            if (exe.Length != size || Hex(SHA256.Create().ComputeHash(exe)) != sha) {
                Log.Line("[update] download does not match the manifest (" + exe.Length + " bytes) - ignored");
                return false;
            }

            string fresh = self + ".new", old = self + ".old";
            try {
                File.WriteAllBytes(fresh, exe);
                File.Move(self, old);
                try { File.Move(fresh, self); }
                catch { File.Move(old, self); throw; }
            } catch (UnauthorizedAccessException ex) {
                // the install folder is not writable by this user (measured on prod 2026-10-05: an install under
                // D:\Player answered "access denied", so that launcher could never update)
                TryDelete(fresh);
                Log.Line("[update] install folder not writable (" + ex.Message + "); asking Windows for permission");
                if (!InstallElevated(self, exe, version)) return false;
            }

            var psi = new ProcessStartInfo(self, QuoteArgs(args)) { UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(self) };
            psi.EnvironmentVariables[UpdatedEnv] = "1";
            Process.Start(psi);
            Log.Line("[update] installed " + version + ", restarted");
            return true;
        }

        const string InstallArg = "--ferns-install-update";

        // Writes the verified exe to %LOCALAPPDATA%\Ferns\update and runs THAT copy elevated (one UAC prompt) to
        // replace `self`. Only the copy step is elevated: this process waits for it and then restarts the launcher
        // itself, so the launcher and the client keep running as the user.
        static bool InstallElevated(string self, byte[] exe, Version version)
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ferns", "update");
            Directory.CreateDirectory(dir);
            string staged = Path.Combine(dir, "FernsLauncher-" + Guid.NewGuid().ToString("N") + ".exe");
            // %LOCALAPPDATA% is writable by anything running as this user, so the staged file must not be
            // replaceable before the elevated start. Written, closed, then re-opened READ-only with FileShare.Read
            // (no other writer, no rename, no delete -- and Windows refuses to run an image someone holds open for
            // writing, so the hold itself must be read-only), its bytes re-checked against the verified update,
            // and held until the elevated copy has finished.
            using (var w = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None)) w.Write(exe, 0, exe.Length);
            using (var hold = new FileStream(staged, FileMode.Open, FileAccess.Read, FileShare.Read))
            try {
                var onDisk = new byte[exe.Length + 1];
                int got = 0, n;
                while (got < onDisk.Length && (n = hold.Read(onDisk, got, onDisk.Length - got)) > 0) got += n;
                bool same = got == exe.Length;
                for (int i = 0; same && i < exe.Length; ++i) same = onDisk[i] == exe[i];
                if (!same) { Log.Line("[update] staged update changed on disk - not installing"); return false; }
                var psi = new ProcessStartInfo(staged, InstallArg + " \"" + self + "\"") { UseShellExecute = true, Verb = "runas" };
                using (var p = Process.Start(psi)) {
                    if (!p.WaitForExit(60000) || p.ExitCode != 0) {
                        Log.Line("[update] elevated install did not complete");
                        return false;
                    }
                }
            } catch (System.ComponentModel.Win32Exception ex) {
                Log.Line("[update] elevated install declined or failed: " + ex.Message);   // 1223 = the user said no
                return false;
            } finally {
                hold.Dispose();
                TryDelete(staged);
            }
            return true;
        }

        // Elevated: put this exe (the verified update) in place of `target`. Only a launcher exe is accepted.
        static bool InstallOver(string self, string target)
        {
            try {
                target = Path.GetFullPath(target);
                if (!target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    || !Path.GetFileName(target).StartsWith("FernsLauncher", StringComparison.OrdinalIgnoreCase)
                    || !File.Exists(target)) return false;
                TryDelete(target + ".old");
                File.Move(target, target + ".old");
                try { File.Copy(self, target); }
                catch { File.Move(target + ".old", target); throw; }
                return true;
            } catch {
                return false;
            }
        }

        internal static bool Verify(byte[] data, byte[] sig)
        {
            // provider type 24 (PROV_RSA_AES): the default PROV_RSA_FULL cannot do SHA-256 signatures
            using (var rsa = new RSACryptoServiceProvider(new CspParameters(24))) {
                rsa.PersistKeyInCsp = false;
                rsa.FromXmlString(PublicKeyXml);
                return rsa.VerifyData(data, "SHA256", sig);
            }
        }

        internal static byte[] Fetch(string url, int maxBytes, int timeoutMs)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Timeout = timeoutMs; req.ReadWriteTimeout = timeoutMs;
            req.UserAgent = "FernsLauncher/" + CurrentVersion();
            req.AllowAutoRedirect = false;
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var s = resp.GetResponseStream())
            using (var ms = new MemoryStream()) {
                var buf = new byte[65536];
                int n;
                while ((n = s.Read(buf, 0, buf.Length)) > 0) {
                    if (ms.Length + n > maxBytes) throw new InvalidDataException(url + " is larger than " + maxBytes + " bytes");
                    ms.Write(buf, 0, n);
                }
                return ms.ToArray();
            }
        }

        internal static string Hex(byte[] b)
        {
            var sb = new StringBuilder(b.Length * 2);
            foreach (byte x in b) sb.Append(x.ToString("x2"));
            return sb.ToString();
        }

        static string QuoteArgs(string[] args)
        {
            var sb = new StringBuilder();
            foreach (string a in args) {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append('"').Append(a.Replace("\"", "")).Append('"');
            }
            return sb.ToString();
        }

        static void TryDelete(string path)
        {
            // the previous process may still be exiting; the next start retries
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }
}
