// ClientUpdate.cs - keeps the CLIENT FOLDER (everything next to the launcher) in step with a signed manifest.
//
// gamejoin.<domain>/v1/client-update/ serves:
//   manifest.txt        "ferns-client-update 1\nchannel <prod|dev>\nversion <n>\n" then one line per entry:
//                         "file <sha256> <size> <relative/path>"   the file must exist with exactly these bytes
//                         "delete <relative/path>"                 remove it if present
//   manifest.sig        base64 RSA-3072 PKCS#1 v1.5 signature over the exact bytes of manifest.txt, SHA-256, made
//                       with the SAME key as the launcher self-update (Updater.cs), so the same trust applies:
//                       whoever controls the server or the network can withhold an update but cannot push one.
//   files/<sha256>      file contents, addressed by their own hash (immutable, so a CDN may cache them).
//
// Runs on every launch, after the client has been closed and before it starts. It acts only when the manifest
// version is strictly newer than the one recorded in ferns_client_version.txt (no rollback to an older signed
// set). It then downloads only the files whose size or SHA-256 differ, checks every download against the
// manifest, and swaps them in all together: each old file is renamed to <name>.ferns-old first, and any failure
// puts every renamed file back. Any problem -- no network, 404 (nothing published), bad signature, a file in
// use -- logs a line and the launch goes ahead on the files already there.
//
// Never touched, whatever the manifest says: the launcher exes (they update themselves), AppSettings.xml (the
// launcher writes it), the version file, the WebView2 browser profile, logs\ and the staging folder.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace FernsLauncher
{
    static class ClientUpdate
    {
        const int MaxManifestBytes = 4 * 1024 * 1024;
        const long MaxFileBytes = 1L << 30;
        const string VersionFile = "ferns_client_version.txt";
        const string StageDir = ".ferns-update";
        const string OldSuffix = ".ferns-old";

        // held while game files are being replaced or the client is being started; see MainForm.CancelLaunch
        public static readonly object Gate = new object();

        // FERNS_CLIENT_UPDATE_URL points a test run at another server; the manifest must still carry a valid signature.
        static string BaseUrl { get {
            string o = Environment.GetEnvironmentVariable("FERNS_CLIENT_UPDATE_URL");
            return !string.IsNullOrEmpty(o) ? o.TrimEnd('/') + "/" : "https://gamejoin." + Env.Domain + "/v1/client-update/";
        } }

        // Immutable blobs are served by R2/Cloudflare; keep the signed manifest on gamejoin.
        // A local test URL overrides both so it stays hermetic.
        static string FilesUrl { get {
            string o = Environment.GetEnvironmentVariable("FERNS_CLIENT_UPDATE_FILES_URL");
            if (!string.IsNullOrEmpty(o)) return o.TrimEnd('/') + "/";
            o = Environment.GetEnvironmentVariable("FERNS_CLIENT_UPDATE_URL");
            if (!string.IsNullOrEmpty(o)) return o.TrimEnd('/') + "/";
            return "https://internalcdn." + Env.Domain + "/client-update/";
        } }

        struct Entry { public bool Delete; public string Sha; public long Size; public string Rel; }

        // status: shown in the launcher window. Returns normally in every case; the launch continues.
        public static void Run(string clientDir, Action<string> status)
        {
            try {
                Check(clientDir, status);
            } catch (Exception ex) {
                Log.Line("[client-update] skipped: " + ex.GetType().Name + ": " + ex.Message);
            } finally {
                TryDeleteDir(Path.Combine(clientDir, StageDir));
            }
        }

        static void Check(string clientDir, Action<string> status)
        {
            clientDir = Path.GetFullPath(clientDir);
            byte[] manifest;
            try { manifest = Updater.Fetch(BaseUrl + "manifest.txt", MaxManifestBytes, 8000); }
            catch (WebException ex) {
                var r = ex.Response as HttpWebResponse;
                Log.Line("[client-update] no manifest (" + (r != null ? "HTTP " + (int)r.StatusCode : ex.Status.ToString()) + ")");
                return;
            }
            byte[] sig = Convert.FromBase64String(Encoding.ASCII.GetString(Updater.Fetch(BaseUrl + "manifest.sig", 4096, 8000)).Trim());
            if (!Updater.Verify(manifest, sig)) { Log.Line("[client-update] manifest signature does NOT verify - ignored"); return; }

            string text = Encoding.UTF8.GetString(manifest);
            var head = Regex.Match(text, "\\Aferns-client-update 1\nchannel ([a-z]+)\nversion ([0-9]{1,10})\n");
            if (!head.Success) { Log.Line("[client-update] manifest format not understood - ignored"); return; }
            if (head.Groups[1].Value != Env.Tag) { Log.Line("[client-update] manifest is for channel " + head.Groups[1].Value + ", this is " + Env.Tag); return; }
            int version = int.Parse(head.Groups[2].Value);
            int installed = InstalledVersion(clientDir);
            bool hasCore = File.Exists(Path.Combine(clientDir, "RobloxPlayerBeta.exe"))
                        && File.Exists(Path.Combine(clientDir, "RobloxPlayerBeta.dll"));
            if (version <= installed && hasCore) return;   // the common case: nothing new, nothing hashed
            if (version <= installed) Log.Line("[client-update] version " + installed + " but RobloxPlayerBeta core is missing - repairing");

            var entries = new List<Entry>();
            foreach (string line in text.Substring(head.Length).Split('\n')) {
                if (line.Length == 0) continue;
                var f = Regex.Match(line, "\\Afile ([0-9a-f]{64}) ([0-9]{1,12}) (.+)\\z");
                var d = Regex.Match(line, "\\Adelete (.+)\\z");
                Entry e;
                if (f.Success) e = new Entry { Sha = f.Groups[1].Value, Size = long.Parse(f.Groups[2].Value), Rel = f.Groups[3].Value };
                else if (d.Success) e = new Entry { Delete = true, Rel = d.Groups[1].Value };
                else { Log.Line("[client-update] bad manifest line - ignored: " + line); return; }
                if (!SafeRel(clientDir, e.Rel)) { Log.Line("[client-update] refused path in manifest: " + e.Rel); return; }
                if (!e.Delete && (e.Size < 0 || e.Size > MaxFileBytes)) { Log.Line("[client-update] size out of range: " + e.Rel); return; }
                entries.Add(e);
            }
            Log.Line("[client-update] version " + installed + " -> " + version + ", " + entries.Count + " entries");

            // what differs from the manifest
            status("Checking game files...");
            var need = new List<Entry>();
            var gone = new List<Entry>();
            long needBytes = 0;
            foreach (var e in entries) {
                string full = FullPath(clientDir, e.Rel);
                if (e.Delete) { if (File.Exists(full)) gone.Add(e); continue; }
                if (File.Exists(full) && new FileInfo(full).Length == e.Size && FileSha(full) == e.Sha) continue;
                need.Add(e);
                needBytes += e.Size;
            }

            // download + verify into the staging folder (same volume, so the swap below is a rename)
            string stage = Path.Combine(clientDir, StageDir);
            Directory.CreateDirectory(stage);
            // Fresh install: one signed-manifest-verified zip is far faster than 2,854 HTTP objects.
            if ((installed == 0 || !hasCore) && need.Count > 100 && TryBundle(clientDir, stage, entries, version, status)) return;
            // A SHA is staged once even when several paths share the same bytes.
            var unique = new List<Entry>();
            var seen = new HashSet<string>();
            long uniqueBytes = 0;
            foreach (var e in need) {
                if (!seen.Add(e.Sha)) continue;
                unique.Add(e);
                uniqueBytes += e.Size;
            }
            ServicePointManager.DefaultConnectionLimit = 16;
            ServicePointManager.Expect100Continue = false;
            int completed = 0;
            long done = 0;
            object statusLock = new object();
            status(string.Format("Updating game files (0/{0}, 0 of {1} MB)...", unique.Count, uniqueBytes >> 20));
            Parallel.ForEach(unique, new ParallelOptions { MaxDegreeOfParallelism = 12 }, e => {
                string staged = Path.Combine(stage, e.Sha);
                if (!File.Exists(staged) || FileSha(staged) != e.Sha) DownloadVerified(FilesUrl + "files/" + e.Sha, staged, e.Size, e.Sha);
                int c = Interlocked.Increment(ref completed);
                long d = Interlocked.Add(ref done, e.Size);
                if (c == unique.Count || (c & 7) == 0) {
                    lock (statusLock) status(string.Format("Updating game files ({0}/{1}, {2} of {3} MB)...", c, unique.Count, d >> 20, uniqueBytes >> 20));
                }
            });

            // swap everything in, or nothing
            status("Installing game update...");
            lock (Gate) {
            var moved = new List<KeyValuePair<string, string>>();   // (live path, its .ferns-old) to put back on failure
            var placed = new List<string>();                         // live paths that were new files
            try {
                foreach (var e in need) {
                    string full = FullPath(clientDir, e.Rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(full));
                    if (File.Exists(full)) {
                        string old = full + OldSuffix;
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(full, old);
                        moved.Add(new KeyValuePair<string, string>(full, old));
                    } else placed.Add(full);
                    File.Copy(Path.Combine(stage, e.Sha), full, true);
                }
                foreach (var e in gone) {
                    string full = FullPath(clientDir, e.Rel);
                    string old = full + OldSuffix;
                    if (File.Exists(old)) File.Delete(old);
                    File.Move(full, old);
                    moved.Add(new KeyValuePair<string, string>(full, old));
                }
            } catch (Exception ex) {
                Log.Line("[client-update] install failed, rolling back: " + ex.GetType().Name + ": " + ex.Message);
                foreach (string p in placed) { try { File.Delete(p); } catch { } }
                for (int i = moved.Count - 1; i >= 0; --i) {
                    try { if (File.Exists(moved[i].Key)) File.Delete(moved[i].Key); File.Move(moved[i].Value, moved[i].Key); } catch { }
                }
                status("Game update could not be installed - starting the current version");
                return;
            }
            foreach (var kv in moved) { try { File.Delete(kv.Value); } catch { } }
            File.WriteAllText(Path.Combine(clientDir, VersionFile), version + "\n", new UTF8Encoding(false));
            Log.Line("[client-update] installed version " + version + ": " + need.Count + " file(s), " + (needBytes >> 20) + " MB, " + gone.Count + " deleted");
            }
        }

        // Fresh install fast path. The zip is not signed itself; every extracted file is
        // checked against the signed manifest before anything is copied into the client.
        static bool TryBundle(string clientDir, string stage, List<Entry> entries, int version, Action<string> status)
        {
            string bundle = Path.Combine(stage, "bundle-" + version + ".zip");
            string unpack = Path.Combine(stage, "bundle");
            try {
                ServicePointManager.DefaultConnectionLimit = 16;
                status("Downloading client bundle...");
                long shown = -1;
                Download(FilesUrl + "bundle-" + version + ".zip", bundle, 1L << 31, (got, total) => {
                    if (got >> 20 == shown) return;
                    shown = got >> 20;
                    status(total > 0 ? string.Format("Downloading game files ({0} of {1} MB)...", shown, total >> 20)
                                     : string.Format("Downloading game files ({0} MB)...", shown));
                });
                status("Verifying client bundle...");
                TryDeleteDir(unpack);
                Directory.CreateDirectory(unpack);
                string root = Path.GetFullPath(unpack).TrimEnd('\\') + "\\";
                using (var z = ZipFile.OpenRead(bundle)) {
                    foreach (var en in z.Entries) {
                        string rel = en.FullName.Replace('\\', '/');
                        if (!SafeRel(clientDir, rel)) continue;
                        string dest = Path.Combine(unpack, rel.Replace('/', '\\'));
                        if (!Path.GetFullPath(dest).StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                        Directory.CreateDirectory(Path.GetDirectoryName(dest));
                        en.ExtractToFile(dest, true);
                    }
                }
                foreach (var e in entries) {
                    if (e.Delete) continue;
                    string src = Path.Combine(unpack, e.Rel.Replace('/', '\\'));
                    if (!File.Exists(src) || new FileInfo(src).Length != e.Size || FileSha(src) != e.Sha) {
                        Log.Line("[client-update] bundle mismatch for " + e.Rel + " - falling back to files");
                        return false;
                    }
                }
                status("Installing client bundle...");
                lock (Gate) {
                foreach (var e in entries) {
                    if (e.Delete) continue;
                    string src = Path.Combine(unpack, e.Rel.Replace('/', '\\'));
                    string full = FullPath(clientDir, e.Rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(full));
                    File.Copy(src, full, true);
                }
                File.WriteAllText(Path.Combine(clientDir, VersionFile), version + "\n", new UTF8Encoding(false));
                }
                Log.Line("[client-update] installed bundle version " + version + ": " + entries.Count + " entries");
                return true;
            } catch (Exception ex) {
                Log.Line("[client-update] bundle failed: " + ex.GetType().Name + ": " + ex.Message);
                return false;
            } finally {
                TryDeleteDir(unpack);
                try { if (File.Exists(bundle)) File.Delete(bundle); } catch { }
            }
        }

        const int StallMs = 10000;        // no bytes for this long = the connection is dead
        const int MaxDeadTries = 6;       // give up after this many tries in a row that brought nothing

        // Downloads url to dest, at most max bytes. Connections to the CDN sometimes freeze part way (measured
        // 2026-12-29: 2 of 5 fresh installs), so a dead one is dropped after StallMs and the next continues at the
        // same byte. The caller checks the content: everything here is compared with the signed manifest afterwards.
        static void Download(string url, string dest, long max, Action<long, long> progress)
        {
            long got = 0, total = -1;
            int dead = 0;
            var buf = new byte[1 << 16];
            using (var o = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None)) {
                while (total < 0 || got < total) {
                    long before = got;
                    HttpWebRequest req = null;
                    try {
                        req = (HttpWebRequest)WebRequest.Create(url);
                        req.Timeout = StallMs; req.ReadWriteTimeout = StallMs;
                        req.UserAgent = "FernsLauncher/" + System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
                        req.AllowAutoRedirect = false;
                        if (got > 0) req.AddRange(got);
                        var resp = (HttpWebResponse)req.GetResponse();
                        if (resp.StatusCode != HttpStatusCode.OK && resp.StatusCode != HttpStatusCode.PartialContent)
                            throw new InvalidDataException(url + " answered HTTP " + (int)resp.StatusCode);
                        if (got > 0 && resp.StatusCode == HttpStatusCode.OK) { got = before = 0; o.SetLength(0); }   // no ranges here: from the start
                        if (resp.ContentLength >= 0) total = got + resp.ContentLength;
                        if (total > max) throw new InvalidDataException(url + " is larger than " + max + " bytes");
                        var s = resp.GetResponseStream();
                        int n;
                        while ((n = s.Read(buf, 0, buf.Length)) > 0) {
                            o.Write(buf, 0, n);
                            got += n;
                            if (got > max) throw new InvalidDataException(url + " is larger than " + max + " bytes");
                            if (progress != null) progress(got, total);
                        }
                        if (total < 0) return;   // the server gave no length: the end of the stream is the end
                        if (got < total) throw new IOException("the connection closed early");
                    } catch (Exception ex) {
                        var web = ex as WebException;
                        var r = web != null ? web.Response as HttpWebResponse : null;
                        // an answer such as 404 will not change; a dead or overloaded connection may
                        bool retry = r != null ? (int)r.StatusCode >= 500 || (int)r.StatusCode == 429 : web != null || (ex is IOException && !(ex is InvalidDataException));
                        dead = got > before ? 0 : dead + 1;
                        if (!retry || dead >= MaxDeadTries) throw;
                        Log.Line("[client-update] " + Path.GetFileName(url) + ": " + ex.Message + " at " + got + " of " + total + " bytes, continuing");
                        if (dead > 0) Thread.Sleep(500 * dead);
                    } finally {
                        // Abort, not Dispose: disposing a frozen response waits for the rest of it
                        if (req != null) req.Abort();
                    }
                }
            }
        }

        static int InstalledVersion(string clientDir)
        {
            try {
                int v;
                return int.TryParse(File.ReadAllText(Path.Combine(clientDir, VersionFile)).Trim(), out v) ? v : 0;
            } catch { return 0; }
        }

        // Relative, forward slashes, no "..", no drive or root, nothing the launcher owns, and inside clientDir.
        static bool SafeRel(string clientDir, string rel)
        {
            if (rel.Length == 0 || rel.Length > 260) return false;
            if (rel.StartsWith("/") || rel.Contains("\\") || rel.Contains(":") || rel.Contains("\0")) return false;
            foreach (string part in rel.Split('/'))
                if (part.Length == 0 || part == "." || part == "..") return false;
            string first = rel.Split('/')[0].ToLowerInvariant();
            string name = rel.ToLowerInvariant();
            if (name == "appsettings.xml" || name == VersionFile || name.EndsWith(OldSuffix)) return false;
            if (first == StageDir || first == "logs" || first == "robloxplayerbeta.exe.webview2") return false;
            if (!rel.Contains("/") && name.StartsWith("fernslauncher") && name.EndsWith(".exe")) return false;
            string full = FullPath(clientDir, rel);
            return full.StartsWith(clientDir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        }

        static string FullPath(string clientDir, string rel)
        {
            return Path.GetFullPath(Path.Combine(clientDir, rel.Replace('/', '\\')));
        }

        static string FileSha(string path)
        {
            using (var s = File.OpenRead(path))
            using (var h = SHA256.Create()) return Updater.Hex(h.ComputeHash(s));
        }

        // One file, compared with the manifest; a mismatch deletes it.
        static void DownloadVerified(string url, string dest, long size, string sha)
        {
            if (size == 0) File.WriteAllBytes(dest, new byte[0]);
            else Download(url, dest, size, null);
            long got = new FileInfo(dest).Length;
            if (got == size && FileSha(dest) == sha) return;
            try { File.Delete(dest); } catch { }
            throw new InvalidDataException(url + " does not match the manifest (" + got + " bytes)");
        }

        static void TryDeleteDir(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }
    }
}
