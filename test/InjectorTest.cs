// Drives the input engine directly on a HIDDEN desktop: no network, nothing on the user's screen, no stolen
// focus, so it can run while somebody is really using DuoSeat on this PC.
// usage: InjectorTest.exe same|diff     A and B in two windows of the same browser, or B alone in the browser
// Player A's typing is played by posting to A's window what Windows would deliver there.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace DuoSeat
{
    static class InjectorTest
    {
        // click-through, like DuoSeat's real cursor window
        class Ghost : Form { protected override CreateParams CreateParams { get { CreateParams p = base.CreateParams; p.ExStyle |= 0x80000 | 0x20 | 0x8000000; return p; } } }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SI { public int cb; public string r, desk, title; public int x, y, xs, ys, xc, yc, fill, flags; public short show, r2; public IntPtr r3, i, o, e; }
        [StructLayout(LayoutKind.Sequential)] struct PI { public IntPtr p, t; public int pid, tid; }
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateDesktop(string n, IntPtr a, IntPtr b, int f, uint acc, IntPtr sa);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CreateProcess(string app, StringBuilder cmd, IntPtr a, IntPtr b, bool inh, uint fl, IntPtr env, string dir, ref SI si, out PI pi);
        [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr h, uint ms);
        [DllImport("user32.dll")] static extern short VkKeyScan(char c);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc p, IntPtr l);
        [DllImport("user32.dll")] static extern IntPtr SetActiveWindow(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int c);
        delegate bool EnumProc(IntPtr h, IntPtr l);
        const string Desk = "DuoSeatTest";
        static Injector inj;
        static StreamWriter log;
        static void Say(string s) { log.WriteLine(s); log.Flush(); }

        static PI Run(string cmd)
        {
            SI si = new SI(); si.cb = Marshal.SizeOf(typeof(SI)); si.desk = Desk; PI pi;
            if (!CreateProcess(null, new StringBuilder(cmd), IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, null, ref si, out pi)) throw new Exception("run failed " + Marshal.GetLastWin32Error());
            return pi;
        }
        static string Title(IntPtr h) { StringBuilder s = new StringBuilder(2048); GetWindowText(h, s, 2048); return s.ToString(); }
        static IntPtr Find(string start)
        {
            for (int i = 0; i < 100; i++)
            {
                IntPtr r = IntPtr.Zero;
                EnumWindows(delegate (IntPtr h, IntPtr l) { if (Title(h).StartsWith(start)) { r = h; return false; } return true; }, IntPtr.Zero);
                if (r != IntPtr.Zero) return r;
                Thread.Sleep(250);
            }
            throw new Exception("no window " + start);
        }
        static string Got(IntPtr h, string name)
        {
            string t = Title(h); int a = t.IndexOf('|') + 1, b = t.IndexOf("^");
            return b > a ? t.Substring(a, b - a) : "?" + t;
        }
        static IntPtr Active(IntPtr h)
        {
            GUITHREADINFO gi = new GUITHREADINFO(); gi.cbSize = Marshal.SizeOf(typeof(GUITHREADINFO));
            W.GetGUIThreadInfo(W.ThreadOf(h), ref gi); return gi.hwndActive;
        }
        static void Key(int vk, bool down) { inj.Handle(Proto.Key, vk, Injector.ScanOf(vk), down ? 2 : 0); }
        static void Type(string s)
        {
            foreach (char ch in s)
            {
                if (ch == '\n') { Key(0x0D, true); Key(0x0D, false); Thread.Sleep(12); continue; }
                short r = VkKeyScan(ch); bool sh = (r & 0x100) != 0;
                if (sh) Key(0xA0, true);
                Key(r & 0xFF, true); Thread.Sleep(6); Key(r & 0xFF, false);
                if (sh) Key(0xA0, false);
                Thread.Sleep(6);
            }
        }
        [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr dc, uint f);
        static void Shot(IntPtr h, int w, int ht)
        {
            using (System.Drawing.Bitmap b = new System.Drawing.Bitmap(w, ht))
            {
                using (System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(b)) { IntPtr dc = g.GetHdc(); PrintWindow(h, dc, 2); g.ReleaseHdc(dc); }
                b.Save(Path.Combine(Path.GetTempPath(), "duoseat-injtest.png"));
            }
        }
        static void Edge(string prof, string title)
        {
            string f = Path.Combine(prof, title + ".html");
            File.WriteAllText(f, "<title>" + title + "|^</title><body style='margin:0'><textarea id=t autofocus style='width:100%;height:95vh;font-size:22px'></textarea><script>t.oninput=()=>document.title='" + title + "|'+t.value.replace(/\\n/g,'~')+'^'</script>");
            string exe = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe";
            Run("\"" + exe + "\" --user-data-dir=\"" + prof + "\" --no-first-run --disable-sync --disable-features=CalculateNativeWinOcclusion --new-window \"file:///" + f.Replace('\\', '/') + "\"");
        }

        [STAThread]
        static int Main(string[] args)
        {
            string logf = Path.Combine(Path.GetTempPath(), "duoseat-injtest.log");
            if (args.Length < 2)
            {
                File.WriteAllText(logf, "");
                CreateDesktop(Desk, IntPtr.Zero, IntPtr.Zero, 0, 0x1FF | 0xF0000, IntPtr.Zero);
                PI pi = Run("\"" + Application.ExecutablePath + "\" " + args[0] + " inside");
                WaitForSingleObject(pi.p, 55000);
                Console.WriteLine(File.ReadAllText(logf));
                return 0;
            }
            log = new StreamWriter(new FileStream(logf, FileMode.Append, FileAccess.Write, FileShare.ReadWrite));
            try { Inside(args[0] == "same"); } catch (Exception ex) { Say(ex.ToString()); }
            return 0;
        }

        static void Inside(bool same)
        {
            W.MakeDpiAware();
            string prof = Path.Combine(Path.GetTempPath(), "duoseat-inj-" + Process.GetCurrentProcess().Id);
            Directory.CreateDirectory(prof);
            IntPtr hb = IntPtr.Zero, ha = IntPtr.Zero;
            IntPtr curH = IntPtr.Zero, formA = IntPtr.Zero, boxA = IntPtr.Zero;
            Form fa = null;
            Thread ui = new Thread(delegate ()
            {
                Form cur = new Ghost { FormBorderStyle = FormBorderStyle.None, ShowInTaskbar = false, Width = 8, Height = 8, StartPosition = FormStartPosition.Manual };
                if (!same)      // A works in some other program
                {
                    fa = new Form { Text = "A", StartPosition = FormStartPosition.Manual, Left = 40, Top = 120, Width = 700, Height = 600 };
                    TextBox tb = new TextBox { Multiline = true, Dock = DockStyle.Fill }; fa.Controls.Add(tb);
                    formA = fa.Handle; boxA = tb.Handle;
                }
                curH = cur.Handle; Application.Run();
            }) { IsBackground = true };
            ui.SetApartmentState(ApartmentState.STA); ui.Start();
            while (curH == IntPtr.Zero) Thread.Sleep(10);
            try
            {
                Edge(prof, "SeatB"); hb = Find("SeatB|");
                if (same) { Edge(prof, "SeatA"); ha = Find("SeatA|"); }
                Thread.Sleep(6000);
                W.SetWindowPos(hb, IntPtr.Zero, 800, 120, 700, 600, W.SWP_NOZORDER | W.SWP_NOACTIVATE);
                if (same)
                {
                    W.SetWindowPos(ha, IntPtr.Zero, 40, 120, 700, 600, W.SWP_NOZORDER | W.SWP_NOACTIVATE);
                    uint me = W.GetCurrentThreadId(), et = W.ThreadOf(ha);
                    W.AttachThreadInput(me, et, true); W.SetForegroundWindow(ha); SetActiveWindow(ha); W.SetFocus(ha); W.AttachThreadInput(me, et, false);
                    Say("same browser thread: " + (W.ThreadOf(ha) == W.ThreadOf(hb)));
                    W.TestForeground = delegate { return Active(hb); };   // whichever of the two the browser has active gets A's keys
                }
                else { fa.Invoke((Action)delegate { fa.Show(); fa.Activate(); W.SetForegroundWindow(formA); }); W.TestForeground = delegate { return formA; }; }
                Thread.Sleep(500);
                string bText = "Hello from B, Both TYPING at once (ok)\nLine 2";
                int aTyped = 0, wrong = 0;
                List<double> lat = new List<double>();
                Thread b = new Thread(delegate ()
                {
                    System.Windows.Forms.Message m; W.PeekMessage(out m, IntPtr.Zero, 0, 0, 0);
                    RECT area = new RECT(); area.Right = 1920; area.Bottom = 1080;
                    inj = new Injector(area); inj.CursorHwnd = curH;
                    RECT r; W.GetWindowRect(hb, out r);
                    inj.Handle(Proto.Move, r.Left + 300 - inj.BX, r.Top + 350 - inj.BY, 0); Thread.Sleep(50);
                    inj.Handle(Proto.Button, 0, 1, 0); Thread.Sleep(40); inj.Handle(Proto.Button, 0, 0, 0); Thread.Sleep(200);
                    Type(bText);
                    Thread.Sleep(600);
                    { RECT g; W.GetWindowRect(hb, out g); Say("  B's click hit " + inj.BTop + " (window is " + hb + ") at " + inj.BX + "," + inj.BY + ", window at " + g.Left + "," + g.Top + " " + g.Width + "x" + g.Height); Shot(hb, g.Width, g.Height); }
                    Say("  before shortcut: B has [" + Got(hb, "SeatB") + "]");
                    // cursor lag while B types: how long until the drawn cursor is where B's mouse is
                    int dir = 1;
                    for (int i = 0; i < 40; i++)
                    {
                        Stopwatch sw = Stopwatch.StartNew();
                        Key(0xA0, true); Key('X', true); Key('X', false); Key(0xA0, false);
                        inj.Handle(Proto.Move, 3 * dir, 0, 0); dir = -dir;
                        int want = inj.BX - 1; RECT q;
                        do { W.GetWindowRect(curH, out q); } while (q.Left != want && sw.ElapsedMilliseconds < 1000);
                        lat.Add(sw.Elapsed.TotalMilliseconds);
                        Thread.Sleep(15);
                    }
                    Thread.Sleep(2000);
                });
                b.Start();
                System.Reflection.FieldInfo ff = typeof(Injector).GetField("Free");      // what the host's keyboard hook does to A's keys
                WaitHandle free = ff == null ? null : (WaitHandle)ff.GetValue(null);
                IntPtr af = ha;
                while (b.IsAlive)
                {
                    if (same) { if (free != null) free.WaitOne(100); af = Active(hb); if (af != ha) wrong++; }
                    else af = boxA;
                    { W.PostMessage(af, W.WM_CHAR, new IntPtr('q'), new IntPtr(1)); aTyped++; }
                    Thread.Sleep(30);
                }
                Thread.Sleep(800);
                string want2 = bText.Replace('\n', '~') + new string('X', 40), gotB = Got(hb, "SeatB");
                Say("B typed ok: " + (gotB == want2) + "  got [" + gotB + "]");
                if (same) { string gotA = Got(ha, "SeatA"); Say("A typed " + aTyped + " (" + wrong + " went to B's window), arrived " + gotA.Length + ", only A's own keys: " + (gotA.Trim('q') == "")); }
                else Say("A typed " + aTyped + ", arrived " + (int)fa.Invoke((Func<int>)delegate { return fa.Controls[0].Text.Length; }));
                { System.Reflection.FieldInfo gf = typeof(Injector).GetField("GuardFixes"); if (gf != null) Say("focus handed back " + gf.GetValue(inj) + " times"); gf = typeof(Injector).GetField("SliceMs"); if (gf != null) Say("focus lent per key: worst " + ((double)gf.GetValue(null)).ToString("0.0") + " ms, average " + ((double)typeof(Injector).GetField("SliceSum").GetValue(null) / Math.Max(1, (int)typeof(Injector).GetField("Slices").GetValue(null))).ToString("0.00") + " ms"); }
                lat.Sort();
                Say("cursor lag while typing: median " + lat[lat.Count / 2].ToString("0.0") + " ms, worst " + lat[lat.Count - 1].ToString("0.0") + " ms");
                // Ctrl+A then a letter: the shortcut must hit B's window only
                Key(0xA2, true); Key('A', true); Key('A', false); Key(0xA2, false); Thread.Sleep(100); Type("done"); Thread.Sleep(900);
                Say("after Ctrl+A + done: B has [" + Got(hb, "SeatB") + "]" + (same ? " A has " + Got(ha, "SeatA").Length : ""));
            }
            finally
            {
                foreach (IntPtr h in new[] { hb, ha }) if (h != IntPtr.Zero) W.PostMessage(h, 0x10, IntPtr.Zero, IntPtr.Zero);
                Thread.Sleep(500);
            }
        }
    }
}
