// NetSpeedBar - live internet speed meter on the Windows taskbar.
// Approved defaults: upload (up arrow) on top, download (down arrow) below, Kbps/Mbps,
// font 10.5pt, placed 280px from the left edge of the taskbar (drag it to move; position is saved).
// Build: run build.bat (uses the C# compiler that ships with Windows).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace NetSpeedBar
{
    static class Program
    {
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main()
        {
            bool created;
            using (var mutex = new Mutex(true, "NetSpeedBar_SingleInstance", out created))
            {
                if (!created) return;
                try { SetProcessDPIAware(); } catch { }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MeterForm());
            }
        }
    }

    class MeterForm : Form
    {
        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int Left, Top, Right, Bottom; }

        const int WS_EX_TOOLWINDOW = 0x80;
        const int WS_EX_NOACTIVATE = 0x08000000;
        const int GWL_STYLE = -16;
        const int WS_POPUP = unchecked((int)0x80000000);
        const int WS_CHILD = 0x40000000;
        const int WS_VISIBLE = 0x10000000;
        const uint SWP_NOSIZE = 1, SWP_NOMOVE = 2, SWP_NOZORDER = 4, SWP_NOACTIVATE = 0x10, SWP_FRAMECHANGED = 0x20;
        static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr FindWindow(string cls, string win);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string win);
        [DllImport("user32.dll")]
        static extern IntPtr SetParent(IntPtr child, IntPtr parent);
        [DllImport("user32.dll")]
        static extern IntPtr GetParent(IntPtr h);
        [DllImport("user32.dll")]
        static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
        static extern int SetWindowLong(IntPtr h, int index, int value);
        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer zTimer = new System.Windows.Forms.Timer();
        readonly NotifyIcon tray = new NotifyIcon();
        readonly ToolTip tip = new ToolTip();
        readonly string cfgDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NetSpeedBar");

        // speed state
        long lastRx, lastTx, startRx, startTx;
        DateTime lastTime;
        double downBps, upBps;

        // settings
        bool useBits = true;
        string adapterId = "";
        bool stick = false;       // embed inside the taskbar (off by default on Windows 11)
        bool anchorLeft = true;   // true = left end of taskbar, false = next to the clock/tray area
        int offsetL = 280;        // distance (px) from the left edge of the taskbar - default matches the approved position
        bool oneLine = false;
        bool light = false;
        int sizeLevel = 2;        // 0 = auto, 1=9pt, 2=10.5pt (default), 3=12pt, 4=14pt, 5=16pt, 6=20pt
        int offset = 6;           // distance from the tray area

        // layout
        Font font;
        int lineH = 16, arrowW = 10, lastMaxH = -1;
        Color cDown, cUp, cText;
        static readonly float[] Sizes = { 9f, 10.5f, 12f, 14f, 16f, 20f };
        static readonly string[] SizeNames = { "\u0635\u063a\u064a\u0631", "\u0645\u062a\u0648\u0633\u0637", "\u0643\u0628\u064a\u0631", "\u0643\u0628\u064a\u0631 \u062c\u062f\u0627\u064b", "\u0636\u062e\u0645", "\u0636\u062e\u0645 \u062c\u062f\u0627\u064b" };

        // taskbar state
        bool embedded;
        bool dragging;
        int dragStartX;
        int curEdge, curTbLeft;
        bool curTrayLeft;

        string CfgFile { get { return Path.Combine(cfgDir, "settings5.txt"); } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        public MeterForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-5000, -5000);
            Size = new Size(120, 40);
            DoubleBuffered = true;
            timer.Interval = 1000;

            stick = !IsWin11();
            LoadSettings();
            ApplyTheme();
            BuildMenu();

            long rx, tx;
            ReadTotals(out rx, out tx);
            lastRx = startRx = rx;
            lastTx = startTx = tx;
            lastTime = DateTime.UtcNow;

            Shown += delegate { SafeReposition(); };
            timer.Tick += delegate { OnTick(); };
            timer.Start();
            zTimer.Interval = 250;
            zTimer.Tick += delegate
            {
                if (!embedded && Visible && !dragging)
                    SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            };
            zTimer.Start();
        }

        // ---------------- theme / layout ----------------
        void ApplyTheme()
        {
            if (light)
            {
                BackColor = Color.FromArgb(243, 243, 243);
                cText = Color.FromArgb(20, 20, 20);
                cUp = Color.FromArgb(20, 20, 20);
                cDown = Color.FromArgb(0, 95, 215);
            }
            else
            {
                BackColor = Color.FromArgb(33, 41, 49);
                cText = Color.FromArgb(240, 240, 240);
                cUp = Color.FromArgb(240, 240, 240);
                cDown = Color.FromArgb(70, 140, 255);
            }
            Invalidate();
        }

        Size MeasureLayout(Font f)
        {
            Size t = TextRenderer.MeasureText("999.9 Mbps", f, new Size(2000, 200), TextFormatFlags.NoPadding);
            lineH = t.Height;
            arrowW = TextRenderer.MeasureText("\u2191", f, new Size(2000, 200), TextFormatFlags.NoPadding).Width;
            if (oneLine) return new Size(2 * (arrowW + 4 + t.Width + 10), lineH + 2);
            return new Size(arrowW + 4 + t.Width + 10, lineH * 2 + 2);
        }

        void ApplyScale(int maxH)
        {
            if (font != null) { font.Dispose(); font = null; }
            if (sizeLevel == 0)
            {
                for (float pt = 14f; pt >= 7f; pt -= 0.5f)
                {
                    Font f = new Font("Segoe UI", pt, FontStyle.Regular);
                    if (MeasureLayout(f).Height <= maxH) { font = f; break; }
                    f.Dispose();
                }
                if (font == null) font = new Font("Segoe UI", 7f, FontStyle.Regular);
            }
            else
            {
                font = new Font("Segoe UI", Sizes[sizeLevel - 1], FontStyle.Regular);
            }
            Size s = MeasureLayout(font);
            Width = s.Width;
            Height = sizeLevel == 0 ? maxH : s.Height;   // auto: fill the taskbar height exactly
            lastMaxH = maxH;
            Invalidate();
        }

        void EnsureScale(int maxH)
        {
            if (font == null || (sizeLevel == 0 && maxH != lastMaxH)) ApplyScale(maxH);
        }

        void ForceRelayout()
        {
            if (font != null) { font.Dispose(); font = null; }
            SafeReposition();
        }

        // ---------------- taskbar placement ----------------
        bool GetTaskbar(out IntPtr tb, out RECT tbR, out RECT trR, out bool haveTray)
        {
            tbR = new RECT(); trR = new RECT(); haveTray = false;
            tb = FindWindow("Shell_TrayWnd", null);
            if (tb == IntPtr.Zero) return false;
            if (!GetWindowRect(tb, out tbR)) return false;
            IntPtr trayWnd = FindWindowEx(tb, IntPtr.Zero, "TrayNotifyWnd", null);
            if (trayWnd != IntPtr.Zero && GetWindowRect(trayWnd, out trR) && (trR.Right - trR.Left) > 20)
                haveTray = true;
            return true;
        }

        void Embed(IntPtr tb)
        {
            try
            {
                TopMost = false;
                int st = GetWindowLong(Handle, GWL_STYLE);
                st = (st & ~WS_POPUP) | WS_CHILD | WS_VISIBLE;
                SetWindowLong(Handle, GWL_STYLE, st);
                SetParent(Handle, tb);
                SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
                embedded = true;
            }
            catch { }
        }

        void Unembed()
        {
            try
            {
                SetParent(Handle, IntPtr.Zero);
                int st = GetWindowLong(Handle, GWL_STYLE);
                st = (st & ~WS_CHILD) | WS_POPUP;
                SetWindowLong(Handle, GWL_STYLE, st);
                SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
                embedded = false;
                TopMost = true;
            }
            catch { }
        }

        void SafeReposition()
        {
            try { Reposition(); } catch { }
        }

        void Reposition()
        {
            IntPtr tb; RECT tbR, trR; bool haveTray;
            bool ok = GetTaskbar(out tb, out tbR, out trR, out haveTray);
            bool horizontal = ok && (tbR.Right - tbR.Left) >= (tbR.Bottom - tbR.Top);

            if (!horizontal)
            {
                // vertical / hidden taskbar: floating fallback in the screen corner
                if (embedded) Unembed();
                EnsureScale(40);
                Rectangle wa = Screen.PrimaryScreen.WorkingArea;
                if (!dragging) Location = new Point(wa.Right - Width - 8, wa.Bottom - Height - 8);
                return;
            }

            int tbH = tbR.Bottom - tbR.Top;
            EnsureScale(tbH);

            if (stick && (!embedded || GetParent(Handle) != tb)) Embed(tb);
            if (!stick && embedded) Unembed();

            bool trayLeft = haveTray
                ? (trR.Left - tbR.Left) < (tbR.Right - trR.Right)
                : CultureInfo.CurrentUICulture.TextInfo.IsRightToLeft;
            int edge = haveTray ? (trayLeft ? trR.Right : trR.Left) : (trayLeft ? tbR.Left : tbR.Right);

            curEdge = edge; curTrayLeft = trayLeft; curTbLeft = tbR.Left;

            int x = anchorLeft ? tbR.Left + offsetL : (trayLeft ? edge + offset : edge - Width - offset);
            x = Math.Max(tbR.Left, Math.Min(x, tbR.Right - Width));
            int y = tbR.Top + (tbH - Height) / 2;
            Point target = embedded ? new Point(x - tbR.Left, y - tbR.Top) : new Point(x, y);
            if (!dragging && Location != target) Location = target;
        }

        // ---------------- network ----------------
        IEnumerable<NetworkInterface> Adapters()
        {
            IEnumerable<NetworkInterface> all = NetworkInterface.GetAllNetworkInterfaces().Where(n =>
                n.OperationalStatus == OperationalStatus.Up &&
                n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                n.NetworkInterfaceType != NetworkInterfaceType.Tunnel);
            if (adapterId != "") all = all.Where(n => n.Id == adapterId);
            return all;
        }

        void ReadTotals(out long rx, out long tx)
        {
            rx = 0; tx = 0;
            foreach (NetworkInterface n in Adapters())
            {
                try
                {
                    IPv4InterfaceStatistics st = n.GetIPv4Statistics();
                    rx += st.BytesReceived;
                    tx += st.BytesSent;
                }
                catch { }
            }
        }

        void OnTick()
        {
            long rx, tx;
            ReadTotals(out rx, out tx);
            DateTime now = DateTime.UtcNow;
            double dt = Math.Max(0.001, (now - lastTime).TotalSeconds);
            downBps = rx >= lastRx ? (rx - lastRx) / dt : 0;
            upBps = tx >= lastTx ? (tx - lastTx) / dt : 0;
            if (rx < lastRx || tx < lastTx) { startRx = rx; startTx = tx; }
            lastRx = rx; lastTx = tx; lastTime = now;

            string t = string.Format("\u2193 {0}  \u2191 {1}", Fmt(downBps), Fmt(upBps));
            tray.Text = t.Length > 63 ? t.Substring(0, 63) : t;
            tip.SetToolTip(this, string.Format("\u0627\u0644\u0625\u062c\u0645\u0627\u0644\u064a \u0645\u0646\u0630 \u0627\u0644\u062a\u0634\u063a\u064a\u0644:\n\u2193 {0}\n\u2191 {1}",
                FmtSize(lastRx - startRx), FmtSize(lastTx - startTx)));

            SafeReposition();
            Invalidate();
        }

        string Fmt(double bytesPerSec)
        {
            if (useBits)
            {
                double b = bytesPerSec * 8;
                if (b >= 1000000) return string.Format("{0:0.0} Mbps", b / 1000000);
                return string.Format("{0:0.0} Kbps", b / 1000);
            }
            if (bytesPerSec >= 1024 * 1024) return string.Format("{0:0.00} MB/s", bytesPerSec / 1024 / 1024);
            if (bytesPerSec >= 1024) return string.Format("{0:0.0} KB/s", bytesPerSec / 1024);
            return string.Format("{0:0} B/s", bytesPerSec);
        }

        static string FmtSize(long b)
        {
            double v = b;
            if (v >= 1024.0 * 1024 * 1024) return string.Format("{0:0.00} GB", v / 1024 / 1024 / 1024);
            if (v >= 1024 * 1024) return string.Format("{0:0.0} MB", v / 1024 / 1024);
            if (v >= 1024) return string.Format("{0:0} KB", v / 1024);
            return string.Format("{0:0} B", v);
        }

        // ---------------- painting ----------------
        protected override void OnPaint(PaintEventArgs e)
        {
            if (font == null) return;
            Graphics g = e.Graphics;
            if (oneLine)
            {
                int half = Width / 2;
                DrawRow(g, 0, 0, half, Height, false, upBps);
                DrawRow(g, half, 0, Width - half, Height, true, downBps);
            }
            else
            {
                int h = Height / 2;
                DrawRow(g, 0, 0, Width, h, false, upBps);
                DrawRow(g, 0, h, Width, Height - h, true, downBps);
            }
        }

        void DrawRow(Graphics g, int x, int y, int w, int h, bool down, double bps)
        {
            TextFormatFlags fl = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
            Rectangle ra = new Rectangle(x + 4, y, arrowW + 4, h);
            TextRenderer.DrawText(g, down ? "\u2193" : "\u2191", font, ra, down ? cDown : cUp, fl);
            Rectangle rt = new Rectangle(x + 4 + arrowW + 2, y, Math.Max(10, w - arrowW - 6), h);
            TextRenderer.DrawText(g, Fmt(bps), font, rt, cText, fl);
        }

        // ---------------- mouse ----------------
        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) { dragging = true; dragStartX = e.X; }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (dragging) Left = Left + e.X - dragStartX;
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (dragging)
            {
                dragging = false;
                int screenLeft = embedded ? Left + curTbLeft : Left;
                int off = curTrayLeft ? screenLeft - curEdge : curEdge - (screenLeft + Width);
                if (anchorLeft) offsetL = Math.Max(0, screenLeft - curTbLeft);
                else offset = Math.Max(0, off);
                SaveSettings();
                SafeReposition();
            }
            base.OnMouseUp(e);
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            try { Process.Start("taskmgr.exe"); } catch { }
            base.OnMouseDoubleClick(e);
        }

        // ---------------- menu ----------------
        void BuildMenu()
        {
            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Opening += delegate { RefreshMenu(menu); };
            ContextMenuStrip = menu;

            using (Bitmap bmp = new Bitmap(32, 32))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (SolidBrush gd = new SolidBrush(Color.FromArgb(40, 200, 100)))
                    using (SolidBrush ou = new SolidBrush(Color.FromArgb(255, 160, 40)))
                    {
                        g.FillPolygon(gd, new Point[] { new Point(0, 15), new Point(15, 15), new Point(7, 31) });
                        g.FillRectangle(gd, 4, 0, 7, 16);
                        g.FillPolygon(ou, new Point[] { new Point(16, 16), new Point(31, 16), new Point(23, 0) });
                        g.FillRectangle(ou, 20, 15, 7, 16);
                    }
                }
                tray.Icon = Icon.FromHandle(bmp.GetHicon());
            }
            try
            {
                Icon own = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (own != null) tray.Icon = own;
            }
            catch { }
            tray.Text = "NetSpeedBar";
            tray.ContextMenuStrip = menu;
            tray.Visible = true;
        }

        void RefreshMenu(ContextMenuStrip m)
        {
            m.Items.Clear();

            ToolStripMenuItem unit = new ToolStripMenuItem("\u0627\u0644\u0648\u062d\u062f\u0629");
            ToolStripMenuItem bytesItem = new ToolStripMenuItem("\u0628\u0627\u064a\u062a (KB/s, MB/s)");
            bytesItem.Checked = !useBits;
            ToolStripMenuItem bitsItem = new ToolStripMenuItem("\u0628\u062a (Kbps, Mbps)");
            bitsItem.Checked = useBits;
            bytesItem.Click += delegate { useBits = false; SaveSettings(); ForceRelayout(); };
            bitsItem.Click += delegate { useBits = true; SaveSettings(); ForceRelayout(); };
            unit.DropDownItems.Add(bytesItem);
            unit.DropDownItems.Add(bitsItem);
            m.Items.Add(unit);

            ToolStripMenuItem sz = new ToolStripMenuItem("\u062d\u062c\u0645 \u0627\u0644\u062e\u0637");
            ToolStripMenuItem autoItem = new ToolStripMenuItem("\u062a\u0644\u0642\u0627\u0626\u064a (\u064a\u0645\u0644\u0623 \u0627\u0631\u062a\u0641\u0627\u0639 \u0627\u0644\u0634\u0631\u064a\u0637)");
            autoItem.Checked = sizeLevel == 0;
            autoItem.Click += delegate { sizeLevel = 0; SaveSettings(); ForceRelayout(); };
            sz.DropDownItems.Add(autoItem);
            for (int i = 0; i < SizeNames.Length; i++)
            {
                int lvl = i + 1;
                ToolStripMenuItem si = new ToolStripMenuItem(SizeNames[i]);
                si.Checked = sizeLevel == lvl;
                si.Click += delegate { sizeLevel = lvl; SaveSettings(); ForceRelayout(); };
                sz.DropDownItems.Add(si);
            }
            m.Items.Add(sz);

            ToolStripMenuItem one = new ToolStripMenuItem("\u0639\u0631\u0636 \u0641\u064a \u0633\u0637\u0631 \u0648\u0627\u062d\u062f (\u062e\u0637 \u0623\u0643\u0628\u0631)");
            one.Checked = oneLine;
            one.Click += delegate { oneLine = !oneLine; SaveSettings(); ForceRelayout(); };
            m.Items.Add(one);

            ToolStripMenuItem lt = new ToolStripMenuItem("\u062e\u0644\u0641\u064a\u0629 \u0641\u0627\u062a\u062d\u0629");
            lt.Checked = light;
            lt.Click += delegate { light = !light; SaveSettings(); ApplyTheme(); };
            m.Items.Add(lt);

            ToolStripMenuItem pos = new ToolStripMenuItem("\u0627\u0644\u0645\u0648\u0636\u0639");
            ToolStripMenuItem posL = new ToolStripMenuItem("\u064a\u0633\u0627\u0631 \u0634\u0631\u064a\u0637 \u0627\u0644\u0645\u0647\u0627\u0645");
            posL.Checked = anchorLeft;
            posL.Click += delegate { anchorLeft = true; SaveSettings(); SafeReposition(); };
            ToolStripMenuItem posT = new ToolStripMenuItem("\u0628\u062c\u0627\u0646\u0628 \u0645\u0646\u0637\u0642\u0629 \u0627\u0644\u0633\u0627\u0639\u0629");
            posT.Checked = !anchorLeft;
            posT.Click += delegate { anchorLeft = false; SaveSettings(); SafeReposition(); };
            pos.DropDownItems.Add(posL);
            pos.DropDownItems.Add(posT);
            m.Items.Add(pos);

            ToolStripMenuItem st = new ToolStripMenuItem("\u062a\u062b\u0628\u064a\u062a \u062f\u0627\u062e\u0644 \u0634\u0631\u064a\u0637 \u0627\u0644\u0645\u0647\u0627\u0645");
            st.Checked = stick;
            st.Click += delegate { stick = !stick; SaveSettings(); SafeReposition(); };
            m.Items.Add(st);

            ToolStripMenuItem ad = new ToolStripMenuItem("\u0643\u0631\u062a \u0627\u0644\u0634\u0628\u0643\u0629");
            ToolStripMenuItem allItem = new ToolStripMenuItem("\u0643\u0644 \u0627\u0644\u0643\u0631\u0648\u062a \u0627\u0644\u0646\u0634\u0637\u0629");
            allItem.Checked = adapterId == "";
            allItem.Click += delegate { adapterId = ""; ResetTotals(); SaveSettings(); };
            ad.DropDownItems.Add(allItem);
            foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.NetworkInterfaceType == NetworkInterfaceType.Loopback || n.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                    continue;
                string id = n.Id;
                ToolStripMenuItem it = new ToolStripMenuItem(n.Name);
                it.Checked = adapterId == id;
                it.Click += delegate { adapterId = id; ResetTotals(); SaveSettings(); };
                ad.DropDownItems.Add(it);
            }
            m.Items.Add(ad);

            ToolStripMenuItem resetTotals = new ToolStripMenuItem("\u062a\u0635\u0641\u064a\u0631 \u0627\u0644\u0625\u062c\u0645\u0627\u0644\u064a");
            resetTotals.Click += delegate { ResetTotals(); };
            m.Items.Add(resetTotals);

            ToolStripMenuItem resetPos = new ToolStripMenuItem("\u0625\u0639\u0627\u062f\u0629 \u0627\u0644\u0645\u0648\u0636\u0639 \u0627\u0644\u0627\u0641\u062a\u0631\u0627\u0636\u064a");
            resetPos.Click += delegate { offset = 6; offsetL = 280; SaveSettings(); SafeReposition(); };
            m.Items.Add(resetPos);

            ToolStripMenuItem startup = new ToolStripMenuItem("\u0627\u0644\u062a\u0634\u063a\u064a\u0644 \u0645\u0639 \u0648\u064a\u0646\u062f\u0648\u0632");
            startup.Checked = IsStartup();
            startup.Click += delegate { SetStartup(!IsStartup()); };
            m.Items.Add(startup);

            m.Items.Add(new ToolStripSeparator());
            ToolStripMenuItem exit = new ToolStripMenuItem("\u062e\u0631\u0648\u062c");
            exit.Click += delegate { tray.Visible = false; Application.Exit(); };
            m.Items.Add(exit);
        }

        void ResetTotals()
        {
            long rx, tx;
            ReadTotals(out rx, out tx);
            lastRx = startRx = rx; lastTx = startTx = tx; lastTime = DateTime.UtcNow;
        }

        static bool IsWin11()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    int b;
                    return k != null && int.TryParse(Convert.ToString(k.GetValue("CurrentBuildNumber")), out b) && b >= 22000;
                }
            }
            catch { return false; }
        }

        // ---------------- startup ----------------
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        static bool IsStartup()
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
            {
                return k != null && k.GetValue("NetSpeedBar") != null;
            }
        }

        static void SetStartup(bool on)
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey, true))
            {
                if (k == null) return;
                if (on) k.SetValue("NetSpeedBar", "\"" + Application.ExecutablePath + "\"");
                else k.DeleteValue("NetSpeedBar", false);
            }
        }

        // ---------------- settings ----------------
        void LoadSettings()
        {
            try
            {
                if (!File.Exists(CfgFile)) return;
                foreach (string line in File.ReadAllLines(CfgFile))
                {
                    string[] p = line.Split(new char[] { '=' }, 2);
                    if (p.Length != 2) continue;
                    int v;
                    switch (p[0])
                    {
                        case "bits": useBits = p[1] == "1"; break;
                        case "adapter": adapterId = p[1]; break;
                        case "stick": stick = p[1] == "1"; break;
                        case "anchor": anchorLeft = p[1] == "1"; break;
                        case "offsetl": if (int.TryParse(p[1], out v)) offsetL = Math.Max(0, v); break;
                        case "oneline": oneLine = p[1] == "1"; break;
                        case "light": light = p[1] == "1"; break;
                        case "size": if (int.TryParse(p[1], out v) && v >= 0 && v <= Sizes.Length) sizeLevel = v; break;
                        case "offset": if (int.TryParse(p[1], out v)) offset = Math.Max(0, v); break;
                    }
                }
            }
            catch { }
        }

        void SaveSettings()
        {
            try
            {
                Directory.CreateDirectory(cfgDir);
                File.WriteAllLines(CfgFile, new string[]
                {
                    "bits=" + (useBits ? "1" : "0"),
                    "adapter=" + adapterId,
                    "stick=" + (stick ? "1" : "0"),
                    "anchor=" + (anchorLeft ? "1" : "0"),
                    "offsetl=" + offsetL,
                    "oneline=" + (oneLine ? "1" : "0"),
                    "light=" + (light ? "1" : "0"),
                    "size=" + sizeLevel,
                    "offset=" + offset
                });
            }
            catch { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { tray.Visible = false; tray.Dispose(); timer.Dispose(); zTimer.Dispose(); tip.Dispose(); if (font != null) font.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
