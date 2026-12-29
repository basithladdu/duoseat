// The live picture for Player B, app and browser. Only the parts of the screen that changed are sent, in full
// resolution: typing a letter is a couple of KB instead of a whole new picture. B's own cursor is drawn on B's
// side (no round trip), so it moves like a mouse that is plugged in.
//   message: int32 width, int32 height, uint16 count, then per piece: uint16 x, y, w, h, int32 length, JPEG
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace DuoSeat
{
    class Feed
    {
        const int Tile = 64;
        [DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl)] static extern int memcmp(IntPtr a, IntPtr b, UIntPtr n);
        [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr h, uint a);

        readonly Injector inj;
        readonly Action<byte[]> send;
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        volatile bool alive = true, on, local, full;
        int unacked;
        static readonly ImageCodecInfo jpeg = Codec();
        static ImageCodecInfo Codec() { foreach (ImageCodecInfo c in ImageCodecInfo.GetImageEncoders()) if (c.MimeType == "image/jpeg") return c; return null; }

        public Feed(Injector inj, Action<byte[]> send) { this.inj = inj; this.send = send; }

        public void Start() { new Thread(Run) { IsBackground = true, Name = "feed", Priority = ThreadPriority.BelowNormal }.Start(); }
        public void Stop() { alive = false; wake.Set(); }

        // localCursor: B's app draws B's cursor itself, so leave it out of the picture
        public void Set(bool on, bool localCursor)
        {
            if (on && !this.on) { full = true; Interlocked.Exchange(ref unacked, 0); }
            local = localCursor; this.on = on;
            wake.Set();
        }
        public void Acked() { if (Interlocked.Decrement(ref unacked) < 0) Interlocked.Exchange(ref unacked, 0); wake.Set(); }

        Bitmap cur, old;
        bool[] soft;            // pieces that went out in low quality and still need a sharp copy
        long bytesPerMs = 4000; // measured below

        void Run()
        {
            IntPtr cursorWin = inj.CursorHwnd; bool hidden = false;
            System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
            long lastFrame = 0, lastChange = 0;
            try
            {
                while (alive)
                {
                    bool hide = on && local;
                    if (hide != hidden) { SetWindowDisplayAffinity(cursorWin, hide ? 0x11u : 0u); hidden = hide; }   // WDA_EXCLUDEFROMCAPTURE
                    if (!on) { wake.WaitOne(1000); continue; }
                    if (Thread.VolatileRead(ref unacked) >= 2) { wake.WaitOne(500); continue; }   // two on the way is enough: never build a queue
                    // 60 times a second while something happens, 20 when nothing has changed for a while
                    long now = clock.ElapsedMilliseconds;
                    bool busy = now - lastChange < 1500 || Environment.TickCount - inj.LastInput < 1500;
                    long due = lastFrame + (busy ? 15 : 50);
                    if (now < due) { Thread.Sleep((int)(due - now)); now = clock.ElapsedMilliseconds; }
                    lastFrame = now;
                    byte[] msg;
                    try { msg = Next(now - lastChange > 150); }
                    catch (System.ComponentModel.Win32Exception) { Thread.Sleep(200); continue; }  // lock screen or UAC: nothing to show
                    if (msg == null) continue;
                    if (!sharpening) lastChange = now;
                    Interlocked.Increment(ref unacked);
                    long t0 = clock.ElapsedMilliseconds;
                    send(msg);
                    long ms = clock.ElapsedMilliseconds - t0;
                    if (msg.Length > 60000) bytesPerMs = (bytesPerMs * 3 + msg.Length / Math.Max(1, ms)) / 4;
                }
            }
            catch { }
            if (hidden) SetWindowDisplayAffinity(cursorWin, 0);
            if (cur != null) cur.Dispose();
            if (old != null) old.Dispose();
        }

        bool sharpening;

        // null = nothing changed
        public byte[] Next(bool quiet)
        {
            RECT a = inj.Area;
            int w = a.Width, h = a.Height;
            if (w <= 0 || h <= 0) return null;
            if (cur == null || cur.Width != w || cur.Height != h)
            {
                if (cur != null) { cur.Dispose(); old.Dispose(); }
                cur = new Bitmap(w, h, PixelFormat.Format32bppRgb); old = new Bitmap(w, h, PixelFormat.Format32bppRgb);
                full = true;
            }
            using (Graphics g = Graphics.FromImage(cur))
            {
                g.CopyFromScreen(a.Left, a.Top, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
                WebPlayer.Cursors(g, a, inj, !local);
            }
            int cols = (w + Tile - 1) / Tile, rows = (h + Tile - 1) / Tile;
            if (soft == null || soft.Length != cols * rows) soft = new bool[cols * rows];
            bool[] hit = new bool[cols * rows];
            int n = 0;
            if (full) { full = false; for (int i = 0; i < hit.Length; i++) hit[i] = true; n = hit.Length; }
            else n = Diff(w, h, cols, rows, hit);

            sharpening = false;
            int q = 88;
            if (n == 0)
            {
                if (!quiet) return null;
                for (int i = 0; i < soft.Length; i++) if (soft[i]) { hit[i] = true; soft[i] = false; n++; }
                if (n == 0) return null;
                sharpening = true;                      // the picture is still: replace the soft pieces with sharp ones
            }
            else if (n > hit.Length / 5)
            {
                q = bytesPerMs > 6000 ? 65 : bytesPerMs > 2000 ? 50 : 38;     // video or scrolling: speed first, sharp when it stops
                for (int i = 0; i < hit.Length; i++) if (hit[i]) soft[i] = true;
            }
            else for (int i = 0; i < hit.Length; i++) if (hit[i]) soft[i] = false;

            byte[] msg = Pack(w, h, cols, rows, hit, q);
            Bitmap t = cur; cur = old; old = t;         // old = what B has now
            return msg;
        }

        int Diff(int w, int h, int cols, int rows, bool[] hit)
        {
            Rectangle all = new Rectangle(0, 0, w, h);
            BitmapData x = cur.LockBits(all, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb), y = old.LockBits(all, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            int n = 0;
            try
            {
                for (int row = 0; row < rows; row++)
                {
                    int top = row * Tile, left = cols, lines = Math.Min(Tile, h - top);
                    // most of the screen hasn't changed: check whole bands first
                    if (memcmp(x.Scan0 + top * x.Stride, y.Scan0 + top * y.Stride, (UIntPtr)(lines * x.Stride)) == 0) continue;
                    for (int l = top; l < top + lines && left > 0; l++)
                    {
                        IntPtr p = x.Scan0 + l * x.Stride, o = y.Scan0 + l * y.Stride;
                        if (memcmp(p, o, (UIntPtr)(w * 4)) == 0) continue;
                        for (int c = 0; c < cols; c++)
                        {
                            if (hit[row * cols + c]) continue;
                            int px = c * Tile, len = Math.Min(Tile, w - px);
                            if (memcmp(p + px * 4, o + px * 4, (UIntPtr)(len * 4)) != 0) { hit[row * cols + c] = true; n++; left--; }
                        }
                    }
                }
            }
            finally { cur.UnlockBits(x); old.UnlockBits(y); }
            return n;
        }

        byte[] Pack(int w, int h, int cols, int rows, bool[] hit, int quality)
        {
            // glue neighbouring pieces into bigger rectangles
            List<Rectangle> rects = new List<Rectangle>();
            for (int row = 0; row < rows; row++)
                for (int c = 0; c < cols; c++)
                {
                    if (!hit[row * cols + c]) continue;
                    int c2 = c; while (c2 + 1 < cols && hit[row * cols + c2 + 1]) c2++;
                    int r2 = row;
                    while (r2 + 1 < rows)
                    {
                        bool all = true;
                        for (int i = c; i <= c2 && all; i++) all = hit[(r2 + 1) * cols + i];
                        if (!all) break;
                        r2++;
                    }
                    for (int i = row; i <= r2; i++) for (int j = c; j <= c2; j++) hit[i * cols + j] = false;
                    rects.Add(Rectangle.FromLTRB(c * Tile, row * Tile, Math.Min(w, (c2 + 1) * Tile), Math.Min(h, (r2 + 1) * Tile)));
                }
            using (EncoderParameters ep = new EncoderParameters(1))
            using (MemoryStream m = new MemoryStream())
            using (BinaryWriter bw = new BinaryWriter(m))
            {
                ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
                bw.Write(w); bw.Write(h); bw.Write((ushort)rects.Count);
                foreach (Rectangle r in rects)
                    using (Bitmap part = cur.Clone(r, PixelFormat.Format24bppRgb))
                    using (MemoryStream pm = new MemoryStream())
                    {
                        part.Save(pm, jpeg, ep);
                        bw.Write((ushort)r.X); bw.Write((ushort)r.Y); bw.Write((ushort)r.Width); bw.Write((ushort)r.Height);
                        bw.Write((int)pm.Length); bw.Write(pm.GetBuffer(), 0, (int)pm.Length);
                    }
                bw.Flush();
                return m.ToArray();
            }
        }
    }

    // B's own browser on A's PC. Two windows of one browser share a single keyboard focus; a separate browser
    // (own profile folder, stays signed in for B) is a separate program, so both can type with nothing in the way.
    static class BrowserForB
    {
        delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc p, IntPtr l);

        static string Exe()
        {
            foreach (string name in new[] { "chrome.exe", "msedge.exe", "brave.exe" })
                foreach (Microsoft.Win32.RegistryKey root in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
                    using (Microsoft.Win32.RegistryKey k = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + name))
                    {
                        string p = k == null ? null : k.GetValue(null) as string;
                        if (p != null && File.Exists(p.Trim('"'))) return p.Trim('"');
                    }
            return null;
        }

        static HashSet<IntPtr> Windows()
        {
            HashSet<IntPtr> s = new HashSet<IntPtr>();
            EnumWindows(delegate (IntPtr h, IntPtr l) { if (W.IsWindowVisible(h) && W.ClassOf(h) == "Chrome_WidgetWin_1") s.Add(h); return true; }, IntPtr.Zero);
            return s;
        }

        static object Call(object o, string name, params object[] a) { return o.GetType().InvokeMember(name, System.Reflection.BindingFlags.InvokeMethod, null, o, a); }
        static object Get(object o, string name) { return o.GetType().InvokeMember(name, System.Reflection.BindingFlags.GetProperty, null, o, null); }

        // null = fine, otherwise what went wrong
        public static string Open(RECT area)
        {
            string exe = Exe();
            if (exe == null) return "No Chrome, Edge or Brave found on this PC.";
            IntPtr front = W.GetForegroundWindow();
            HashSet<IntPtr> before = Windows();
            string args = "--user-data-dir=\"" + Path.Combine(Folders.Data, "browser-B") + "\" --no-first-run --no-default-browser-check --new-window";
            // Explorer starts it, so it runs as a normal program even when DuoSeat is admin
            object shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
            object windows = Call(shell, "Windows");
            object desktop = Call(windows, "FindWindowSW", 0, 0, 8, 0, 1);
            object app = Get(Get(desktop, "Document"), "Application");
            Call(app, "ShellExecute", exe, args, "", "open", 1);
            for (int i = 0; i < 100; i++)
            {
                Thread.Sleep(100);
                foreach (IntPtr h in Windows())
                {
                    if (before.Contains(h)) continue;
                    int w = Math.Min(1500, area.Width - 60), hh = Math.Min(950, area.Height - 90);
                    W.SetWindowPos(h, W.HWND_TOP, area.Left + (area.Width - w) / 2, area.Top + (area.Height - hh) / 2, w, hh, W.SWP_NOACTIVATE);
                    if (W.IsWindow(front)) W.SetForegroundWindow(front);       // A keeps typing where they were
                    return null;
                }
            }
            return "The browser didn't open.";
        }
    }
}
