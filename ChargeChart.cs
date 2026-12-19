using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Management;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Windows.Forms;
using Microsoft.Win32;

static class LiveState
{
    public static Reading Current;
}

static class ChargeHistory
{
    public struct Sample
    {
        public DateTime Time;
        public int Percent;
    }

    struct Item
    {
        public long Unix;
        public int Percent;
        public Item(long unix, int percent) { Unix = unix; Percent = percent; }
    }

    static readonly object Gate = new object();
    static readonly List<Item> Items = new List<Item>();
    static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    const int KeepSeconds = 26 * 3600;
    const int MinGapSeconds = 30;
    static string _path;
    static long _lastRewrite;

    public static void Load()
    {
        try
        {
            _path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "BatteryWatts", "charge.log");
            if (!File.Exists(_path)) return;
            string[] lines = File.ReadAllLines(_path);
            List<Item> loaded = new List<Item>();
            long min = NowUnix() - KeepSeconds;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0) continue;
                int space = line.IndexOf(' ');
                if (space <= 0) continue;
                long unix;
                int percent;
                if (!long.TryParse(line.Substring(0, space), out unix)) continue;
                if (!int.TryParse(line.Substring(space + 1), out percent)) continue;
                if (percent < 0 || percent > 100 || unix < min) continue;
                if (loaded.Count > 0 && loaded[loaded.Count - 1].Unix == unix)
                    loaded[loaded.Count - 1] = new Item(unix, percent);
                else
                    loaded.Add(new Item(unix, percent));
            }
            lock (Gate)
            {
                Items.Clear();
                Items.AddRange(loaded);
            }
            if (loaded.Count < lines.Length) Rewrite(NowUnix());
        }
        catch { }
    }

    public static void Add(int percent)
    {
        if (percent < 0 || percent > 100) return;
        long unix = NowUnix();
        bool rewritten = false;
        lock (Gate)
        {
            bool has = Items.Count > 0;
            long lastUnix = has ? Items[Items.Count - 1].Unix : 0;
            int lastPercent = has ? Items[Items.Count - 1].Percent : 0;
            if (!ShouldStore(lastUnix, lastPercent, has, unix, percent)) return;
            Item item = new Item(unix, percent);
            if (has && unix == lastUnix) Items[Items.Count - 1] = item;
            else Items.Add(item);
            rewritten = Trim(unix);
            if (!rewritten)
            {
                try { Append(unix, percent); }
                catch { }
            }
        }
    }

    public static Sample[] Snapshot()
    {
        lock (Gate)
        {
            Sample[] copy = new Sample[Items.Count];
            for (int i = 0; i < Items.Count; i++)
            {
                copy[i].Time = Epoch.AddSeconds(Items[i].Unix).ToLocalTime();
                copy[i].Percent = Items[i].Percent;
            }
            return copy;
        }
    }

    public static bool ShouldStore(long lastUnix, int lastPercent, bool hasLast, long unix, int percent)
    {
        if (!hasLast) return true;
        if (unix < lastUnix) return false;
        if (percent != lastPercent) return true;
        return unix - lastUnix >= MinGapSeconds;
    }

    static bool Trim(long now)
    {
        long min = now - KeepSeconds;
        int cut = 0;
        while (cut < Items.Count && Items[cut].Unix < min) cut++;
        if (cut == 0) return false;
        Items.RemoveRange(0, cut);
        if (now - _lastRewrite < 3600) return false;
        Rewrite(now);
        return true;
    }

    static void Rewrite(long now)
    {
        _lastRewrite = now;
        if (_path == null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(_path));
        List<string> lines = new List<string>();
        lock (Gate)
        {
            for (int i = 0; i < Items.Count; i++)
                lines.Add(Items[i].Unix + " " + Items[i].Percent);
        }
        File.WriteAllLines(_path, lines.ToArray());
    }

    static void Append(long unix, int percent)
    {
        if (_path == null)
        {
            _path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "BatteryWatts", "charge.log");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(_path));
        File.AppendAllText(_path, unix + " " + percent + "\r\n");
    }

    static long NowUnix()
    {
        return (long)(DateTime.UtcNow - Epoch).TotalSeconds;
    }
}

static class AppDrain
{
    struct Row
    {
        public long Bucket;
        public string Name;
        public long Weight;
    }

    static readonly object Gate = new object();
    static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    static readonly List<Row> Rows = new List<Row>();
    static readonly Dictionary<string, string> Paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, Bitmap> Icons = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
    static Dictionary<int, long> _cpu;
    static Live[] _liveApps = new Live[0];
    static Live[] _liveServices = new Live[0];
    static long _lastSample;
    static long _lastSave;
    static bool _enabled = true;
    static string _path;
    const int KeepSeconds = 26 * 3600;

    public static void Load()
    {
        try
        {
            _path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "BatteryWatts", "drain.log");
            if (!File.Exists(_path)) return;
            string[] lines = File.ReadAllLines(_path);
            long min = NowUnix() - KeepSeconds;
            List<Row> loaded = new List<Row>();
            for (int i = 0; i < lines.Length; i++)
            {
                string[] parts = lines[i].Split('\t');
                if (parts.Length != 3) continue;
                long bucket;
                long weight;
                if (!long.TryParse(parts[0], out bucket)) continue;
                if (!long.TryParse(parts[2], out weight)) continue;
                if (bucket < min || weight <= 0 || parts[1].Length == 0) continue;
                AddMerged(loaded, bucket, parts[1], weight);
            }
            lock (Gate)
            {
                Rows.Clear();
                Rows.AddRange(loaded);
            }
        }
        catch { }
    }

    public static bool Enabled
    {
        get { return _enabled; }
    }

    public static void SetEnabled(bool on)
    {
        lock (Gate)
        {
            _enabled = on;
            if (!on)
            {
                _cpu = null;
                _lastSample = 0;
            }
        }
    }

    public struct Live
    {
        public string Name;
        public string Title;
        public double Watts;
    }

    public static Live[] CurrentApps()
    {
        lock (Gate) return CopyLive(_liveApps);
    }

    public static Live[] CurrentServices()
    {
        lock (Gate) return CopyLive(_liveServices);
    }

    public static void Close(string processName, string title, bool service)
    {
        if (processName == null || processName.Length == 0) return;
        if (IsProtected(processName))
        {
            if (service) StopService(title);
        }
        else
        {
            if (service) StopService(title);
            KillByName(processName);
        }
        lock (Gate)
        {
            if (service) _liveServices = WithoutTitle(_liveServices, title);
            else _liveApps = WithoutName(_liveApps, processName);
        }
    }

    static bool IsProtected(string processName)
    {
        switch (processName.ToLowerInvariant())
        {
            case "svchost":
            case "csrss":
            case "lsass":
            case "wininit":
            case "winlogon":
            case "services":
            case "smss":
                return true;
            default:
                return false;
        }
    }

    static void KillByName(string processName)
    {
        Process[] found = Process.GetProcessesByName(processName);
        for (int i = 0; i < found.Length; i++)
        {
            try { found[i].Kill(); }
            catch { }
            finally { found[i].Dispose(); }
        }
    }

    static void StopService(string displayName)
    {
        if (displayName == null || displayName.Length == 0) return;
        string safe = displayName.Replace("'", "''");
        try
        {
            using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                "SELECT * FROM Win32_Service WHERE DisplayName = '" + safe + "'"))
            using (ManagementObjectCollection items = searcher.Get())
            {
                foreach (ManagementObject service in items)
                {
                    using (service) service.InvokeMethod("StopService", null);
                }
            }
        }
        catch { }
    }

    static Live[] WithoutName(Live[] source, string processName)
    {
        List<Live> left = new List<Live>();
        for (int i = 0; i < source.Length; i++)
        {
            if (string.Equals(source[i].Name, processName, StringComparison.OrdinalIgnoreCase)) continue;
            left.Add(source[i]);
        }
        return left.ToArray();
    }

    static Live[] WithoutTitle(Live[] source, string title)
    {
        List<Live> left = new List<Live>();
        for (int i = 0; i < source.Length; i++)
        {
            if (string.Equals(source[i].Title, title, StringComparison.OrdinalIgnoreCase)) continue;
            left.Add(source[i]);
        }
        return left.ToArray();
    }

    public static void Sample(bool count, double watts)
    {
        if (!_enabled) return;
        long unix = NowUnix();
        if (_lastSample != 0 && unix - _lastSample < 2) return;
        List<ProcCpu> now = ReadProcs();
        Dictionary<int, List<string>> services = ServiceNames();
        lock (Gate)
        {
            bool gap = _lastSample != 0 && unix - _lastSample > 120;
            double seconds = _lastSample == 0 ? 0 : unix - _lastSample;
            bool record = count && watts >= 0.3 && _cpu != null && !gap && seconds >= 1 && seconds <= 120;
            Dictionary<int, long> nextCpu = new Dictionary<int, long>();
            List<string> appNames = new List<string>();
            List<long> appDeltas = new List<long>();
            List<int> svcPids = new List<int>();
            List<long> svcDeltas = new List<long>();
            long total = 0;
            for (int i = 0; i < now.Count; i++)
            {
                ProcCpu proc = now[i];
                nextCpu[proc.Pid] = proc.Cpu;
                if (!record) continue;
                long prev;
                if (!_cpu.TryGetValue(proc.Pid, out prev)) continue;
                long delta = proc.Cpu - prev;
                if (delta <= 0 || Noise(proc.Name)) continue;
                total += delta;
                if (services.ContainsKey(proc.Pid))
                {
                    svcPids.Add(proc.Pid);
                    svcDeltas.Add(delta);
                }
                else if (!Skip(proc.Name))
                {
                    appNames.Add(proc.Name);
                    appDeltas.Add(delta);
                }
            }
            if (record && total > 0)
            {
                long bucket = unix / 60 * 60;
                Dictionary<string, double> apps = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < appNames.Count; i++)
                {
                    double share = appDeltas[i] / (double)total;
                    double w = watts * share;
                    long mWs = (long)Math.Round(w * 1000.0 * seconds);
                    if (mWs > 0) AddMerged(Rows, bucket, appNames[i], mWs);
                    double have;
                    if (apps.TryGetValue(appNames[i], out have)) apps[appNames[i]] = have + w;
                    else apps[appNames[i]] = w;
                }
                Dictionary<string, double> svcWatts = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, string> svcProc = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < svcPids.Count; i++)
                {
                    List<string> hosted = services[svcPids[i]];
                    if (hosted.Count == 0) continue;
                    double each = watts * (svcDeltas[i] / (double)total) / hosted.Count;
                    string procName = "svchost";
                    for (int p = 0; p < now.Count; p++)
                    {
                        if (now[p].Pid == svcPids[i]) procName = now[p].Name;
                    }
                    for (int s = 0; s < hosted.Count; s++)
                    {
                        double have;
                        if (svcWatts.TryGetValue(hosted[s], out have)) svcWatts[hosted[s]] = have + each;
                        else svcWatts[hosted[s]] = each;
                        svcProc[hosted[s]] = procName;
                    }
                }
                _liveApps = ToLive(apps, false, null);
                _liveServices = ToLive(svcWatts, true, svcProc);
            }
            else if (!count)
            {
                _liveApps = new Live[0];
                _liveServices = new Live[0];
            }
            _cpu = nextCpu;
            _lastSample = unix;
            if (unix - _lastSave >= 60)
            {
                _lastSave = unix;
                Save(unix);
            }
        }
    }

    static Live[] ToLive(Dictionary<string, double> watts, bool service, Dictionary<string, string> procNames)
    {
        List<string> keys = new List<string>();
        foreach (KeyValuePair<string, double> pair in watts)
        {
            if (pair.Value >= 0.05) keys.Add(pair.Key);
        }
        keys.Sort(delegate(string a, string b) { return watts[b].CompareTo(watts[a]); });
        Live[] rows = new Live[keys.Count];
        for (int i = 0; i < keys.Count; i++)
        {
            rows[i].Title = service ? keys[i] : Pretty(keys[i]);
            rows[i].Watts = watts[keys[i]];
            string proc;
            if (service && procNames != null && procNames.TryGetValue(keys[i], out proc)) rows[i].Name = proc;
            else rows[i].Name = keys[i];
        }
        return rows;
    }

    static Live[] CopyLive(Live[] source)
    {
        Live[] copy = new Live[source.Length];
        for (int i = 0; i < source.Length; i++) copy[i] = source[i];
        return copy;
    }

    public struct Use
    {
        public string Name;
        public string Title;
        public long MilliWattSeconds;
    }

    public static Use[] TopUses(DateTime from, DateTime to, int count)
    {
        if (count < 1) count = 1;
        long start = Unix(from);
        long end = Unix(to);
        Dictionary<string, long> sum = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        lock (Gate)
        {
            for (int i = 0; i < Rows.Count; i++)
            {
                if (Rows[i].Bucket < start || Rows[i].Bucket >= end) continue;
                long have;
                if (sum.TryGetValue(Rows[i].Name, out have)) sum[Rows[i].Name] = have + Rows[i].Weight;
                else sum[Rows[i].Name] = Rows[i].Weight;
            }
        }
        List<string> names = new List<string>(sum.Keys);
        names.Sort(delegate(string a, string b)
        {
            int byWeight = sum[b].CompareTo(sum[a]);
            if (byWeight != 0) return byWeight;
            return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        });
        if (names.Count > count) names.RemoveRange(count, names.Count - count);
        Use[] result = new Use[names.Count];
        for (int i = 0; i < names.Count; i++)
        {
            result[i].Name = names[i];
            result[i].Title = Pretty(names[i]);
            result[i].MilliWattSeconds = sum[names[i]];
        }
        return result;
    }

    public static Bitmap IconFor(string name)
    {
        if (name == null) return null;
        lock (Icons)
        {
            Bitmap cached;
            if (Icons.TryGetValue(name, out cached)) return cached;
        }
        string path = null;
        lock (Gate) Paths.TryGetValue(name, out path);
        Bitmap created = null;
        if (path != null && File.Exists(path))
        {
            try
            {
                using (Icon icon = Icon.ExtractAssociatedIcon(path))
                {
                    if (icon != null) created = icon.ToBitmap();
                }
            }
            catch { }
        }
        lock (Icons) Icons[name] = created;
        return created;
    }

    static void RememberPath(string name, string path)
    {
        if (name == null || path == null || path.Length == 0) return;
        lock (Gate) Paths[name] = path;
    }

    static void AddMerged(List<Row> rows, long bucket, string name, long weight)
    {
        for (int i = rows.Count - 1; i >= 0; i--)
        {
            if (rows[i].Bucket != bucket) continue;
            if (!string.Equals(rows[i].Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            Row row = rows[i];
            row.Weight += weight;
            rows[i] = row;
            return;
        }
        Row created = new Row();
        created.Bucket = bucket;
        created.Name = name;
        created.Weight = weight;
        rows.Add(created);
    }

    struct ProcCpu
    {
        public int Pid;
        public string Name;
        public long Cpu;
    }

    static List<ProcCpu> ReadProcs()
    {
        List<ProcCpu> list = new List<ProcCpu>();
        Process[] all = Process.GetProcesses();
        for (int i = 0; i < all.Length; i++)
        {
            Process process = all[i];
            try
            {
                string name = process.ProcessName;
                if (name == null || name.Length == 0 || Noise(name)) continue;
                bool known;
                lock (Gate) known = Paths.ContainsKey(name);
                if (!known)
                {
                    try
                    {
                        ProcessModule module = process.MainModule;
                        if (module != null) RememberPath(name, module.FileName);
                    }
                    catch { }
                }
                ProcCpu item = new ProcCpu();
                item.Pid = process.Id;
                item.Name = name;
                item.Cpu = process.TotalProcessorTime.Ticks;
                list.Add(item);
            }
            catch { }
            finally
            {
                process.Dispose();
            }
        }
        return list;
    }

    static Dictionary<int, List<string>> _services;
    static long _servicesAt;

    static Dictionary<int, List<string>> ServiceNames()
    {
        long now = NowUnix();
        if (_services != null && now - _servicesAt < 10) return _services;
        Dictionary<int, List<string>> map = new Dictionary<int, List<string>>();
        try
        {
            using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                "SELECT DisplayName, ProcessId FROM Win32_Service WHERE State = 'Running'"))
            using (ManagementObjectCollection items = searcher.Get())
            {
                foreach (ManagementObject mo in items)
                {
                    using (mo)
                    {
                        object pidValue = mo["ProcessId"];
                        object title = mo["DisplayName"];
                        if (pidValue == null || title == null) continue;
                        int pid = Convert.ToInt32(pidValue);
                        string name = Convert.ToString(title);
                        if (pid <= 0 || name == null || name.Length == 0) continue;
                        List<string> hosted;
                        if (!map.TryGetValue(pid, out hosted))
                        {
                            hosted = new List<string>();
                            map[pid] = hosted;
                        }
                        hosted.Add(name);
                    }
                }
            }
        }
        catch { }
        _services = map;
        _servicesAt = now;
        return map;
    }

    static bool Noise(string name)
    {
        switch (name.ToLowerInvariant())
        {
            case "idle":
            case "system":
            case "registry":
            case "memory compression":
            case "secure system":
                return true;
            default:
                return false;
        }
    }

    static bool Skip(string name)
    {
        switch (name.ToLowerInvariant())
        {
            case "idle":
            case "system":
            case "registry":
            case "memory compression":
            case "secure system":
            case "csrss":
            case "smss":
            case "wininit":
            case "winlogon":
            case "services":
            case "lsass":
            case "svchost":
            case "fontdrvhost":
            case "dwm":
            case "explorer":
            case "searchhost":
            case "searchindexer":
            case "startmenuexperiencehost":
            case "textinputhost":
            case "runtimebroker":
            case "shellexperiencehost":
            case "applicationframehost":
            case "sihost":
            case "taskhostw":
            case "ctfmon":
            case "conhost":
            case "dllhost":
            case "wmiprvse":
            case "spoolsv":
            case "audiodg":
            case "dashost":
            case "msmpeng":
            case "nissrv":
            case "securityhealthservice":
            case "sgrmbroker":
            case "tiworker":
            case "widgetservice":
            case "lockapp":
                return true;
            default:
                return false;
        }
    }

    static string Pretty(string name)
    {
        switch (name.ToLowerInvariant())
        {
            case "chrome": return "Chrome";
            case "msedge": return "Edge";
            case "firefox": return "Firefox";
            case "opera": return "Opera";
            case "brave": return "Brave";
            case "cursor": return "Cursor";
            case "powershell": return "PowerShell";
            case "node": return "Node";
            case "code": return "VS Code";
            case "discord": return "Discord";
            case "telegram": return "Telegram";
            case "spotify": return "Spotify";
            case "steam": return "Steam";
            case "vlc": return "VLC";
            case "winword": return "Word";
            case "excel": return "Excel";
            case "powerpnt": return "PowerPoint";
            case "outlook": return "Outlook";
            case "teams": return "Teams";
            case "slack": return "Slack";
            case "zoom": return "Zoom";
            case "obs64": return "OBS";
            default:
                if (name.Length == 1) return name.ToUpperInvariant();
                return char.ToUpper(name[0]) + name.Substring(1);
        }
    }

    static void Save(long now)
    {
        try
        {
            if (_path == null)
            {
                _path = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "BatteryWatts", "drain.log");
            }
            long min = now - KeepSeconds;
            List<string> lines = new List<string>();
            for (int i = Rows.Count - 1; i >= 0; i--)
            {
                if (Rows[i].Bucket < min) Rows.RemoveAt(i);
            }
            for (int i = 0; i < Rows.Count; i++)
            {
                string name = Rows[i].Name.Replace("\t", " ").Replace("\r", "").Replace("\n", "");
                lines.Add(Rows[i].Bucket + "\t" + name + "\t" + Rows[i].Weight);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(_path));
            File.WriteAllLines(_path, lines.ToArray());
        }
        catch { }
    }

    static long Unix(DateTime local)
    {
        return (long)(local.ToUniversalTime() - Epoch).TotalSeconds;
    }

    static long NowUnix()
    {
        return (long)(DateTime.UtcNow - Epoch).TotalSeconds;
    }
}

sealed class ChargeChart : Form
{
    static readonly int[] Spans = { 30, 60, 180, 360, 720, 1440 };
    static Font BigFont;
    static Font SubFont;
    static Font ChipFont;
    static Font AxisFont;
    static StringFormat AlignCenter;
    static StringFormat AlignFar;

    readonly Timer _timer;
    int _minutes;
    int _hoverChip = -1;
    int _hoverX = -1;
    int _hoverTile = -1;
    int _page;
    int _scroll;
    List<AppTile> _tiles = new List<AppTile>();
    bool _light;

    public ChargeChart()
    {
        EnsureFonts();
        Text = "Заряд батареи";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimizeBox = true;
        MaximizeBox = true;
        ShowInTaskbar = true;
        MinimumSize = new Size(760, 600);
        Size = new Size(860, 600);
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Font = SubFont;
        KeyPreview = true;
        _minutes = Startup.ChartMinutes();
        _light = Power.LightTheme();
        BackColor = Page(_light);
        _timer = new Timer();
        _timer.Interval = 5000;
        _timer.Tick += delegate
        {
            if (IsDisposed) return;
            bool light = Power.LightTheme();
            if (light != _light)
            {
                _light = light;
                ApplyChrome();
            }
            Invalidate();
        };
    }

    public static void SavePreview(string path)
    {
        EnsureFonts();
        DateTime now = DateTime.Now;
        ChargeHistory.Sample[] samples = new ChargeHistory.Sample[25];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i].Time = now.AddHours(-6).AddMinutes(i * 15);
            int pct = 86 - i * 3;
            if (i > 16) pct += (i - 16) * 6;
            if (pct < 8) pct = 8;
            if (pct > 100) pct = 100;
            samples[i].Percent = pct;
        }
        using (Bitmap bmp = new Bitmap(860, 560))
        using (Graphics g = Graphics.FromImage(bmp))
        {
            int unused = 0;
            PaintContent(g, bmp.Size, samples, 360, 42, "6,4 Вт · от батареи", "", false, 2, -1, null, -1, 0, ref unused);
            bmp.Save(path);
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyChrome();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _timer.Start();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _timer.Stop();
        _timer.Dispose();
        base.OnFormClosed(e);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape)
        {
            Close();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Chrome chrome = Measure(ClientSize, _page);
        int chip = -1;
        for (int i = 0; i < chrome.Chips.Length; i++)
        {
            if (chrome.Chips[i].Contains(e.Location)) chip = i;
        }
        int tile = -1;
        for (int i = 0; i < _tiles.Count; i++)
        {
            if (_tiles[i].Bounds.Contains(e.Location)) tile = i;
        }
        int hoverX = tile < 0 && Plot(chrome.Card).Contains(e.Location) ? e.X : -1;
        bool onToggle = HitToggle(chrome, e.Location) >= 0;
        bool onEnd = _page != 0 && EndAt(chrome, e.Location) >= 0;
        Cursor = chip >= 0 || tile >= 0 || onToggle || onEnd ? Cursors.Hand : Cursors.Default;
        if (chip != _hoverChip || hoverX != _hoverX || tile != _hoverTile)
        {
            _hoverChip = chip;
            _hoverX = hoverX;
            _hoverTile = tile;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoverChip != -1 || _hoverX != -1 || _hoverTile != -1)
        {
            _hoverChip = -1;
            _hoverX = -1;
            _hoverTile = -1;
            Cursor = Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_page == 0) return;
        _scroll -= e.Delta / 2;
        if (_scroll < 0) _scroll = 0;
        Invalidate();
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left) return;
        Chrome chrome = Measure(ClientSize, _page);
        int tab = HitRect(chrome.Tabs, e.Location);
        if (tab >= 0)
        {
            _page = tab;
            _scroll = 0;
            _hoverTile = -1;
            Invalidate();
            return;
        }
        if (_page != 0)
        {
            TryEnd(chrome, e.Location);
            return;
        }
        for (int i = 0; i < chrome.Chips.Length; i++)
        {
            if (!chrome.Chips[i].Contains(e.Location)) continue;
            if (Spans[i] == _minutes) return;
            _minutes = Spans[i];
            try { Startup.SetChartMinutes(_minutes); }
            catch { }
            Invalidate();
            return;
        }
        int toggle = HitToggle(chrome, e.Location);
        if (toggle == 0) Widget.UsePanel(!Startup.PanelVisible());
        else if (toggle == 1) Widget.UseApps(!AppDrain.Enabled);
        else if (toggle == 2) Widget.UseAutostart(!Startup.IsOn());
        if (toggle >= 0) Invalidate();
    }

    static int HitRect(Rectangle[] rects, Point point)
    {
        if (rects == null) return -1;
        for (int i = 0; i < rects.Length; i++)
        {
            if (rects[i].Contains(point)) return i;
        }
        return -1;
    }

    static int HitToggle(Chrome chrome, Point point)
    {
        if (chrome.Toggles == null) return -1;
        for (int i = 0; i < chrome.Toggles.Length; i++)
        {
            if (chrome.Toggles[i].Contains(point)) return i;
        }
        return -1;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Reading live = LiveState.Current;
        ChargeHistory.Sample[] samples = ChargeHistory.Snapshot();
        DateTime from = DateTime.Now.AddMinutes(-_minutes);
        string note = "";
        if (samples.Length > 0 && samples[0].Time > from.AddMinutes(1))
            note = "Запись с " + samples[0].Time.ToString("HH:mm");
        string subtitle = !live.HasBattery ? "Нет батареи" : Power.FormatWatts(live.Watts) + " · " + Power.Source(live);
        int percent = live.HasBattery ? live.Percent : -1;
        List<AppTile> tiles = new List<AppTile>();
        int scroll = _scroll;
        PaintContent(e.Graphics, ClientSize, samples, _minutes, percent, subtitle, note, _light, _hoverChip, _hoverX, tiles, _hoverTile, _page, ref scroll);
        _tiles = tiles;
        _scroll = scroll;
    }

    static void PaintContent(
        Graphics g, Size size, ChargeHistory.Sample[] samples, int minutes, int livePercent,
        string subtitle, string note, bool light, int hoverChip, int hoverX, List<AppTile> tiles, int hoverTile, int page, ref int scroll)
    {
        EnsureFonts();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Page(light));
        Chrome chrome = Measure(size, page);
        Color text = light ? Color.FromArgb(28, 28, 28) : Color.FromArgb(245, 245, 245);
        Color muted = light ? Color.FromArgb(110, 110, 110) : Color.FromArgb(168, 168, 168);
        Color accent = Accent(light);
        DrawTabs(g, chrome.Tabs, page, light, text, muted);

        string big = livePercent >= 0 ? livePercent + "%" : "—";
        using (Brush brush = new SolidBrush(text))
            g.DrawString(big, BigFont, brush, chrome.Header.X, chrome.Header.Y + 2);
        Rectangle right = new Rectangle(chrome.Header.X + 150, chrome.Header.Y + 8, chrome.Header.Width - 150, 24);
        using (Brush brush = new SolidBrush(muted))
        {
            g.DrawString(subtitle, SubFont, brush, right, AlignFar);
            if (note != null && note.Length > 0)
            {
                Rectangle noteRow = new Rectangle(right.X, right.Bottom, right.Width, 20);
                g.DrawString(note, AxisFont, brush, noteRow, AlignFar);
            }
        }

        for (int i = 0; i < chrome.Chips.Length; i++)
        {
            bool selected = Spans[i] == minutes;
            bool hover = i == hoverChip && !selected;
            Color fill = selected
                ? accent
                : (hover
                    ? (light ? Color.FromArgb(236, 236, 236) : Color.FromArgb(58, 58, 58))
                    : (light ? Color.White : Color.FromArgb(46, 46, 46)));
            Color ink = selected ? (Bright(accent) ? Color.FromArgb(20, 20, 20) : Color.White) : text;
            DrawChip(g, chrome.Chips[i], SpanLabel(Spans[i]), fill, ink, light && !selected);
        }

        if (page != 0)
        {
            DrawUsage(g, chrome.List, page == 2, light, text, muted, ref scroll);
            return;
        }

        bool[] switches = { Startup.PanelVisible(), AppDrain.Enabled, Startup.IsOn() };
        for (int i = 0; i < chrome.Toggles.Length; i++)
            DrawSwitch(g, chrome.Toggles[i], ToggleLabels[i], switches[i], light, accent, text);

        DrawChart(g, chrome.Card, samples, minutes, livePercent, light, accent, text, muted, hoverX, tiles);
        if (tiles != null && hoverTile >= 0 && hoverTile < tiles.Count)
            DrawFlyout(g, tiles[hoverTile], size, light, text, muted);
    }

    static void DrawChart(
        Graphics g, Rectangle card, ChargeHistory.Sample[] samples, int minutes, int livePercent,
        bool light, Color accent, Color text, Color muted, int hoverX, List<AppTile> tiles)
    {
        Color cardColor = light ? Color.White : Color.FromArgb(44, 44, 44);
        Color border = light ? Color.FromArgb(226, 226, 226) : Color.FromArgb(68, 68, 68);
        using (GraphicsPath path = Round(card, 16))
        using (Brush fill = new SolidBrush(cardColor))
        using (Pen pen = new Pen(border))
        {
            g.FillPath(fill, path);
            g.DrawPath(pen, path);
        }

        Rectangle plot = Plot(card);
        if (plot.Width < 20 || plot.Height < 20) return;

        DateTime to = DateTime.Now;
        DateTime from = to.AddMinutes(-minutes);
        // Preview calls pass samples already in the past relative to a fixed "now" stored on the last sample's day.
        // Live mode uses DateTime.Now. If the newest sample is more than a minute ahead of Now, the caller is a preview.
        if (samples.Length > 0 && samples[samples.Length - 1].Time > to.AddMinutes(1))
        {
            to = samples[samples.Length - 1].Time;
            from = to.AddMinutes(-minutes);
        }

        Color grid = light ? Color.FromArgb(232, 232, 232) : Color.FromArgb(62, 62, 62);
        using (Pen gridPen = new Pen(grid))
        {
            for (int pct = 0; pct <= 100; pct += 25)
            {
                float y = Y(plot, pct);
                g.DrawLine(gridPen, plot.Left, y, plot.Right, y);
                Rectangle label = new Rectangle(card.Left + 6, (int)y - 8, 34, 16);
                using (Brush brush = new SolidBrush(muted))
                    g.DrawString(pct.ToString(), AxisFont, brush, label, AlignFar);
            }
        }

        TimeSpan step = Tick(minutes);
        DateTime tick = Snap(from, step);
        if (tick < from) tick = tick.Add(step);
        using (Pen gridPen = new Pen(grid))
        using (Brush brush = new SolidBrush(muted))
        {
            while (tick <= to)
            {
                float x = X(plot, from, to, tick);
                g.DrawLine(gridPen, x, plot.Top, x, plot.Bottom);
                string label = tick.ToString("HH':'mm");
                SizeF sz = g.MeasureString(label, AxisFont);
                float lx = x - sz.Width / 2f;
                if (lx < plot.Left) lx = plot.Left;
                if (lx + sz.Width > plot.Right) lx = plot.Right - sz.Width;
                g.DrawString(label, AxisFont, brush, lx, plot.Bottom + 4);
                tick = tick.Add(step);
            }
        }

        List<List<PointF>> segments = BuildSegments(samples, plot, from, to, livePercent);
        if (segments.Count == 0)
        {
            using (Brush brush = new SolidBrush(muted))
                g.DrawString("Нет данных за этот период", SubFont, brush, card, AlignCenter);
        }
        else
        {

        Color fillColor = Color.FromArgb(light ? 42 : 58, accent);
        using (Brush area = new SolidBrush(fillColor))
        using (Pen line = new Pen(accent, 2.25f))
        {
            line.LineJoin = LineJoin.Round;
            line.StartCap = LineCap.Round;
            line.EndCap = LineCap.Round;
            for (int s = 0; s < segments.Count; s++)
            {
                List<PointF> seg = segments[s];
                if (seg.Count >= 2)
                {
                    float spanX = Math.Abs(seg[seg.Count - 1].X - seg[0].X);
                    if (spanX >= 8f)
                    {
                        using (GraphicsPath areaPath = new GraphicsPath())
                        {
                            areaPath.AddLines(seg.ToArray());
                            areaPath.AddLine(seg[seg.Count - 1].X, plot.Bottom, seg[0].X, plot.Bottom);
                            areaPath.CloseFigure();
                            g.FillPath(area, areaPath);
                        }
                    }
                    g.DrawLines(line, seg.ToArray());
                }
            }
        }

        PointF end = segments[segments.Count - 1][segments[segments.Count - 1].Count - 1];
        using (Brush ring = new SolidBrush(cardColor))
        using (Brush dot = new SolidBrush(accent))
        {
            g.FillEllipse(ring, end.X - 6f, end.Y - 6f, 12f, 12f);
            g.FillEllipse(dot, end.X - 3.5f, end.Y - 3.5f, 7f, 7f);
        }
        }

        PlaceTiles(g, plot, samples, from, to, livePercent, step, light, tiles);

        if (hoverX < plot.Left || hoverX > plot.Right) return;
        double span = (to - from).TotalSeconds;
        if (span <= 0) return;
        DateTime at = from.AddSeconds((hoverX - plot.Left) / (double)plot.Width * span);
        int hoverPercent = -1;
        if (livePercent >= 0 && (to - at).TotalSeconds <= 1) hoverPercent = livePercent;
        for (int i = 0; i < samples.Length; i++)
        {
            if (samples[i].Time <= at) hoverPercent = samples[i].Percent;
        }
        if (hoverPercent < 0) return;
        float hy = Y(plot, hoverPercent);
        using (Pen hoverPen = new Pen(Color.FromArgb(140, accent)))
            g.DrawLine(hoverPen, hoverX, plot.Top, hoverX, plot.Bottom);
        using (Brush ring = new SolidBrush(cardColor))
        using (Brush dot = new SolidBrush(accent))
        {
            g.FillEllipse(ring, hoverX - 6f, hy - 6f, 12f, 12f);
            g.FillEllipse(dot, hoverX - 3.5f, hy - 3.5f, 7f, 7f);
        }
        string caption = at.ToString("HH':'mm") + "   " + hoverPercent + "%";
        SizeF cap = g.MeasureString(caption, AxisFont);
        float bx = hoverX + 10;
        float by = hy - cap.Height - 10;
        if (bx + cap.Width + 12 > card.Right) bx = hoverX - cap.Width - 18;
        if (by < card.Top + 8) by = hy + 10;
        RectangleF box = new RectangleF(bx, by, cap.Width + 12, cap.Height + 6);
        using (GraphicsPath bubble = Round(Rectangle.Round(box), 8))
        using (Brush bubbleFill = new SolidBrush(light ? Color.FromArgb(250, 250, 250) : Color.FromArgb(28, 28, 28)))
        using (Pen bubblePen = new Pen(border))
        using (Brush ink = new SolidBrush(text))
        {
            g.FillPath(bubbleFill, bubble);
            g.DrawPath(bubblePen, bubble);
            g.DrawString(caption, AxisFont, ink, box.X + 6, box.Y + 3);
        }
    }

    static List<List<PointF>> BuildSegments(
        ChargeHistory.Sample[] samples, Rectangle plot, DateTime from, DateTime to, int livePercent)
    {
        List<List<PointF>> segments = new List<List<PointF>>();
        if (samples == null) samples = new ChargeHistory.Sample[0];
        int first = 0;
        while (first < samples.Length && samples[first].Time < from) first++;
        int begin = first;
        if (first > 0 && (from - samples[first - 1].Time).TotalMinutes <= 15) begin = first - 1;

        List<PointF> current = null;
        DateTime prev = DateTime.MinValue;
        int lastPercent = -1;
        for (int i = begin; i < samples.Length; i++)
        {
            if (samples[i].Time > to) break;
            if (current != null && (samples[i].Time - prev).TotalMinutes > 15)
            {
                if (current.Count > 0) segments.Add(current);
                current = null;
            }
            if (current == null) current = new List<PointF>();
            DateTime t = samples[i].Time < from ? from : samples[i].Time;
            current.Add(new PointF(X(plot, from, to, t), Y(plot, samples[i].Percent)));
            prev = samples[i].Time;
            lastPercent = samples[i].Percent;
        }
        if (current != null && lastPercent >= 0 && (to - prev).TotalMinutes <= 15)
        {
            int endPercent = livePercent >= 0 ? livePercent : lastPercent;
            float x = X(plot, from, to, to);
            float y = Y(plot, endPercent);
            if (current.Count > 0 && Math.Abs(current[current.Count - 1].X - x) < 3f)
                current[current.Count - 1] = new PointF(x, y);
            else if (prev < to)
                current.Add(new PointF(x, y));
        }
        if (current != null && current.Count > 0) segments.Add(current);
        if (segments.Count == 0 && livePercent >= 0)
        {
            List<PointF> only = new List<PointF>();
            only.Add(new PointF(X(plot, from, to, to), Y(plot, livePercent)));
            segments.Add(only);
        }
        return segments;
    }

    const int TileSize = 26;

    static void PlaceTiles(
        Graphics g, Rectangle plot, ChargeHistory.Sample[] samples, DateTime from, DateTime to,
        int livePercent, TimeSpan step, bool light, List<AppTile> tiles)
    {
        if (tiles == null || !AppDrain.Enabled) return;
        tiles.Clear();
        DateTime tick = Snap(from, step);
        if (tick < from) tick = tick.Add(step);
        while (tick <= to)
        {
            DateTime next = tick.Add(step);
            if (next > to) next = to;
            if (next <= tick)
            {
                tick = tick.Add(step);
                continue;
            }
            AppDrain.Use[] uses = AppDrain.TopUses(tick, next, 2);
            if (uses.Length > 0)
            {
                float lineY = LineAt(samples, plot, from, to, tick, livePercent);
                int need = uses.Length * (TileSize + 4) - 4;
                float spaceBelow = plot.Bottom - 4 - (lineY + 10);
                float spaceAbove = (lineY - 10) - plot.Top;
                bool below = spaceBelow >= need || spaceBelow >= spaceAbove;
                float y = below ? lineY + 10 : lineY - 10 - need;
                if (y < plot.Top + 2) y = plot.Top + 2;
                float tickX = X(plot, from, to, tick);
                long total = 0;
                for (int i = 0; i < uses.Length; i++) total += uses[i].MilliWattSeconds;
                double hours = (next - tick).TotalHours;
                for (int i = 0; i < uses.Length; i++)
                {
                    int x = (int)Math.Round(tickX - TileSize / 2f);
                    if (x < plot.Left + 2) x = plot.Left + 2;
                    if (x + TileSize > plot.Right - 2) x = plot.Right - 2 - TileSize;
                    Rectangle bounds = new Rectangle(x, (int)Math.Round(y), TileSize, TileSize);
                    bounds = Nudge(bounds, tiles, plot, below);
                    AppTile tile = new AppTile();
                    tile.Bounds = bounds;
                    tile.Name = uses[i].Name;
                    tile.Title = uses[i].Title;
                    tile.WattHours = uses[i].MilliWattSeconds / 3600000.0;
                    tile.Watts = hours > 0 ? tile.WattHours / hours : 0;
                    tile.Share = total > 0 ? uses[i].MilliWattSeconds / (double)total : 0;
                    tiles.Add(tile);
                    DrawAppTile(g, bounds, uses[i].Name, uses[i].Title, light);
                    y = bounds.Bottom + 4;
                }
            }
            tick = tick.Add(step);
        }
    }

    static Rectangle Nudge(Rectangle bounds, List<AppTile> tiles, Rectangle plot, bool below)
    {
        for (int pass = 0; pass < 6; pass++)
        {
            bool hit = false;
            for (int i = 0; i < tiles.Count; i++)
            {
                if (!tiles[i].Bounds.IntersectsWith(bounds)) continue;
                hit = true;
                break;
            }
            if (!hit) break;
            if (below) bounds.Y += TileSize + 4;
            else bounds.Y -= TileSize + 4;
            if (bounds.Bottom > plot.Bottom - 2 || bounds.Top < plot.Top + 2)
            {
                bounds.X -= TileSize + 6;
                if (bounds.X < plot.Left + 2) bounds.X = plot.Right - 2 - TileSize;
                if (below) bounds.Y = plot.Bottom - 2 - TileSize;
                else bounds.Y = plot.Top + 2;
            }
        }
        return bounds;
    }

    static void DrawAppTile(Graphics g, Rectangle bounds, string name, string title, bool light)
    {
        Color fill = light ? Color.FromArgb(244, 255, 255, 255) : Color.FromArgb(236, 32, 32, 32);
        Color border = light ? Color.FromArgb(210, 210, 210) : Color.FromArgb(92, 92, 92);
        using (GraphicsPath path = Round(bounds, 6))
        using (Brush brush = new SolidBrush(fill))
        using (Pen pen = new Pen(border))
        {
            g.FillPath(brush, path);
            g.DrawPath(pen, path);
        }
        Bitmap icon = AppDrain.IconFor(name);
        Rectangle inner = new Rectangle(bounds.X + 4, bounds.Y + 4, bounds.Width - 8, bounds.Height - 8);
        if (icon != null)
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(icon, inner);
        }
        else
        {
            string letter = title != null && title.Length > 0 ? title.Substring(0, 1) : "?";
            using (Brush brush = new SolidBrush(light ? Color.FromArgb(32, 32, 32) : Color.White))
                g.DrawString(letter, AxisFont, brush, bounds, AlignCenter);
        }
    }

    static void DrawFlyout(Graphics g, AppTile tile, Size view, bool light, Color text, Color muted)
    {
        int width = 210;
        int height = 76;
        int x = tile.Bounds.Right + 10;
        int y = tile.Bounds.Top - 8;
        if (x + width > view.Width - 12) x = tile.Bounds.Left - width - 10;
        if (y + height > view.Height - 12) y = view.Height - 12 - height;
        if (x < 8) x = 8;
        if (y < 8) y = 8;
        Rectangle box = new Rectangle(x, y, width, height);
        Color fill = light ? Color.FromArgb(252, 252, 252) : Color.FromArgb(44, 44, 44);
        Color border = light ? Color.FromArgb(216, 216, 216) : Color.FromArgb(78, 78, 78);
        using (GraphicsPath shadowPath = Round(new Rectangle(box.X + 1, box.Y + 2, box.Width, box.Height), 8))
        using (GraphicsPath path = Round(box, 8))
        using (Brush shadow = new SolidBrush(Color.FromArgb(light ? 28 : 70, 0, 0, 0)))
        using (Brush brush = new SolidBrush(fill))
        using (Pen pen = new Pen(border))
        {
            g.FillPath(shadow, shadowPath);
            g.FillPath(brush, path);
            g.DrawPath(pen, path);
        }
        Rectangle iconBox = new Rectangle(box.X + 12, box.Y + 16, 32, 32);
        DrawAppTile(g, iconBox, tile.Name, tile.Title, light);
        string power = tile.Watts.ToString("0.0", System.Globalization.CultureInfo.GetCultureInfo("ru-RU")) + " Вт";
        string energy = tile.WattHours.ToString("0.00", System.Globalization.CultureInfo.GetCultureInfo("ru-RU"))
            + " Вт·ч · " + ((int)Math.Round(tile.Share * 100)).ToString() + "%";
        using (Brush titleBrush = new SolidBrush(text))
        using (Brush bodyBrush = new SolidBrush(muted))
        {
            g.DrawString(tile.Title, SubFont, titleBrush, box.X + 54, box.Y + 12);
            g.DrawString(power, SubFont, titleBrush, box.X + 54, box.Y + 32);
            g.DrawString(energy, AxisFont, bodyBrush, box.X + 54, box.Y + 52);
        }
    }

    static float LineAt(
        ChargeHistory.Sample[] samples, Rectangle plot, DateTime from, DateTime to, DateTime t, int livePercent)
    {
        int percent = -1;
        if (samples != null)
        {
            for (int i = 0; i < samples.Length; i++)
            {
                if (samples[i].Time <= t) percent = samples[i].Percent;
            }
        }
        if (percent < 0) percent = livePercent;
        if (percent < 0) return plot.Top + plot.Height / 2f;
        return Y(plot, percent);
    }

    sealed class AppTile
    {
        public Rectangle Bounds;
        public string Name;
        public string Title;
        public double Watts;
        public double WattHours;
        public double Share;
    }

    static void DrawChip(Graphics g, Rectangle rect, string label, Color fill, Color ink, bool border)
    {
        using (GraphicsPath path = Round(rect, rect.Height))
        using (Brush brush = new SolidBrush(fill))
        {
            g.FillPath(brush, path);
            if (border)
            {
                using (Pen pen = new Pen(Color.FromArgb(214, 214, 214)))
                    g.DrawPath(pen, path);
            }
        }
        using (Brush brush = new SolidBrush(ink))
            g.DrawString(label, ChipFont, brush, rect, AlignCenter);
    }

    static Chrome Measure(Size size, int page)
    {
        Chrome chrome = new Chrome();
        int x = 24;
        int w = Math.Max(10, size.Width - 48);
        chrome.Header = new Rectangle(x, 16, w, 58);
        chrome.Tabs = new Rectangle[PageLabels.Length];
        int tabX = x;
        int tabY = chrome.Header.Bottom + 4;
        for (int i = 0; i < PageLabels.Length; i++)
        {
            int tw = TextWidth(PageLabels[i]) + 28;
            chrome.Tabs[i] = new Rectangle(tabX, tabY, tw, 32);
            tabX += tw;
        }
        int afterTabs = tabY + 36;
        if (page != 0)
        {
            chrome.List = new Rectangle(x, afterTabs, w, Math.Max(40, size.Height - afterTabs - 16));
            chrome.ChipRow = Rectangle.Empty;
            chrome.Toggles = new Rectangle[0];
            chrome.Chips = new Rectangle[0];
            chrome.Card = Rectangle.Empty;
            return chrome;
        }
        chrome.ChipRow = new Rectangle(x, afterTabs, w, 34);
        chrome.Toggles = new Rectangle[ToggleLabels.Length];
        int tx = x;
        int ty = chrome.ChipRow.Bottom + 10;
        for (int i = 0; i < ToggleLabels.Length; i++)
        {
            int tw = 44 + TextWidth(ToggleLabels[i]) + 18;
            if (tx > x && tx + tw > x + w)
            {
                tx = x;
                ty += 32;
            }
            chrome.Toggles[i] = new Rectangle(tx, ty, tw, 28);
            tx += tw + 16;
        }
        int top = ty + 28 + 12;
        chrome.Card = new Rectangle(x, top, w, Math.Max(40, size.Height - top - 20));
        chrome.Chips = new Rectangle[Spans.Length];
        int cursor = chrome.ChipRow.X;
        for (int i = 0; i < Spans.Length; i++)
        {
            int width = TextWidth(SpanLabel(Spans[i])) + 28;
            chrome.Chips[i] = new Rectangle(cursor, chrome.ChipRow.Y, width, chrome.ChipRow.Height);
            cursor += width + 8;
        }
        return chrome;
    }

    static Rectangle Plot(Rectangle card)
    {
        return new Rectangle(card.X + 48, card.Y + 14, Math.Max(10, card.Width - 64), Math.Max(10, card.Height - 44));
    }

    static string FitWidth(Graphics g, string text, Font font, float maxWidth)
    {
        if (text == null || text.Length == 0) return "";
        if (g.MeasureString(text, font).Width <= maxWidth) return text;
        string cut = text;
        while (cut.Length > 1 && g.MeasureString(cut + "…", font).Width > maxWidth)
            cut = cut.Substring(0, cut.Length - 1);
        return cut + "…";
    }

    static int TextWidth(string text)
    {
        EnsureFonts();
        return (int)Math.Ceiling(TextRenderer.MeasureText(text, ChipFont).Width * 0.82);
    }

    static float X(Rectangle plot, DateTime from, DateTime to, DateTime t)
    {
        double span = (to - from).TotalSeconds;
        if (span <= 0) return plot.Right;
        double u = (t - from).TotalSeconds / span;
        if (u < 0) u = 0;
        if (u > 1) u = 1;
        return plot.Left + (float)(u * plot.Width);
    }

    static float Y(Rectangle plot, int percent)
    {
        if (percent < 0) percent = 0;
        if (percent > 100) percent = 100;
        return plot.Top + (100 - percent) / 100f * plot.Height;
    }

    static TimeSpan Tick(int minutes)
    {
        if (minutes <= 30) return TimeSpan.FromMinutes(5);
        if (minutes <= 60) return TimeSpan.FromMinutes(15);
        if (minutes <= 180) return TimeSpan.FromMinutes(30);
        if (minutes <= 360) return TimeSpan.FromHours(1);
        if (minutes <= 720) return TimeSpan.FromHours(2);
        return TimeSpan.FromHours(4);
    }

    static DateTime Snap(DateTime t, TimeSpan step)
    {
        if (step.TotalHours >= 1)
        {
            int hours = (int)step.TotalHours;
            int hour = t.Hour - (t.Hour % hours);
            return new DateTime(t.Year, t.Month, t.Day, hour, 0, 0);
        }
        int mins = (int)step.TotalMinutes;
        if (mins < 1) mins = 1;
        int minute = t.Minute - (t.Minute % mins);
        return new DateTime(t.Year, t.Month, t.Day, t.Hour, minute, 0);
    }

    static string SpanLabel(int minutes)
    {
        if (minutes == 30) return "30 минут";
        if (minutes == 60) return "1 час";
        if (minutes == 180) return "3 часа";
        if (minutes == 360) return "6 часов";
        if (minutes == 720) return "12 часов";
        return "24 часа";
    }

    static Color Page(bool light)
    {
        return light ? Color.FromArgb(243, 243, 243) : Color.FromArgb(32, 32, 32);
    }

    static Color Accent(bool light)
    {
        Color color = Color.FromArgb(91, 209, 138);
        try
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM", false))
            {
                if (key != null)
                {
                    object value = key.GetValue("AccentColor");
                    if (value is int)
                    {
                        int n = (int)value;
                        color = Color.FromArgb(n & 255, (n >> 8) & 255, (n >> 16) & 255);
                    }
                }
            }
        }
        catch { }
        int max = Math.Max(color.R, Math.Max(color.G, color.B));
        int min = Math.Min(color.R, Math.Min(color.G, color.B));
        if (max - min < 28 || color.R + color.G + color.B < (light ? 80 : 180))
            color = Color.FromArgb(91, 209, 138);
        return color;
    }

    static bool Bright(Color color)
    {
        return color.R * 0.3 + color.G * 0.59 + color.B * 0.11 > 150;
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

    static void EnsureFonts()
    {
        if (SubFont != null) return;
        SubFont = new Font("Segoe UI", 10f, FontStyle.Regular, GraphicsUnit.Point);
        ChipFont = new Font("Segoe UI", 9f, FontStyle.Regular, GraphicsUnit.Point);
        AxisFont = new Font("Segoe UI", 8.5f, FontStyle.Regular, GraphicsUnit.Point);
        try { BigFont = new Font("Segoe UI Semibold", 28f, FontStyle.Regular, GraphicsUnit.Point); }
        catch { BigFont = new Font("Segoe UI", 28f, FontStyle.Bold, GraphicsUnit.Point); }
        AlignCenter = new StringFormat();
        AlignCenter.Alignment = StringAlignment.Center;
        AlignCenter.LineAlignment = StringAlignment.Center;
        AlignFar = new StringFormat();
        AlignFar.Alignment = StringAlignment.Far;
        AlignFar.LineAlignment = StringAlignment.Center;
    }

    void ApplyChrome()
    {
        _light = Power.LightTheme();
        BackColor = Page(_light);
        int dark = _light ? 0 : 1;
        try
        {
            Native.SetDarkTitle(Handle, dark);
        }
        catch { }
        Invalidate();
    }

    sealed class Chrome
    {
        public Rectangle Header;
        public Rectangle ChipRow;
        public Rectangle Card;
        public Rectangle[] Chips;
        public Rectangle[] Toggles;
        public Rectangle[] Tabs;
        public Rectangle List;
    }

    static readonly string[] PageLabels = { "Заряд", "Приложения", "Службы" };

    static readonly string[] ToggleLabels = {
        "Виджет на панели задач",
        "Отслеживать приложения",
        "Запускать вместе с Windows"
    };

    static void DrawTabs(Graphics g, Rectangle[] tabs, int page, bool light, Color text, Color muted)
    {
        if (tabs == null) return;
        Color accent = Accent(light);
        for (int i = 0; i < tabs.Length && i < PageLabels.Length; i++)
        {
            bool selected = i == page;
            using (Brush brush = new SolidBrush(selected ? text : muted))
                g.DrawString(PageLabels[i], SubFont, brush, tabs[i], AlignCenter);
            if (!selected) continue;
            using (Brush brush = new SolidBrush(accent))
                g.FillRectangle(brush, tabs[i].X + 8, tabs[i].Bottom - 3, Math.Max(8, tabs[i].Width - 16), 2);
        }
    }

    static void DrawUsage(Graphics g, Rectangle list, bool services, bool light, Color text, Color muted, ref int scroll)
    {
        AppDrain.Live[] rows = services ? AppDrain.CurrentServices() : AppDrain.CurrentApps();
            string empty = !AppDrain.Enabled
            ? "Отслеживание выключено"
            : (services
                ? "Службы появятся через пару секунд, когда батарея разряжается"
                : "Приложения появятся через пару секунд, когда батарея разряжается");
        if (rows.Length == 0)
        {
            using (Brush brush = new SolidBrush(muted))
                g.DrawString(empty, SubFont, brush, list, AlignCenter);
            scroll = 0;
            return;
        }
        using (Brush brush = new SolidBrush(muted))
            g.DrawString("Прямо сейчас", AxisFont, brush, list.X + 4, list.Y + 2);
        Rectangle body = new Rectangle(list.X, list.Y + 22, list.Width, Math.Max(10, list.Height - 22));
        int rowH = 48;
        int maxScroll = Math.Max(0, rows.Length * rowH - body.Height);
        if (scroll > maxScroll) scroll = maxScroll;
        if (scroll < 0) scroll = 0;
        g.SetClip(body);
        Color line = light ? Color.FromArgb(230, 230, 230) : Color.FromArgb(58, 58, 58);
        for (int i = 0; i < rows.Length; i++)
        {
            int y = body.Y - scroll + i * rowH;
            if (y + rowH < body.Y || y > body.Bottom) continue;
            Rectangle row = new Rectangle(body.X, y, body.Width, rowH);
            Rectangle icon = new Rectangle(row.X + 4, row.Y + 10, 28, 28);
            DrawAppTile(g, icon, rows[i].Name, rows[i].Title, light);
            using (Brush brush = new SolidBrush(text))
                g.DrawString(rows[i].Title, SubFont, brush, row.X + 44, row.Y + 14);
            Rectangle end = EndButton(row);
            DrawEndButton(g, end, light, muted, text);
            string watts = rows[i].Watts.ToString("0.0", System.Globalization.CultureInfo.GetCultureInfo("ru-RU")) + " Вт";
            SizeF size = g.MeasureString(watts, SubFont);
            using (Brush brush = new SolidBrush(text))
                g.DrawString(watts, SubFont, brush, end.X - size.Width - 12, row.Y + 14);
            using (Pen pen = new Pen(line))
                g.DrawLine(pen, row.X + 44, row.Bottom - 1, row.Right, row.Bottom - 1);
        }
        g.ResetClip();
    }

    static Rectangle EndButton(Rectangle row)
    {
        return new Rectangle(row.Right - 104, row.Y + 11, 92, 26);
    }

    static void DrawEndButton(Graphics g, Rectangle button, bool light, Color muted, Color text)
    {
        Color fill = light ? Color.FromArgb(232, 232, 232) : Color.FromArgb(58, 58, 58);
        using (GraphicsPath path = Round(button, 6))
        using (Brush brush = new SolidBrush(fill))
        using (Pen pen = new Pen(muted))
        {
            g.FillPath(brush, path);
            g.DrawPath(pen, path);
        }
        using (Brush brush = new SolidBrush(text))
            g.DrawString("Завершить", AxisFont, brush, button, AlignCenter);
    }

    void TryEnd(Chrome chrome, Point point)
    {
        int index = EndAt(chrome, point);
        if (index < 0) return;
        bool services = _page == 2;
        AppDrain.Live[] rows = services ? AppDrain.CurrentServices() : AppDrain.CurrentApps();
        if (index >= rows.Length) return;
        AppDrain.Close(rows[index].Name, rows[index].Title, services);
        Invalidate();
    }

    int EndAt(Chrome chrome, Point point)
    {
        if (_page == 0 || chrome.List.Width < 10) return -1;
        Rectangle body = new Rectangle(chrome.List.X, chrome.List.Y + 22, chrome.List.Width, Math.Max(10, chrome.List.Height - 22));
        if (!body.Contains(point)) return -1;
        AppDrain.Live[] rows = _page == 2 ? AppDrain.CurrentServices() : AppDrain.CurrentApps();
        int rowH = 48;
        int index = (point.Y - body.Y + _scroll) / rowH;
        if (index < 0 || index >= rows.Length) return -1;
        int y = body.Y - _scroll + index * rowH;
        Rectangle row = new Rectangle(body.X, y, body.Width, rowH);
        if (!EndButton(row).Contains(point)) return -1;
        return index;
    }

    static void DrawSwitch(Graphics g, Rectangle row, string label, bool on, bool light, Color accent, Color text)
    {
        Rectangle track = new Rectangle(row.X, row.Y + (row.Height - 18) / 2, 36, 18);
        Color trackColor = on ? accent : (light ? Color.FromArgb(198, 198, 198) : Color.FromArgb(78, 78, 78));
        using (GraphicsPath path = Round(track, track.Height))
        using (Brush brush = new SolidBrush(trackColor))
            g.FillPath(brush, path);
        int knob = 14;
        int kx = on ? track.Right - knob - 2 : track.X + 2;
        int ky = track.Y + 2;
        using (Brush brush = new SolidBrush(Color.White))
            g.FillEllipse(brush, kx, ky, knob, knob);
        using (Brush brush = new SolidBrush(text))
            g.DrawString(label, ChipFont, brush, track.Right + 8, row.Y + 5);
    }
}
