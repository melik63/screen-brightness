// Global hotkeys -> monitor brightness over DDC/CI (dxva2), with an on-screen indicator, a tray icon and a slider panel.
// Ctrl+Alt+Shift+F11 = down, Ctrl+Alt+Shift+F12 = up. Optional argument: step in percent (default 5).
// Brightness is set to 100% on start and on exit.
// "Together" on: all monitors share one level. Off: sliders are independent, hotkeys shift every monitor by the step.
// Starting a second copy opens the panel of the running one.
// Build: see README.md (build.ps1)
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

static class Native
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct PhysicalMonitor { public IntPtr Handle; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description; }
    [StructLayout(LayoutKind.Sequential)]
    public struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct MonitorInfoEx { public int Size; public Rect Monitor, Work; public uint Flags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key;
    }
    public delegate bool MonitorEnumProc(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);

    [DllImport("user32", SetLastError = true)] public static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint vk);
    [DllImport("user32")] public static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    [DllImport("user32")] public static extern bool SetProcessDPIAware();
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern bool EnumDisplayDevices(string device, uint index, ref DisplayDevice result, uint flags);
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string className, string title);
    [DllImport("user32")] public static extern bool PostMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32")] public static extern bool AllowSetForegroundWindow(int processId);
    [DllImport("user32")] public static extern bool DestroyIcon(IntPtr icon);
    [DllImport("dwmapi")] public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("user32")] public static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
    [DllImport("dxva2")] public static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr monitor, out uint count);
    [DllImport("dxva2", CharSet = CharSet.Unicode)] public static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr monitor, uint count, [Out] PhysicalMonitor[] monitors);
    [DllImport("dxva2")] public static extern bool DestroyPhysicalMonitor(IntPtr handle);
    [DllImport("dxva2", SetLastError = true)] public static extern bool GetMonitorBrightness(IntPtr handle, out uint min, out uint current, out uint max);
    [DllImport("dxva2", SetLastError = true)] public static extern bool SetMonitorBrightness(IntPtr handle, uint value);
}

// Errors only.
static class Logger
{
    static readonly string LogPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "screen-brightness.log");

    public static void Write(string text)
    {
        try
        {
            if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 100000) File.Delete(LogPath);
            File.AppendAllText(LogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + text + Environment.NewLine);
        }
        catch (Exception) { }
    }
}

class MonitorState
{
    public string Key, Name;
    public int Percent;
}

static class MonitorNames
{
    // "\\?\DISPLAY#HPN366F#4&b611704&0&UID41011#{guid}" -> model name from EDID.
    public static string Read(string device)
    {
        try
        {
            var info = new Native.DisplayDevice { Size = Marshal.SizeOf(typeof(Native.DisplayDevice)) };
            if (!Native.EnumDisplayDevices(device, 0, ref info, 1)) return "Монитор";
            var parts = info.Id.Split('#');
            if (parts.Length < 3) return "Монитор";
            string path = @"SYSTEM\CurrentControlSet\Enum\DISPLAY\" + parts[1] + "\\" + parts[2] + @"\Device Parameters";
            using (var key = Registry.LocalMachine.OpenSubKey(path))
            {
                var edid = key == null ? null : key.GetValue("EDID") as byte[];
                for (int i = 54; edid != null && i + 18 <= 126; i += 18)
                    if (edid[i] == 0 && edid[i + 1] == 0 && edid[i + 3] == 0xFC)
                        return Encoding.ASCII.GetString(edid, i + 5, 13).Split('\n')[0].Trim();
            }
        }
        catch (Exception e) { Logger.Write("Monitor name: " + e.Message); }
        return "Монитор";
    }
}

// Owns all DDC/CI traffic on one background thread.
class BrightnessWorker
{
    const int BurstIdleMs = 1500, StartAttempts = 15, StartRetryMs = 2000;

    class Target { public IntPtr Handle; public string Key, Name; public int X, Min, Max, Level, Percent; }

    readonly AutoResetEvent wake = new AutoResetEvent(false);
    readonly object gate = new object();
    readonly int step;
    readonly Action<List<MonitorState>, bool> report; // states, show indicator
    readonly Thread thread;
    Dictionary<string, int> pendingLevels = new Dictionary<string, int>();
    int pendingSteps;
    volatile bool stopping;

    public volatile bool Together = true;

    public BrightnessWorker(int stepPercent, Action<List<MonitorState>, bool> onReport)
    {
        step = stepPercent;
        report = onReport;
        thread = new Thread(Run) { IsBackground = true };
    }

    public void Start() { thread.Start(); }
    public void Step(int direction) { lock (gate) pendingSteps += direction; wake.Set(); }
    public void SetLevel(string key, int percent) { lock (gate) pendingLevels[key] = percent; wake.Set(); }
    public void Refresh() { wake.Set(); }

    // Restores 100% and waits for it to be sent.
    public void Stop()
    {
        stopping = true;
        wake.Set();
        if (!thread.Join(8000)) Logger.Write("Worker did not finish in time");
    }

    void Run()
    {
        int failed;
        for (int i = 0; i < StartAttempts && !stopping; i++)
        {
            int count = SetAllToFull(out failed);
            if (count > 0 && failed == 0) break;
            wake.WaitOne(StartRetryMs); // right after logon monitors may not answer yet
        }
        while (!stopping)
        {
            wake.WaitOne();
            if (!stopping) HandleBurst();
        }
        SetAllToFull(out failed);
    }

    // Requests arriving while DDC/CI is busy are merged; levels are re-read at the start of each burst.
    void HandleBurst()
    {
        int failed;
        var targets = Open(out failed);
        do
        {
            int steps;
            Dictionary<string, int> levels;
            lock (gate)
            {
                steps = pendingSteps;
                levels = pendingLevels;
                pendingSteps = 0;
                pendingLevels = new Dictionary<string, int>();
            }
            foreach (var t in targets)
            {
                int value;
                if (levels.TryGetValue(t.Key, out value)) t.Percent = value;
            }
            if (steps != 0 && targets.Count > 0)
            {
                int shared = targets[0].Percent;
                foreach (var t in targets)
                    t.Percent = Math.Max(0, Math.Min(100, (Together ? shared : t.Percent) + steps * step));
            }
            Report(targets, steps != 0);
            foreach (var t in targets) Apply(t);
        } while (wake.WaitOne(BurstIdleMs) && !stopping);
        Close(targets);
    }

    void Report(List<Target> targets, bool show)
    {
        report(targets.Select(t => new MonitorState { Key = t.Key, Name = t.Name, Percent = t.Percent }).ToList(), show);
    }

    int SetAllToFull(out int failed)
    {
        var targets = Open(out failed);
        foreach (var t in targets)
        {
            t.Percent = 100;
            if (!Apply(t)) failed++;
        }
        if (!stopping) Report(targets, false);
        Close(targets);
        return targets.Count;
    }

    static bool Apply(Target t)
    {
        int level = t.Min + (int)Math.Round(t.Percent * (t.Max - t.Min) / 100.0);
        if (level == t.Level) return true;
        if (Native.SetMonitorBrightness(t.Handle, (uint)level)) { t.Level = level; return true; }
        Logger.Write("SetMonitorBrightness failed, error " + Marshal.GetLastWin32Error());
        return false;
    }

    static List<Target> Open(out int failed)
    {
        var targets = new List<Target>();
        int errors = 0;
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, dc, rect, data) =>
        {
            uint count;
            if (!Native.GetNumberOfPhysicalMonitorsFromHMONITOR(monitor, out count)) { errors++; return true; }
            var physical = new Native.PhysicalMonitor[count];
            if (!Native.GetPhysicalMonitorsFromHMONITOR(monitor, count, physical)) { errors++; return true; }
            var info = new Native.MonitorInfoEx { Size = Marshal.SizeOf(typeof(Native.MonitorInfoEx)) };
            Native.GetMonitorInfo(monitor, ref info);
            for (int n = 0; n < physical.Length; n++)
            {
                var p = physical[n];
                uint min = 0, current = 0, max = 0;
                bool ok = false;
                for (int i = 0; i < 3 && !ok; i++)
                {
                    ok = Native.GetMonitorBrightness(p.Handle, out min, out current, out max);
                    if (!ok) Thread.Sleep(60);
                }
                if (ok && max > min)
                    targets.Add(new Target
                    {
                        Handle = p.Handle, Key = info.Device + "/" + n, Name = MonitorNames.Read(info.Device), X = info.Monitor.Left,
                        Min = (int)min, Max = (int)max, Level = (int)current,
                        Percent = (int)Math.Round((current - min) * 100.0 / (max - min))
                    });
                else
                {
                    errors++;
                    Logger.Write("Monitor does not answer over DDC/CI: " + p.Description);
                    Native.DestroyPhysicalMonitor(p.Handle);
                }
            }
            return true;
        }, IntPtr.Zero);
        failed = errors;

        targets = targets.OrderBy(t => t.X).ToList();
        if (targets.Count == 2 && targets[0].X != targets[1].X)
        {
            targets[0].Name += " (левый)";
            targets[1].Name += " (правый)";
        }
        else if (targets.Count > 1)
            for (int i = 0; i < targets.Count; i++) targets[i].Name = (i + 1) + ". " + targets[i].Name;
        return targets;
    }

    static void Close(List<Target> targets)
    {
        foreach (var t in targets) Native.DestroyPhysicalMonitor(t.Handle);
    }
}

// Colours and sizes of the Logi Options+ controls; follows the Windows app theme like Options+ does.
static class Theme
{
    const string Personalize = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    public static bool Light;
    public static Color Accent { get { return Light ? Color.FromArgb(0x81, 0x4E, 0xFA) : Color.FromArgb(0x00, 0xEA, 0xD0); } }
    public static Color AccentHover { get { return Light ? Color.FromArgb(0x67, 0x3E, 0xC8) : Color.FromArgb(0x03, 0xDB, 0xC3); } }
    public static Color Hole { get { return Light ? Color.White : Color.Black; } }
    public static Color Track { get { return Light ? Color.FromArgb(0xE1, 0xE2, 0xE3) : Color.FromArgb(0x33, 0x33, 0x33); } }
    public static Color ToggleOff { get { return Light ? Color.FromArgb(0xE1, 0xE2, 0xE3) : Color.FromArgb(0x66, 0x66, 0x66); } }
    public static Color ToggleOffHover { get { return Light ? Color.FromArgb(0xD6, 0xD6, 0xD6) : Color.Gray; } }
    public static Color Back { get { return Light ? Color.FromArgb(0xFB, 0xFB, 0xFB) : Color.FromArgb(0x19, 0x19, 0x19); } }
    public static Color Border { get { return Light ? Color.FromArgb(0xEF, 0xEF, 0xEF) : Color.FromArgb(0x33, 0x33, 0x33); } }
    public static Color Text { get { return Light ? Color.FromArgb(0x22, 0x24, 0x25) : Color.FromArgb(0xFB, 0xFB, 0xFB); } }
    public static Color Glow { get { return Light ? Color.FromArgb(51, 63, 81, 181) : Color.FromArgb(77, 28, 214, 192); } }

    public static void Load() { Light = 1.Equals(Registry.GetValue(Personalize, "AppsUseLightTheme", 1)); }

    public static Font Font(float size, bool bold)
    {
        return new Font(bold ? "Segoe UI Semibold" : "Segoe UI", size, FontStyle.Regular, GraphicsUnit.Pixel);
    }

    public static void Apply(Form form)
    {
        Load();
        form.BackColor = Back;
        form.ForeColor = Text;
        int round = 2, border = ColorTranslator.ToWin32(Border); // DWMWA_WINDOW_CORNER_PREFERENCE = 33, DWMWA_BORDER_COLOR = 34
        Native.DwmSetWindowAttribute(form.Handle, 33, ref round, 4);
        Native.DwmSetWindowAttribute(form.Handle, 34, ref border, 4);
    }
}

static class Sun
{
    public static void Draw(Graphics g, RectangleF r, Color color)
    {
        float cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2, radius = r.Width / 2;
        using (var brush = new SolidBrush(color))
        using (var pen = new Pen(color, r.Width * 0.09f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            float core = radius * 0.48f;
            g.FillEllipse(brush, cx - core, cy - core, core * 2, core * 2);
            for (int i = 0; i < 8; i++)
            {
                double a = i * Math.PI / 4;
                float x = (float)Math.Cos(a), y = (float)Math.Sin(a);
                g.DrawLine(pen, cx + x * radius * 0.70f, cy + y * radius * 0.70f, cx + x * radius * 0.92f, cy + y * radius * 0.92f);
            }
        }
    }
}

// Click-through indicator that never takes focus.
class Indicator : Form
{
    readonly System.Windows.Forms.Timer hideTimer = new System.Windows.Forms.Timer { Interval = 1500 };
    readonly float scale;
    List<MonitorState> rows = new List<MonitorState>();

    public Indicator()
    {
        using (var g = Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96f;
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        DoubleBuffered = true;
        Size = new Size((int)(280 * scale), (int)(52 * scale));
        hideTimer.Tick += (s, e) => { hideTimer.Stop(); Hide(); };
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            p.ExStyle |= 0x08000000 | 0x00000080 | 0x00000020 | 0x00000008; // NOACTIVATE, TOOLWINDOW, TRANSPARENT, TOPMOST
            return p;
        }
    }

    // One row when all monitors have the same level, otherwise one row per monitor.
    public void ShowLevels(List<MonitorState> states)
    {
        Theme.Apply(this);
        rows = states.Select(m => m.Percent).Distinct().Count() > 1 ? states : states.Take(1).ToList();
        Height = (int)((rows.Count > 1 ? 12 + 44 * rows.Count : 52) * scale);
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(area.X + (area.Width - Width) / 2, area.Bottom - Height - (int)(48 * scale));
        if (!Visible) Show();
        Refresh();
        hideTimer.Stop();
        hideTimer.Start();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        Sun.Draw(g, new RectangleF(15 * scale, Height / 2f - 11 * scale, 22 * scale, 22 * scale), Theme.Text);
        using (var text = new SolidBrush(Theme.Text))
        using (var accent = new SolidBrush(Theme.Accent))
        using (var font = Theme.Font(14 * scale, true))
        using (var small = Theme.Font(12 * scale, false))
        using (var format = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
        {
            if (rows.Count == 0)
                g.DrawString("Мониторы не отвечают", font, text, 48 * scale, 16 * scale);
            for (int i = 0; i < rows.Count; i++)
            {
                float y = (rows.Count > 1 ? 38 + 44 * i : 26) * scale;
                if (rows.Count > 1) g.DrawString(rows[i].Name, small, text, 46 * scale, y - 27 * scale);
                Bar.Draw(g, 54 * scale, y, 156 * scale, scale, rows[i].Percent, false);
                g.DrawString(rows[i].Percent + "%", font, accent, new RectangleF(212 * scale, y - 13 * scale, 56 * scale, 26 * scale), format);
            }
        }
    }
}

static class Bar
{
    // Options+ slider: 4.8 px track, 16 px ring with a 6 px hole, 5 px glow when focused.
    public static void Draw(Graphics g, float x, float y, float width, float scale, int percent, bool focused)
    {
        float at = x + width * percent / 100f;
        Line(g, Theme.Track, x, x + width, y, 4.8f * scale);
        if (percent > 0) Line(g, Theme.Accent, x, at, y, 4.8f * scale);
        if (focused) Dot(g, Theme.Glow, at, y, 13 * scale);
        Dot(g, Theme.Accent, at, y, 8 * scale);
        Dot(g, Theme.Hole, at, y, 3 * scale);
    }

    static void Line(Graphics g, Color color, float from, float to, float y, float thickness)
    {
        using (var pen = new Pen(color, thickness) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawLine(pen, from, y, to, y);
    }

    static void Dot(Graphics g, Color color, float x, float y, float radius)
    {
        using (var brush = new SolidBrush(color)) g.FillEllipse(brush, x - radius, y - radius, 2 * radius, 2 * radius);
    }
}

// Options+ switch: label on the left, 28x16 px pill on the right.
class Toggle : CheckBox
{
    readonly float scale;
    bool hover;

    public Toggle(float dpiScale)
    {
        scale = dpiScale;
        AutoSize = false;
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    protected override void OnMouseEnter(EventArgs e) { hover = true; base.OnMouseEnter(e); Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; base.OnMouseLeave(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Theme.Back);
        TextRenderer.DrawText(g, Text, Font, new Rectangle(0, 0, Width, Height), Theme.Text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float w = 28 * scale, h = 16 * scale, x = Width - w - 3 * scale, y = (Height - h) / 2, d = 12 * scale, gap = 2 * scale;
        var color = Checked ? (hover ? Theme.AccentHover : Theme.Accent) : (hover ? Theme.ToggleOffHover : Theme.ToggleOff);
        using (var path = new GraphicsPath())
        using (var brush = new SolidBrush(color))
        using (var knob = new SolidBrush(Theme.Hole))
        {
            path.AddArc(x, y, h, h, 90, 180);
            path.AddArc(x + w - h, y, h, h, 270, 180);
            path.CloseFigure();
            g.FillPath(brush, path);
            g.FillEllipse(knob, Checked ? x + w - gap - d : x + gap, y + gap, d, d);
            if (Focused && ShowFocusCues)
                using (var pen = new Pen(Theme.Accent, scale)) g.DrawRectangle(pen, x - 2 * scale, y - 2 * scale, w + 4 * scale, h + 4 * scale);
        }
    }
}

class Slider : Control
{
    readonly float scale;
    int percent;

    public string Key;
    public event Action<Slider> Changed; // raised only by the user

    public Slider(float dpiScale)
    {
        scale = dpiScale;
        SetStyle(ControlStyles.Selectable | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        TabStop = true;
        Cursor = Cursors.Hand;
    }

    public int Percent
    {
        get { return percent; }
        set { if (percent != value) { percent = value; Invalidate(); } }
    }

    float Pad { get { return 13 * scale; } } // room for the glow

    void Change(int value)
    {
        value = Math.Max(0, Math.Min(100, value));
        if (value == percent) return;
        Percent = value;
        Changed(this);
    }

    void ChangeTo(int x) { Change((int)Math.Round((x - Pad) * 100 / (Width - 2 * Pad))); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (e.Button == MouseButtons.Left) ChangeTo(e.X);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (e.Button == MouseButtons.Left) ChangeTo(e.X);
    }

    protected override void OnMouseWheel(MouseEventArgs e) { Change(percent + Math.Sign(e.Delta) * 5); }

    protected override bool IsInputKey(Keys key)
    {
        return key == Keys.Left || key == Keys.Right || key == Keys.Up || key == Keys.Down || base.IsInputKey(key);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Right || e.KeyCode == Keys.Up) Change(percent + 1);
        if (e.KeyCode == Keys.Left || e.KeyCode == Keys.Down) Change(percent - 1);
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Bar.Draw(g, Pad, Height / 2f, Width - 2 * Pad, scale, percent, Focused);
    }
}

// Opens from the tray: a slider per monitor and the "together" switch.
class SliderPanel : Form
{
    readonly float scale;
    readonly List<Slider> sliders = new List<Slider>();
    readonly List<Label> values = new List<Label>();
    readonly Toggle together;
    string layout;
    DateTime hiddenAt;

    public event Action<string, int> LevelChanged;
    public event Action<bool> TogetherChanged;

    public SliderPanel(bool togetherOn)
    {
        using (var g = Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96f;
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        KeyPreview = true;
        Text = "Screen Brightness";
        Font = Theme.Font(14 * scale, true);
        together = new Toggle(scale);
        together.Text = "Регулировать вместе";
        together.Checked = togetherOn;
        together.CheckedChanged += (s, e) => TogetherChanged(together.Checked);
    }

    int S(float value) { return (int)Math.Round(value * scale); }

    protected override CreateParams CreateParams
    {
        get { var p = base.CreateParams; p.ExStyle |= 0x00000080; return p; } // TOOLWINDOW
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        hiddenAt = DateTime.UtcNow;
        Hide();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape) Hide();
    }

    // Clicking the tray icon while the panel is open first deactivates it; do not reopen it on the same click.
    public void Toggle()
    {
        if (Visible) { Hide(); return; }
        if ((DateTime.UtcNow - hiddenAt).TotalMilliseconds < 300) return;
        Theme.Apply(this);
        foreach (var label in values) label.ForeColor = Theme.Accent;
        Invalidate(true);
        Place();
        ActiveControl = null;
        Show();
        Activate();
    }

    void Place()
    {
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(area.Right - Width - S(12), area.Bottom - Height - S(12));
    }

    public void SetStates(List<MonitorState> states)
    {
        string wanted = string.Join("|", states.Select(m => m.Key + m.Name));
        if (wanted != layout) { Build(states); layout = wanted; }
        if (sliders.Any(s => s.Capture)) return; // do not fight the user's drag
        for (int i = 0; i < sliders.Count; i++) SetValue(i, states[i].Percent);
    }

    void SetValue(int i, int percent)
    {
        sliders[i].Percent = percent;
        values[i].Text = percent + "%";
    }

    void Build(List<MonitorState> states)
    {
        SuspendLayout();
        foreach (var c in Controls.Cast<Control>().Where(c => c != together).ToList()) c.Dispose();
        Controls.Clear();
        sliders.Clear();
        values.Clear();
        int width = S(320), y = S(14);
        if (states.Count == 0)
        {
            Controls.Add(new Label { Text = "Мониторы не отвечают", Bounds = new Rectangle(S(16), y, width - S(32), S(22)) });
            y += S(32);
        }
        foreach (var state in states)
        {
            Controls.Add(new Label { Text = state.Name, AutoEllipsis = true, Bounds = new Rectangle(S(16), y, S(230), S(22)) });
            var value = new Label { ForeColor = Theme.Accent, TextAlign = ContentAlignment.TopRight, Bounds = new Rectangle(width - S(76), y, S(60), S(22)) };
            var slider = new Slider(scale) { Key = state.Key, AccessibleName = state.Name, Bounds = new Rectangle(S(5), y + S(22), width - S(10), S(28)) };
            slider.Changed += OnSlider;
            Controls.Add(value);
            Controls.Add(slider);
            values.Add(value);
            sliders.Add(slider);
            y += S(60);
        }
        together.Bounds = new Rectangle(S(18), y + S(2), width - S(33), S(24));
        together.Visible = states.Count > 1;
        Controls.Add(together);
        ClientSize = new Size(width, y + (states.Count > 1 ? S(38) : 0));
        ResumeLayout();
        if (Visible) Place();
    }

    void OnSlider(Slider source)
    {
        for (int i = 0; i < sliders.Count; i++)
        {
            if (sliders[i] != source && !together.Checked) continue;
            SetValue(i, source.Percent);
            LevelChanged(sliders[i].Key, source.Percent);
        }
    }
}

// Hidden window: receives hotkeys; WM_CLOSE exits cleanly.
class HotkeyWindow : NativeWindow
{
    const int WM_CLOSE = 0x0010, WM_HOTKEY = 0x0312;
    const uint Mods = 1 | 2 | 4, VK_F11 = 0x7A, VK_F12 = 0x7B; // Alt + Ctrl + Shift

    public event Action<int> Step;
    public event Action CloseRequested;
    public event Action PanelRequested;

    public const string Title = "ScreenBrightnessWindow";
    public const int ShowPanel = 0x8001; // WM_APP + 1

    public HotkeyWindow() { CreateHandle(new CreateParams { Caption = Title }); }

    public bool Register()
    {
        if (Native.RegisterHotKey(Handle, 1, Mods, VK_F11) && Native.RegisterHotKey(Handle, 2, Mods, VK_F12)) return true;
        Logger.Write("RegisterHotKey failed, error " + Marshal.GetLastWin32Error());
        return false;
    }

    public void Unregister() { Native.UnregisterHotKey(Handle, 1); Native.UnregisterHotKey(Handle, 2); }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY) { Step(m.WParam.ToInt32() == 2 ? 1 : -1); return; }
        if (m.Msg == ShowPanel) { PanelRequested(); return; }
        if (m.Msg == WM_CLOSE) { CloseRequested(); return; }
        base.WndProc(ref m);
    }
}

class TrayApp : ApplicationContext
{
    const string SettingsKey = @"HKEY_CURRENT_USER\Software\ScreenBrightness";

    readonly Indicator indicator = new Indicator();
    readonly SliderPanel panel;
    readonly HotkeyWindow window = new HotkeyWindow();
    readonly NotifyIcon tray = new NotifyIcon();
    readonly ToolStripMenuItem status = new ToolStripMenuItem("Запуск...") { Enabled = false };
    readonly BrightnessWorker worker;
    readonly IntPtr iconHandle;
    bool exiting;

    public bool Ready { get; private set; }

    public TrayApp(int step)
    {
        IntPtr force = indicator.Handle; // BeginInvoke needs a created handle
        worker = new BrightnessWorker(step, (states, show) =>
            indicator.BeginInvoke((Action)(() => Update(states, show))));
        worker.Together = !0.Equals(Registry.GetValue(SettingsKey, "Together", 1));
        panel = new SliderPanel(worker.Together);
        panel.LevelChanged += worker.SetLevel;
        panel.TogetherChanged += on =>
        {
            worker.Together = on;
            Registry.SetValue(SettingsKey, "Together", on ? 1 : 0, RegistryValueKind.DWord);
        };

        using (var bitmap = new Bitmap(32, 32))
        {
            using (var g = Graphics.FromImage(bitmap))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Sun.Draw(g, new RectangleF(0, 0, 32, 32), Theme.Accent);
            }
            iconHandle = bitmap.GetHicon();
        }

        var menu = new ContextMenuStrip();
        menu.Items.Add(status);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Регулировка яркости", null, (s, e) => TogglePanel());
        menu.Items.Add("Завершить (вернуть 100%)", null, (s, e) => Exit());
        tray.Icon = Icon.FromHandle(iconHandle);
        tray.Text = "Яркость: запуск...";
        tray.ContextMenuStrip = menu;

        tray.MouseUp += (s, e) => { if (e.Button == MouseButtons.Left) TogglePanel(); };

        window.Step += worker.Step;
        window.PanelRequested += TogglePanel;
        window.CloseRequested += Exit;
        if (!window.Register())
        {
            MessageBox.Show("Не удалось занять Ctrl+Alt+Shift+F11/F12: сочетание использует другая программа.", "Screen Brightness", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        Ready = true;
        tray.Visible = true;
        worker.Start();
    }

    void TogglePanel()
    {
        panel.Toggle();
        if (panel.Visible) worker.Refresh();
    }

    void Update(List<MonitorState> states, bool show)
    {
        if (exiting) return;
        var levels = states.Select(m => m.Percent + "%").ToList();
        string text = levels.Count == 0 ? "Мониторы не отвечают"
            : "Яркость: " + (levels.Distinct().Count() == 1 ? levels[0] : string.Join(" / ", levels));
        status.Text = text;
        tray.Text = text.Length > 63 ? text.Substring(0, 63) : text;
        panel.SetStates(states);
        if (show) indicator.ShowLevels(states);
    }

    void Exit()
    {
        if (exiting) return;
        exiting = true;
        window.Unregister();
        indicator.Hide();
        panel.Hide();
        tray.Visible = false;
        worker.Stop();
        Native.DestroyIcon(iconHandle);
        ExitThread();
    }
}

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        int step;
        if (args.Length == 0 || !int.TryParse(args[0], out step) || step < 1 || step > 100) step = 5;

        bool first;
        using (new Mutex(true, "Local\\ScreenBrightness", out first))
        {
            if (!first)
            {
                Native.AllowSetForegroundWindow(-1);
                Native.PostMessage(Native.FindWindow(null, HotkeyWindow.Title), HotkeyWindow.ShowPanel, IntPtr.Zero, IntPtr.Zero);
                return 0;
            }
            Native.SetProcessDPIAware();
            Application.EnableVisualStyles();
            Theme.Load();
            var app = new TrayApp(step);
            if (!app.Ready) return 1;
            Application.Run(app);
        }
        return 0;
    }
}
