using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

static class Program
{
    const string MutexName = "Local\\BatteryWattsWidget";

    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--selfcheck")
        {
            try
            {
                SelfCheck();
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                try
                {
                    File.WriteAllText(Path.Combine(Path.GetTempPath(), "batterywatts-selfcheck.txt"), ex.ToString());
                }
                catch { }
                Environment.Exit(1);
            }
        }

        bool created;
        Mutex mutex = new Mutex(true, MutexName, out created);
        if (!created) return;
        GC.KeepAlive(mutex);
        ChargeHistory.Load();
        AppDrain.Load();

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new Widget());
    }

    static void SelfCheck()
    {
        Power.AssertFormat();
        TrayGlyph.AssertFits();
        Reading live = Power.Query();
        string dir = Path.Combine(Path.GetTempPath(), "batterywatts-preview");
        Directory.CreateDirectory(dir);
        Save("8.5", Color.White, dir);
        Save("16.6", Color.White, dir);
        Save("0.0", Color.FromArgb(180, 180, 180), dir);
        Save(Power.TrayText(live), Color.White, Path.Combine(dir, "live.png"));
        File.WriteAllText(
            Path.Combine(dir, "result.txt"),
            "has=" + live.HasBattery
            + " watts=" + live.Watts.ToString(CultureInfo.InvariantCulture)
            + " online=" + live.Online
            + " text=" + Power.FormatWatts(live.Watts));
        if (!ChargeHistory.ShouldStore(0, 0, false, 100, 50)) throw new Exception("store first");
        if (ChargeHistory.ShouldStore(100, 50, true, 110, 50)) throw new Exception("store gap");
        if (!ChargeHistory.ShouldStore(100, 50, true, 130, 50)) throw new Exception("store 30s");
        if (!ChargeHistory.ShouldStore(100, 50, true, 101, 49)) throw new Exception("store change");
        if (ChargeHistory.ShouldStore(100, 50, true, 90, 40)) throw new Exception("store back");
        ChargeChart.SavePreview(Path.Combine(dir, "chart.png"));
        if (!live.HasBattery) throw new Exception("battery not found");
        if (live.Watts < 0 || live.Watts > 250) throw new Exception("watts out of range: " + live.Watts);
        if (live.Percent < 0 || live.Percent > 100) throw new Exception("percent " + live.Percent);
    }

    static void Save(string text, Color color, string dirOrFile)
    {
        string path = dirOrFile.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
            ? dirOrFile
            : Path.Combine(dirOrFile, text + ".png");
        using (Bitmap bmp = TrayGlyph.Draw(text, color))
            bmp.Save(path);
    }
}

struct Reading
{
    public bool HasBattery;
    public double Watts;
    public bool Online;
    public bool Charging;
    public int Percent;
}

static class Power
{
    static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static int _cachedPercent = -1;
    static int _percentTick;
    static double _capacityWh = -1;

    public static Reading Query()
    {
        Reading reading = new Reading();
        reading.Percent = -1;
        EnsureCapacity();
        double dischargeMw = 0;
        double chargeMw = 0;
        using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
            @"root\wmi", "SELECT DischargeRate, ChargeRate, Charging, PowerOnline FROM BatteryStatus"))
        using (ManagementObjectCollection items = searcher.Get())
        {
            foreach (ManagementObject mo in items)
            {
                using (mo)
                {
                    reading.HasBattery = true;
                    object discharge = mo["DischargeRate"];
                    object charge = mo["ChargeRate"];
                    if (discharge != null) dischargeMw += Convert.ToDouble(discharge);
                    if (charge != null) chargeMw += Convert.ToDouble(charge);
                    if (AsBool(mo["Charging"])) reading.Charging = true;
                    if (AsBool(mo["PowerOnline"])) reading.Online = true;
                }
            }
        }
        if (chargeMw > 0 && chargeMw >= dischargeMw)
        {
            reading.Charging = true;
            reading.Watts = chargeMw / 1000.0;
        }
        else
        {
            reading.Charging = false;
            reading.Watts = dischargeMw / 1000.0;
        }
        if (reading.Watts < 0) reading.Watts = 0;
        int percentTick = Environment.TickCount;
        if (_cachedPercent >= 0 && unchecked(percentTick - _percentTick) < 30000)
        {
            reading.Percent = _cachedPercent;
            return reading;
        }
        try
        {
            using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                "SELECT EstimatedChargeRemaining FROM Win32_Battery"))
            using (ManagementObjectCollection items = searcher.Get())
            {
                foreach (ManagementObject mo in items)
                {
                    using (mo)
                    {
                        object percent = mo["EstimatedChargeRemaining"];
                        if (percent == null) continue;
                        int value = Convert.ToInt32(percent);
                        if (value < 0 || value > 100) continue;
                        reading.Percent = value;
                        reading.HasBattery = true;
                        _cachedPercent = value;
                        _percentTick = percentTick;
                        break;
                    }
                }
            }
        }
        catch { }
        return reading;
    }

    public static string FormatWatts(double watts)
    {
        if (watts >= 99.95) return Math.Round(watts).ToString("0", Ru) + " Вт";
        return watts.ToString("0.0", Ru) + " Вт";
    }

    public static string TrayText(Reading reading)
    {
        if (!reading.HasBattery) return "-";
        if (reading.Watts >= 10) return Math.Floor(reading.Watts).ToString("0", Inv);
        return reading.Watts.ToString("0.0", Inv);
    }

    public static string Source(Reading reading)
    {
        if (reading.Charging && reading.Watts >= 0.05) return "зарядка";
        if (reading.Online && reading.Watts < 0.05) return "от сети";
        return "от батареи";
    }

    public static string Tip(Reading reading)
    {
        if (!reading.HasBattery) return "Батарея не найдена";
        string tip = FormatWatts(reading.Watts) + " " + Source(reading);
        string runtime = FormatRuntime(_capacityWh, reading.Percent, reading.Watts, reading.Charging);
        if (runtime != null) tip += " · " + runtime;
        return tip;
    }

    public static string FormatRuntime(double capacityWh, int percent, double watts, bool charging)
    {
        if (charging || capacityWh <= 0 || percent < 0 || watts < 0.3) return null;
        int total = (int)Math.Round(capacityWh * percent / 100.0 / watts * 60.0);
        if (total < 1) return "меньше минуты";
        int hours = total / 60;
        int minutes = total % 60;
        if (hours > 0 && minutes > 0) return hours + " ч " + minutes + " мин";
        if (hours > 0) return hours + " ч";
        return minutes + " мин";
    }

    static void EnsureCapacity()
    {
        if (_capacityWh >= 0) return;
        double mwh = SumCapacity("SELECT FullChargedCapacity FROM BatteryFullChargedCapacity", "FullChargedCapacity");
        if (mwh <= 0) mwh = SumCapacity("SELECT DesignedCapacity FROM BatteryStaticData", "DesignedCapacity");
        _capacityWh = mwh > 0 ? mwh / 1000.0 : 0;
    }

    static double SumCapacity(string query, string field)
    {
        double sum = 0;
        try
        {
            using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(@"root\wmi", query))
            using (ManagementObjectCollection items = searcher.Get())
            {
                foreach (ManagementObject mo in items)
                {
                    using (mo)
                    {
                        object value = mo[field];
                        if (value != null) sum += Convert.ToDouble(value);
                    }
                }
            }
        }
        catch { }
        return sum;
    }

    public static string Status(Reading reading)
    {
        if (!reading.HasBattery) return "Батарея не найдена";
        return "Сейчас: " + FormatWatts(reading.Watts) + " · " + Source(reading);
    }

    public static bool LightTheme()
    {
        try
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false))
            {
                if (key == null) return false;
                object v = key.GetValue("SystemUsesLightTheme");
                return v is int && (int)v != 0;
            }
        }
        catch { return false; }
    }

    public static void AssertFormat()
    {
        Expect(FormatWatts(8.486), "8,5 Вт");
        Expect(FormatWatts(0), "0,0 Вт");
        Expect(FormatWatts(15.04), "15,0 Вт");
        Expect(FormatWatts(16.608), "16,6 Вт");
        Expect(FormatWatts(120.4), "120 Вт");
        Expect(TrayText(Make(8.486, false)), "8.5");
        Expect(TrayText(Make(9.94, false)), "9.9");
        Expect(TrayText(Make(16.608, false)), "16");
        Expect(TrayText(Make(55.9, false)), "55");
        Expect(TrayText(Make(120.4, true)), "120");
        Expect(Source(Make(0, true)), "от сети");
        Expect(Source(Make(12, false)), "от батареи");
        Reading charging = Make(27.4, true);
        charging.Charging = true;
        Expect(Source(charging), "зарядка");
        Expect(FormatWatts(charging.Watts), "27,4 Вт");
        Expect(FormatRuntime(50, 50, 10, false), "2 ч 30 мин");
        Expect(FormatRuntime(50, 10, 10, false), "30 мин");
        Expect(FormatRuntime(50, 100, 10, false), "5 ч");
        if (FormatRuntime(50, 50, 10, true) != null) throw new Exception("runtime while charging");
    }

    static Reading Make(double watts, bool online)
    {
        Reading r = new Reading();
        r.HasBattery = true;
        r.Watts = watts;
        r.Online = online;
        return r;
    }

    static void Expect(string actual, string expected)
    {
        if (actual != expected) throw new Exception("expected " + expected + " got " + actual);
    }

    static bool AsBool(object value)
    {
        if (value == null) return false;
        if (value is bool) return (bool)value;
        return Convert.ToInt64(value) != 0;
    }
}

static class Startup
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string PrefKey = @"Software\BatteryWatts";
    const string RunName = "Потребление от батареи";

    public static void Init()
    {
        using (RegistryKey pref = Registry.CurrentUser.CreateSubKey(PrefKey))
        {
            object cur = pref.GetValue("Autostart");
            bool on = cur == null || Convert.ToInt32(cur) != 0;
            if (cur == null) pref.SetValue("Autostart", 1, RegistryValueKind.DWord);
            Apply(on);
        }
    }

    public static bool IsOn()
    {
        using (RegistryKey run = Registry.CurrentUser.OpenSubKey(RunKey, false))
        {
            if (run == null) return false;
            object v = run.GetValue(RunName);
            return v != null && string.Equals(Convert.ToString(v), Command(), StringComparison.OrdinalIgnoreCase);
        }
    }

    public static void Set(bool on)
    {
        using (RegistryKey pref = Registry.CurrentUser.CreateSubKey(PrefKey))
            pref.SetValue("Autostart", on ? 1 : 0, RegistryValueKind.DWord);
        Apply(on);
    }

    public static bool PanelVisible()
    {
        using (RegistryKey pref = Registry.CurrentUser.OpenSubKey(PrefKey, false))
        {
            if (pref == null) return true;
            object v = pref.GetValue("ShowPanel");
            if (v == null) return true;
            return Convert.ToInt32(v) != 0;
        }
    }

    public static void SetPanel(bool on)
    {
        using (RegistryKey pref = Registry.CurrentUser.CreateSubKey(PrefKey))
            pref.SetValue("ShowPanel", on ? 1 : 0, RegistryValueKind.DWord);
    }

    public static bool TrackApps()
    {
        using (RegistryKey pref = Registry.CurrentUser.OpenSubKey(PrefKey, false))
        {
            if (pref == null) return true;
            object v = pref.GetValue("TrackApps");
            if (v == null) return true;
            return Convert.ToInt32(v) != 0;
        }
    }

    public static void SetTrackApps(bool on)
    {
        using (RegistryKey pref = Registry.CurrentUser.CreateSubKey(PrefKey))
            pref.SetValue("TrackApps", on ? 1 : 0, RegistryValueKind.DWord);
    }

    public static int ChartMinutes()
    {
        try
        {
            using (RegistryKey pref = Registry.CurrentUser.OpenSubKey(PrefKey, false))
            {
                if (pref == null) return 60;
                object v = pref.GetValue("ChartMinutes");
                if (v == null) return 60;
                int minutes = Convert.ToInt32(v);
                if (minutes == 30 || minutes == 60 || minutes == 180 || minutes == 360 || minutes == 720 || minutes == 1440)
                    return minutes;
            }
        }
        catch { }
        return 60;
    }

    public static void SetChartMinutes(int minutes)
    {
        using (RegistryKey pref = Registry.CurrentUser.CreateSubKey(PrefKey))
            pref.SetValue("ChartMinutes", minutes, RegistryValueKind.DWord);
    }

    public static void Promote()
    {
        try
        {
            string exe = Application.ExecutablePath;
            using (RegistryKey root = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings", true))
            {
                if (root == null) return;
                foreach (string name in root.GetSubKeyNames())
                {
                    using (RegistryKey sub = root.OpenSubKey(name, true))
                    {
                        if (sub == null) continue;
                        object path = sub.GetValue("ExecutablePath");
                        if (path == null) continue;
                        if (!string.Equals(Convert.ToString(path), exe, StringComparison.OrdinalIgnoreCase)) continue;
                        sub.SetValue("IsPromoted", 1, RegistryValueKind.DWord);
                    }
                }
            }
        }
        catch { }
    }

    static void Apply(bool on)
    {
        using (RegistryKey run = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (on) run.SetValue(RunName, Command());
            else run.DeleteValue(RunName, false);
        }
    }

    static string Command()
    {
        return "\"" + Application.ExecutablePath + "\"";
    }
}

static class TrayGlyph
{
    const int Size = 32;

    public static void AssertFits()
    {
        string[] samples = { "0.0", "8.5", "9.9", "16.6", "99.9", "100", "-" };
        for (int i = 0; i < samples.Length; i++)
        {
            using (Bitmap bmp = Draw(samples[i], Color.White))
            {
                if (bmp.Width != Size || bmp.Height != Size) throw new Exception("size");
            }
        }
    }

    public static Icon Create(string text, Color fg)
    {
        using (Bitmap bmp = Draw(text, fg))
            return ToIcon(bmp);
    }

    public static Bitmap Draw(string text, Color fg)
    {
        if (text == null || text.Length == 0) text = "-";
        Bitmap bmp = new Bitmap(Size, Size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(255, 28, 28, 28));
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            Stamp(g, text, new RectangleF(1, 1, Size - 2, Size - 2), fg);
        }
        return bmp;
    }

    static void Stamp(Graphics dest, string text, RectangleF box, Color color)
    {
        using (Bitmap tmp = new Bitmap(Size * 3, Size * 3, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
        using (Graphics g = Graphics.FromImage(tmp))
        using (StringFormat format = new StringFormat(StringFormat.GenericTypographic))
        {
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            format.FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip;
            float lo = 8f;
            float hi = box.Height * 2.2f;
            float good = 8f;
            Rectangle ink = Rectangle.Empty;
            for (int i = 0; i < 8; i++)
            {
                float mid = (lo + hi) / 2f;
                using (Font font = MakeFont(mid))
                using (Brush brush = new SolidBrush(color))
                {
                    g.Clear(Color.Transparent);
                    g.DrawString(text, font, brush, 0, 0, format);
                }
                Rectangle next = FindInk(tmp);
                if (next.Width >= 1 && next.Width <= box.Width && next.Height <= box.Height)
                {
                    good = mid;
                    ink = next;
                    lo = mid;
                }
                else hi = mid;
            }
            if (ink.Width < 1) return;
            using (Font font = MakeFont(good))
            using (Brush brush = new SolidBrush(color))
            {
                g.Clear(Color.Transparent);
                g.DrawString(text, font, brush, 0, 0, format);
            }
            ink = FindInk(tmp);
            float dx = box.X + (box.Width - ink.Width) / 2f - ink.X;
            float dy = box.Y + (box.Height - ink.Height) / 2f - ink.Y;
            dest.DrawImage(tmp, dx, dy);
        }
    }

    static Rectangle FindInk(Bitmap bmp)
    {
        int minX = bmp.Width;
        int minY = bmp.Height;
        int maxX = -1;
        int maxY = -1;
        System.Drawing.Imaging.BitmapData data = bmp.LockBits(
            new Rectangle(0, 0, bmp.Width, bmp.Height),
            System.Drawing.Imaging.ImageLockMode.ReadOnly,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            int stride = data.Stride;
            byte[] raw = new byte[stride * bmp.Height];
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, raw, 0, raw.Length);
            for (int y = 0; y < bmp.Height; y++)
            {
                int row = y * stride;
                for (int x = 0; x < bmp.Width; x++)
                {
                    if (raw[row + x * 4 + 3] < 40) continue;
                    if (x < minX) minX = x;
                    if (y < minY) minY = y;
                    if (x > maxX) maxX = x;
                    if (y > maxY) maxY = y;
                }
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        if (maxX < 0) return Rectangle.Empty;
        return new Rectangle(minX, minY, maxX - minX + 1, maxY - minY + 1);
    }

    static Font MakeFont(float px)
    {
        try { return new Font("Segoe UI Semibold", px, FontStyle.Regular, GraphicsUnit.Pixel); }
        catch { return new Font("Segoe UI", px, FontStyle.Bold, GraphicsUnit.Pixel); }
    }

    static Icon ToIcon(Bitmap bmp)
    {
        IntPtr handle = bmp.GetHicon();
        try
        {
            using (System.Drawing.Icon tmp = System.Drawing.Icon.FromHandle(handle))
                return (System.Drawing.Icon)tmp.Clone();
        }
        finally
        {
            Native.DestroyIcon(handle);
        }
    }
}

sealed class Widget : Form
{
    const int WM_CONTEXTMENU = 0x007B;
    static readonly TextFormatFlags DrawFlags =
        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;
    static readonly TextFormatFlags MeasureFlags =
        TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;

    readonly NotifyIcon _tray;
    readonly ContextMenuStrip _menu;
    readonly ToolStripMenuItem _status;
    readonly ToolStripMenuItem _auto;
    readonly ToolStripMenuItem _panel;
    readonly ToolStripMenuItem _apps;
    readonly ToolTip _tip;
    readonly System.Windows.Forms.Timer _timer;
    Reading _reading;
    string _label = "…";
    string _trayText = "";
    Color _fore = Color.White;
    Color _border = Color.FromArgb(72, 72, 72);
    Color _trayFore = Color.White;
    int _busy;
    int _tick = 1;
    bool _showPanel = true;
    ChargeChart _chart;
    static Widget _ui;

    public Widget()
    {
        Text = "Потребление от батареи";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        Font = MakeFont();
        BackColor = Color.FromArgb(32, 32, 32);
        AccessibleName = Text;

        _menu = new ContextMenuStrip();
        _menu.Font = SystemFonts.MenuFont;
        _status = new ToolStripMenuItem("Батарея не найдена");
        _status.Enabled = false;
        _showPanel = Startup.PanelVisible();
        _panel = new ToolStripMenuItem("Виджет на панели задач");
        _panel.CheckOnClick = true;
        _panel.Checked = _showPanel;
        _panel.Click += delegate { UsePanel(_panel.Checked); };
        AppDrain.SetEnabled(Startup.TrackApps());
        _apps = new ToolStripMenuItem("Отслеживать приложения");
        _apps.CheckOnClick = true;
        _apps.Checked = AppDrain.Enabled;
        _apps.Click += delegate { UseApps(_apps.Checked); };
        _auto = new ToolStripMenuItem("Запускать вместе с Windows");
        _auto.CheckOnClick = true;
        _auto.Click += delegate { UseAutostart(_auto.Checked); };
        ToolStripMenuItem exit = new ToolStripMenuItem("Выход");
        exit.Click += delegate { Close(); };
        _menu.Items.Add(_status);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_panel);
        _menu.Items.Add(_apps);
        _menu.Items.Add(_auto);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(exit);
        _menu.Opening += delegate
        {
            _status.Text = Power.Status(_reading);
            _panel.Checked = _showPanel;
            _apps.Checked = AppDrain.Enabled;
            _auto.Checked = Startup.IsOn();
        };

        _tray = new NotifyIcon();
        _tray.ContextMenuStrip = _menu;
        _tray.Text = Text;
        _tray.MouseClick += delegate(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) OpenChart();
        };
        _ui = this;

        _tip = new ToolTip();
        _tip.ShowAlways = true;

        Apply(new Reading(), false);
        Rectangle wa = Screen.PrimaryScreen.WorkingArea;
        Location = new Point(wa.Right - Width - 8, wa.Bottom - Height - 8);

        Startup.Init();
        _tray.Visible = true;

        _timer = new System.Windows.Forms.Timer();
        _timer.Interval = 2000;
        _timer.Tick += OnTick;
        _timer.Start();
        IntPtr created = Handle;
        if (created == IntPtr.Zero) return;
        Kick();
    }

    protected override bool ShowWithoutActivation
    {
        get { return true; }
    }

    protected override void SetVisibleCore(bool value)
    {
        if (!_showPanel) value = false;
        base.SetVisibleCore(value);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
            cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
            return cp;
        }
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        if (!_timer.Enabled) _timer.Start();
        Place();
        Kick();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left) OpenChart();
    }

    void OpenChart()
    {
        if (_chart != null && !_chart.IsDisposed)
        {
            _chart.Close();
            return;
        }
        _chart = new ChargeChart();
        _chart.FormClosed += delegate { _chart = null; };
        _chart.Show();
        _chart.Activate();
    }

    public static void UsePanel(bool on)
    {
        if (_ui != null) _ui.ApplyPanel(on);
    }

    public static void UseApps(bool on)
    {
        if (_ui != null) _ui.ApplyApps(on);
    }

    public static void UseAutostart(bool on)
    {
        if (_ui != null) _ui.ApplyAutostart(on);
    }

    void ApplyPanel(bool on)
    {
        try { Startup.SetPanel(on); }
        catch { on = Startup.PanelVisible(); }
        _showPanel = on;
        _panel.Checked = on;
        if (_showPanel)
        {
            if (!Visible) Show();
            Place();
        }
        else if (Visible) Hide();
        if (_chart != null && !_chart.IsDisposed) _chart.Invalidate();
    }

    void ApplyApps(bool on)
    {
        try { Startup.SetTrackApps(on); }
        catch { on = Startup.TrackApps(); }
        AppDrain.SetEnabled(on);
        _apps.Checked = on;
        if (_chart != null && !_chart.IsDisposed) _chart.Invalidate();
    }

    void ApplyAutostart(bool on)
    {
        try { Startup.Set(on); }
        catch { on = Startup.IsOn(); }
        _auto.Checked = on;
        if (_chart != null && !_chart.IsDisposed) _chart.Invalidate();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        if (_ui == this) _ui = null;
        if (_chart != null && !_chart.IsDisposed) _chart.Close();
        _timer.Stop();
        _tray.Visible = false;
        _tray.Dispose();
        base.OnFormClosed(e);
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (Width > 1 && Height > 1) UpdateRegion();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        Rectangle bounds = new Rectangle(0, 0, Width - 1, Height - 1);
        using (GraphicsPath path = Round(bounds, Height / 2))
        using (SolidBrush brush = new SolidBrush(BackColor))
            e.Graphics.FillPath(brush, path);
        Rectangle inner = new Rectangle(1, 1, Width - 3, Height - 3);
        if (inner.Width > 4 && inner.Height > 4)
        {
            using (GraphicsPath path = Round(inner, inner.Height / 2))
            using (Pen pen = new Pen(_border))
                e.Graphics.DrawPath(pen, path);
        }
        TextRenderer.DrawText(e.Graphics, _label, Font, new Rectangle(0, 0, Width, Height), _fore, DrawFlags);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_CONTEXTMENU)
        {
            int lp = m.LParam.ToInt32();
            Point p = lp == -1
                ? new Point(Left + Width / 2, Top + Height / 2)
                : new Point(unchecked((short)(lp & 0xFFFF)), unchecked((short)((lp >> 16) & 0xFFFF)));
            ShowMenuAt(p);
            return;
        }
        base.WndProc(ref m);
    }

    void OnTick(object sender, EventArgs e)
    {
        if (IsDisposed) return;
        Place();
        if (_tick <= 2) Startup.Promote();
        _tick++;
        if (_tick % 3 == 0) Kick();
        else RefreshApps();
    }

    void RefreshApps()
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
        Reading reading = _reading;
        ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                bool drain = reading.HasBattery && !reading.Charging && reading.Watts >= 0.3;
                AppDrain.Sample(drain, drain ? reading.Watts : 0);
            }
            catch { }
            try
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    try
                    {
                        if (!IsDisposed && _chart != null && !_chart.IsDisposed) _chart.Invalidate();
                    }
                    finally { Interlocked.Exchange(ref _busy, 0); }
                });
            }
            catch (InvalidOperationException)
            {
                Interlocked.Exchange(ref _busy, 0);
            }
        });
    }

    void Kick()
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
        ThreadPool.QueueUserWorkItem(delegate
        {
            Reading reading;
            try { reading = Power.Query(); }
            catch { reading = new Reading(); }
            try
            {
                bool drain = reading.HasBattery && !reading.Charging && reading.Watts >= 0.3;
                AppDrain.Sample(drain, drain ? reading.Watts : 0);
            }
            catch { }
            try
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    try { if (!IsDisposed) Apply(reading, true); }
                    finally { Interlocked.Exchange(ref _busy, 0); }
                });
            }
            catch (InvalidOperationException)
            {
                Interlocked.Exchange(ref _busy, 0);
            }
        });
    }

    void Apply(Reading reading, bool place)
    {
        _reading = reading;
        bool light = Power.LightTheme();
        string label = reading.HasBattery ? Power.FormatWatts(reading.Watts) : "—";
        Color fore = PillFore(reading, light);
        Color back = light ? Color.FromArgb(247, 247, 247) : Color.FromArgb(43, 43, 43);
        Color border = light ? Color.FromArgb(196, 196, 196) : Color.FromArgb(82, 82, 82);
        bool changed = label != _label || fore.ToArgb() != _fore.ToArgb() || back.ToArgb() != BackColor.ToArgb();
        _label = label;
        _fore = fore;
        _border = border;
        BackColor = back;
        AccessibleName = label;
        if (changed)
        {
            ResizeToText();
            Invalidate();
        }

        string tip = Power.Tip(reading);
        _tip.SetToolTip(this, tip + ". Левый клик — график, правый — меню.");
        LiveState.Current = reading;
        if (reading.HasBattery && reading.Percent >= 0) ChargeHistory.Add(reading.Percent);
        _tray.Text = tip;

        string tray = Power.TrayText(reading);
        Color trayFore = TrayFore(reading);
        if (tray != _trayText || trayFore.ToArgb() != _trayFore.ToArgb() || _tray.Icon == null)
        {
            _trayText = tray;
            _trayFore = trayFore;
            Icon icon = TrayGlyph.Create(tray, trayFore);
            Icon old = _tray.Icon;
            _tray.Icon = icon;
            if (old != null) old.Dispose();
        }
        if (place) Place();
    }

    void ResizeToText()
    {
        Size sz = TextRenderer.MeasureText(_label, Font, new Size(1000, 100), MeasureFlags);
        int w = Math.Max(52, sz.Width + 20);
        int h = Math.Max(26, Math.Min(34, sz.Height + 12));
        if (w != Width || h != Height) Size = new Size(w, h);
    }

    void Place()
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (!_showPanel)
        {
            if (Visible) Hide();
            return;
        }
        if (ForegroundIsFullscreen())
        {
            if (Visible) Hide();
            return;
        }

        IntPtr tray = Native.FindWindow("Shell_TrayWnd", null);
        IntPtr notify = Native.FindWindowEx(tray, IntPtr.Zero, "TrayNotifyWnd", null);
        Rectangle screen = Screen.PrimaryScreen.Bounds;
        int x;
        int y;
        if (notify == IntPtr.Zero)
        {
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            x = wa.Right - Width - 8;
            y = wa.Bottom - Height - 8;
        }
        else
        {
            Native.RECT nr;
            Native.GetWindowRect(notify, out nr);
            screen = Screen.FromRectangle(Rectangle.FromLTRB(nr.Left, nr.Top, nr.Right, nr.Bottom)).Bounds;
            Rectangle trayRect = Rectangle.FromLTRB(nr.Left, nr.Top, nr.Right, nr.Bottom);
            Rectangle visible = Rectangle.Intersect(trayRect, screen);
            if (visible.Width < 20 || visible.Height < 20)
            {
                if (Visible) Hide();
                return;
            }
            bool horizontal = trayRect.Width >= trayRect.Height;
            if (horizontal)
            {
                x = nr.Left - Width - 8;
                y = nr.Top + (trayRect.Height - Height) / 2;
                IntPtr task = TaskList(tray);
                Native.RECT tr;
                if (task != IntPtr.Zero && Native.GetWindowRect(task, out tr) && x < tr.Right + 4)
                {
                    x = nr.Right - Width - 12;
                    y = nr.Top - Height - 6;
                }
            }
            else
            {
                x = nr.Left + (trayRect.Width - Width) / 2;
                y = nr.Top - Height - 6;
                if (y < screen.Top + 2) y = nr.Bottom + 6;
            }
        }

        if (x < screen.Left) x = screen.Left;
        if (y < screen.Top) y = screen.Top;
        if (x + Width > screen.Right) x = screen.Right - Width;
        if (y + Height > screen.Bottom) y = screen.Bottom - Height;
        if (Visible && Left == x && Top == y) return;
        Native.SetWindowPos(Handle, Native.HWND_TOPMOST, x, y, 0, 0,
            Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
    }

    static IntPtr TaskList(IntPtr tray)
    {
        IntPtr rebar = Native.FindWindowEx(tray, IntPtr.Zero, "ReBarWindow32", null);
        IntPtr task = Native.FindWindowEx(rebar, IntPtr.Zero, "MSTaskSwWClass", null);
        if (task != IntPtr.Zero) return task;
        return Native.FindWindowEx(tray, IntPtr.Zero, "MSTaskSwWClass", null);
    }

    static bool ForegroundIsFullscreen()
    {
        IntPtr hwnd = Native.GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return false;
        StringBuilder cls = new StringBuilder(256);
        Native.GetClassName(hwnd, cls, cls.Capacity);
        string name = cls.ToString();
        if (name == "Progman" || name == "WorkerW" || name == "Shell_TrayWnd") return false;
        Native.RECT r;
        if (!Native.GetWindowRect(hwnd, out r)) return false;
        Rectangle b = Screen.FromHandle(hwnd).Bounds;
        return r.Left <= b.Left && r.Top <= b.Top && r.Right >= b.Right && r.Bottom >= b.Bottom;
    }

    void ShowMenuAt(Point screen)
    {
        if (_menu.Visible)
        {
            _menu.Close();
            return;
        }
        Native.SetForegroundWindow(Handle);
        _menu.Show(screen);
    }

    void UpdateRegion()
    {
        using (GraphicsPath path = Round(new Rectangle(0, 0, Width, Height), Height / 2))
        {
            Region prev = Region;
            Region = new Region(path);
            if (prev != null) prev.Dispose();
        }
    }

    static GraphicsPath Round(Rectangle bounds, int radius)
    {
        int d = Math.Max(2, radius * 2);
        if (d > bounds.Width) d = bounds.Width;
        if (d > bounds.Height) d = bounds.Height;
        GraphicsPath path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    static Color PillFore(Reading reading, bool light)
    {
        if (reading.Charging && reading.Watts >= 0.05)
            return light ? Color.FromArgb(22, 130, 74) : Color.FromArgb(91, 209, 138);
        if (!reading.HasBattery || reading.Watts < 0.05)
            return light ? Color.FromArgb(120, 120, 120) : Color.FromArgb(160, 160, 160);
        if (reading.Watts >= 20)
            return light ? Color.FromArgb(176, 98, 0) : Color.FromArgb(255, 196, 64);
        return light ? Color.FromArgb(20, 20, 20) : Color.FromArgb(245, 245, 245);
    }

    static Color TrayFore(Reading reading)
    {
        if (reading.Charging && reading.Watts >= 0.05) return Color.FromArgb(91, 209, 138);
        if (!reading.HasBattery || reading.Watts < 0.05) return Color.FromArgb(180, 180, 180);
        if (reading.Watts >= 20) return Color.FromArgb(255, 196, 64);
        return Color.White;
    }

    static Font MakeFont()
    {
        try { return new Font("Segoe UI Semibold", 11f, FontStyle.Regular, GraphicsUnit.Point); }
        catch { return new Font("Segoe UI", 11f, FontStyle.Bold, GraphicsUnit.Point); }
    }
}

static class Native
{
    public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_SHOWWINDOW = 0x0040;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindow(string cls, string wnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string wnd);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassName(IntPtr hwnd, StringBuilder cls, int max);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    public static extern bool DestroyIcon(IntPtr handle);

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public static void SetDarkTitle(IntPtr hwnd, int dark)
    {
        DwmSetWindowAttribute(hwnd, 20, ref dark, 4);
        DwmSetWindowAttribute(hwnd, 19, ref dark, 4);
    }
}
