// Player B's live view of A's screen (or the virtual screen made for B).
// Your mouse over the picture drives your orange cursor over there; your keys go there
// while this window is in front. Player A's own cursor and typing are never touched.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;

namespace DuoSeat
{
    class ViewerForm : Form
    {
        readonly ClientForm owner;
        Bitmap frame;
        int lastNx = -1, lastNy = -1;

        public ViewerForm(ClientForm owner)
        {
            this.owner = owner;
            Text = "DuoSeat - live view (your cursor is the orange one)";
            BackColor = Color.Black;
            StartPosition = FormStartPosition.CenterScreen;
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            ClientSize = new Size(Math.Min(1280, wa.Width - 80), Math.Min(760, wa.Height - 80));
            if (Aero.AppIcon != null) Icon = Aero.AppIcon;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            KeyPreview = true;
            Cursor = OrangeCursor();
            WindowState = FormWindowState.Maximized;
        }

        // called on the network thread
        public void PushFrame(byte[] jpg)
        {
            Bitmap b = null;
            try
            {
                using (MemoryStream ms = new MemoryStream(jpg))
                using (Image tmp = Image.FromStream(ms))
                    b = new Bitmap(tmp);
            }
            catch { }
            if (IsDisposed || !IsHandleCreated) { if (b != null) b.Dispose(); return; }
            try
            {
                BeginInvoke((Action)delegate
                {
                    if (b != null)
                    {
                        Bitmap old = frame; frame = b;
                        if (old != null) old.Dispose();
                        Invalidate();
                    }
                    owner.Send(Proto.Ack, 0, 0, 0);
                });
            }
            catch { }
        }

        // Only the parts that changed (Feed.cs). Decoded here on the network thread, painted on the window's.
        public void PushPatch(byte[] m)
        {
            int w = BitConverter.ToInt32(m, 0), h = BitConverter.ToInt32(m, 4), n = BitConverter.ToUInt16(m, 8), p = 10;
            if (w < 1 || h < 1 || w > 16384 || h > 16384) return;
            Rectangle[] at = new Rectangle[n]; Bitmap[] parts = new Bitmap[n];
            for (int i = 0; i < n; i++)
            {
                at[i] = new Rectangle(BitConverter.ToUInt16(m, p), BitConverter.ToUInt16(m, p + 2), BitConverter.ToUInt16(m, p + 4), BitConverter.ToUInt16(m, p + 6));
                int len = BitConverter.ToInt32(m, p + 8);
                try { parts[i] = new Bitmap(new MemoryStream(m, p + 12, len)); } catch { }
                p += 12 + len;
            }
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke((Action)delegate
                {
                    if (frame == null || frame.Width != w || frame.Height != h)
                    {
                        if (frame != null) frame.Dispose();
                        frame = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                        Invalidate();
                    }
                    Rectangle f = Fit(); double s = (double)f.Width / w;
                    using (Graphics g = Graphics.FromImage(frame))
                    {
                        g.CompositingMode = CompositingMode.SourceCopy;
                        g.InterpolationMode = InterpolationMode.NearestNeighbor;
                        g.PixelOffsetMode = PixelOffsetMode.Half;
                        for (int i = 0; i < n; i++)
                        {
                            if (parts[i] == null) continue;
                            g.DrawImage(parts[i], at[i], 0, 0, at[i].Width, at[i].Height, GraphicsUnit.Pixel);
                            parts[i].Dispose();
                            Invalidate(new Rectangle(f.X + (int)(at[i].X * s) - 2, f.Y + (int)(at[i].Y * s) - 2, (int)(at[i].Width * s) + 5, (int)(at[i].Height * s) + 5));
                        }
                    }
                    Update();                       // on screen first, then ask for more
                    owner.Send(Proto.Ack, 0, 0, 0);
                });
            }
            catch { }
        }

        // B's cursor is this laptop's real cursor, painted orange: it can't lag
        static Cursor orange;
        static Cursor OrangeCursor()
        {
            if (orange != null) return orange;
            using (Bitmap b = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(b)) WebPlayer.Arrow(g, 1, 1, Color.FromArgb(255, 140, 0), "B");
                IntPtr icon = b.GetHicon();
                ICONINFO ii; GetIconInfo(icon, out ii);
                ii.fIcon = false; ii.x = 1; ii.y = 1;
                orange = new Cursor(CreateIconIndirect(ref ii));
            }
            return orange;
        }
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct ICONINFO { public bool fIcon; public int x, y; public IntPtr mask, color; }
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool GetIconInfo(IntPtr h, out ICONINFO i);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr CreateIconIndirect(ref ICONINFO i);

        Rectangle Fit()
        {
            Rectangle c = ClientRectangle;
            if (frame == null || c.Width <= 0 || c.Height <= 0) return c;
            double s = Math.Min((double)c.Width / frame.Width, (double)c.Height / frame.Height);
            int w = (int)(frame.Width * s), h = (int)(frame.Height * s);
            return new Rectangle((c.Width - w) / 2, (c.Height - h) / 2, w, h);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Color.Black);
            if (frame == null)
            {
                TextRenderer.DrawText(e.Graphics, "Waiting for Player A's screen...", Font, ClientRectangle, Color.Gray,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }
            Rectangle fit = Fit();
            e.Graphics.CompositingMode = CompositingMode.SourceCopy;
            e.Graphics.InterpolationMode = fit.Width == frame.Width ? InterpolationMode.NearestNeighbor : InterpolationMode.Bilinear;
            e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
            e.Graphics.DrawImage(frame, fit);
        }

        bool ToNorm(Point p, out int nx, out int ny)
        {
            Rectangle r = Fit();
            nx = ny = 0;
            if (frame == null || r.Width <= 0) return false;
            nx = (int)Math.Round(Math.Max(0, Math.Min(1, (p.X - r.X) / (double)r.Width)) * 10000);
            ny = (int)Math.Round(Math.Max(0, Math.Min(1, (p.Y - r.Y) / (double)r.Height)) * 10000);
            return true;
        }

        void MoveTo(Point p)
        {
            int nx, ny;
            if (owner.Capturing || !ToNorm(p, out nx, out ny)) return;
            if (nx == lastNx && ny == lastNy) return;
            lastNx = nx; lastNy = ny;
            owner.Send(Proto.MoveAbs, nx, ny, 0);
        }

        static int Btn(MouseButtons b)
        {
            switch (b)
            {
                case MouseButtons.Right: return 1;
                case MouseButtons.Middle: return 2;
                case MouseButtons.XButton1: return 3;
                case MouseButtons.XButton2: return 4;
                default: return 0;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); MoveTo(e.Location); }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (owner.Capturing) return;
            MoveTo(e.Location);
            owner.Send(Proto.Button, Btn(e.Button), 1, 0);
        }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (owner.Capturing) return;
            MoveTo(e.Location);
            owner.Send(Proto.Button, Btn(e.Button), 0, 0);
        }
        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (owner.Capturing) return;
            MoveTo(e.Location);
            owner.Send(Proto.Wheel, e.Delta, 0, 0);
        }

        // sideways scroll (touchpad / tilt wheel) has no WinForms event
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == W.WM_MOUSEHWHEEL && !owner.Capturing)
            {
                int delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
                if (delta != 0) owner.Send(Proto.Wheel, delta, 1, 0);
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            base.OnFormClosed(e);
            if (frame != null) { frame.Dispose(); frame = null; }
        }
    }
}
