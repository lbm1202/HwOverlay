// HwOverlay: always-on-top, click-through CPU/GPU stats overlay pinned to the top-right corner of the
// primary screen (lbm-mini). Values come from HWiNFO's shared memory (HWiNFO must be running with
// "Shared Memory Support" on). Readings are matched by HWiNFO's original English labels, so the
// Korean UI language and reading reorders don't matter.
// It follows HWiNFO: hidden while HWiNFO isn't running, shown within ~2 s of HWiNFO starting, and hidden
// as soon as HWiNFO exits (the process keeps idling with a trimmed working set).
// Alt+R shows/hides it. The tray icon has the same toggle, an autostart switch and exit.
// Build: build.cmd (.NET Framework 4.x csc, so C# 5 syntax only).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("HwOverlay")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]

namespace HwOverlay
{
    static class Program
    {
        internal const string WindowTitle = "HwOverlay.lbm";
        internal static readonly string AppDir = Path.GetDirectoryName(Application.ExecutablePath);

        [STAThread]
        static void Main(string[] args)
        {
            Native.EnablePerMonitorDpi();
            bool quit = args.Length > 0 && string.Equals(args[0], "--quit", StringComparison.OrdinalIgnoreCase);
            bool first;
            using (var mutex = new Mutex(true, "Local\\HwOverlay.lbm", out first))
            {
                if (!first)
                {
                    if (quit)
                    {
                        IntPtr h = Native.FindWindow(null, WindowTitle);
                        if (h != IntPtr.Zero) Native.PostMessage(h, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    }
                    return;
                }
                if (quit) return;
                Application.EnableVisualStyles();
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += (s, e) => Log.Write("UI exception: " + e.Exception);
                AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Write("Fatal: " + e.ExceptionObject);
                using (var app = new OverlayApp()) Application.Run(app);
            }
        }
    }

    sealed class OverlayApp : ApplicationContext
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "HwOverlay";

        readonly HwinfoReader reader = new HwinfoReader();
        readonly OverlayWindow window = new OverlayWindow();
        readonly NotifyIcon tray = new NotifyIcon();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly MenuItem miShow, miAutostart;
        readonly string hiddenFlag = Path.Combine(Program.AppDir, "HwOverlay.hidden");
        readonly IntPtr iconHandle;
        bool wanted;    // the user's Alt+R choice (persisted in HwOverlay.hidden)
        bool visible;   // on screen: wanted and HWiNFO running, or the short "HWiNFO 꺼져 있음" notice
        bool hotkeyOk, hotkeyWarned;
        DateTime noticeUntil = DateTime.MinValue;
        string trayText;
        int ticks;

        public OverlayApp()
        {
            wanted = !File.Exists(hiddenFlag);
            window.HotkeyPressed += Toggle;
            window.CloseRequested += ExitThread;
            window.DisplayChanged += delegate { if (visible) window.Render(reader); };

            miShow = new MenuItem("오버레이 표시\tAlt+R", delegate { Toggle(); });
            miAutostart = new MenuItem("Windows 시작 시 실행", delegate { SetAutostart(!miAutostart.Checked); });
            var menu = new ContextMenu(new[] { miShow, miAutostart, new MenuItem("-"), new MenuItem("종료", delegate { ExitThread(); }) });
            menu.Popup += delegate { miShow.Checked = wanted; miAutostart.Checked = AutostartEnabled(); };
            tray.ContextMenu = menu;
            tray.Icon = MakeTrayIcon(out iconHandle);
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) Toggle(); };
            tray.Visible = true;

            RegisterHotkey();
            timer.Interval = 500;
            timer.Tick += OnTick;
            timer.Start();
            Refresh();
        }

        void OnTick(object sender, EventArgs e)
        {
            ticks++;
            if (!hotkeyOk && ticks % 10 == 0) RegisterHotkey();
            Refresh();
            if (visible && ticks % 4 == 0) window.KeepOnTop();
        }

        // The overlay follows HWiNFO: it appears once HWiNFO is running and disappears when HWiNFO exits.
        // HWiNFO is only polled while the user wants the overlay.
        void Refresh()
        {
            bool notice = DateTime.UtcNow < noticeUntil;
            bool changed = (wanted || notice) && reader.Update();
            bool running = reader.State != HwState.Waiting;
            if ((wanted && running) || notice)
            {
                if (changed || !visible || window.ScreenChanged()) window.Render(reader);
                if (!visible)
                {
                    window.ShowNoActivate();
                    visible = true;
                }
            }
            else if (visible)
            {
                window.Hide();
                visible = false;
                Native.TrimWorkingSet();
            }
            SetTrayText(running);
        }

        void Toggle()
        {
            wanted = !wanted;
            noticeUntil = DateTime.MinValue;
            if (!wanted) reader.Release();   // don't keep HWiNFO's shared memory open while hidden
            Refresh();
            if (wanted && reader.State == HwState.Waiting)
            {
                noticeUntil = DateTime.UtcNow.AddSeconds(3);   // tell the user why nothing appears
                Refresh();
            }
            try
            {
                if (wanted) File.Delete(hiddenFlag); else File.WriteAllText(hiddenFlag, "");
            }
            catch (Exception ex) { Log.Write("state file: " + ex.Message); }
        }

        void SetTrayText(bool running)
        {
            string text = !hotkeyOk ? "HwOverlay: Alt+R 사용 불가 (아이콘 클릭으로 전환)"
                        : !wanted ? "HwOverlay: 숨김 (Alt+R로 표시)"
                        : running ? "HwOverlay: Alt+R로 숨기기"
                        : "HwOverlay: HWiNFO 꺼짐 (켜지면 자동 표시)";
            if (text == trayText) return;
            trayText = text;
            tray.Text = text;
        }

        void RegisterHotkey()
        {
            hotkeyOk = window.RegisterHotkey();
            if (!hotkeyOk)
            {
                Log.Write("Alt+R RegisterHotKey failed (error " + Marshal.GetLastWin32Error() + "), retrying");
                if (!hotkeyWarned)
                {
                    hotkeyWarned = true;
                    tray.ShowBalloonTip(6000, "HwOverlay",
                        "Alt+R을 다른 프로그램이 쓰고 있어요. 트레이 아이콘을 클릭해서 켜고 끌 수 있고, 단축키는 계속 다시 시도해요.",
                        ToolTipIcon.Warning);
                }
            }
            else if (hotkeyWarned) Log.Write("Alt+R registered");
            trayText = null;   // refreshed on the next tick
        }

        static bool AutostartEnabled()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                return k != null && k.GetValue(RunName) != null;
        }

        static void SetAutostart(bool on)
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (on) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\"");
                    else k.DeleteValue(RunName, false);
                }
            }
            catch (Exception ex) { Log.Write("autostart: " + ex.Message); }
        }

        static Icon MakeTrayIcon(out IntPtr handle)
        {
            using (var bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (var path = Gfx.RoundedRect(new RectangleF(1, 1, 30, 30), 7))
                    using (var bg = new SolidBrush(Color.FromArgb(255, 30, 30, 32)))
                        g.FillPath(bg, path);
                    g.FillRectangle(Theme.CpuBrush, 7, 9, 18, 5);
                    g.FillRectangle(Theme.GpuBrush, 7, 18, 12, 5);
                }
                handle = bmp.GetHicon();
                return Icon.FromHandle(handle);
            }
        }

        protected override void ExitThreadCore()
        {
            timer.Stop();
            tray.Visible = false;
            base.ExitThreadCore();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                timer.Dispose();
                tray.Dispose();
                window.Dispose();
                reader.Dispose();
                if (iconHandle != IntPtr.Zero) Native.DestroyIcon(iconHandle);
            }
            base.Dispose(disposing);
        }
    }

    // Layered, click-through, no-activate tool window drawn with per-pixel alpha (UpdateLayeredWindow).
    sealed class OverlayWindow : NativeWindow, IDisposable
    {
        const int HotkeyId = 0x4857;
        const float BaseEmPx = 14f;   // value font size at 100 % scaling; everything else scales from it
        static readonly string[] RowLabels = { "CPU", "GPU" };
        static readonly string[] Units = { "%", "°C", "MHz", "V", "W" };
        static readonly string[] Widest = { "100", "100.0", "0000", "0.000", "000.0" };  // fixed column widths: no jitter
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static readonly StringFormat Typo = StringFormat.GenericTypographic;
        static readonly Graphics Meter = CreateMeter();
        static float shadowPx = 1f;

        public event Action HotkeyPressed, CloseRequested, DisplayChanged;

        Native.RECT monitor;
        uint dpi;
        Font valueFont, unitFont, msgFont;
        float labelW;
        readonly float[] valueW = new float[5], unitW = new float[5];

        public OverlayWindow()
        {
            var cp = new CreateParams();
            cp.Caption = Program.WindowTitle;
            cp.Style = Native.WS_POPUP;
            cp.ExStyle = Native.WS_EX_LAYERED | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW
                       | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST;
            CreateHandle(cp);
        }

        public bool RegisterHotkey()
        {
            return Native.RegisterHotKey(Handle, HotkeyId, Native.MOD_ALT | Native.MOD_NOREPEAT, (uint)Keys.R);
        }

        public void ShowNoActivate()
        {
            Native.ShowWindow(Handle, Native.SW_SHOWNOACTIVATE);
            KeepOnTop();
        }

        public void Hide() { Native.ShowWindow(Handle, Native.SW_HIDE); }

        public void KeepOnTop()
        {
            Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
        }

        // Resolution, primary-monitor or scaling change since the last render.
        public bool ScreenChanged()
        {
            Native.RECT r;
            uint d;
            Native.GetPrimaryMonitor(out r, out d);
            return d != dpi || r.Left != monitor.Left || r.Top != monitor.Top || r.Right != monitor.Right || r.Bottom != monitor.Bottom;
        }

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case Native.WM_HOTKEY:
                    if (m.WParam.ToInt32() == HotkeyId && HotkeyPressed != null) HotkeyPressed();
                    return;
                case Native.WM_MOUSEACTIVATE:
                    m.Result = new IntPtr(Native.MA_NOACTIVATE);
                    return;
                case Native.WM_DISPLAYCHANGE:
                case Native.WM_DPICHANGED:
                    if (DisplayChanged != null) DisplayChanged();
                    return;
                case Native.WM_CLOSE:
                    if (CloseRequested != null) CloseRequested();
                    return;
            }
            base.WndProc(ref m);
        }

        // Re-reads the primary monitor every time, so resolution and scaling changes are picked up here.
        public void Render(HwinfoReader reader)
        {
            Native.RECT mon;
            uint d;
            Native.GetPrimaryMonitor(out mon, out d);
            monitor = mon;
            using (Bitmap bmp = Compose(reader.State, reader.Values, d))
            {
                int margin = (int)Math.Round(8f * d / 96f);
                Present(bmp, mon.Right - bmp.Width - margin, mon.Top + margin);
            }
        }

        // Draws the overlay for the given effective DPI (96 = 100 %).
        internal Bitmap Compose(HwState state, double[] values, uint d)
        {
            if (valueFont == null || d != dpi) BuildFonts(d);
            dpi = d;
            string msg = StatusMessage(state);
            float em = valueFont.Size;
            float padX = Snap(0.7f * em), padY = Snap(0.3f * em), lineH = Snap(1.42f * em);
            float labelGap = 0.6f * em, unitGap = 0.16f * em, fieldGap = 0.9f * em;
            int w, h;
            if (msg == null)
            {
                float content = labelW + labelGap + 4 * fieldGap;
                for (int i = 0; i < 5; i++) content += valueW[i] + unitGap + unitW[i];
                w = (int)Math.Ceiling(2 * padX + content);
                h = (int)Math.Ceiling(2 * padY + 2 * lineH);
            }
            else
            {
                w = (int)Math.Ceiling(2 * padX + Measure(msg, msgFont));
                h = (int)Math.Ceiling(2 * padY + lineH);
            }

            var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);
                using (var path = Gfx.RoundedRect(new RectangleF(0.5f, 0.5f, w - 1f, h - 1f), 0.35f * em))
                {
                    g.FillPath(Theme.BackgroundBrush, path);
                    g.DrawPath(Theme.BorderPen, path);
                }
                if (msg != null)
                {
                    DrawAt(g, msg, msgFont, Theme.MessageBrush, padX, padY + Baseline(lineH, msgFont));
                }
                else
                {
                    for (int row = 0; row < 2; row++)
                    {
                        float baseline = padY + row * lineH + Baseline(lineH, valueFont);
                        float x = padX;
                        DrawAt(g, RowLabels[row], valueFont, row == 0 ? Theme.CpuBrush : Theme.GpuBrush, x, baseline);
                        x += labelW + labelGap;
                        for (int i = 0; i < 5; i++)
                        {
                            double v = values[row * 5 + i];
                            string t = Format(i, v);
                            Brush br = i == 1 ? Theme.TempBrush(row, v) : Theme.ValueBrush;
                            DrawAt(g, t, valueFont, br, x + valueW[i] - Measure(t, valueFont), baseline);
                            DrawAt(g, Units[i], unitFont, Theme.UnitBrush, x + valueW[i] + unitGap, baseline);
                            x += valueW[i] + unitGap + unitW[i] + fieldGap;
                        }
                    }
                }
            }
            return bmp;
        }

        static string StatusMessage(HwState s)
        {
            switch (s)
            {
                case HwState.Waiting: return "HWiNFO 꺼져 있음";
                case HwState.Disabled: return "HWiNFO 공유 메모리 꺼짐";
                case HwState.Stale: return "HWiNFO 응답 없음";
                default: return null;
            }
        }

        static string Format(int field, double v)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return "–";
            switch (field)
            {
                case 1: return v.ToString("0.0", Inv);     // temperature
                case 3: return v.ToString("0.000", Inv);   // voltage
                case 4: return v.ToString("0.0", Inv);     // power
                default: return Math.Round(v).ToString("0", Inv);
            }
        }

        void BuildFonts(uint d)
        {
            DisposeFonts();
            float em = BaseEmPx * d / 96f;
            shadowPx = Math.Max(1f, (float)Math.Round(d / 96f));
            valueFont = new Font("Segoe UI", em, FontStyle.Bold, GraphicsUnit.Pixel);
            unitFont = new Font("Segoe UI Semibold", em * 0.72f, FontStyle.Regular, GraphicsUnit.Pixel);
            msgFont = new Font("Malgun Gothic", em * 0.86f, FontStyle.Bold, GraphicsUnit.Pixel);
            labelW = Math.Max(Measure("CPU", valueFont), Measure("GPU", valueFont));
            for (int i = 0; i < 5; i++)
            {
                valueW[i] = Measure(Widest[i], valueFont);
                unitW[i] = Measure(Units[i], unitFont);
            }
        }

        void DisposeFonts()
        {
            if (valueFont != null) valueFont.Dispose();
            if (unitFont != null) unitFont.Dispose();
            if (msgFont != null) msgFont.Dispose();
            valueFont = unitFont = msgFont = null;
        }

        static Graphics CreateMeter()
        {
            var g = Graphics.FromImage(new Bitmap(1, 1));
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            return g;
        }

        static float Measure(string s, Font f) { return Meter.MeasureString(s, f, PointF.Empty, Typo).Width; }

        static float Snap(float v) { return (float)Math.Round(v); }

        // Baseline offset inside a line so the cap height (~0.7 em) sits in the middle.
        static float Baseline(float lineH, Font f) { return lineH / 2f + 0.35f * f.Size; }

        static void DrawAt(Graphics g, string s, Font f, Brush b, float x, float baseline)
        {
            FontFamily ff = f.FontFamily;
            float y = baseline - f.Size * ff.GetCellAscent(f.Style) / ff.GetEmHeight(f.Style);
            g.DrawString(s, f, Theme.ShadowBrush, x + shadowPx, y + shadowPx, Typo);
            g.DrawString(s, f, b, x, y, Typo);
        }

        void Present(Bitmap bmp, int x, int y)
        {
            IntPtr screenDc = Native.GetDC(IntPtr.Zero);
            IntPtr memDc = Native.CreateCompatibleDC(screenDc);
            IntPtr hBmp = bmp.GetHbitmap(Color.FromArgb(0));
            IntPtr old = Native.SelectObject(memDc, hBmp);
            try
            {
                var size = new Native.SIZE(bmp.Width, bmp.Height);
                var src = new Native.POINT(0, 0);
                var dst = new Native.POINT(x, y);
                var blend = new Native.BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
                if (!Native.UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, Native.ULW_ALPHA))
                    Log.Write("UpdateLayeredWindow failed: " + Marshal.GetLastWin32Error());
            }
            finally
            {
                Native.SelectObject(memDc, old);
                Native.DeleteObject(hBmp);
                Native.DeleteDC(memDc);
                Native.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero)
            {
                Native.UnregisterHotKey(Handle, HotkeyId);
                DestroyHandle();
            }
            DisposeFonts();
        }
    }

    enum HwState { Waiting, Disabled, Stale, Ok }

    // Reads HWiNFO's shared memory (HWiNFO_SENSORS_SHARED_MEM2, packed layout):
    // header 0 signature, 12 poll time (int64 s), 20/24/28 sensor offset/size/count,
    // 32/36/40 reading offset/size/count, 44 polling period (ms).
    // sensor +8 original name; reading +4 sensor index, +12 original label, +284 value (double).
    sealed class HwinfoReader : IDisposable
    {
        const string MapName = "Global\\HWiNFO_SENS_SM2";
        const uint LiveSignature = 0x53695748; // "HWiS"; "DEAD" when shared memory is switched off
        const int Fields = 5;                   // usage, temperature, clock, voltage, power
        const int CpuClock = 2;

        // Candidate labels per field, best first. Row 0 = CPU, row 1 = GPU.
        static readonly string[][] CpuLabels =
        {
            new[] { "Total CPU Usage" },
            new[] { "CPU (Tctl/Tdie)", "CPU (Tdie)", "CPU Package", "CPU (Tctl)" },
            null, // clock: busiest thread's effective clock (falls back to the highest "Core N Clock")
            new[] { "CPU VDDCR_VDD Voltage (SVI3 TFN)", "CPU Core Voltage (SVI2 TFN)", "Vcore", "CPU Core Voltage", "CPU DLVRin Vcore" },
            new[] { "CPU Package Power", "CPU PPT" },
        };
        static readonly string[][] GpuLabels =
        {
            new[] { "GPU Core Load", "GPU Utilization" },
            new[] { "GPU Temperature" },
            new[] { "GPU Clock" },
            new[] { "GPU Core Voltage" },
            new[] { "GPU Power" },
        };
        static readonly string[] FieldNames = { "usage", "temp", "clock", "voltage", "power" };
        // Effective clock = real average including sleep, so it shows how hard the CPU is working;
        // "Core N Clock" is only the clock a core runs at when awake (sits at ~4980 MHz at idle).
        // AMD: "Core 0 T0 Effective Clock"; Intel hybrid: "P-core 0 Effective Clock" (" T0" with Hyper-Threading).
        static readonly Regex EffectiveClockLabel = new Regex(@"^(?:[PE]-core|Core) \d+(?: T\d+)? Effective Clock$", RegexOptions.CultureInvariant);
        static readonly Regex CoreClockLabel = new Regex(@"^(?:[PE]-core|Core) \d+ Clock\b", RegexOptions.CultureInvariant);

        public readonly double[] Values = new double[2 * Fields];
        public HwState State = HwState.Waiting;

        struct Slot { public long Pos; public uint Sensor; public string Label; }

        readonly List<Slot>[] slots = new List<Slot>[2 * Fields];
        readonly byte[] strBuf = new byte[128];
        MemoryMappedFile mmf;
        MemoryMappedViewAccessor view;
        IntPtr hwinfoProcess;   // SYNCHRONIZE handle: signalled the moment HWiNFO exits
        int hwinfoPid, livePid; // livePid: the HWiNFO instance that has already published live data
        uint offS, sizeS, numS, offR, sizeR, numR;
        bool resolved;
        long lastPoll = long.MinValue;
        DateTime lastPollSeen, nextOpen = DateTime.MinValue;

        public HwinfoReader()
        {
            for (int i = 0; i < slots.Length; i++)
            {
                slots[i] = new List<Slot>();
                Values[i] = double.NaN;
            }
        }

        // True when what the overlay should show changed (a new HWiNFO sample or a new state).
        public bool Update()
        {
            HwState before = State;
            bool fresh;
            try { fresh = Poll(); }
            catch (Exception ex)
            {
                Log.Write("HWiNFO read error: " + ex.Message);
                Close();
                State = HwState.Waiting;
                nextOpen = DateTime.UtcNow.AddSeconds(2);
                fresh = false;
            }
            if (State != before) Log.Write("HWiNFO state " + before + " -> " + State);
            return fresh || State != before;
        }

        bool Poll()
        {
            DateTime now = DateTime.UtcNow;
            if (view == null)
            {
                if (now < nextOpen) return false;
                if (!Open())
                {
                    nextOpen = now.AddSeconds(2);
                    State = HwState.Waiting;
                    return false;
                }
                // After a stall, wait for HWiNFO to post a new sample before trusting the data again.
                lastPoll = State == HwState.Stale ? view.ReadInt64(12) : long.MinValue;
                lastPollSeen = now;
            }
            if (hwinfoProcess != IntPtr.Zero && Native.WaitForSingleObject(hwinfoProcess, 0) == 0)
            {
                Close();   // HWiNFO exited: release its mapping so the next HWiNFO starts clean
                State = HwState.Waiting;
                nextOpen = now.AddSeconds(2);
                return false;
            }
            if (view.ReadUInt32(0) != LiveSignature)
            {
                // A starting HWiNFO may not have marked the memory live yet: only report "off" for an
                // instance that was live before (e.g. shared memory switched off or timed out).
                bool wasLive = hwinfoPid != 0 && hwinfoPid == livePid;
                Close();
                State = wasLive ? HwState.Disabled : HwState.Waiting;
                nextOpen = now.AddSeconds(wasLive ? 5 : 2);
                return false;
            }
            livePid = hwinfoPid;
            // The poll time only has 1 s resolution, so it is used for stall detection; new samples are
            // detected by comparing values (two 1 s polls can land in the same second).
            long poll = view.ReadInt64(12);
            if (poll != lastPoll)
            {
                lastPoll = poll;
                lastPollSeen = now;
            }
            else
            {
                // HWiNFO hung or exited while we still hold the old mapping: drop it and reopen.
                double limit = Math.Max(10.0, view.ReadUInt32(44) * 5 / 1000.0);
                if ((now - lastPollSeen).TotalSeconds > limit)
                {
                    Close();
                    State = HwState.Stale;
                    nextOpen = now.AddSeconds(2);
                    return false;
                }
                if (State == HwState.Stale) return false;   // reopened after a stall: wait for a fresh sample
            }
            if (!resolved || HeaderChanged() || !SlotsValid()) Resolve();
            bool changed = false, any = false;
            for (int i = 0; i < Values.Length; i++)
            {
                double v = Read(slots[i], i == CpuClock);
                if (!v.Equals(Values[i])) { Values[i] = v; changed = true; }
                any |= slots[i].Count > 0;
            }
            if (!any)
            {
                State = HwState.Waiting;   // HWiNFO just started and hasn't published its sensors yet
                return false;
            }
            State = HwState.Ok;
            return changed;
        }

        // Called when the user hides the overlay.
        public void Release()
        {
            Close();
            State = HwState.Waiting;
            nextOpen = DateTime.MinValue;
        }

        bool Open()
        {
            try
            {
                mmf = MemoryMappedFile.OpenExisting(MapName, MemoryMappedFileRights.Read);
                view = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
                resolved = false;
            }
            catch (FileNotFoundException) { Close(); return false; }
            catch (UnauthorizedAccessException ex) { Log.Write("HWiNFO shared memory: " + ex.Message); Close(); return false; }
            // The mapping can outlive HWiNFO while another reader holds it, so also require the process.
            if (!FindHwinfo(out hwinfoProcess, out hwinfoPid)) { Close(); return false; }
            return true;
        }

        // False when no HWiNFO process exists. The handle stays zero if HWiNFO (elevated) can't be opened;
        // exit is then caught by the stall timeout instead.
        static bool FindHwinfo(out IntPtr handle, out int pid)
        {
            handle = IntPtr.Zero;
            pid = 0;
            bool found = false;
            foreach (string name in new[] { "HWiNFO64", "HWiNFO32", "HWiNFO_ARM64" })
            {
                Process[] procs = Process.GetProcessesByName(name);
                foreach (Process p in procs)
                {
                    if (!found) pid = p.Id;
                    found = true;
                    if (handle == IntPtr.Zero) handle = Native.OpenProcess(Native.SYNCHRONIZE, false, (uint)p.Id);
                    p.Dispose();
                }
            }
            if (found && handle == IntPtr.Zero)
                Log.Write("HWiNFO process handle unavailable (error " + Marshal.GetLastWin32Error() + "); exit detection uses the stall timeout");
            return found;
        }

        void Close()
        {
            if (view != null) { view.Dispose(); view = null; }
            if (mmf != null) { mmf.Dispose(); mmf = null; }
            if (hwinfoProcess != IntPtr.Zero) { Native.CloseHandle(hwinfoProcess); hwinfoProcess = IntPtr.Zero; }
            resolved = false;
        }

        public void Dispose() { Close(); }

        bool HeaderChanged()
        {
            return view.ReadUInt32(20) != offS || view.ReadUInt32(24) != sizeS || view.ReadUInt32(28) != numS
                || view.ReadUInt32(32) != offR || view.ReadUInt32(36) != sizeR || view.ReadUInt32(40) != numR;
        }

        // HWiNFO inserts readings while running (new drives, PresentMon...), which shifts positions.
        bool SlotsValid()
        {
            foreach (var list in slots)
                foreach (var s in list)
                    if (view.ReadUInt32(s.Pos + 4) != s.Sensor || ReadString(s.Pos + 12) != s.Label) return false;
            return true;
        }

        void Resolve()
        {
            offS = view.ReadUInt32(20); sizeS = view.ReadUInt32(24); numS = view.ReadUInt32(28);
            offR = view.ReadUInt32(32); sizeR = view.ReadUInt32(36); numR = view.ReadUInt32(40);
            if (offS + (long)sizeS * numS > view.Capacity || offR + (long)sizeR * numR > view.Capacity)
                throw new InvalidDataException("HWiNFO layout is larger than the mapped view");

            var names = new string[numS];
            for (uint i = 0; i < numS; i++) names[i] = ReadString(offS + (long)i * sizeS + 8);
            int gpu = -1;
            for (int i = 0; i < names.Length && gpu < 0; i++) if (names[i].StartsWith("dGPU", StringComparison.Ordinal)) gpu = i;
            for (int i = 0; i < names.Length && gpu < 0; i++) if (names[i].StartsWith("GPU [", StringComparison.Ordinal)) gpu = i;

            var coreClocks = new List<Slot>();
            var rank = new int[slots.Length];
            for (int i = 0; i < slots.Length; i++) { slots[i].Clear(); rank[i] = int.MaxValue; }
            for (uint r = 0; r < numR; r++)
            {
                long pos = offR + (long)r * sizeR;
                uint sensor = view.ReadUInt32(pos + 4);
                if (sensor >= numS) continue;
                var slot = new Slot { Pos = pos, Sensor = sensor, Label = ReadString(pos + 12) };
                string name = names[sensor];
                if (sensor == gpu)
                {
                    for (int f = 0; f < Fields; f++) Offer(Fields + f, GpuLabels[f], slot, rank);
                    continue;
                }
                if (name.StartsWith("dGPU", StringComparison.Ordinal) || name.StartsWith("iGPU", StringComparison.Ordinal)
                    || name.StartsWith("GPU [", StringComparison.Ordinal)) continue;
                bool cpuSensor = name.StartsWith("CPU [", StringComparison.Ordinal);
                if (cpuSensor && EffectiveClockLabel.IsMatch(slot.Label)) slots[CpuClock].Add(slot);
                else if (cpuSensor && CoreClockLabel.IsMatch(slot.Label)) coreClocks.Add(slot);
                for (int f = 0; f < Fields; f++)
                    if (CpuLabels[f] != null && (cpuSensor || f == 3)) Offer(f, CpuLabels[f], slot, rank); // board "Vcore" is a fallback
            }
            if (slots[CpuClock].Count == 0) slots[CpuClock].AddRange(coreClocks);
            resolved = true;

            var sb = new StringBuilder("Resolved readings (" + numR + "):");
            for (int i = 0; i < slots.Length; i++)
            {
                sb.Append(i < Fields ? " CPU " : " GPU ").Append(FieldNames[i % Fields]).Append('=');
                sb.Append(slots[i].Count == 0 ? "MISSING" : slots[i].Count > 1 ? "max of " + slots[i].Count : slots[i][0].Label).Append(';');
            }
            Log.Write(sb.ToString());
        }

        void Offer(int index, string[] candidates, Slot slot, int[] rank)
        {
            int k = Array.IndexOf(candidates, slot.Label);
            if (k < 0 || k >= rank[index]) return;
            rank[index] = k;
            slots[index].Clear();
            slots[index].Add(slot);
        }

        double Read(List<Slot> list, bool max)
        {
            double v = double.NaN;
            foreach (var s in list)
            {
                double x = view.ReadDouble(s.Pos + 284);
                if (double.IsNaN(v) || (max && x > v)) v = x;
                if (!max) break;
            }
            return v;
        }

        string ReadString(long pos)
        {
            view.ReadArray(pos, strBuf, 0, strBuf.Length);
            int n = Array.IndexOf(strBuf, (byte)0);
            if (n < 0) n = strBuf.Length;
            return Encoding.Default.GetString(strBuf, 0, n);
        }
    }

    static class Theme
    {
        public static readonly SolidBrush BackgroundBrush = new SolidBrush(Color.FromArgb(110, 14, 14, 16));   // ~43 % opaque
        public static readonly Pen BorderPen = new Pen(Color.FromArgb(30, 255, 255, 255), 1f);
        public static readonly SolidBrush ShadowBrush = new SolidBrush(Color.FromArgb(170, 0, 0, 0));   // keeps text readable on bright windows
        public static readonly SolidBrush CpuBrush = new SolidBrush(Color.FromArgb(255, 255, 122, 69));
        public static readonly SolidBrush GpuBrush = new SolidBrush(Color.FromArgb(255, 118, 185, 0));
        public static readonly SolidBrush ValueBrush = new SolidBrush(Color.White);
        public static readonly SolidBrush UnitBrush = new SolidBrush(Color.FromArgb(255, 195, 200, 208));
        public static readonly SolidBrush MessageBrush = new SolidBrush(Color.FromArgb(255, 215, 215, 215));
        static readonly SolidBrush WarmBrush = new SolidBrush(Color.FromArgb(255, 255, 204, 77));
        static readonly SolidBrush HotBrush = new SolidBrush(Color.FromArgb(255, 255, 92, 92));

        // CPU Tctl 85 / 92 °C (the cooler curve reaches 100 % at 92); GPU 80 / 87 °C (its curve tops out at 88).
        public static Brush TempBrush(int row, double t)
        {
            if (double.IsNaN(t)) return ValueBrush;
            double warm = row == 0 ? 85 : 80, hot = row == 0 ? 92 : 87;
            return t >= hot ? HotBrush : t >= warm ? WarmBrush : (Brush)ValueBrush;
        }
    }

    static class Gfx
    {
        public static GraphicsPath RoundedRect(RectangleF r, float radius)
        {
            float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            var p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    static class Log
    {
        static readonly string FilePath = Path.Combine(Program.AppDir, "HwOverlay.log");
        static string last;
        static DateTime lastAt;

        // Errors and state changes only; repeats of the same line are suppressed for 10 minutes.
        public static void Write(string msg)
        {
            try
            {
                if (msg == last && (DateTime.Now - lastAt).TotalMinutes < 10) return;
                last = msg;
                lastAt = DateTime.Now;
                var fi = new FileInfo(FilePath);
                if (fi.Exists && fi.Length > 256 * 1024) fi.Delete();
                File.AppendAllText(FilePath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + msg + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }
    }

    static class Native
    {
        public const int WS_POPUP = unchecked((int)0x80000000);
        public const int WS_EX_LAYERED = 0x80000, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80,
                         WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOPMOST = 0x8;
        public const int WM_CLOSE = 0x10, WM_MOUSEACTIVATE = 0x21, WM_DISPLAYCHANGE = 0x7E, WM_HOTKEY = 0x312,
                         WM_DPICHANGED = 0x2E0, MA_NOACTIVATE = 3;
        public const uint MOD_ALT = 1, MOD_NOREPEAT = 0x4000;
        public const int SW_HIDE = 0, SW_SHOWNOACTIVATE = 4, ULW_ALPHA = 2;
        public const uint SWP_NOSIZE = 1, SWP_NOMOVE = 2, SWP_NOACTIVATE = 0x10, SWP_NOOWNERZORDER = 0x200;
        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }
        [StructLayout(LayoutKind.Sequential)]
        public struct SIZE { public int CX, CY; public SIZE(int cx, int cy) { CX = cx; CY = cy; } }
        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        public struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

        [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("shcore.dll")] static extern int SetProcessDpiAwareness(int value);
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
        [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO mi);
        [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
        [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr hMonitor, int type, out uint dpiX, out uint dpiY);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int cmd);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hWnd, IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
            IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr hIcon);
        public const uint SYNCHRONIZE = 0x00100000;
        [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll")] public static extern uint WaitForSingleObject(IntPtr handle, uint ms);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);

        // While hidden the process only idles, so hand its pages back to Windows.
        public static void TrimWorkingSet()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
        }

        public static void EnablePerMonitorDpi()
        {
            try { if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return; } catch (EntryPointNotFoundException) { }
            try { if (SetProcessDpiAwareness(2) == 0) return; } catch (Exception) { }
            SetProcessDPIAware();
        }

        // Physical-pixel bounds and effective DPI of the primary monitor (always contains 0,0).
        public static void GetPrimaryMonitor(out RECT rect, out uint dpi)
        {
            IntPtr mon = MonitorFromPoint(new POINT(0, 0), 1 /* MONITOR_DEFAULTTOPRIMARY */);
            var mi = new MONITORINFO();
            mi.cbSize = Marshal.SizeOf(typeof(MONITORINFO));
            if (!GetMonitorInfo(mon, ref mi))
            {
                mi.rcMonitor.Right = GetSystemMetrics(0);
                mi.rcMonitor.Bottom = GetSystemMetrics(1);
            }
            rect = mi.rcMonitor;
            uint dx, dy;
            dpi = GetDpiForMonitor(mon, 0 /* MDT_EFFECTIVE_DPI */, out dx, out dy) == 0 && dx > 0 ? dx : 96;
        }
    }
}
