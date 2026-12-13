using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace AirPodsSwitch
{
    internal sealed class WidgetSettings
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Size { get; set; }
        public bool OnTop { get; set; }
        public int LockDb { get; set; }      // 固定分貝目標，0 = 關閉
        public bool CapOnly { get; set; }    // 只壓太大聲，不自動調大
        public bool HideDb { get; set; }     // 不在圖示上顯示分貝
    }

    // 2026-12-13：右鍵選單改成深色，和浮動圖示、提示框同一套配色（預設白色選單太突兀）。
    internal sealed class DarkMenuColors : ProfessionalColorTable
    {
        internal static readonly Color Back = Color.FromArgb(26, 30, 39);
        internal static readonly Color Hover = Color.FromArgb(44, 53, 70);
        internal static readonly Color Border = Color.FromArgb(62, 72, 92);
        internal static readonly Color Line = Color.FromArgb(50, 58, 74);
        internal static readonly Color Text = Color.FromArgb(232, 236, 244);
        internal static readonly Color Dim = Color.FromArgb(140, 150, 170);
        internal static readonly Color Accent = Color.FromArgb(104, 217, 157);
        public override Color ToolStripDropDownBackground { get { return Back; } }
        public override Color ImageMarginGradientBegin { get { return Back; } }
        public override Color ImageMarginGradientMiddle { get { return Back; } }
        public override Color ImageMarginGradientEnd { get { return Back; } }
        public override Color MenuBorder { get { return Border; } }
        public override Color MenuItemBorder { get { return Hover; } }
        public override Color MenuItemSelected { get { return Hover; } }
        public override Color MenuItemSelectedGradientBegin { get { return Hover; } }
        public override Color MenuItemSelectedGradientEnd { get { return Hover; } }
        public override Color MenuItemPressedGradientBegin { get { return Hover; } }
        public override Color MenuItemPressedGradientEnd { get { return Hover; } }
        public override Color SeparatorDark { get { return Line; } }
        public override Color SeparatorLight { get { return Back; } }
        public override Color CheckBackground { get { return Back; } }
        public override Color CheckSelectedBackground { get { return Hover; } }
        public override Color CheckPressedBackground { get { return Hover; } }
        public override Color ButtonSelectedBorder { get { return Hover; } }
    }

    internal sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        internal DarkMenuRenderer() : base(new DarkMenuColors()) { RoundedEdges = false; }

        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        // Windows 11：讓視窗（選單、提示框）有系統原生的圓角與柔和陰影；舊版 Windows 會安靜地忽略。
        internal static void RoundCorners(Control control)
        {
            EventHandler apply = (s, e) => { try { int round = 2; DwmSetWindowAttribute(control.Handle, 33, ref round, sizeof(int)); } catch { } };
            if (control.IsHandleCreated) apply(control, EventArgs.Empty);
            control.HandleCreated += apply;
        }

        // 選到的那一項：內縮的圓角色塊，不要整條方形反白。
        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || !e.Item.Enabled) return;
            Rectangle r = new Rectangle(4, 1, e.Item.Width - 8, e.Item.Height - 2);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath path = new GraphicsPath())
            {
                int d = 10;
                path.AddArc(r.Left, r.Top, d, d, 180, 90);
                path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
                path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
                path.CloseFigure();
                using (SolidBrush b = new SolidBrush(DarkMenuColors.Hover)) e.Graphics.FillPath(b, path);
            }
        }

        // 外框交給 Windows 11 的圓角處理，自己不畫方框。
        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e) { }

        internal static void Apply(ContextMenuStrip menu)
        {
            RoundCorners(menu);
            menu.Renderer = new DarkMenuRenderer();
            menu.Font = new Font("Microsoft JhengHei UI", 10f);
            menu.Padding = new Padding(2, 6, 2, 6);
            menu.ShowImageMargin = true;
            menu.ItemAdded += (s, e) => Style(e.Item);
            foreach (ToolStripItem item in menu.Items) Style(item);
        }

        internal static void Style(ToolStripItem item)
        {
            ToolStripMenuItem m = item as ToolStripMenuItem;
            if (m == null) return;
            m.Padding = new Padding(4, 5, 4, 5);
            if (m.DropDown != null)
            {
                RoundCorners(m.DropDown);
                m.DropDown.Renderer = new DarkMenuRenderer();
                m.DropDown.Font = new Font("Microsoft JhengHei UI", 10f);
                m.DropDown.Padding = new Padding(2, 6, 2, 6);
                m.DropDown.ItemAdded += (s, e) => Style(e.Item);
                foreach (ToolStripItem sub in m.DropDownItems) Style(sub);
            }
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = !e.Item.Enabled ? DarkMenuColors.Dim : ((e.Item as ToolStripMenuItem) != null && ((ToolStripMenuItem)e.Item).Checked ? DarkMenuColors.Accent : DarkMenuColors.Text);
            // 2026-12-13：正黑體下方預留的空間比上方多，Windows 置中後字看起來偏上。實際量字的墨跡，往下補回來。
            // 實測：Windows 給的文字框靠上，字比反白色塊中心高約 5 像素。改用整列高度置中，再依字型墨跡微調。
            Rectangle r = e.TextRectangle;
            int h = e.Item.Height;
            e.TextFormat = (e.TextFormat & ~(TextFormatFlags.Top | TextFormatFlags.Bottom)) | TextFormatFlags.VerticalCenter;
            e.TextRectangle = new Rectangle(r.X, InkOffset(e.TextFont, h, e.TextFormat), r.Width, h);
            base.OnRenderItemText(e);
        }

        private static readonly Dictionary<string, int> inkOffsets = new Dictionary<string, int>();

        // 把中文字畫在指定高度的框裡，量出墨跡中心離框中心差幾像素（正數 = 要往下移）。
        internal static int InkOffset(Font font, int height, TextFormatFlags flags)
        {
            if (font == null || height < 4) return 0;
            string key = font.Name + "|" + font.Size + "|" + height + "|" + (int)flags;
            int cached;
            if (inkOffsets.TryGetValue(key, out cached)) return cached;
            int offset = (int)Math.Round(MeasureInkCenterError(font, height, flags, 0));
            inkOffsets[key] = offset;
            return offset;
        }

        internal static double MeasureInkCenterError(Font font, int height, TextFormatFlags flags, int shift)
        {
            using (Bitmap bmp = new Bitmap(220, height, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.White);
                    TextRenderer.DrawText(g, "連回電腦固定分貝圖示大小", font, new Rectangle(0, shift, 220, height), Color.Black, Color.White, flags | TextFormatFlags.Left);
                }
                int top = -1, bottom = -1;
                for (int y = 0; y < height; y++)
                    for (int x = 0; x < 220; x++)
                        if (bmp.GetPixel(x, y).R < 128) { if (top < 0) top = y; bottom = y; break; }
                if (top < 0) return 0;
                return height / 2.0 - (top + bottom + 1) / 2.0;
            }
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = DarkMenuColors.Dim;
            base.OnRenderArrow(e);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using (Pen pen = new Pen(DarkMenuColors.Line))
                e.Graphics.DrawLine(pen, 10, y, e.Item.Width - 10, y);
        }

        // 勾選記號：綠色小勾，不要預設的藍色方框。
        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            Rectangle r = e.ImageRectangle;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (Pen pen = new Pen(DarkMenuColors.Accent, 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                e.Graphics.DrawLines(pen, new[] {
                    new PointF(r.Left + r.Width * 0.22f, r.Top + r.Height * 0.52f),
                    new PointF(r.Left + r.Width * 0.43f, r.Top + r.Height * 0.72f),
                    new PointF(r.Left + r.Width * 0.80f, r.Top + r.Height * 0.30f) });
        }
    }

    internal sealed class StatusBubble : Form
    {
        private readonly Label title = new Label { AutoSize = true, Font = new Font("Microsoft JhengHei UI", 10, FontStyle.Bold), ForeColor = Color.White, Location = new Point(14, 9), BackColor = Color.Transparent };
        private readonly Label body = new Label { AutoSize = true, Font = new Font("Microsoft JhengHei UI", 9), ForeColor = Color.FromArgb(196, 206, 224), Location = new Point(14, 32), MaximumSize = new Size(310, 0), BackColor = Color.Transparent };
        private readonly System.Windows.Forms.Timer hide = new System.Windows.Forms.Timer();
        private Color accentColor = Color.FromArgb(108, 155, 255);

        internal StatusBubble()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            DoubleBuffered = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(26, 30, 39);
            AutoScaleMode = AutoScaleMode.None;
            Controls.AddRange(new Control[] { title, body });
            DarkMenuRenderer.RoundCorners(this);
            hide.Tick += (sender, e) => { hide.Stop(); Hide(); };
            EventHandler close = (sender, e) => { hide.Stop(); Hide(); };
            Click += close; title.Click += close; body.Click += close;
        }
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get { CreateParams p = base.CreateParams; p.ExStyle |= 0x08000000 | 0x00000080; return p; }
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (SolidBrush bar = new SolidBrush(accentColor))
                e.Graphics.FillRectangle(bar, 0, 0, 4, Height);
        }
        internal string LastTitle { get; private set; }
        internal void ShowNear(Rectangle anchor, string heading, string text, Color color, int milliseconds)
        {
            LastTitle = heading;
            title.Text = heading;
            body.Text = text;
            accentColor = color;
            int width = Math.Max(title.PreferredWidth, body.PreferredWidth) + 28;
            int height = 32 + body.PreferredHeight + 11;
            ClientSize = new Size(width, height);
            Rectangle area = Screen.FromRectangle(anchor).WorkingArea;
            int x = anchor.Left - width - 8; if (x < area.Left) x = anchor.Right + 8;
            int y = anchor.Bottom - height; if (y < area.Top) y = area.Top;
            Location = new Point(Math.Max(area.Left, Math.Min(area.Right - width, x)), Math.Min(area.Bottom - height, y));
            if (!Visible) Show();
            Invalidate(true);
            TopMost = true;
            hide.Stop(); hide.Interval = milliseconds; hide.Start();
        }
        protected override void Dispose(bool disposing) { if (disposing) hide.Dispose(); base.Dispose(disposing); }
    }

    internal sealed class CompactSwitchWindow : Form
    {
        private readonly StatusBubble bubble = new StatusBubble();
        private static readonly Color InfoColor = Color.FromArgb(108, 155, 255);
        private static readonly Color OkColor = Color.FromArgb(104, 217, 157);
        private static readonly Color MuteColor = Color.FromArgb(245, 176, 65);
        private static readonly Color WarnColor = Color.FromArgb(237, 111, 107);
        private const string StartupKey = "Software\\Microsoft\\Windows\\CurrentVersion\\Run";
        private readonly string settingsPath = Path.Combine(SwitchOperations.Root, "widget-settings.json");
        private readonly EventWaitHandle showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\AirPodsSwitch.ShowPanel");
        private readonly System.Windows.Forms.Timer refresh = new System.Windows.Forms.Timer { Interval = 4000 };
        private readonly System.Windows.Forms.Timer animation = new System.Windows.Forms.Timer { Interval = 60 };
        private readonly System.Windows.Forms.Timer clickTimer = new System.Windows.Forms.Timer { Interval = 260 };
        private readonly ToolTip tip = new ToolTip { InitialDelay = 300, ReshowDelay = 100, AutoPopDelay = 9000 };
        private readonly ContextMenuStrip menu = new ContextMenuStrip();
        private readonly ToolStripMenuItem connectItem;
        private readonly ToolStripMenuItem disconnectItem;
        private readonly ToolStripMenuItem onTopItem;
        private readonly ToolStripMenuItem startupItem;
        private readonly ToolStripMenuItem sizesItem;
        private readonly NotifyIcon tray;
        private readonly PassiveConnectDetector passiveDetector = new PassiveConnectDetector();

        private bool busy;
        private bool passiveGuarding;
        private bool connected;
        private bool muted;
        private bool failed;
        private bool hovered;
        private bool pointerDown;
        private bool dragged;
        private bool allowExit;
        private bool registeredConnect;
        private bool registeredDisconnect;
        private bool waitingLate;
        private bool slowNotified;
        private int shownSecond = -1;
        private string currentAction;
        private DateTime lateUntil;
        private DateTime nextLateRetryAt;
        private int lateRetryCount;
        private readonly System.Diagnostics.Stopwatch actionTimer = new System.Diagnostics.Stopwatch();
        private const int LateWaitSeconds = 60;
        private const int SlowNoticeSeconds = 6;
        private float volume;
        private int? batteryPercent;
        private DateTime nextBatteryCheck = DateTime.MinValue;
        private bool batteryChecking;
        private List<string> batteryKeywords = new List<string>();
        private int phase;
        // 分貝顯示與固定
        private readonly LoopbackMeter meter = new LoopbackMeter();
        private readonly System.Windows.Forms.Timer loudTimer = new System.Windows.Forms.Timer { Interval = 500 };
        private readonly ToolStripMenuItem lockItem = new ToolStripMenuItem("固定分貝");
        private readonly ToolStripMenuItem capOnlyItem = new ToolStripMenuItem("只壓太大聲（不自動調大）") { CheckOnClick = true };
        private int lockDb;
        private bool capOnly;
        private bool hideDbBadge;
        private readonly ToolStripMenuItem showDbItem = new ToolStripMenuItem("圖示上顯示分貝") { CheckOnClick = true };
        private double? earDb;
        private string airpodsEndpointId;
        private DateTime nextEndpointCheck;
        private double? lastContentDbfs;
        private DateTime nextLoudLog = DateTime.MinValue;
        private Point mouseOrigin;
        private Point locationOrigin;

        [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool UnregisterHotKey(IntPtr window, int id);
        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr handle);
        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll", SetLastError = true)] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll", SetLastError = true)] private static extern IntPtr CreateCompatibleDC(IntPtr hDC);
        [DllImport("gdi32.dll", SetLastError = true)] private static extern bool DeleteDC(IntPtr hDC);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);
        [DllImport("gdi32.dll", SetLastError = true)] private static extern bool DeleteObject(IntPtr hObject);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, IntPtr pptDst, ref NativeSize psize, IntPtr hdcSrc, ref NativePoint pptSrc, int crKey, ref BlendFunction pblend, int dwFlags);

        [StructLayout(LayoutKind.Sequential)] private struct NativePoint { internal int X; internal int Y; }
        [StructLayout(LayoutKind.Sequential)] private struct NativeSize { internal int Width; internal int Height; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct BlendFunction
        {
            internal byte BlendOp;
            internal byte BlendFlags;
            internal byte SourceConstantAlpha;
            internal byte AlphaFormat;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams p = base.CreateParams;
                p.ExStyle |= 0x00080000 | 0x00000080;
                return p;
            }
        }

        internal CompactSwitchWindow(bool hidden)
        {
            Text = "AirPods 一鍵切換";
            AccessibleName = "AirPods 浮動圖示";
            AccessibleDescription = "左鍵連回電腦，滾輪調音量，中鍵或雙擊中斷連線，右鍵開啟功能選單，可拖曳圖示。";
            FormBorderStyle = FormBorderStyle.None;
            ControlBox = false;
            MinimizeBox = false;
            MaximizeBox = false;
            MinimumSize = new Size(40, 40);
            MaximumSize = new Size(64, 64);
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Color.FromArgb(28, 32, 41);
            Cursor = Cursors.Hand;
            TopMost = true;

            WidgetSettings settings = LoadSettings();
            ClientSize = new Size(settings.Size, settings.Size);
            Location = KeepVisible(new Point(settings.X, settings.Y));
            TopMost = settings.OnTop;

            connectItem = new ToolStripMenuItem("連回電腦", null, (sender, e) => StartAction("connect")) { ShortcutKeyDisplayString = "Ctrl+Alt+A" };
            disconnectItem = new ToolStripMenuItem("中斷電腦連線", null, (sender, e) => StartAction("disconnect")) { ShortcutKeyDisplayString = "Ctrl+Alt+D" };
            sizesItem = new ToolStripMenuItem("圖示大小");
            AddSize("小（40）", 40);
            AddSize("標準（48）", 48);
            AddSize("大（64）", 64);
            onTopItem = new ToolStripMenuItem("保持在最上層") { Checked = TopMost, CheckOnClick = true };
            onTopItem.CheckedChanged += (sender, e) => { TopMost = onTopItem.Checked; SaveSettings(); };
            startupItem = new ToolStripMenuItem("登入時啟動") { Checked = IsStartupEnabled(), CheckOnClick = true };
            startupItem.CheckedChanged += (sender, e) => {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(StartupKey))
                    if (startupItem.Checked) key.SetValue("AirPodsOneClick", "\"" + System.Reflection.Assembly.GetExecutingAssembly().Location + "\"");
                    else key.DeleteValue("AirPodsOneClick", false);
            };
            lockDb = settings.LockDb >= 45 && settings.LockDb <= 95 ? settings.LockDb : 0;
            capOnly = settings.CapOnly;
            capOnlyItem.Checked = capOnly;
            capOnlyItem.CheckedChanged += (sender, e) => { capOnly = capOnlyItem.Checked; SaveSettings(); UpdateTip(); };
            hideDbBadge = settings.HideDb;
            showDbItem.Checked = !hideDbBadge;
            showDbItem.CheckedChanged += (sender, e) => { hideDbBadge = !showDbItem.Checked; SaveSettings(); RenderLayered(); };
            BuildLockMenu();
            menu.Items.AddRange(new ToolStripItem[] {
                connectItem, disconnectItem, new ToolStripSeparator(), lockItem, new ToolStripSeparator(),
                new ToolStripMenuItem("選擇耳機…", null, (sender, e) => { if (!busy && HeadphoneSetup.Configure()) { failed = false; batteryKeywords.Clear(); RefreshStatus(); } }),
                sizesItem, onTopItem, startupItem,
                new ToolStripSeparator(), new ToolStripMenuItem("隱藏浮動圖示", null, (sender, e) => Hide()),
                new ToolStripMenuItem("結束程式", null, (sender, e) => { allowExit = true; Close(); })
            });
            DarkMenuRenderer.Apply(menu);
            lockItem.DropDownOpening += (sender, e) => BuildLockMenu();
            // 選單打開時不要讓圖示的說明框蓋在選單上面。
            menu.Opening += (sender, e) => { tip.Active = false; };
            menu.Closed += (sender, e) => { tip.Active = true; };


            ContextMenuStrip trayMenu = new ContextMenuStrip();
            trayMenu.Items.Add("顯示浮動圖示", null, (sender, e) => ShowWidget());
            trayMenu.Items.Add("連回電腦", null, (sender, e) => StartAction("connect"));
            trayMenu.Items.Add("中斷電腦連線", null, (sender, e) => StartAction("disconnect"));
            trayMenu.Items.Add("結束程式", null, (sender, e) => { allowExit = true; Close(); });
            DarkMenuRenderer.Apply(trayMenu);
            tray = new NotifyIcon { Icon = LoadTrayIcon(), Text = "AirPods 一鍵切換", Visible = true, ContextMenuStrip = trayMenu };
            tray.MouseClick += (sender, e) => { if (e.Button == MouseButtons.Left) ShowWidget(); };

            clickTimer.Tick += (sender, e) => { clickTimer.Stop(); StartAction("connect"); };
            refresh.Tick += (sender, e) => { if (showRequest.WaitOne(0)) ShowWidget(); RefreshStatus(); };
            animation.Tick += (sender, e) => {
                phase = (phase + 18) % 360;
                RenderLayered();
                int second = (int)actionTimer.Elapsed.TotalSeconds;
                if ((busy || waitingLate) && second != shownSecond) { shownSecond = second; UpdateTip(); }
                if (busy && currentAction == "connect" && !slowNotified && actionTimer.Elapsed.TotalSeconds >= SlowNoticeSeconds)
                {
                    slowNotified = true;
                    UpdateTip();
                    Notify("AirPods 還在連線…", "請確認耳機已戴上；若手機正在通話，請先結束通話。", InfoColor, 6000);
                }
            };
            Shown += (sender, e) => {
                registeredConnect = RegisterHotKey(Handle, 1, 0x4003, 0x41);
                registeredDisconnect = RegisterHotKey(Handle, 2, 0x4003, 0x44);
                Program.Log("WIDGET " + ClientSize.Width + "x" + ClientSize.Height + " at " + Left + "," + Top + "; HOTKEY connect=" + registeredConnect + " disconnect=" + registeredDisconnect);
                RenderLayered();
                RefreshStatus();
                refresh.Start();
                meter.Start();
                loudTimer.Tick += (s2, e2) => LoudnessTick();
                loudTimer.Start();
                if (hidden) BeginInvoke((Action)delegate { Hide(); });
            };
            VisibleChanged += (sender, e) => { if (Visible && IsHandleCreated) RenderLayered(); };
            // 浮動圖示不該被最小化：被最小化就馬上還原並重畫，圖示不會消失。
            Resize += (sender, e) => {
                if (WindowState == FormWindowState.Minimized)
                {
                    Program.Log("WIDGET minimized by system; restoring");
                    BeginInvoke((Action)delegate { if (!IsDisposed) { WindowState = FormWindowState.Normal; ClientSize = new Size(Math.Max(40, ClientSize.Width), Math.Max(40, ClientSize.Height)); RenderLayered(); } });
                }
                else RenderLayered();
            };
            FormClosing += (sender, e) => {
                if (!allowExit && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
            };
            FormClosed += (sender, e) => {
                SaveSettings();
                if (registeredConnect) UnregisterHotKey(Handle, 1);
                if (registeredDisconnect) UnregisterHotKey(Handle, 2);
                loudTimer.Dispose(); meter.Dispose();
                refresh.Dispose(); animation.Dispose(); clickTimer.Dispose(); tip.Dispose(); showRequest.Dispose(); tray.Dispose(); trayMenu.Dispose(); menu.Dispose(); bubble.Dispose(); if (trayIcon != null) trayIcon.Dispose();
            };
        }

        private Icon trayIcon;
        private string trayIconState;
        private Icon LoadTrayIcon() { UpdateTrayIcon(); return trayIcon ?? SystemIcons.Information; }
        private void UpdateTrayIcon()
        {
            bool spinning = busy || waitingLate;
            string state = spinning ? "busy" : failed ? "failed" : connected ? (muted ? "muted" : "on") : "off";
            if (state == trayIconState) return;
            try
            {
                Size size = SystemInformation.SmallIconSize;
                using (Bitmap bitmap = RenderBitmap(Math.Max(size.Width, size.Height), connected, muted, failed && !spinning, false, false, 0))
                {
                    if (spinning)
                    {
                        using (Graphics g = Graphics.FromImage(bitmap))
                        {
                            g.SmoothingMode = SmoothingMode.AntiAlias;
                            g.ScaleTransform(bitmap.Width / 48f, bitmap.Height / 48f);
                            using (SolidBrush dot = new SolidBrush(Color.FromArgb(112, 163, 255)))
                                g.FillEllipse(dot, 33, 33, 12, 12);
                        }
                    }
                    IntPtr handle = bitmap.GetHicon();
                    Icon fresh = (Icon)Icon.FromHandle(handle).Clone();
                    DestroyIcon(handle);
                    Icon old = trayIcon;
                    trayIcon = fresh; trayIconState = state;
                    if (tray != null) tray.Icon = trayIcon;
                    if (old != null) old.Dispose();
                }
            }
            catch (Exception error) { Program.Log("TRAY ICON " + error.Message); }
        }

        private WidgetSettings LoadSettings()
        {
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            WidgetSettings settings = new WidgetSettings { X = area.Right - 72, Y = area.Bottom - 72, Size = 48, OnTop = true };
            try
            {
                if (File.Exists(settingsPath))
                {
                    WidgetSettings saved = new JavaScriptSerializer().Deserialize<WidgetSettings>(File.ReadAllText(settingsPath));
                    if (saved != null) settings = saved;
                }
                if (settings.Size != 40 && settings.Size != 48 && settings.Size != 64) settings.Size = 48;
            }
            catch { }
            return settings;
        }
        private Point KeepVisible(Point point)
        {
            Rectangle area = Screen.FromPoint(new Point(point.X + Width / 2, point.Y + Height / 2)).WorkingArea;
            return new Point(Math.Max(area.Left, Math.Min(area.Right - Width, point.X)), Math.Max(area.Top, Math.Min(area.Bottom - Height, point.Y)));
        }
        private void SaveSettings()
        {
            // 被最小化時位置／大小是假的（0×0），存下去下次會跑到螢幕角落，所以不存。
            if (WindowState == FormWindowState.Minimized || ClientSize.Width < 40 || ClientSize.Height < 40) return;
            try { File.WriteAllText(settingsPath, new JavaScriptSerializer().Serialize(new WidgetSettings { X = Left, Y = Top, Size = ClientSize.Width, OnTop = TopMost, LockDb = lockDb, CapOnly = capOnly, HideDb = hideDbBadge })); }
            catch { }
        }
        private bool IsStartupEnabled()
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(StartupKey)) return key != null && key.GetValue("AirPodsOneClick") != null;
        }
        private void AddSize(string label, int pixels)
        {
            ToolStripMenuItem item = new ToolStripMenuItem(label) { Checked = ClientSize.Width == pixels };
            item.Click += (sender, e) => {
                ClientSize = new Size(pixels, pixels);
                Location = KeepVisible(Location);
                foreach (ToolStripMenuItem option in sizesItem.DropDownItems) option.Checked = option == item;
                SaveSettings();
                RenderLayered();
            };
            sizesItem.DropDownItems.Add(item);
        }

        private static GraphicsPath Rounded(RectangleF bounds, float radius)
        {
            GraphicsPath path = new GraphicsPath();
            float diameter = radius * 2;
            path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
            path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
            path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure(); return path;
        }

        internal static Bitmap RenderBitmap(int dimension, bool connected, bool muted, bool failed, bool busy, bool hovered, int phase, string badge = null, bool badgeLocked = false)
        {
            // 視窗被最小化（Win+M 等）時大小是 0×0，new Bitmap(0,0) 會丟「參數無效」。
            if (dimension < 1) dimension = 1;
            Bitmap bmp = new Bitmap(dimension, dimension, PixelFormat.Format32bppPArgb);
            using (Graphics graphics = Graphics.FromImage(bmp))
            {
                graphics.Clear(Color.Transparent);
                DrawIcon(graphics, new Size(dimension, dimension), Color.FromArgb(28, 32, 41), hovered, failed, connected, muted, busy, phase, badge, badgeLocked);
            }
            return bmp;
        }

        private void RenderLayered()
        {
            if (IsDisposed || !IsHandleCreated || !Visible) return;
            // 被最小化時不畫（大小是 0×0）；還原時 Resize 事件會再畫一次。
            if (WindowState == FormWindowState.Minimized || ClientSize.Width < 1 || ClientSize.Height < 1) return;
            try { RenderLayeredCore(); }
            catch (Exception error) { Program.Log("RENDER " + error.GetType().Name + ": " + error.Message); }
        }
        private void RenderLayeredCore()
        {
            string badge = !hideDbBadge && earDb.HasValue && connected && !muted ? earDb.Value.ToString("0") : null;
            using (Bitmap bitmap = RenderBitmap(ClientSize.Width, connected, muted, failed, busy || waitingLate, hovered, phase, badge, lockDb > 0))
            {
                IntPtr screenDc = GetDC(IntPtr.Zero);
                IntPtr memDc = CreateCompatibleDC(screenDc);
                IntPtr hBitmap = IntPtr.Zero;
                IntPtr oldBitmap = IntPtr.Zero;
                try
                {
                    hBitmap = bitmap.GetHbitmap(Color.FromArgb(0));
                    oldBitmap = SelectObject(memDc, hBitmap);
                    NativeSize size = new NativeSize { Width = bitmap.Width, Height = bitmap.Height };
                    NativePoint src = new NativePoint { X = 0, Y = 0 };
                    BlendFunction blend = new BlendFunction { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
                    UpdateLayeredWindow(Handle, screenDc, IntPtr.Zero, ref size, memDc, ref src, 0, ref blend, 2);
                }
                finally
                {
                    if (oldBitmap != IntPtr.Zero) SelectObject(memDc, oldBitmap);
                    if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
                    DeleteDC(memDc);
                    ReleaseDC(IntPtr.Zero, screenDc);
                }
            }
        }

        internal static void DrawIcon(Graphics graphics, Size dimensions, Color backgroundColor, bool hovered, bool failed, bool connected, bool muted, bool busy, int phase, string badge = null, bool badgeLocked = false)
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.CompositingQuality = CompositingQuality.HighQuality;
            graphics.ScaleTransform(dimensions.Width / 48f, dimensions.Height / 48f);

            if (hovered || busy)
            {
                Color glow = busy ? Color.FromArgb(65, 112, 163, 255) : Color.FromArgb(55, 108, 155, 255);
                using (GraphicsPath halo = Rounded(new RectangleF(0.6f, 0.6f, 46.8f, 46.8f), 12.2f))
                using (Pen haloPen = new Pen(glow, 1.8f))
                    graphics.DrawPath(haloPen, halo);
            }
            else
            {
                using (GraphicsPath shadow = Rounded(new RectangleF(1.2f, 1.8f, 45.6f, 45.6f), 11.5f))
                using (SolidBrush shadowBrush = new SolidBrush(Color.FromArgb(42, 0, 0, 0)))
                    graphics.FillPath(shadowBrush, shadow);
            }

            using (GraphicsPath background = Rounded(new RectangleF(1.5f, 1.5f, 45f, 45f), 11f))
            using (LinearGradientBrush fill = new LinearGradientBrush(
                new RectangleF(1.5f, 1.5f, 45f, 45f),
                hovered ? Color.FromArgb(48, 58, 78) : Color.FromArgb(36, 41, 53),
                hovered ? Color.FromArgb(35, 43, 59) : backgroundColor,
                LinearGradientMode.Vertical))
            using (Pen edge = new Pen(
                failed ? Color.FromArgb(237, 111, 107)
                : busy ? Color.FromArgb(112, 163, 255)
                : hovered ? Color.FromArgb(120, 168, 255)
                : (connected && muted) ? Color.FromArgb(245, 176, 65)
                : Color.FromArgb(82, 98, 130), 1.35f))
            {
                graphics.FillPath(fill, background);
                graphics.DrawPath(edge, background);
            }

            bool showBadge = !string.IsNullOrEmpty(badge) && connected && !failed && !busy;
            if (showBadge) graphics.TranslateTransform(0, -4.5f);
            using (Pen band = new Pen(Color.FromArgb(238, 243, 255), 2.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                graphics.DrawArc(band, 12.5f, 10, 23, 25, 180, 180);
            using (SolidBrush white = new SolidBrush(Color.FromArgb(238, 243, 255)))
            using (GraphicsPath left = Rounded(new RectangleF(10.5f, 22, 7, 14), 3))
            using (GraphicsPath right = Rounded(new RectangleF(30.5f, 22, 7, 14), 3))
            {
                graphics.FillPath(white, left);
                graphics.FillPath(white, right);
            }
            if (showBadge) graphics.TranslateTransform(0, 4.5f);

            if (busy)
            {
                using (Pen spinner = new Pen(Color.FromArgb(112, 163, 255), 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    graphics.DrawArc(spinner, 5.2f, 5.2f, 37.6f, 37.6f, phase, 105);
            }
            else if (!string.IsNullOrEmpty(badge) && connected && !failed)
            {
                // 2026-12-13：耳朵聽到約幾分貝，直接畫在圖示下方的小膠囊裡（取代綠點：有數字就代表已連線）。
                // 框線：固定分貝時藍色，其他綠色；85 dB 以上數字變橘色提醒太大聲。
                int value; int.TryParse(badge, out value);
                RectangleF pill = new RectangleF(8.5f, 31.5f, 31f, 14.5f);
                using (GraphicsPath path = Rounded(pill, 7.2f))
                using (SolidBrush fill = new SolidBrush(Color.FromArgb(240, 18, 22, 30)))
                using (Pen edge = new Pen(badgeLocked ? InfoColor : OkColor, 1.3f))
                {
                    graphics.FillPath(fill, path);
                    graphics.DrawPath(edge, path);
                }
                graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                using (Font font = new Font("Segoe UI", 12.5f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (SolidBrush ink = new SolidBrush(value >= 85 ? MuteColor : Color.FromArgb(240, 245, 255)))
                using (StringFormat center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    graphics.DrawString(badge, font, ink, new RectangleF(pill.X, pill.Y + 0.6f, pill.Width, pill.Height), center);
            }
            else
            {
                using (SolidBrush border = new SolidBrush(backgroundColor))
                    graphics.FillEllipse(border, 32.5f, 32.5f, 12.5f, 12.5f);
                Color dotColor = failed ? WarnColor
                    : (connected && muted) ? MuteColor
                    : connected ? OkColor
                    : Color.FromArgb(128, 142, 168);
                using (SolidBrush dot = new SolidBrush(dotColor))
                    graphics.FillEllipse(dot, 34.5f, 34.5f, 8.5f, 8.5f);
                if (connected && muted && !failed)
                {
                    using (Pen slash = new Pen(backgroundColor, 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        graphics.DrawLine(slash, 36.2f, 41.2f, 41.2f, 36.2f);
                }
            }
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovered = true; RenderLayered(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovered = false; RenderLayered(); }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Middle)
            {
                StartAction(connected ? "disconnect" : "connect");
                return;
            }
            if (e.Button != MouseButtons.Left) return;
            pointerDown = true; dragged = false; mouseOrigin = MousePosition; locationOrigin = Location; Capture = true;
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!pointerDown) return;
            Point now = MousePosition;
            int dx = now.X - mouseOrigin.X, dy = now.Y - mouseOrigin.Y;
            if (Math.Abs(dx) > 4 || Math.Abs(dy) > 4) dragged = true;
            if (dragged) Location = KeepVisible(new Point(locationOrigin.X + dx, locationOrigin.Y + dy));
        }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left || !pointerDown) return;
            pointerDown = false; Capture = false;
            if (dragged) { SaveSettings(); return; }
            if (busy) return;

            if (!connected || muted)
            {
                clickTimer.Stop();
                StartAction("connect");
            }
            else if (clickTimer.Enabled)
            {
                clickTimer.Stop();
                StartAction("disconnect");
            }
            else
            {
                clickTimer.Start();
            }
        }
        private void BuildLockMenu()
        {
            lockItem.DropDownItems.Clear();
            lockItem.DropDownItems.Add(new ToolStripMenuItem(earDb.HasValue ? "現在耳朵聽到約 " + earDb.Value.ToString("0") + " dB" : "現在沒在播放，量不到分貝") { Enabled = false });
            lockItem.DropDownItems.Add(new ToolStripSeparator());
            ToolStripMenuItem off = new ToolStripMenuItem("關閉") { Checked = lockDb == 0 };
            off.Click += (s, e) => SetLock(0);
            lockItem.DropDownItems.Add(off);
            ToolStripMenuItem now = new ToolStripMenuItem("固定在現在的大小");
            now.Click += (s, e) => { if (earDb.HasValue) SetLock((int)Math.Round(earDb.Value)); else Notify("固定分貝", "要先播放聲音，才量得到現在幾分貝。", InfoColor, 3000); };
            lockItem.DropDownItems.Add(now);
            lockItem.DropDownItems.Add(new ToolStripSeparator());
            foreach (int db in new[] { 60, 65, 70, 75, 80 })
            {
                int target = db;
                ToolStripMenuItem item = new ToolStripMenuItem(db + " dB" + (db == 60 ? "　安靜" : db == 70 ? "　一般聆聽" : db == 80 ? "　偏大聲" : "")) { Checked = lockDb == db };
                item.Click += (s, e) => SetLock(target);
                lockItem.DropDownItems.Add(item);
            }
            if (lockDb > 0 && lockDb % 5 != 0)
                lockItem.DropDownItems.Add(new ToolStripMenuItem(lockDb + " dB（目前）") { Checked = true });
            lockItem.DropDownItems.Add(new ToolStripSeparator());
            lockItem.DropDownItems.Add(capOnlyItem);
            lockItem.DropDownItems.Add(showDbItem);
            lockItem.Text = lockDb > 0 ? "固定分貝　" + lockDb + " dB" : "固定分貝　關閉";
        }

        private void SetLock(int db)
        {
            lockDb = db;
            BuildLockMenu();
            SaveSettings();
            UpdateTip();
            Program.Log("LOUDNESS lock " + (db > 0 ? db + " dB" + (capOnly ? " cap-only" : "") : "off"));
            Notify("固定分貝", db > 0 ? "會把耳朵聽到的大小維持在約 " + db + " dB" + (capOnly ? "（只壓太大聲）" : "") + "。滾輪改成調目標分貝。" : "已關閉，滾輪恢復調音量。", OkColor, 3000);
        }

        // 每 0.5 秒：算耳朵聽到約幾分貝；有開固定分貝就慢慢調音量往目標靠。
        private void LoudnessTick()
        {
            // 分貝功能全關（不顯示也沒固定）：停止量測、放開裝置。
            meter.Paused = hideDbBadge && lockDb == 0;
            if (busy || !connected || meter.Paused) { airpodsEndpointId = null; if (earDb != null) { earDb = null; UpdateTip(); RenderLayered(); } return; }
            // 2026-12-13：原本每 0.5 秒掃描全部音訊裝置，實測造成 AirPods 音樂斷斷續續。
            // 現在耳機是哪個裝置只每 15 秒確認一次，音量直接從量測中的裝置讀。
            if (airpodsEndpointId == null || DateTime.Now >= nextEndpointCheck)
            {
                nextEndpointCheck = DateTime.Now.AddSeconds(15);
                bool isDefaultNow; string id;
                SwitchOperations.ReadVolumeFraction(out isDefaultNow, out id);
                airpodsEndpointId = id;
            }
            float meterVolume = meter.Volume;
            float? fraction = meterVolume >= 0 ? (float?)meterVolume : null;
            double? content = meter.CurrentDbfs();
            lastContentDbfs = content;
            double? before = earDb;
            if (!fraction.HasValue || content == null || muted || meter.Muted || airpodsEndpointId == null
                || !string.Equals(meter.DeviceId, airpodsEndpointId, StringComparison.OrdinalIgnoreCase))
            {
                earDb = null;
            }
            else
            {
                LoudnessCalibration cal = LoudnessModel.Current;
                earDb = LoudnessModel.EstimateDb(cal, fraction.Value, content.Value);
                if (lockDb > 0)
                {
                    double desired = LoudnessModel.FractionForTarget(cal, lockDb, content.Value);
                    double next = LoudnessModel.NextFraction(fraction.Value, desired, capOnly);
                    if (Math.Abs(next - fraction.Value) >= 0.005 && SwitchOperations.SetVolumeFraction((float)next))
                    {
                        volume = (float)(next * 100);
                        earDb = LoudnessModel.EstimateDb(cal, next, content.Value);
                        if (DateTime.Now >= nextLoudLog)
                        {
                            nextLoudLog = DateTime.Now.AddSeconds(10);
                            Program.Log("LOUDNESS content=" + content.Value.ToString("0.0") + "dBFS vol " + (fraction.Value * 100).ToString("0") + "%->" + (next * 100).ToString("0") + "% ear~" + earDb.Value.ToString("0") + "dB target=" + lockDb);
                        }
                    }
                }
            }
            if ((before == null) != (earDb == null) || (before.HasValue && earDb.HasValue && Math.Round(before.Value) != Math.Round(earDb.Value))) { UpdateTip(); RenderLayered(); }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (busy || !connected || e.Delta == 0) return;
            if (lockDb > 0)
            {
                lockDb = Math.Max(45, Math.Min(95, lockDb + (e.Delta > 0 ? 1 : -1)));
                BuildLockMenu(); SaveSettings(); UpdateTip();
                Notify("固定分貝", "目標約 " + lockDb + " dB" + (earDb.HasValue ? " · 現在約 " + earDb.Value.ToString("0") + " dB" : ""), OkColor, 1500);
                return;
            }
            float delta = e.Delta > 0 ? 0.02f : -0.02f;
            bool unmutedNow;
            float? next = SwitchOperations.AdjustVolume(delta, out unmutedNow);
            if (!next.HasValue) return;
            volume = next.Value;
            if (unmutedNow) muted = false;
            UpdateTip();
            RenderLayered();
            string msg = "目前音量 " + volume.ToString("0") + "%" + (earDb.HasValue && lastContentDbfs.HasValue ? " · 約 " + LoudnessModel.EstimateDb(LoudnessModel.Current, volume / 100f, lastContentDbfs.Value).ToString("0") + " dB" : "") + (unmutedNow ? "（已解除靜音）" : "");
            Notify("AirPods 音量", msg, OkColor, 1500);
        }

        private void ShowWidget() { Location = KeepVisible(Location); Show(); BringToFront(); RenderLayered(); }
        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x312 && message.WParam.ToInt32() == 1) { Program.Log("HOTKEY connect requested"); StartAction("connect"); return; }
            if (message.Msg == 0x312 && message.WParam.ToInt32() == 2) { Program.Log("HOTKEY disconnect requested"); StartAction("disconnect"); return; }
            base.WndProc(ref message);
        }

        private void RefreshStatus()
        {
            if (busy) return;
            bool wasGuarding = passiveGuarding;
            try
            {
                using (Audio audio = new Audio())
                {
                    if (batteryKeywords.Count == 0)
                        batteryKeywords = SwitchOperations.ExtractBaseKeywords(audio.ConfiguredNames);
                    Endpoint endpoint = SwitchOperations.Current(audio);
                    connected = endpoint != null && endpoint.State == 1;
                    volume = endpoint == null ? 0 : endpoint.VolumePercent ?? 0;
                    muted = endpoint != null && endpoint.Muted == true;

                    if (!waitingLate && !wasGuarding)
                    {
                        if (passiveDetector.Observe(connected))
                        {
                            StartPassiveGuard();
                        }
                        else if (connected)
                        {
                            SwitchOperations.RememberVolume(endpoint);
                        }
                    }
                }
            }
            catch { connected = false; }

            if (connected) RefreshBatteryAsync();
            else batteryPercent = null;

            if (waitingLate) CheckLateConnect();
            int desiredRefresh = waitingLate ? 1000 : 4000;
            if (refresh.Interval != desiredRefresh) refresh.Interval = desiredRefresh;
            UpdateTip();
            RenderLayered();
        }

        private void RefreshBatteryAsync()
        {
            if (batteryChecking || DateTime.Now < nextBatteryCheck) return;
            batteryChecking = true;
            nextBatteryCheck = DateTime.Now.AddSeconds(15);
            List<string> keys = new List<string>(batteryKeywords);
            ThreadPool.QueueUserWorkItem(delegate {
                int? pct = BluetoothBattery.TryReadPercent(keys);
                if (IsDisposed || !IsHandleCreated) return;
                BeginInvoke((Action)delegate {
                    batteryChecking = false;
                    if (connected && batteryPercent != pct)
                    {
                        batteryPercent = pct;
                        UpdateTip();
                    }
                });
            });
        }

        private void StartPassiveGuard()
        {
            if (passiveGuarding || busy) return;
            passiveGuarding = true;
            ThreadPool.QueueUserWorkItem(delegate {
                SwitchResult result = SwitchOperations.GuardPassiveConnect();
                if (IsDisposed || !IsHandleCreated) return;
                BeginInvoke((Action)delegate {
                    passiveGuarding = false;
                    if (result != null && result.Success)
                    {
                        connected = true;
                        volume = result.VolumePercent ?? volume;
                        muted = result.Muted == true;
                        passiveDetector.Sync(true);
                        UpdateTip();
                        RenderLayered();
                        Notify("AirPods 已自動連上", BuildConnectDetail(result, true), OkColor, result.VolumeRestoredFrom.HasValue ? 4000 : 2600);
                    }
                });
            });
        }

        private void CheckLateConnect()
        {
            SwitchResult late = connected && !SwitchOperations.SimulateNeverConnect
                ? SwitchOperations.FinishLateConnect((long)actionTimer.Elapsed.TotalMilliseconds) : null;
            if (late != null)
            {
                waitingLate = false; failed = false; animation.Stop(); actionTimer.Stop();
                volume = late.VolumePercent ?? volume; muted = late.Muted == true;
                passiveDetector.Sync(true);
                Program.Log("LATE CONNECT ok after " + late.Milliseconds + " ms");
                Notify("AirPods 已連回電腦", "耳機較晚連上 · " + BuildConnectDetail(late, false), OkColor, 4000);
            }
            else if (DateTime.Now >= lateUntil)
            {
                waitingLate = false; failed = true; animation.Stop(); actionTimer.Stop();
                passiveDetector.Sync(false);
                Program.Log("LATE CONNECT gave up");
                Notify("AirPods 沒有連上", "已多等 " + LateWaitSeconds + " 秒仍未連上電腦。請確認耳機已戴上，再按一次重試。", WarnColor, 8000);
            }
            else if (lateRetryCount < 2 && DateTime.Now >= nextLateRetryAt)
            {
                lateRetryCount++;
                nextLateRetryAt = DateTime.Now.AddSeconds(20);
                ThreadPool.QueueUserWorkItem(delegate { SwitchOperations.SendGentleRetry(); });
            }
        }

        private void Notify(string heading, string text, Color color, int milliseconds)
        {
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            Rectangle anchor = Visible ? Bounds : new Rectangle(area.Right - 8, area.Bottom - 8, 0, 0);
            bubble.ShowNear(anchor, heading, text, color, milliseconds);
            Program.Log("NOTICE " + heading + " | " + text);
        }

        private void UpdateTip()
        {
            string bat = batteryPercent.HasValue ? " · 電量 " + batteryPercent.Value + "%" : "";
            string state = busy ? "正在切換…（" + actionTimer.Elapsed.TotalSeconds.ToString("0") + " 秒）"
                : waitingLate ? "等待耳機連上…（最多再 " + Math.Max(0, (lateUntil - DateTime.Now).TotalSeconds).ToString("0") + " 秒）"
                : connected ? "已連線 · 音量 " + volume.ToString("0") + "%" + (earDb.HasValue ? " · 約 " + earDb.Value.ToString("0") + " dB" : "") + (muted ? " · 已靜音" : "") + bat : "電腦端未連線";
            string lockText = lockDb > 0 ? "\n固定分貝：" + lockDb + " dB" + (capOnly ? "（只壓太大聲）" : "") + "，滾輪調目標" : "";
            tip.SetToolTip(this,
                "AirPods｜" + state + lockText +
                (connected && !earDb.HasValue ? "\n（播放聲音時會顯示耳朵聽到約幾分貝）" : "") +
                "\n左鍵：連回電腦　滾輪：" + (lockDb > 0 ? "調目標分貝" : "調音量") +
                "\n中鍵／已連線雙擊：中斷連線　拖曳：移動" +
                "\n右鍵：選單　Ctrl+Alt+A 連回｜Ctrl+Alt+D 中斷");
            string trayText = "AirPods｜" + state;
            tray.Text = trayText.Length <= 63 ? trayText : trayText.Substring(0, 63);
            connectItem.Enabled = !busy;
            disconnectItem.Enabled = !busy;
            UpdateTrayIcon();
        }

        internal static string VolumeText(SwitchResult result)
        {
            string now = (result.VolumePercent ?? 0).ToString("0") + "%";
            return result.VolumeRestoredFrom.HasValue
                ? "音量已從 " + result.VolumeRestoredFrom.Value.ToString("0") + "% 調回 " + now
                : "音量 " + now;
        }

        private static string BuildConnectDetail(SwitchResult result, bool passive)
        {
            List<string> parts = new List<string>();
            parts.Add(passive ? "已自動確認有聲" : "已解除靜音");
            parts.Add(VolumeText(result));
            if (result.DefaultOutputForced) parts.Add("已切為預設播放");
            return string.Join(" · ", parts.ToArray());
        }

        private void StartAction(string action)
        {
            if (busy) return;
            clickTimer.Stop();
            busy = true; failed = false; waitingLate = false; slowNotified = false; currentAction = action;
            actionTimer.Restart(); animation.Start(); UpdateTip(); RenderLayered();
            ThreadPool.QueueUserWorkItem(delegate {
                SwitchResult result = SwitchOperations.Run(action);
                if (IsDisposed || !IsHandleCreated) return;
                BeginInvoke((Action)delegate {
                    busy = false;
                    bool canWaitLonger = !result.Success && action == "connect" && result.ReconnectRequested;
                    if (canWaitLonger)
                    {
                        waitingLate = true; failed = false;
                        lateRetryCount = 0;
                        lateUntil = DateTime.Now.AddSeconds(LateWaitSeconds);
                        nextLateRetryAt = DateTime.Now.AddSeconds(15);
                        Program.Log("CONNECT timed out, waiting up to " + LateWaitSeconds + "s in background: " + result.Message);
                        RefreshStatus();
                        return;
                    }
                    failed = !result.Success; animation.Stop(); actionTimer.Stop();
                    if (result.Success) passiveDetector.Sync(result.Connected);
                    RefreshStatus();
                    if (!result.Success) Notify("AirPods 切換失敗", result.Message, WarnColor, 6000);
                    else if (result.Connected) Notify("AirPods 已連回電腦", BuildConnectDetail(result, false), OkColor, result.VolumeRestoredFrom.HasValue ? 4000 : 2600);
                    else Notify("AirPods 已中斷電腦連線", "現在可以從 iPhone 選擇 AirPods。", InfoColor, 3000);
                });
            });
        }
    }
}
