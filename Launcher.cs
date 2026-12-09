/*
 * Branch Ops Tracker - Windows launcher + desktop helper   (v1.23.13)
 *
 * What it does
 *   1. Starts Edge/Chrome in --app mode on the local index.html (same as before, same data profile).
 *   2. Runs a tiny HTTP helper on 127.0.0.1 (loopback only) INSIDE this EXE. index.html talks to it
 *      to do the things a web page can never do: open Windows File Explorer, show the native folder
 *      picker, list / read / open the files inside a staff folder.
 *
 * Routes (all under /__clip/, same names the Electron build used):
 *      GET  /__clip/cap            capability probe (no token)
 *      GET  /__clip/ping           keep-alive
 *      POST /__clip/open-folder    {path,name,autoCreate}  -> resolve / create Y:\staff\<NAME> / open Explorer
 *      POST /__clip/pick-folder    {defaultPath}           -> native folder picker
 *      POST /__clip/list-folder    {path}                  -> files for "View Files"
 *      POST /__clip/read-file      {dir,name}              -> base64 for Preview / Send
 *      POST /__clip/open-path      {dir,name}              -> open one file in its Windows app
 *
 * Security: loopback only, exclusive port, random per-install token (header X-BranchOps-Token),
 * Host + Origin checks (a web site in your browser cannot drive it), blocked executable extensions.
 *
 * NOTE: written in C# 5 on purpose - the build scripts use the csc.exe that ships with Windows.
 */
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace BranchOpsTrackerLauncher
{
    static class Program
    {
        const string AppVersion = "1.23.13";
        const int PreferredPort = 47813;
        const int MaxBody = 256 * 1024;
        const long MaxReadBytes = 30L * 1024 * 1024;

        static string LogPath, DataRoot, ProfileDir, BridgeFile, Token;
        static int Port;
        static TcpListener Listener;
        static long LastActivityTicks = DateTime.UtcNow.Ticks;
        static int ActiveRequests;
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 64 };

        // ------------------------------------------------------------------ logging
        static void Log(string msg)
        {
            try { File.AppendAllText(LogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg + Environment.NewLine); }
            catch { }
        }

        // ------------------------------------------------------------------ browser discovery (unchanged)
        static string FromRegistry(string exe)
        {
            string[] roots = { "HKEY_LOCAL_MACHINE", "HKEY_CURRENT_USER" };
            string[] subs = {
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths\"
            };
            foreach (string r in roots)
            {
                foreach (string sub in subs)
                {
                    try
                    {
                        string v = Registry.GetValue(r + "\\" + sub + exe, "", null) as string;
                        if (!string.IsNullOrEmpty(v))
                        {
                            v = v.Trim('"');
                            if (File.Exists(v)) return v;
                        }
                    }
                    catch { }
                }
            }
            return null;
        }

        static string FindBrowser()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

            string[] candidates = new string[]
            {
                FromRegistry("msedge.exe"),
                Path.Combine(pf86, @"Microsoft\Edge\Application\msedge.exe"),
                Path.Combine(pf, @"Microsoft\Edge\Application\msedge.exe"),
                FromRegistry("chrome.exe"),
                Path.Combine(pf, @"Google\Chrome\Application\chrome.exe"),
                Path.Combine(pf86, @"Google\Chrome\Application\chrome.exe"),
                Path.Combine(localAppData, @"Google\Chrome\Application\chrome.exe")
            };
            foreach (string c in candidates)
            {
                if (!string.IsNullOrEmpty(c) && File.Exists(c)) return c;
            }
            return null;
        }

        // ------------------------------------------------------------------ bridge settings (port + token persist across runs)
        static bool IsHexToken(string t)
        {
            return !string.IsNullOrEmpty(t) && t.Length >= 16 && Regex.IsMatch(t, "^[A-Za-z0-9]+$");
        }

        static void ReadBridgeFile(out int port, out string token)
        {
            port = 0; token = null;
            try
            {
                if (!File.Exists(BridgeFile)) return;
                Dictionary<string, object> d = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(BridgeFile));
                object p, t;
                if (d.TryGetValue("port", out p)) port = Convert.ToInt32(p);
                if (d.TryGetValue("token", out t)) token = t as string;
                if (!IsHexToken(token)) token = null;
            }
            catch (Exception ex) { Log("bridge.json unreadable: " + ex.Message); port = 0; token = null; }
        }

        static void WriteBridgeFile()
        {
            try
            {
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["port"] = Port; d["token"] = Token; d["version"] = AppVersion;
                File.WriteAllText(BridgeFile, Json.Serialize(d));
            }
            catch (Exception ex) { Log("bridge.json not written: " + ex.Message); }
        }

        static string NewToken()
        {
            byte[] b = new byte[16];
            using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider()) { rng.GetBytes(b); }
            StringBuilder sb = new StringBuilder();
            foreach (byte x in b) sb.Append(x.ToString("x2"));
            return sb.ToString();
        }

        // ------------------------------------------------------------------ HTTP helper (raw loopback sockets - no URL ACL / admin rights needed)
        class Req
        {
            public string Method = "", Path = "", Body = "";
            public Dictionary<string, string> H = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public bool TooLarge;
            public string Hdr(string k) { string v; return H.TryGetValue(k, out v) ? v : ""; }
        }

        class Res
        {
            public int Code = 200;
            public string Body = "";
        }

        static bool StartServer()
        {
            int saved; string savedToken;
            ReadBridgeFile(out saved, out savedToken);
            Token = savedToken ?? NewToken();
            // last-used port first, then the standard one, then any free port (0)
            List<int> tries = new List<int>();
            if (saved > 0 && saved <= 65535) tries.Add(saved);
            if (!tries.Contains(PreferredPort)) tries.Add(PreferredPort);
            tries.Add(0);
            foreach (int p in tries)
            {
                try
                {
                    TcpListener l = new TcpListener(IPAddress.Loopback, p);
                    l.ExclusiveAddressUse = true;
                    l.Start(32);
                    Listener = l;
                    Port = ((IPEndPoint)l.LocalEndpoint).Port;
                    break;
                }
                catch (Exception ex) { Log("port " + p + " unavailable: " + ex.Message); }
            }
            if (Listener == null) return false;
            WriteBridgeFile();
            Thread t = new Thread(AcceptLoop);
            t.IsBackground = true;
            t.Name = "BranchOps-helper";
            t.Start();
            Log("Helper listening on 127.0.0.1:" + Port);
            return true;
        }

        static void AcceptLoop()
        {
            while (true)
            {
                TcpClient c;
                try { c = Listener.AcceptTcpClient(); }
                catch { break; }
                Thread w = new Thread(HandleClient);
                w.IsBackground = true;
                w.Start(c);
            }
        }

        static void Touch() { Interlocked.Exchange(ref LastActivityTicks, DateTime.UtcNow.Ticks); }

        static void HandleClient(object o)
        {
            TcpClient client = (TcpClient)o;
            Interlocked.Increment(ref ActiveRequests);
            try
            {
                client.ReceiveTimeout = 15000;
                client.SendTimeout = 120000;
                using (client)
                using (NetworkStream ns = client.GetStream())
                {
                    Req req = ReadRequest(ns);
                    if (req == null) return;
                    Res res;
                    try { res = Route(req); }
                    catch (Exception ex) { Log("route error: " + ex); res = Fail(500, "Helper error: " + ex.Message); }
                    WriteResponse(ns, res);
                }
            }
            catch (Exception ex) { Log("connection: " + ex.Message); }
            finally { Interlocked.Decrement(ref ActiveRequests); Touch(); }
        }

        static int IndexOfHeaderEnd(byte[] b, int len)
        {
            for (int i = 0; i + 3 < len; i++)
                if (b[i] == 13 && b[i + 1] == 10 && b[i + 2] == 13 && b[i + 3] == 10) return i;
            return -1;
        }

        static Req ReadRequest(Stream s)
        {
            byte[] buf = new byte[32768];
            int len = 0, hdrEnd = -1;
            while (hdrEnd < 0)
            {
                if (len == buf.Length) return null;
                int n = s.Read(buf, len, buf.Length - len);
                if (n <= 0) return null;
                len += n;
                hdrEnd = IndexOfHeaderEnd(buf, len);
            }
            string head = Encoding.ASCII.GetString(buf, 0, hdrEnd);
            string[] lines = head.Split(new string[] { "\r\n" }, StringSplitOptions.None);
            string[] rl = lines[0].Split(' ');
            if (rl.Length < 2) return null;
            Req r = new Req();
            r.Method = rl[0].ToUpperInvariant();
            string target = rl[1];
            int q = target.IndexOf('?');
            r.Path = q >= 0 ? target.Substring(0, q) : target;
            for (int i = 1; i < lines.Length; i++)
            {
                int c = lines[i].IndexOf(':');
                if (c <= 0) continue;
                r.H[lines[i].Substring(0, c).Trim()] = lines[i].Substring(c + 1).Trim();
            }
            int cl = 0;
            int.TryParse(r.Hdr("content-length"), out cl);
            if (cl < 0) cl = 0;
            if (cl > MaxBody) { r.TooLarge = true; return r; }
            if (cl > 0)
            {
                byte[] body = new byte[cl];
                int have = Math.Min(cl, len - (hdrEnd + 4));
                if (have > 0) Buffer.BlockCopy(buf, hdrEnd + 4, body, 0, have);
                while (have < cl)
                {
                    int n = s.Read(body, have, cl - have);
                    if (n <= 0) break;
                    have += n;
                }
                r.Body = Encoding.UTF8.GetString(body, 0, have);
            }
            return r;
        }

        static string StatusText(int code)
        {
            switch (code)
            {
                case 200: return "OK";
                case 204: return "No Content";
                case 400: return "Bad Request";
                case 401: return "Unauthorized";
                case 403: return "Forbidden";
                case 404: return "Not Found";
                case 405: return "Method Not Allowed";
                case 413: return "Payload Too Large";
                default: return "Error";
            }
        }

        static void WriteResponse(Stream s, Res r)
        {
            byte[] body = Encoding.UTF8.GetBytes(r.Body ?? "");
            StringBuilder h = new StringBuilder();
            h.Append("HTTP/1.1 ").Append(r.Code).Append(' ').Append(StatusText(r.Code)).Append("\r\n");
            h.Append("Content-Type: application/json; charset=utf-8\r\n");
            h.Append("Content-Length: ").Append(body.Length).Append("\r\n");
            h.Append("Cache-Control: no-store\r\n");
            h.Append("X-Content-Type-Options: nosniff\r\n");
            h.Append("Access-Control-Allow-Origin: *\r\n");
            h.Append("Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n");
            h.Append("Access-Control-Allow-Headers: Content-Type, X-BranchOps, X-BranchOps-Token\r\n");
            h.Append("Access-Control-Allow-Private-Network: true\r\n");
            h.Append("Access-Control-Max-Age: 600\r\n");
            h.Append("Connection: close\r\n\r\n");
            byte[] hb = Encoding.ASCII.GetBytes(h.ToString());
            s.Write(hb, 0, hb.Length);
            if (body.Length > 0) s.Write(body, 0, body.Length);
            s.Flush();
        }

        static Res Fail(int code, string msg)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["ok"] = false; d["error"] = msg;
            Res r = new Res(); r.Code = code; r.Body = Json.Serialize(d);
            return r;
        }

        static Res Reply(Dictionary<string, object> d)
        {
            Res r = new Res(); r.Body = Json.Serialize(d);
            return r;
        }

        static bool TokenOk(string t)
        {
            if (t == null || Token == null || t.Length != Token.Length) return false;
            int diff = 0;
            for (int i = 0; i < t.Length; i++) diff |= t[i] ^ Token[i];
            return diff == 0;
        }

        static Res Route(Req r)
        {
            // DNS-rebinding guard: only talk to requests addressed to the loopback name+port
            string host = r.Hdr("host");
            if (!(string.Equals(host, "127.0.0.1:" + Port, StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(host, "localhost:" + Port, StringComparison.OrdinalIgnoreCase)))
                return Fail(403, "Bad host");

            // Only the local app page (file:// -> Origin "null") or non-browser callers; never another web site
            string origin = r.Hdr("origin");
            if (origin.Length > 0 && origin != "null" && !origin.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
                return Fail(403, "Origin not allowed");

            if (r.Method == "OPTIONS") { Res o = new Res(); o.Code = 204; return o; }
            if (r.TooLarge) return Fail(413, "Request too large");

            string path = r.Path;

            if (r.Method == "GET" && path == "/__clip/cap")
            {
                Touch();
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["ok"] = true; d["helper"] = "BranchOpsTracker.exe"; d["version"] = AppVersion;
                d["clip"] = false; d["drag"] = false; d["show"] = false; d["folders"] = true;
                return Reply(d);
            }

            if (!TokenOk(r.Hdr("x-branchops-token"))) return Fail(401, "Bad or missing helper token. Close the app window and start Branch Ops Tracker again.");
            Touch();

            if (path == "/__clip/ping")
            {
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["ok"] = true; d["version"] = AppVersion;
                return Reply(d);
            }

            if (r.Method != "POST") return Fail(405, "Use POST");

            Dictionary<string, object> o2 = new Dictionary<string, object>();
            if (!string.IsNullOrEmpty(r.Body))
            {
                try { o2 = Json.Deserialize<Dictionary<string, object>>(r.Body) ?? o2; }
                catch { return Fail(400, "Bad JSON"); }
            }

            switch (path)
            {
                case "/__clip/open-folder": return Reply(OpenStaffFolder(o2));
                case "/__clip/pick-folder": return Reply(PickFolder(o2));
                case "/__clip/list-folder": return Reply(ListFolder(o2));
                case "/__clip/read-file": return Reply(ReadFile(o2));
                case "/__clip/open-path": return Reply(OpenFilePath(o2));
            }
            return Fail(404, "Unknown route");
        }

        // ------------------------------------------------------------------ small helpers
        static string Str(Dictionary<string, object> o, string k)
        {
            object v;
            if (o.TryGetValue(k, out v) && v != null) return Convert.ToString(v);
            return "";
        }

        static bool Bool(Dictionary<string, object> o, string k, bool def)
        {
            object v;
            if (!o.TryGetValue(k, out v) || v == null) return def;
            if (v is bool) return (bool)v;
            string s = Convert.ToString(v).ToLowerInvariant();
            return !(s == "false" || s == "0" || s == "");
        }

        static Dictionary<string, object> Ok()
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["ok"] = true;
            return d;
        }

        static Dictionary<string, object> Err(string msg)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["ok"] = false; d["error"] = msg;
            return d;
        }

        /// <summary>Runs work on an STA thread (needed for ShellExecute + dialogs). Returns null if finished, else an error text.</summary>
        static string RunSta(ThreadStart work, int ms)
        {
            string err = null;
            Thread t = new Thread(delegate ()
            {
                try { work(); }
                catch (Exception ex) { err = ex.Message; }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Start();
            if (!t.Join(ms)) return "Timed out.";
            return err;
        }

        /// <summary>Directory.Exists with a time limit - a disconnected network drive can otherwise hang for a long time.</summary>
        static bool DirExists(string p)
        {
            if (string.IsNullOrEmpty(p)) return false;
            bool res = false;
            Thread t = new Thread(delegate ()
            {
                try { res = Directory.Exists(p); } catch { res = false; }
            });
            t.IsBackground = true;
            t.Start();
            if (!t.Join(8000)) return false;
            return res;
        }

        static string StaffRoot()
        {
            string env = Environment.GetEnvironmentVariable("BO_STAFF_ROOT");
            return string.IsNullOrEmpty(env) ? @"Y:\staff" : env;
        }

        static string Norm(string s)
        {
            return Regex.Replace((s ?? "").ToLowerInvariant(), @"\s+", " ").Trim();
        }

        static string SafeName(string n)
        {
            string s = Regex.Replace(n ?? "", "[<>:\"/\\\\|?*\\u0000-\\u001f]", "");
            s = Regex.Replace(s, @"\s+", " ");
            s = s.TrimEnd('.', ' ').Trim();
            if (s.Length > 80) s = s.Substring(0, 80).Trim();
            return s;
        }

        static string LeafName(string p)
        {
            try
            {
                string t = (p ?? "").TrimEnd('\\', '/');
                string leaf = Path.GetFileName(t);
                return string.IsNullOrEmpty(leaf) ? p : leaf;
            }
            catch { return p; }
        }

        static string ParentOf(string p)
        {
            try { return Path.GetDirectoryName((p ?? "").TrimEnd('\\', '/')); }
            catch { return null; }
        }

        /// <summary>child directory of parent whose name matches name ignoring case and extra spaces</summary>
        static string CiChild(string parent, string name)
        {
            string t = Norm(name);
            if (t.Length == 0 || string.IsNullOrEmpty(parent)) return null;
            try
            {
                foreach (string d in Directory.GetDirectories(parent))
                    if (Norm(Path.GetFileName(d)) == t) return d;
            }
            catch { /* unreadable / drive missing */ }
            return null;
        }

        static string ResolveExisting(string linked, string name)
        {
            Dictionary<string, bool> rootOk = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            Func<string, bool> driveUp = delegate (string path)
            {
                string pr; try { pr = Path.GetPathRoot(path); } catch { return false; }
                if (string.IsNullOrEmpty(pr)) return false;
                bool ok;
                if (!rootOk.TryGetValue(pr, out ok)) { ok = DirExists(pr); rootOk[pr] = ok; }
                return ok;
            };

            if (!string.IsNullOrEmpty(linked) && driveUp(linked))
            {
                if (DirExists(linked)) return linked;
                string hit = CiChild(ParentOf(linked), LeafName(linked));
                if (hit != null) return hit;
            }

            List<string> names = new List<string>();
            foreach (string n in new string[] { name, SafeName(name), string.IsNullOrEmpty(linked) ? "" : LeafName(linked) })
                if (!string.IsNullOrEmpty(n) && !names.Contains(n)) names.Add(n);

            List<string> roots = new List<string>();
            string sr = StaffRoot();
            roots.Add(sr);
            try { roots.Add(Path.GetPathRoot(sr)); } catch { }
            try { roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)); } catch { }
            try { roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)); } catch { }
            try { roots.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")); } catch { }

            List<string> seen = new List<string>();
            foreach (string root in roots)
            {
                if (string.IsNullOrEmpty(root) || seen.Contains(root)) continue;
                seen.Add(root);
                if (!driveUp(root) || !DirExists(root)) continue;
                foreach (string n in names)
                {
                    string hit = CiChild(root, n);
                    if (hit != null) return hit;
                }
            }
            return null;
        }

        // ------------------------------------------------------------------ open in File Explorer
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lp);
        delegate bool EnumWindowsProc(IntPtr h, IntPtr lp);
        [DllImport("user32.dll", CharSet = CharSet.Auto)] static extern int GetClassName(IntPtr h, StringBuilder sb, int n);
        [DllImport("user32.dll", CharSet = CharSet.Auto)] static extern int GetWindowText(IntPtr h, StringBuilder sb, int n);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

        /// <summary>Best effort: bring the Explorer window that just opened in front of the app window.</summary>
        static void FocusExplorerWindow(string dir)
        {
            try
            {
                string leaf = LeafName(dir);
                for (int i = 0; i < 25; i++)
                {
                    Thread.Sleep(120);
                    IntPtr found = IntPtr.Zero;
                    EnumWindows(delegate (IntPtr h, IntPtr lp)
                    {
                        if (!IsWindowVisible(h)) return true;
                        StringBuilder cls = new StringBuilder(64);
                        GetClassName(h, cls, 64);
                        if (cls.ToString() != "CabinetWClass") return true;
                        StringBuilder title = new StringBuilder(512);
                        GetWindowText(h, title, 512);
                        string tt = title.ToString();
                        if (tt.Length > 0 && (tt.StartsWith(leaf, StringComparison.OrdinalIgnoreCase) || tt.IndexOf(leaf, StringComparison.OrdinalIgnoreCase) >= 0))
                        {
                            found = h;
                            return false;
                        }
                        return true;
                    }, IntPtr.Zero);
                    if (found != IntPtr.Zero)
                    {
                        if (IsIconic(found)) ShowWindow(found, 9); // SW_RESTORE
                        keybd_event(0x12, 0, 0, UIntPtr.Zero);      // ALT down/up lets us take the foreground
                        keybd_event(0x12, 0, 2, UIntPtr.Zero);
                        SetForegroundWindow(found);
                        return;
                    }
                }
            }
            catch (Exception ex) { Log("focus: " + ex.Message); }
        }

        /// <summary>Opens a folder or file with the Windows shell (same as double-clicking it). Returns null on success, else the error text.</summary>
        static string ShellOpen(string target, bool focusExplorer)
        {
            string err = RunSta(delegate ()
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = target;
                psi.UseShellExecute = true;
                Process.Start(psi);
            }, 20000);

            if (err != null && focusExplorer)
            {
                // fallback: ask explorer.exe directly
                try
                {
                    ProcessStartInfo p2 = new ProcessStartInfo();
                    p2.FileName = "explorer.exe";
                    string arg = target;
                    if (arg.Length > 3) arg = arg.TrimEnd('\\');
                    p2.Arguments = arg.EndsWith("\\") ? arg : "\"" + arg + "\"";   // a drive root like Y:\ must not end in \"
                    p2.UseShellExecute = false;
                    Process.Start(p2);
                    err = null;
                }
                catch (Exception ex) { err = ex.Message; }
            }
            if (err == null && focusExplorer)
            {
                string dir = target;
                Thread f = new Thread(delegate () { FocusExplorerWindow(dir); });
                f.IsBackground = true;
                f.Start();
            }
            return err;
        }

        static Dictionary<string, object> OpenStaffFolder(Dictionary<string, object> o)
        {
            string linked = Str(o, "path").Trim();
            string name = Str(o, "name").Trim();
            bool autoCreate = Bool(o, "autoCreate", true);
            try
            {
                string dir = ResolveExisting(linked, name);
                bool created = false;
                string how = "found";
                if (dir == null)
                {
                    if (!autoCreate) return Err("No folder found for \"" + (name.Length > 0 ? name : linked) + "\".");
                    string sn = SafeName(name);
                    if (sn.Length == 0) return Err("Cannot create a folder: the staff name is empty.");
                    string target = Path.Combine(StaffRoot(), sn);
                    string driveRoot = Path.GetPathRoot(target);
                    if (!DirExists(driveRoot))
                        return Err("Drive " + driveRoot + " is not available (disconnected?). Connect it and try again, or use Change Folder to pick another folder.");
                    try { Directory.CreateDirectory(target); }
                    catch (Exception e) { return Err("Could not create " + target + ": " + e.Message); }
                    dir = target; created = true; how = "created";
                }
                string err = ShellOpen(dir, true);
                if (err != null) return Err("Windows could not open " + dir + ": " + err);
                Dictionary<string, object> r = Ok();
                r["path"] = dir; r["name"] = LeafName(dir); r["created"] = created; r["how"] = how;
                return r;
            }
            catch (Exception e) { Log("open-folder: " + e); return Err(e.Message); }
        }

        // ------------------------------------------------------------------ native folder picker
        static Dictionary<string, object> PickFolder(Dictionary<string, object> o)
        {
            try
            {
                string want = Str(o, "defaultPath").Trim();
                string start = null;
                if (want.Length > 0 && DirExists(want)) start = want;
                else if (want.Length > 0) { string par = ParentOf(want); if (!string.IsNullOrEmpty(par) && DirExists(par)) start = par; }
                if (start == null) { string sr = StaffRoot(); if (DirExists(sr)) start = sr; }

                string chosen = null;
                string err = RunSta(delegate ()
                {
                    using (Form owner = new Form())
                    {
                        owner.ShowInTaskbar = false;
                        owner.Opacity = 0;
                        owner.TopMost = true;
                        owner.Show();
                        owner.Activate();
                        using (FolderBrowserDialog dlg = new FolderBrowserDialog())
                        {
                            dlg.Description = "Select Staff Folder";
                            dlg.ShowNewFolderButton = true;
                            if (start != null) dlg.SelectedPath = start;
                            if (dlg.ShowDialog(owner) == DialogResult.OK) chosen = dlg.SelectedPath;
                        }
                    }
                }, 10 * 60 * 1000);
                if (err != null) return Err("Could not show the folder picker: " + err);
                Dictionary<string, object> r = Ok();
                if (string.IsNullOrEmpty(chosen)) { r["canceled"] = true; return r; }
                r["canceled"] = false; r["path"] = chosen; r["name"] = LeafName(chosen);
                return r;
            }
            catch (Exception e) { Log("pick-folder: " + e); return Err(e.Message); }
        }

        // ------------------------------------------------------------------ View Files support
        static readonly string[] BlockedExt = { ".exe", ".bat", ".cmd", ".com", ".msi", ".ps1", ".vbs", ".js", ".jse", ".wsf", ".lnk", ".scr", ".reg", ".dll", ".jar" };

        static Dictionary<string, object> ListFolder(Dictionary<string, object> o)
        {
            try
            {
                string dir = Str(o, "path");
                if (dir.Length == 0 || !Path.IsPathRooted(dir) || !DirExists(dir)) return Err("Folder not found: " + dir);
                List<Dictionary<string, object>> dirs = new List<Dictionary<string, object>>();
                List<Dictionary<string, object>> files = new List<Dictionary<string, object>>();
                DateTime epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                foreach (FileSystemInfo fi in new DirectoryInfo(dir).GetFileSystemInfos())
                {
                    string n = fi.Name;
                    if (n.StartsWith("~$") || n == "Thumbs.db" || n == "desktop.ini") continue;
                    if ((fi.Attributes & FileAttributes.System) != 0) continue;
                    bool isDir = (fi.Attributes & FileAttributes.Directory) != 0;
                    Dictionary<string, object> e = new Dictionary<string, object>();
                    e["name"] = n; e["isDir"] = isDir;
                    long size = 0;
                    if (!isDir) { try { size = ((FileInfo)fi).Length; } catch { } }
                    e["size"] = size;
                    try { e["mtime"] = (long)(fi.LastWriteTimeUtc - epoch).TotalMilliseconds; } catch { e["mtime"] = 0L; }
                    (isDir ? dirs : files).Add(e);
                }
                Comparison<Dictionary<string, object>> byName = delegate (Dictionary<string, object> a, Dictionary<string, object> b)
                { return string.Compare((string)a["name"], (string)b["name"], StringComparison.OrdinalIgnoreCase); };
                dirs.Sort(byName); files.Sort(byName);
                List<object> all = new List<object>();
                foreach (Dictionary<string, object> d in dirs) all.Add(d);
                foreach (Dictionary<string, object> f in files) all.Add(f);
                Dictionary<string, object> r = Ok();
                r["path"] = dir; r["files"] = all;
                return r;
            }
            catch (Exception e) { return Err(e.Message); }
        }

        static string FileOf(Dictionary<string, object> o)
        {
            string dir = Str(o, "dir"), name = Str(o, "name");
            if (dir.Length == 0 || name.Length == 0 || !Path.IsPathRooted(dir)) return null;
            if (name != Path.GetFileName(name)) return null; // no path tricks
            return Path.Combine(dir, name);
        }

        static Dictionary<string, object> ReadFile(Dictionary<string, object> o)
        {
            try
            {
                string f = FileOf(o);
                if (f == null) return Err("Invalid file.");
                FileInfo fi = new FileInfo(f);
                if (!fi.Exists) return Err("Not a file.");
                if (fi.Length > MaxReadBytes) return Err("File is larger than " + (MaxReadBytes / 1048576) + " MB - use Open instead.");
                Dictionary<string, object> r = Ok();
                r["name"] = fi.Name; r["size"] = fi.Length; r["base64"] = Convert.ToBase64String(File.ReadAllBytes(f));
                return r;
            }
            catch (Exception e) { return Err(e.Message); }
        }

        static Dictionary<string, object> OpenFilePath(Dictionary<string, object> o)
        {
            try
            {
                string f = FileOf(o);
                if (f == null || !File.Exists(f)) return Err("File not found.");
                string ext = Path.GetExtension(f).ToLowerInvariant();
                if (Array.IndexOf(BlockedExt, ext) >= 0) return Err("For safety, programs/scripts are not opened from here.");
                string err = ShellOpen(f, false);
                if (err != null) return Err(err);
                return Ok();
            }
            catch (Exception e) { return Err(e.Message); }
        }

        // ------------------------------------------------------------------ launcher
        static string BuildUrl(string htmlPath, int port, string token)
        {
            string u = new Uri(htmlPath).AbsoluteUri;
            if (port > 0 && !string.IsNullOrEmpty(token)) u += "?bo=" + port + "." + token;
            return u;
        }

        static Process StartBrowser(string browser, string url)
        {
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.UseShellExecute = false;
            psi.FileName = browser;
            psi.Arguments = string.Format(
                "--app=\"{0}\" --user-data-dir=\"{1}\" --no-first-run --no-default-browser-check --disable-session-crashed-bubble",
                url, ProfileDir);
            Log("Start: " + browser);
            return Process.Start(psi);
        }

        /// <summary>True while Edge/Chrome still owns our profile (it keeps "lockfile" open exclusively while running).</summary>
        static bool BrowserProfileInUse()
        {
            try
            {
                string lf = Path.Combine(ProfileDir, "lockfile");
                using (new FileStream(lf, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { return false; }
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            catch (IOException) { return true; }
            catch (UnauthorizedAccessException) { return true; }
            catch { return false; }
        }

        [STAThread]
        static void Main()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            DataRoot = Path.Combine(localAppData, "BranchOpsTracker");
            LogPath = Path.Combine(DataRoot, "launcher.log");
            BridgeFile = Path.Combine(DataRoot, "bridge.json");
            try
            {
                Directory.CreateDirectory(DataRoot);
                Application.EnableVisualStyles();
                AppDomain.CurrentDomain.UnhandledException += delegate (object s, UnhandledExceptionEventArgs e) { Log("UNHANDLED: " + e.ExceptionObject); };

                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string htmlPath = Path.Combine(baseDir, "index.html");
                if (!File.Exists(htmlPath))
                {
                    MessageBox.Show("index.html was not found next to BranchOpsTracker.exe.\n\nExpected at:\n" + htmlPath +
                        "\n\nReinstall the application.",
                        "Branch Ops Tracker", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }

                // ONE fixed profile folder = your data (localStorage / IndexedDB) always lives in the same place,
                // across restarts, updates and re-installs.  (The page stays on file:// so existing data is untouched.)
                ProfileDir = Path.Combine(DataRoot, "AppProfile");
                Directory.CreateDirectory(ProfileDir);

                string browser = FindBrowser();
                if (browser == null)
                {
                    // Deliberately NO fallback to the default browser: another browser has its own storage,
                    // so the app would open empty and look like your data was lost.
                    Log("No Edge/Chrome found.");
                    MessageBox.Show("Microsoft Edge or Google Chrome is required and was not found on this computer.\n\n" +
                        "Install one of them, then open Branch Ops Tracker again.\n" +
                        "Your data is safe and will appear as before.",
                        "Branch Ops Tracker", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                bool createdNew;
                using (Mutex single = new Mutex(true, "Local\\BranchOpsTrackerHelper_v1", out createdNew))
                {
                    if (!createdNew)
                    {
                        // The helper is already running (e.g. you clicked the shortcut twice): just open another app window against it.
                        int p; string t;
                        ReadBridgeFile(out p, out t);
                        Log("Helper already running; opening window (port " + p + ").");
                        StartBrowser(browser, BuildUrl(htmlPath, p, t));
                        return;
                    }

                    if (!StartServer())
                        Log("WARNING: the desktop helper could not start; Open Folder will not work in this session.");

                    Touch();
                    Process pr = StartBrowser(browser, BuildUrl(htmlPath, Port, Token));
                    if (pr == null) Log("Process.Start returned null (browser reused an existing window).");

                    if (Listener == null) return;

                    // Stay alive (invisible) while the app window is open, so Open Folder keeps working.
                    DateTime started = DateTime.UtcNow;
                    while (true)
                    {
                        Thread.Sleep(5000);
                        if (Interlocked.CompareExchange(ref ActiveRequests, 0, 0) > 0) continue;
                        double idle = (DateTime.UtcNow - new DateTime(Interlocked.Read(ref LastActivityTicks), DateTimeKind.Utc)).TotalSeconds;
                        if (idle < 150 || (DateTime.UtcNow - started).TotalSeconds < 60) continue;
                        if (BrowserProfileInUse()) continue;
                        break;
                    }
                    Log("App window closed; helper exiting.");
                    try { Listener.Stop(); } catch { }
                }
            }
            catch (Exception ex)
            {
                Log("ERROR: " + ex);
                MessageBox.Show("Could not start Branch Ops Tracker:\n" + ex.Message +
                    "\n\nDetails were saved to:\n" + LogPath,
                    "Branch Ops Tracker", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }
}
