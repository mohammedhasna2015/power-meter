using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using WF = System.Windows.Forms;
using WinApp = global::Windows.ApplicationModel;
using Path = System.IO.Path;

namespace PowerMeter
{
    // ---------- Sensors ----------
    static class Native
    {
        [DllImport("nvml.dll")] public static extern int nvmlInit_v2();
        [DllImport("nvml.dll")] public static extern int nvmlShutdown();
        [DllImport("nvml.dll")] public static extern int nvmlDeviceGetCount_v2(out uint count);
        [DllImport("nvml.dll")] public static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
        [DllImport("nvml.dll")] public static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint milliwatts);
        [DllImport("kernel32.dll")] public static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        [DllImport("powrprof.dll")] public static extern int PowerDeterminePlatformRoleEx(int version);
        [DllImport("kernel32.dll")] public static extern bool QueryUnbiasedInterruptTime(out ulong time);
    }

    // Parts without a sensor get a typical value for the kind of machine.
    static class Machine
    {
        public static readonly bool Laptop = IsLaptop();
        public static double BaseW { get { return Laptop ? 5 : 25; } }            // board, disk, fans
        public static double Efficiency { get { return Laptop ? 0.88 : 0.85; } }  // power supply or charger
        static bool IsLaptop()
        {
#if TEST
            if (Environment.GetEnvironmentVariable("PM_LAPTOP") == "1") return true;
#endif
            try { int r = Native.PowerDeterminePlatformRoleEx(2); return r == 2 || r == 8; } // mobile, slate
            catch { return false; }
        }
    }

    class Reading
    {
        public double Dt;                 // seconds since the previous reading
        public double Slow;               // part of Dt spent waiting for the sensors
        public double Cpu, Ram, Gpu;      // watts
        public bool CpuEst, GpuEst;       // true when the value is estimated, not measured
        public double Battery;            // whole-laptop draw while on battery, else 0
        public double InnerScreen, OuterScreens;
    }

    class Sensors
    {
        List<PerformanceCounter> cpu, ram;
        List<IntPtr> gpus;
        double guessedGpu = -1, inner, outer;
        long idle0, total0;
        DateTime nextCpu = DateTime.MinValue, nextGpu = DateTime.MinValue, nextScreens = DateTime.MinValue;
#if TEST
        static readonly bool Off = Environment.GetEnvironmentVariable("PM_NOSENSOR") == "1";
#else
        const bool Off = false;
#endif

        public void Read(Reading r)
        {
            double load = CpuLoad();
            if (Off || !ReadCpu(r))
            {
                r.Cpu = Machine.Laptop ? 4 + load * 26 : 10 + load * 75;
                r.Ram = Machine.Laptop ? 1 : 3;
                r.CpuEst = true;
            }
            if (Off || !ReadGpu(r)) { r.Gpu = GuessGpu(); r.GpuEst = r.Gpu > 0; }
            if (Machine.Laptop) r.Battery = ReadBattery();
            if (DateTime.UtcNow >= nextScreens) { nextScreens = DateTime.UtcNow.AddMinutes(1); ReadScreens(); }
            r.InnerScreen = inner; r.OuterScreens = outer;
        }

        double CpuLoad()
        {
            long idle, kernel, user;
            if (!Native.GetSystemTimes(out idle, out kernel, out user)) return 0.1;
            long total = kernel + user, dt = total - total0, di = idle - idle0; // kernel time includes idle
            idle0 = idle; total0 = total;
            return dt <= 0 ? 0.1 : Math.Max(0, Math.Min(1, 1 - (double)di / dt));
        }

        // Intel RAPL energy counters, published by Windows on supported machines. No admin rights needed.
        bool ReadCpu(Reading r)
        {
            try
            {
                if (cpu == null)
                {
                    if (DateTime.UtcNow < nextCpu) return false;
                    nextCpu = DateTime.UtcNow.AddSeconds(30);
                    string[] names = new PerformanceCounterCategory("Energy Meter").GetInstanceNames();
                    List<PerformanceCounter> c = Open(names, "_PKG"), m = Open(names, "_DRAM");
                    if (c.Count == 0) return false;
                    foreach (PerformanceCounter x in c.Concat(m)) x.NextValue(); // the first value is always 0
                    cpu = c; ram = m;
                    return false;
                }
                r.Cpu = cpu.Sum(x => x.NextValue()) / 1000.0;
                r.Ram = ram.Sum(x => x.NextValue()) / 1000.0;
                return r.Cpu > 0;
            }
            catch { cpu = null; return false; }
        }

        static List<PerformanceCounter> Open(string[] names, string suffix)
        {
            return names.Where(n => n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                        .Select(n => new PerformanceCounter("Energy Meter", "Power", n, true)).ToList();
        }

        bool ReadGpu(Reading r)
        {
            try
            {
                if (gpus == null)
                {
                    if (DateTime.UtcNow < nextGpu) return false;
                    nextGpu = DateTime.UtcNow.AddSeconds(30);
                    if (Native.nvmlInit_v2() != 0) return false;
                    List<IntPtr> found = new List<IntPtr>();
                    uint n; IntPtr h;
                    if (Native.nvmlDeviceGetCount_v2(out n) == 0)
                        for (uint i = 0; i < n; i++) if (Native.nvmlDeviceGetHandleByIndex_v2(i, out h) == 0) found.Add(h);
                    if (found.Count == 0) { Native.nvmlShutdown(); return false; }
                    gpus = found;
                }
                double sum = 0;
                foreach (IntPtr g in gpus)
                {
                    uint mw;
                    int e = Native.nvmlDeviceGetPowerUsage(g, out mw);
                    if (e == 0) sum += mw / 1000.0;
                    else if (e == 3) { sum += Machine.Laptop ? 8 : 15; r.GpuEst = true; } // card has no power sensor
                    else { gpus = null; Native.nvmlShutdown(); return false; }
                }
                r.Gpu = sum;
                return true;
            }
            catch { gpus = null; return false; }
        }

        // Separate cards without a readable sensor. Built-in graphics are already part of the CPU value.
        double GuessGpu()
        {
            if (guessedGpu >= 0) return guessedGpu;
            guessedGpu = 0;
            foreach (ManagementBaseObject o in Wmi(@"root\cimv2", "SELECT Name FROM Win32_VideoController"))
            {
                string n = (o["Name"] as string ?? "").ToUpperInvariant();
                bool card = n.Contains("GEFORCE") || n.Contains("QUADRO") || n.Contains("NVIDIA") || n.Contains("RADEON RX") && !n.Contains("VEGA")
                    || n.Contains("RADEON PRO") || System.Text.RegularExpressions.Regex.IsMatch(n, @"ARC.* [AB]\d{3}");
                if (card) guessedGpu += Machine.Laptop ? 8 : 30;
            }
            return guessedGpu;
        }

        static double ReadBattery()
        {
#if TEST
            string fake = Environment.GetEnvironmentVariable("PM_BATTERY");
            if (!string.IsNullOrEmpty(fake)) return double.Parse(fake, CultureInfo.InvariantCulture);
#endif
            double w = 0;
            foreach (ManagementBaseObject o in Wmi(@"root\wmi", "SELECT Discharging, DischargeRate FROM BatteryStatus"))
                if (o["Discharging"] is bool && (bool)o["Discharging"]) w += Convert.ToDouble(o["DischargeRate"]) / 1000;
            return w > 0.5 && w < 400 ? w : 0;
        }

        // A screen's draw follows its area. 0.0152 W per square cm gives 31 W for a common 27-inch monitor.
        void ReadScreens()
        {
            Dictionary<string, bool> isInner = new Dictionary<string, bool>();
            foreach (ManagementBaseObject o in Wmi(@"root\wmi", "SELECT * FROM WmiMonitorConnectionParams"))
            {
                uint t = Convert.ToUInt32(o["VideoOutputTechnology"]);
                isInner[(string)o["InstanceName"]] = t == 0x80000000 || t == 6 || t == 11 || t == 13;
            }
            double i = 0, e = 0;
            foreach (ManagementBaseObject o in Wmi(@"root\wmi", "SELECT * FROM WmiMonitorBasicDisplayParams WHERE Active = TRUE"))
            {
                double area = Convert.ToDouble(o["MaxHorizontalImageSize"]) * Convert.ToDouble(o["MaxVerticalImageSize"]);
                bool built;
                isInner.TryGetValue((string)o["InstanceName"], out built);
                if (built) i += area > 0 ? area * 0.0065 : 4;
                else e += area > 0 ? area * 0.0152 : 25;
            }
            if (i + e == 0) { if (Machine.Laptop) i = 4; else e = 25; }
            inner = i; outer = e;
        }

        static List<ManagementBaseObject> Wmi(string scope, string query)
        {
            try { using (ManagementObjectSearcher s = new ManagementObjectSearcher(scope, query)) return s.Get().Cast<ManagementBaseObject>().ToList(); }
            catch { return new List<ManagementBaseObject>(); }
        }
    }

    // ---------- Microsoft Store package ----------
    // The Store version may not edit the registry or copy itself, so Windows manages its automatic start.
    static class StorePackage
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern int GetCurrentPackageFullName(ref int length, StringBuilder name);
        public static readonly bool Active = IsActive();
        static bool IsActive()
        {
            try { int n = 0; return GetCurrentPackageFullName(ref n, null) != 15700; } // APPMODEL_ERROR_NO_PACKAGE
            catch (EntryPointNotFoundException) { return false; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool LaunchedAtLogin()
        {
            try
            {
                WinApp.Activation.IActivatedEventArgs a = WinApp.AppInstance.GetActivatedEventArgs();
                return a != null && a.Kind == WinApp.Activation.ActivationKind.StartupTask;
            }
            catch { return false; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool AutoStart()
        {
            try { return On(Task.Run(() => Wait(WinApp.StartupTask.GetAsync("PowerMeterStartup")).State).Result); }
            catch { return false; }
        }

        // Returns the resulting state: Windows refuses to turn it on if the user turned it off in Settings.
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool SetAutoStart(bool on)
        {
            return On(Task.Run(() =>
            {
                WinApp.StartupTask t = Wait(WinApp.StartupTask.GetAsync("PowerMeterStartup"));
                if (on) return Wait(t.RequestEnableAsync());
                t.Disable();
                return t.State;
            }).Result);
        }

        static T Wait<T>(global::Windows.Foundation.IAsyncOperation<T> op)
        {
            for (int i = 0; op.Status == global::Windows.Foundation.AsyncStatus.Started && i < 500; i++) Thread.Sleep(20);
            return op.GetResults();
        }

        static bool On(WinApp.StartupTaskState s) { return s == WinApp.StartupTaskState.Enabled || (int)s == 4; } // 4: enabled by policy
    }

    // ---------- Language ----------
    static class Lang
    {
        public static bool Ar;
        public static string L(string ar, string en) { return Ar ? ar : en; }
        // In Main.xaml every translated value is written "Arabic|English".
        public static string Xaml(string x)
        {
            return System.Text.RegularExpressions.Regex.Replace(x, "\"([^\"|]*)\\|([^\"|]*)\"", m => "\"" + (Ar ? m.Groups[1].Value : m.Groups[2].Value) + "\"");
        }
    }

    // ---------- Data ----------
    class Day
    {
        public DateTime Date;
        public double Seconds, PcWh, MonWh, Price;
        public double Kwh { get { return (PcWh + MonWh) / 1000.0; } }
        public double Cost { get { return Kwh * Price; } }
    }

    class Store
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        public readonly string Dir;
        string Csv { get { return Path.Combine(Dir, "history.csv"); } }
        string Ini { get { return Path.Combine(Dir, "settings.ini"); } }

        public SortedDictionary<DateTime, Day> Days = new SortedDictionary<DateTime, Day>();
        public double Price = 0;
        public string Currency = "";
        public string SaveError;

        public Store(string dir)
        {
            Dir = dir;
            Directory.CreateDirectory(dir);
            if (!LoadCsv(Csv)) LoadCsv(Csv + ".bak");
            string lang = File.Exists(Ini) ? "ar" : CultureInfo.CurrentUICulture.TwoLetterISOLanguageName; // the first version was Arabic only
            if (File.Exists(Ini))
                foreach (string line in File.ReadAllLines(Ini))
                {
                    int i = line.IndexOf('=');
                    if (i < 0) continue;
                    string k = line.Substring(0, i), v = line.Substring(i + 1);
                    double d;
                    if (k == "currency") { Currency = v; continue; }
                    if (k == "lang") { lang = v; continue; }
                    if (!double.TryParse(v, NumberStyles.Float, Inv, out d)) continue;
                    if (k == "price") Price = d;
                }
            Lang.Ar = lang == "ar";
        }

        bool LoadCsv(string file)
        {
            if (!File.Exists(file)) return false;
            foreach (string line in File.ReadAllLines(file).Skip(1))
            {
                string[] p = line.Split(',');
                DateTime date; double s, a, b, c;
                if (p.Length < 5 || !DateTime.TryParseExact(p[0], "yyyy-MM-dd", Inv, DateTimeStyles.None, out date)) continue;
                if (double.TryParse(p[1], NumberStyles.Float, Inv, out s) && double.TryParse(p[2], NumberStyles.Float, Inv, out a)
                    && double.TryParse(p[3], NumberStyles.Float, Inv, out b) && double.TryParse(p[4], NumberStyles.Float, Inv, out c))
                    Days[date] = new Day { Date = date, Seconds = s, PcWh = a, MonWh = b, Price = c };
            }
            return Days.Count > 0;
        }

        public void SaveDays()
        {
            StringBuilder sb = new StringBuilder("date,seconds_on,pc_wh,monitor_wh,price_per_kwh,total_kwh,cost\r\n");
            foreach (Day d in Days.Values)
                sb.AppendFormat(Inv, "{0:yyyy-MM-dd},{1:0},{2:0.000},{3:0.000},{4},{5:0.0000},{6:0.0000}\r\n",
                    d.Date, d.Seconds, d.PcWh, d.MonWh, d.Price, d.Kwh, d.Cost);
            Write(Csv, sb.ToString());
        }

        public void SaveSettings()
        {
            Write(Ini, string.Format(Inv, "price={0}\r\ncurrency={1}\r\nlang={2}\r\n",
                Price, Currency, Lang.Ar ? "ar" : "en"));
        }

        // Write to a temp file, then swap, so a power cut never leaves half a file.
        void Write(string file, string text)
        {
            try
            {
                string tmp = file + ".tmp";
                using (FileStream fs = new FileStream(tmp, FileMode.Create))
                {
                    byte[] b = new UTF8Encoding(true).GetBytes(text);
                    fs.Write(b, 0, b.Length);
                    fs.Flush(true);
                }
                if (File.Exists(file)) File.Replace(tmp, file, file + ".bak"); else File.Move(tmp, file);
                SaveError = null;
            }
            catch (Exception e) { SaveError = e.Message; }
        }

        // A new price applies from today on. Earlier days keep theirs unless they never had one.
        public void SetPrice(double price)
        {
            Price = price;
            foreach (Day d in Days.Values)
                if (d.Date >= DateTime.Today || d.Price == 0) d.Price = price;
        }

        public Day Get(DateTime date)
        {
            Day d;
            if (!Days.TryGetValue(date, out d)) Days[date] = d = new Day { Date = date, Price = Price };
            return d;
        }
    }

    // ---------- App ----------
    class Program
    {
        const double SampleSeconds = 2, GapSeconds = 10, StandbyW = 0.5;
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "PowerMeter";
        static readonly string[] MonthNames = { "كانون الثاني", "شباط", "آذار", "نيسان", "أيار", "حزيران", "تموز", "آب", "أيلول", "تشرين الأول", "تشرين الثاني", "كانون الأول" };
        static readonly string[] DayNames = { "الأحد", "الاثنين", "الثلاثاء", "الأربعاء", "الخميس", "الجمعة", "السبت" };
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static string L(string ar, string en) { return Lang.L(ar, en); }
        static string MonthName(int m) { return Lang.Ar ? MonthNames[m - 1] : Inv.DateTimeFormat.GetMonthName(m); }
        static string DayName(DateTime d) { return Lang.Ar ? DayNames[(int)d.DayOfWeek] : Inv.DateTimeFormat.GetAbbreviatedDayName(d.DayOfWeek); }
        static string DM(DateTime d) { return Lang.Ar ? d.Day + "/" + d.Month : d.Day + " " + Inv.DateTimeFormat.GetAbbreviatedMonthName(d.Month); }
        static string Kwh { get { return L(" كيلو", " kWh"); } }
        static string Watt { get { return L(" واط", " W"); } }

        Application app;
        Window win;
        Store store;
        WF.NotifyIcon tray;
        DateTime month = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        DateTime lastDate = DateTime.Today;
        volatile bool stopping;
        bool exiting, displayOn = true;
        int ticks;
        string shot;

        [STAThread]
        static void Main(string[] args)
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "PowerMeter");
            string shotFile = null, id = "PowerMeter.Single";
#if TEST
            dir = args[0]; shotFile = args[1] == "none" ? null : args[1]; id += ".Test";
#endif
            bool first;
            using (Mutex mutex = new Mutex(true, id, out first))
            using (EventWaitHandle show = new EventWaitHandle(false, EventResetMode.AutoReset, id + ".Show"))
            {
                if (!first) { show.Set(); return; }
                new Program { shot = shotFile }.Run(dir, args.Contains("--tray") || StorePackage.Active && StorePackage.LaunchedAtLogin(), show);
                GC.KeepAlive(mutex);
            }
        }

        T El<T>(string name) where T : class { return (T)win.FindName(name); }
        void Txt(string name, string text) { El<TextBlock>(name).Text = text; }

        void Run(string dir, bool hidden, EventWaitHandle show)
        {
            store = new Store(dir);
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.SessionEnding += delegate { exiting = true; store.SaveDays(); };
            SystemEvents.PowerModeChanged += (o, e) => { if (e.Mode == PowerModes.Suspend) app.Dispatcher.Invoke(new Action(store.SaveDays)); };
            tray = new WF.NotifyIcon { Icon = System.Drawing.Icon.ExtractAssociatedIcon(typeof(Program).Assembly.Location), Visible = true };
            tray.MouseClick += (o, e) => { if (e.Button == WF.MouseButtons.Left) ShowWindow(); };
            BuildUi();

            new Thread(() => { while (true) { show.WaitOne(); app.Dispatcher.BeginInvoke(new Action(ShowWindow)); } }) { IsBackground = true }.Start();
            new Thread(SampleLoop) { IsBackground = true }.Start();

#if TEST
            string size = Environment.GetEnvironmentVariable("PM_SIZE");
            if (!string.IsNullOrEmpty(size)) { win.SizeToContent = SizeToContent.Manual; win.Width = int.Parse(size.Split('x')[0]); win.Height = int.Parse(size.Split('x')[1]); }
#endif
            if (!hidden) ShowWindow();
            app.Run();
            tray.Dispose();
        }

        // Runs at start and again when the language changes.
        void BuildUi()
        {
            Window old = win;
            using (StreamReader s = new StreamReader(typeof(Program).Assembly.GetManifestResourceStream("Main.xaml"), Encoding.UTF8))
                win = (Window)XamlReader.Parse(Lang.Xaml(s.ReadToEnd()));

            FillSettings();
            El<Button>("SaveBtn").Click += delegate { ApplySettings(); };
            El<Button>("LangBtn").Click += delegate { Lang.Ar = !Lang.Ar; store.SaveSettings(); BuildUi(); ShowWindow(); };
            El<Button>("PrevBtn").Click += delegate { month = month.AddMonths(-1); RenderMonth(); };
            El<Button>("NextBtn").Click += delegate { month = month.AddMonths(1); RenderMonth(); };
            El<Button>("FolderBtn").Click += delegate { Process.Start("explorer.exe", "\"" + store.Dir + "\""); };
            CheckBox auto = El<CheckBox>("AutoStart");
            if (StorePackage.Active) auto.IsChecked = StorePackage.AutoStart();
            else using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey)) auto.IsChecked = k != null && k.GetValue(RunName) != null;
            auto.Click += delegate { SetAutoStart(auto); };
            El<Canvas>("Chart").SizeChanged += delegate { RenderMonth(); };
            Window mine = win;
            win.Closing += (o, e) => { if (!exiting && mine == win) { e.Cancel = true; mine.Hide(); } };

            // The window handle exists even while hidden, so display on/off messages always arrive.
            IntPtr h = new WindowInteropHelper(win).EnsureHandle();
            HwndSource.FromHwnd(h).AddHook(Hook);
            Guid g = DisplayState;
            RegisterPowerSettingNotification(h, ref g, 0);

            WF.ContextMenuStrip menu = new WF.ContextMenuStrip { RightToLeft = Lang.Ar ? WF.RightToLeft.Yes : WF.RightToLeft.No };
            menu.Items.Add(L("فتح", "Open"), null, delegate { ShowWindow(); });
            menu.Items.Add(L("إيقاف التسجيل وخروج", "Stop recording and quit"), null, delegate { Quit(); });
            tray.ContextMenuStrip = menu;
            tray.Text = L("عداد الكهرباء", "Power Meter");

            RenderMonth();
            RenderTotals();
            if (old != null)
            {
                win.WindowStartupLocation = WindowStartupLocation.Manual;
                win.Left = old.Left; win.Top = old.Top; win.Width = old.Width; win.Height = old.Height;
                old.Close();
            }
        }

        void Quit()
        {
            exiting = true; stopping = true;
            store.SaveDays();
            app.Shutdown();
        }

        void ShowWindow()
        {
            win.Show();
            if (win.WindowState == WindowState.Minimized) win.WindowState = WindowState.Normal;
            win.Activate();
            RenderMonth();
        }

        // Seconds since boot, without time asleep.
        static double Awake() { ulong t; Native.QueryUnbiasedInterruptTime(out t); return t / 1e7; }

        void SampleLoop()
        {
            double last = Awake();
            Sensors sensors = new Sensors();
            while (!stopping)
            {
                Reading r = new Reading();
                double start = Awake();
#if TEST
                string slow = Environment.GetEnvironmentVariable("PM_SLOWSTART");
                if (!string.IsNullOrEmpty(slow) && ticks == 0) Thread.Sleep(int.Parse(slow));
#endif
                sensors.Read(r);
                double now = Awake();
                r.Dt = now - last;
                r.Slow = now - start;
                last = now;
                app.Dispatcher.BeginInvoke(new Action<Reading>(OnReading), r);
                Thread.Sleep(TimeSpan.FromSeconds(SampleSeconds));
            }
        }

        void OnReading(Reading r)
        {
            // Wall power = component power divided by power-supply efficiency.
            // On battery the laptop reports its whole draw, built-in screen included.
            double inner = displayOn ? r.InnerScreen : 0;
            double pc = r.Battery > 0 ? Math.Max(0, r.Battery - inner) / Machine.Efficiency
                : (r.Cpu + r.Ram + r.Gpu + Machine.BaseW) / Machine.Efficiency;
            double mon = displayOn ? inner / Machine.Efficiency + r.OuterScreens : (r.OuterScreens > 0 ? StandbyW : 0);

            Day d = store.Get(DateTime.Today);
            if (r.Dt - r.Slow < GapSeconds) // a long unexplained gap means standby: not counted. Slow sensors, common right after boot, are.
            {
                d.Seconds += r.Dt;
                d.PcWh += pc * r.Dt / 3600;
                d.MonWh += mon * r.Dt / 3600;
            }

            if (DateTime.Today != lastDate)
            {
                if (month.Year == lastDate.Year && month.Month == lastDate.Month) month = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
                lastDate = DateTime.Today;
            }

            ticks++;
            if (ticks % 15 == 0) store.SaveDays();
            tray.Text = string.Format(Inv, L("الآن {0:0} واط | اليوم {1:0.00} كيلو", "Now {0:0} W | Today {1:0.00} kWh"), pc + mon, d.Kwh);

            if (win.IsVisible)
            {
                Txt("NowW", N(pc + mon, "0"));
                Txt("NowPc", N(pc, "0") + Watt);
                Txt("NowMon", N(mon, "0") + Watt + (displayOn ? "" : L(" (مطفية)", " (off)")));
                string est = L(" (تقدير)", " (estimate)");
                Txt("NowParts", r.Battery > 0
                    ? L("مقاس من البطارية: ", "Measured at the battery: ") + N(r.Battery, "0.0") + Watt
                    : L("المعالج ", "CPU ") + N(r.Cpu, "0") + (r.CpuEst ? est : "") + (r.Gpu > 0 ? L(" · كرت الشاشة ", " · Graphics card ") + N(r.Gpu, "0") + (r.GpuEst ? est : "") : "")
                        + L(" · الرام ", " · Memory ") + N(r.Ram, "0") + (r.CpuEst ? est : "") + L(" · باقي القطع ", " · Other parts ") + N(Machine.BaseW, "0") + est
                        + L(" · والباقي ضياع مزود الطاقة", " · the rest is power-supply loss"));
                string warn = "";
                if (store.SaveError != null) warn += L("تعذر حفظ السجل (رح يحاول مرة ثانية): ", "Could not save the history (will retry): ") + store.SaveError;
                Txt("Warn", warn);
                El<TextBlock>("Warn").Visibility = warn == "" ? Visibility.Collapsed : Visibility.Visible;
                RenderTotals();
                if (ticks % 15 == 0) RenderMonth();
            }
            if (shot != null && ticks == 4) Shoot();
        }

        // ---------- Rendering ----------
        static string N(double v, string f) { return v.ToString(f, Inv); }
        static string Dur(double s) { int m = (int)(s / 60); return (m / 60) + L(" س ", "h ") + (m % 60) + L(" د", "m"); }
        string Money(double v) { return N(v, "#,0.00") + (store.Currency == "" ? "" : " " + store.Currency); }
        string Cost(Day d) { return d.Price > 0 ? Money(d.Cost) : "—"; }

        List<Day> DaysOf(DateTime m) { return store.Days.Values.Where(x => x.Date.Year == m.Year && x.Date.Month == m.Month).ToList(); }

        // Weeks run Saturday to Friday in Arabic and Monday to Sunday in English, and include days from the neighbouring month.
        static DateTime WeekStart(DateTime d) { return d.AddDays(-(((int)d.DayOfWeek + (Lang.Ar ? 1 : 6)) % 7)); }
        List<Day> WeekOf(DateTime start) { return store.Days.Values.Where(x => x.Date >= start && x.Date < start.AddDays(7)).ToList(); }

        void RenderTotals()
        {
            Day t = store.Get(DateTime.Today);
            Txt("TodayCost", t.Price > 0 ? Money(t.Cost) : L("حط سعر الكيلو", "Set a price"));
            Txt("TodayKwh", N(t.Kwh, "0.000") + Kwh);
            Txt("TodayOn", L("اشتغل ", "On for ") + Dur(t.Seconds));
            List<Day> wk = WeekOf(WeekStart(DateTime.Today));
            Txt("WeekCost", store.Price > 0 ? Money(wk.Sum(x => x.Cost)) : "—");
            Txt("WeekKwh", N(wk.Sum(x => x.Kwh), "0.00") + Kwh);
            Txt("WeekOn", L("اشتغل ", "On for ") + Dur(wk.Sum(x => x.Seconds)));
            List<Day> ds = DaysOf(DateTime.Today);
            double cost = ds.Sum(x => x.Cost), kwh = ds.Sum(x => x.Kwh);
            Txt("MonthCost", store.Price > 0 ? Money(cost) : "—");
            Txt("MonthKwh", N(kwh, "0.00") + Kwh);
            Txt("MonthAvg", L("معدل يوم التشغيل ", "Average day ") + N(kwh / Math.Max(1, ds.Count), "0.00") + Kwh);
        }

        static Brush B(string hex) { return (Brush)new BrushConverter().ConvertFromString(hex); }
        static readonly Brush Pc = B("#338ced"), Mon = B("#e76624"), Ink = B("#efefef"), Muted = B("#9c9c9c"), GridLine = B("#2e2e2e"), Hover = B("#14ffffff");

        void RenderMonth()
        {
            List<Day> ds = DaysOf(month);
            Txt("MonthTitle", MonthName(month.Month) + " " + month.Year);
            El<Button>("NextBtn").IsEnabled = month.AddMonths(1) <= DateTime.Today;
            RenderChart(ds);

            StackPanel rows = El<StackPanel>("Rows");
            rows.Children.Clear();
            if (ds.Count > 0) rows.Children.Add(Section(L("مجموع كل أسبوع (من السبت للجمعة)", "Weekly totals (Monday to Sunday)")));
            foreach (DateTime s in ds.Select(x => WeekStart(x.Date)).Distinct().Reverse())
            {
                DateTime e = s.AddDays(6);
                rows.Children.Add(SumRow(false, L("من ", "") + DM(s) + L(" لـ ", " to ") + DM(e), WeekOf(s)));
            }
            if (ds.Count > 0) rows.Children.Add(Section(L("كل يوم", "Every day")));
            foreach (Day d in Enumerable.Reverse(ds))
                rows.Children.Add(Row(false, DayName(d.Date) + " " + DM(d.Date), Dur(d.Seconds),
                    N(d.PcWh / 1000, "0.000"), N(d.MonWh / 1000, "0.000"), N(d.Kwh, "0.000"), Cost(d)));
            if (ds.Count == 0)
                rows.Children.Add(new TextBlock { Text = L("ما في تسجيل بهالشهر", "Nothing recorded this month"), Foreground = Muted, Margin = new Thickness(12) });
            Border total = El<Border>("TotalRow");
            total.Child = SumRow(true, L("مجموع الشهر (", "Month total (") + ds.Count + L(" يوم)", ds.Count == 1 ? " day)" : " days)"), ds);
        }

        UIElement SumRow(bool bold, string title, List<Day> ds)
        {
            return Row(bold, title, Dur(ds.Sum(x => x.Seconds)), N(ds.Sum(x => x.PcWh) / 1000, "0.000"),
                N(ds.Sum(x => x.MonWh) / 1000, "0.000"), N(ds.Sum(x => x.Kwh), "0.000"), ds.Any(x => x.Price > 0) ? Money(ds.Sum(x => x.Cost)) : "—");
        }

        static UIElement Section(string title)
        {
            return new TextBlock { Text = title, Foreground = Ink, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(12, 18, 12, 4) };
        }

        static UIElement Row(bool bold, params string[] cells)
        {
            Grid g = new Grid { Margin = new Thickness(12, 7, 12, 7) };
            for (int i = 0; i < cells.Length; i++)
            {
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(i == 0 ? 1.5 : 1, GridUnitType.Star) });
                TextBlock t = new TextBlock { Text = cells[i], Foreground = Ink, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal };
                Grid.SetColumn(t, i);
                g.Children.Add(t);
            }
            return new Border { Child = g, BorderBrush = GridLine, BorderThickness = new Thickness(0, 0, 0, bold ? 0 : 1) };
        }

        void RenderChart(List<Day> ds)
        {
            Canvas c = El<Canvas>("Chart");
            c.Children.Clear();
            double w = c.ActualWidth, h = c.ActualHeight, left = 44, bottom = 22, top = 8;
            if (w < 100 || h < 60) return;
            double plotH = h - bottom - top, max = ds.Count == 0 ? 1 : Math.Max(0.01, ds.Max(x => x.Kwh));
            double mag = Math.Pow(10, Math.Floor(Math.Log10(max / 3))), step = mag;
            foreach (double k in new[] { 1.0, 2, 5, 10 }) { step = k * mag; if (step * 4 >= max) break; }
            double yMax = Math.Ceiling(max / step - 1e-9) * step;
            for (double v = 0; v <= yMax + step / 2; v += step)
            {
                double y = top + plotH * (1 - v / yMax);
                c.Children.Add(new Line { X1 = left, X2 = w, Y1 = y, Y2 = y, Stroke = GridLine, StrokeThickness = 1, SnapsToDevicePixels = true });
                Label(c, N(v, "0.###"), 0, y - 8, left - 8, TextAlignment.Right);
            }
            int n = DateTime.DaysInMonth(month.Year, month.Month);
            double slot = (w - left) / n, bar = Math.Min(20, slot * 0.6);
            Dictionary<int, Day> by = ds.ToDictionary(x => x.Date.Day);
            for (int i = 1; i <= n; i++)
            {
                double x = left + slot * (i - 1);
                if (i == 1 || i % 5 == 0) Label(c, i.ToString(), x + slot / 2 - 15, h - bottom + 5, 30, TextAlignment.Center);
                Day d;
                if (!by.TryGetValue(i, out d)) continue;
                double hp = plotH * d.PcWh / 1000 / yMax, hm = plotH * d.MonWh / 1000 / yMax, bx = x + (slot - bar) / 2, y0 = top + plotH;
                bool gap = hm > 4 && hp > 4;
                Bar(c, bx, y0 - hp, bar, hp, Pc, 0);
                Bar(c, bx, y0 - hp - hm, bar, gap ? hm - 2 : hm, Mon, Math.Min(4, hm));
                Rectangle hit = new Rectangle { Width = slot, Height = plotH, Fill = Brushes.Transparent };
                hit.ToolTip = new ToolTip
                {
                    FlowDirection = Lang.Ar ? FlowDirection.RightToLeft : FlowDirection.LeftToRight, Background = B("#2a2a2a"), Foreground = Ink, BorderBrush = B("#444444"), Padding = new Thickness(10), FontSize = 13,
                    Content = DayName(d.Date) + " " + DM(d.Date) + L("\nاشتغل: ", "\nOn for: ") + Dur(d.Seconds)
                        + L("\nالجهاز: ", "\nComputer: ") + N(d.PcWh / 1000, "0.000") + Kwh + L("\nالشاشة: ", "\nScreen: ") + N(d.MonWh / 1000, "0.000") + Kwh + L("\nالمجموع: ", "\nTotal: ") + N(d.Kwh, "0.000") + Kwh + L("\nالتكلفة: ", "\nCost: ") + Cost(d)
                };
                ToolTipService.SetInitialShowDelay(hit, 0);
                hit.MouseEnter += delegate { hit.Fill = Hover; };
                hit.MouseLeave += delegate { hit.Fill = Brushes.Transparent; };
                Canvas.SetLeft(hit, x); Canvas.SetTop(hit, top);
                c.Children.Add(hit);
            }
        }

        static void Bar(Canvas c, double x, double y, double w, double h, Brush b, double r)
        {
            Border e = new Border { Width = w, Height = Math.Max(0, h), Background = b, CornerRadius = new CornerRadius(r, r, 0, 0) };
            Canvas.SetLeft(e, x); Canvas.SetTop(e, y);
            c.Children.Add(e);
        }

        static void Label(Canvas c, string s, double x, double y, double w, TextAlignment a)
        {
            TextBlock t = new TextBlock { Text = s, Width = w, TextAlignment = a, Foreground = Muted, FontSize = 11 };
            Canvas.SetLeft(t, x); Canvas.SetTop(t, y);
            c.Children.Add(t);
        }

        // ---------- Settings ----------
        void FillSettings()
        {
            El<TextBox>("Price").Text = N(store.Price, "0.####");
            El<TextBox>("Currency").Text = store.Currency;
        }

        bool Num(string box, double min, double max, out double v)
        {
            StringBuilder sb = new StringBuilder();
            foreach (char ch in El<TextBox>(box).Text.Trim())
                sb.Append(ch >= '\u0660' && ch <= '\u0669' ? (char)('0' + ch - '\u0660') : ch == ',' || ch == '\u066B' ? '.' : ch);
            return double.TryParse(sb.ToString(), NumberStyles.AllowDecimalPoint, Inv, out v) && v >= min && v <= max;
        }

        void ApplySettings()
        {
            double price;
            string err = !Num("Price", 0, 1e6, out price) ? L("سعر الكيلو مش رقم صحيح", "The price is not a valid number") : null;
            if (err != null) { Txt("SaveMsg", err); return; }
            store.Currency = El<TextBox>("Currency").Text.Trim();
            store.SetPrice(price);
            store.SaveSettings();
            string e = store.SaveError;
            store.SaveDays();
            e = e ?? store.SaveError;
            Txt("SaveMsg", e == null ? L("تم الحفظ ✓", "Saved ✓") : L("ما انحفظ: ", "Not saved: ") + e);
            FillSettings();
            RenderTotals();
            RenderMonth();
        }

        void SetAutoStart(CheckBox box)
        {
            try
            {
                if (StorePackage.Active)
                {
                    bool want = box.IsChecked == true, now = StorePackage.SetAutoStart(want);
                    box.IsChecked = now;
                    if (want && !now)
                    {
                        Txt("SaveMsg", L("فعّله من إعدادات ويندوز: التطبيقات ثم بدء التشغيل", "Turn it on in Windows Settings: Apps, then Startup"));
                        return;
                    }
                }
                else using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (box.IsChecked == true)
                    {
                        // Start from a stable copy beside the history, so moving this file breaks nothing.
                        string me = typeof(Program).Assembly.Location, copy = Path.Combine(store.Dir, "PowerMeter.exe");
                        if (!string.Equals(me, copy, StringComparison.OrdinalIgnoreCase)) File.Copy(me, copy, true);
                        k.SetValue(RunName, "\"" + copy + "\" --tray");
                    }
                    else k.DeleteValue(RunName, false);
                }
                Txt("SaveMsg", box.IsChecked == true ? L("رح يشتغل لحاله مع الويندوز ✓", "Will start with Windows ✓") : L("توقف التشغيل التلقائي", "Automatic start is off"));
            }
            catch (Exception e) { box.IsChecked = !box.IsChecked; Txt("SaveMsg", L("ما زبط: ", "That failed: ") + e.Message); }
        }

        // ---------- Display on/off ----------
        static readonly Guid DisplayState = new Guid("6fe69556-704a-47a0-8f24-c28d936fda47");
        [DllImport("user32.dll", SetLastError = true)]
        static extern IntPtr RegisterPowerSettingNotification(IntPtr hwnd, ref Guid setting, int flags);

        IntPtr Hook(IntPtr hwnd, int msg, IntPtr wp, IntPtr lp, ref bool handled)
        {
            if (msg == 0x218 && wp.ToInt32() == 0x8013) // WM_POWERBROADCAST / PBT_POWERSETTINGCHANGE
            {
                Guid g = (Guid)Marshal.PtrToStructure(lp, typeof(Guid));
                if (g == DisplayState) displayOn = Marshal.ReadInt32(lp, 20) != 0;
            }
            return IntPtr.Zero;
        }

        void Shoot()
        {
            FrameworkElement root = (FrameworkElement)win.Content;
            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(root);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using (FileStream f = File.Create(shot)) enc.Save(f);
            Quit();
        }
    }
}
