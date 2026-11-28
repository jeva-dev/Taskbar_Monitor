// Taskbar Monitor - live Upload / Download / CPU / GPU / Temps / RAM / Battery readout on the Windows 11 taskbar,
// on one or several displays. Compiles with the built-in .NET Framework 4.x compiler (C# 5) - see build.cmd.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;
using Microsoft.Win32;

namespace TaskbarMonitor
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            // Per-monitor DPI awareness so text is sharp and placed correctly on displays with different scaling.
            try { if (!Native.SetProcessDpiAwarenessContext(new IntPtr(-4))) Native.SetProcessDPIAware(); }
            catch (EntryPointNotFoundException) { Native.SetProcessDPIAware(); }

            string arg = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            if (arg == "--install") { Installer.Install(); return; }
            if (arg == "--uninstall") { Installer.Uninstall(); return; }

            // Double-clicking the built exe offers to install (or update) it.
            if (arg != "--run" && !Installer.IsRunningFromInstallDir())
            {
                DialogResult r = MessageBox.Show(
                    "Install Taskbar Monitor?\n\n" +
                    "It shows live network, CPU, GPU, temperatures, RAM and battery on your taskbar, " +
                    "starts automatically every time you sign in, and can be removed from " +
                    "Settings > Apps > Installed apps.\n\n(If it's already installed, this updates it and keeps your settings.)",
                    "Taskbar Monitor", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r == DialogResult.Yes) Installer.Install();
                return;
            }

            bool created;
            using (Mutex m = new Mutex(true, "Local\\TaskbarMonitor_SingleInstance", out created))
            {
                if (!created) return;
                Application.EnableVisualStyles();
                Application.Run(new MonitorApp());
            }
        }
    }

    // ------------------------------------------------------------------ Win32
    static class Native
    {
        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }
        [StructLayout(LayoutKind.Sequential)] public struct SIZE { public int cx, cy; public SIZE(int w, int h) { cx = w; cy = h; } }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] public struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);
        [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("user32.dll")] public static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dst, ref POINT pt, ref SIZE sz, IntPtr src, ref POINT srcPt, int key, ref BLENDFUNCTION blend, int flags);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);

        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        public const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10;
        public const int SW_HIDE = 0, SW_SHOWNA = 8;
        public const int WS_EX_TOPMOST = 0x8, WS_EX_TOOLWINDOW = 0x80, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x08000000;

        public static Rectangle WindowRect(IntPtr h)
        {
            RECT r;
            return GetWindowRect(h, out r) ? Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom) : Rectangle.Empty;
        }

        static float? systemDpi;
        public static float SystemDpi
        {
            get
            {
                if (!systemDpi.HasValue) using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) systemDpi = g.DpiX;
                return systemDpi.Value;
            }
        }

        public static float DpiOf(IntPtr h)
        {
            try { uint d = GetDpiForWindow(h); if (d > 0) return d; } catch (EntryPointNotFoundException) { }
            return SystemDpi;
        }
    }

    // ------------------------------------------------------------------ settings (HKCU\Software\TaskbarMonitor)
    enum Placement { LeftOfTray = 0, RightOfApps = 1, LeftOfApps = 2, LeftEdge = 3 }
    enum DisplayMode { MainOnly = 0, All = 1, Selected = 2 }

    class DisplaySettings { public Placement Position; public int OffsetX; }

    static class Settings
    {
        public static bool ShowTemps = true;
        public static bool ShowRam = true;
        public static DisplayMode Displays = DisplayMode.MainOnly;
        public static List<string> SelectedDisplays = new List<string>();
        static Placement legacyPosition = Placement.LeftOfTray;   // v1.1 stored one position for the main display
        static int legacyOffset;

        public static void Load()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(Installer.SettingsKey))
                {
                    if (k == null) return;
                    ShowTemps = GetInt(k, "ShowTemps", 1) != 0;
                    ShowRam = GetInt(k, "ShowRam", 1) != 0;
                    Displays = (DisplayMode)Clamp(GetInt(k, "DisplayMode", 0), 0, 2);
                    string[] sel = k.GetValue("SelectedDisplays") as string[];
                    SelectedDisplays = sel != null ? new List<string>(sel) : new List<string>();
                    legacyPosition = (Placement)Clamp(GetInt(k, "Position", 0), 0, 3);
                    legacyOffset = GetInt(k, "OffsetX", 0);
                }
            }
            catch { }
        }

        public static void Save()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(Installer.SettingsKey))
                {
                    k.SetValue("ShowTemps", ShowTemps ? 1 : 0, RegistryValueKind.DWord);
                    k.SetValue("ShowRam", ShowRam ? 1 : 0, RegistryValueKind.DWord);
                    k.SetValue("DisplayMode", (int)Displays, RegistryValueKind.DWord);
                    k.SetValue("SelectedDisplays", SelectedDisplays.ToArray(), RegistryValueKind.MultiString);
                }
            }
            catch { }
        }

        static string DisplayKey(string device) { return Installer.SettingsKey + @"\Displays\" + device.TrimStart('\\', '.'); }

        public static DisplaySettings ForDisplay(string device, bool primary)
        {
            DisplaySettings d = new DisplaySettings
            {
                Position = primary ? legacyPosition : Placement.LeftOfTray,
                OffsetX = primary ? legacyOffset : 0
            };
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(DisplayKey(device)))
                {
                    if (k != null)
                    {
                        d.Position = (Placement)Clamp(GetInt(k, "Position", (int)d.Position), 0, 3);
                        d.OffsetX = GetInt(k, "OffsetX", d.OffsetX);
                    }
                }
            }
            catch { }
            return d;
        }

        public static void SaveDisplay(string device, DisplaySettings d)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(DisplayKey(device)))
                {
                    k.SetValue("Position", (int)d.Position, RegistryValueKind.DWord);
                    k.SetValue("OffsetX", d.OffsetX, RegistryValueKind.DWord);
                }
            }
            catch { }
        }

        static int GetInt(RegistryKey k, string name, int def) { object v = k.GetValue(name); return v is int ? (int)v : def; }
        static int Clamp(int v, int lo, int hi) { return Math.Max(lo, Math.Min(hi, v)); }
    }

    // ------------------------------------------------------------------ install / uninstall
    static class Installer
    {
        const string AppName = "TaskbarMonitor";
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\TaskbarMonitor";
        public const string SettingsKey = @"Software\TaskbarMonitor";
        public const string Version = "1.2.0";

        static string InstallDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", AppName); }
        }
        static string InstalledExe { get { return Path.Combine(InstallDir, AppName + ".exe"); } }
        static string CurrentExe { get { return Process.GetCurrentProcess().MainModule.FileName; } }

        public static bool IsRunningFromInstallDir()
        {
            return string.Equals(Path.GetFullPath(CurrentExe), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase);
        }

        static void KillOtherInstances()
        {
            int me = Process.GetCurrentProcess().Id;
            foreach (Process p in Process.GetProcessesByName(AppName))
            {
                if (p.Id == me) continue;
                try { p.Kill(); p.WaitForExit(3000); } catch { }
            }
        }

        public static void Install()
        {
            try
            {
                KillOtherInstances();
                Directory.CreateDirectory(InstallDir);
                if (!IsRunningFromInstallDir()) File.Copy(CurrentExe, InstalledExe, true);

                string quoted = "\"" + InstalledExe + "\"";
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                    k.SetValue(AppName, quoted);

                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(UninstallKey))
                {
                    k.SetValue("DisplayName", "Taskbar Monitor");
                    k.SetValue("DisplayVersion", Version);
                    k.SetValue("Publisher", "Taskbar Monitor");
                    k.SetValue("DisplayIcon", InstalledExe);
                    k.SetValue("InstallLocation", InstallDir);
                    k.SetValue("UninstallString", quoted + " --uninstall");
                    k.SetValue("QuietUninstallString", quoted + " --uninstall --quiet");
                    k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                    k.SetValue("EstimatedSize", (int)Math.Max(1, new FileInfo(InstalledExe).Length / 1024), RegistryValueKind.DWord);
                    k.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
                }

                Process.Start(new ProcessStartInfo(InstalledExe) { UseShellExecute = false, WorkingDirectory = InstallDir });
                MessageBox.Show("Taskbar Monitor is installed and running.\n\n" +
                                "Right-click it > Displays to choose which monitors show it.\n" +
                                "Right-click it > Position to choose where it sits on that monitor; drag it to fine-tune.\n" +
                                "Click a section to open the matching tool.\n" +
                                "To remove it: Settings > Apps > Installed apps > Taskbar Monitor > Uninstall.",
                                "Taskbar Monitor", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Install failed:\n" + ex.Message, "Taskbar Monitor", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        public static void Uninstall()
        {
            string[] a = Environment.GetCommandLineArgs();
            bool quiet = a.Length > 2 && a[2].ToLowerInvariant() == "--quiet";
            if (!quiet)
            {
                DialogResult r = MessageBox.Show("Remove Taskbar Monitor from this PC?", "Taskbar Monitor",
                                                 MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r != DialogResult.Yes) return;
            }

            KillOtherInstances();
            try { using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey, true)) if (k != null) k.DeleteValue(AppName, false); } catch { }
            try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }
            try { Registry.CurrentUser.DeleteSubKeyTree(SettingsKey, false); } catch { }

            if (!quiet)
                MessageBox.Show("Taskbar Monitor has been removed.", "Taskbar Monitor", MessageBoxButtons.OK, MessageBoxIcon.Information);

            // The running exe can't delete itself, so a hidden cmd removes the folder after we exit.
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("cmd.exe",
                    "/c ping 127.0.0.1 -n 3 >nul & rmdir /s /q \"" + InstallDir + "\"");
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.WorkingDirectory = Path.GetTempPath();
                Process.Start(psi);
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------ GPU temperature (same source as Task Manager)
    static class GpuTemperature
    {
        [StructLayout(LayoutKind.Sequential)] struct ADAPTERINFO { public uint hAdapter; public uint LuidLow; public int LuidHigh; public uint NumSources; public int Precise; }
        [StructLayout(LayoutKind.Sequential)] struct ENUMADAPTERS2 { public uint NumAdapters; public IntPtr pAdapters; }
        [StructLayout(LayoutKind.Sequential)] struct QUERYADAPTERINFO { public uint hAdapter; public int Type; public IntPtr pData; public uint Size; }
        [StructLayout(LayoutKind.Sequential)] struct CLOSEADAPTER { public uint hAdapter; }
        [DllImport("gdi32.dll")] static extern int D3DKMTEnumAdapters2(ref ENUMADAPTERS2 e);
        [DllImport("gdi32.dll")] static extern int D3DKMTQueryAdapterInfo(ref QUERYADAPTERINFO q);
        [DllImport("gdi32.dll")] static extern int D3DKMTCloseAdapter(ref CLOSEADAPTER c);

        const int KMTQAITYPE_ADAPTERPERFDATA = 62;
        const int PERFDATA_SIZE = 64, TEMP_OFFSET = 56;   // D3DKMT_ADAPTER_PERFDATA.Temperature (deci-Celsius)

        static uint[] handles;
        static DateTime openedAt;
        static bool unsupported;

        public static float Read()
        {
            if (unsupported) return -1;
            try
            {
                if (handles == null || (DateTime.UtcNow - openedAt).TotalMinutes > 5) Open();
                float max = -1;
                IntPtr buf = Marshal.AllocHGlobal(PERFDATA_SIZE);
                try
                {
                    foreach (uint h in handles)
                    {
                        for (int i = 0; i < PERFDATA_SIZE; i += 4) Marshal.WriteInt32(buf, i, 0);
                        QUERYADAPTERINFO q = new QUERYADAPTERINFO { hAdapter = h, Type = KMTQAITYPE_ADAPTERPERFDATA, pData = buf, Size = PERFDATA_SIZE };
                        if (D3DKMTQueryAdapterInfo(ref q) != 0) continue;
                        int t = Marshal.ReadInt32(buf, TEMP_OFFSET);
                        if (t > 0 && t < 1500 && t / 10f > max) max = t / 10f;
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
                return max;
            }
            catch (EntryPointNotFoundException) { unsupported = true; return -1; }
            catch { return -1; }
        }

        static void Open()
        {
            Close();
            ENUMADAPTERS2 e = new ENUMADAPTERS2();
            if (D3DKMTEnumAdapters2(ref e) != 0 || e.NumAdapters == 0) { handles = new uint[0]; openedAt = DateTime.UtcNow; return; }
            int sz = Marshal.SizeOf(typeof(ADAPTERINFO));
            e.pAdapters = Marshal.AllocHGlobal(sz * (int)e.NumAdapters);
            try
            {
                List<uint> list = new List<uint>();
                if (D3DKMTEnumAdapters2(ref e) == 0)
                    for (int i = 0; i < e.NumAdapters; i++)
                        list.Add(((ADAPTERINFO)Marshal.PtrToStructure(new IntPtr(e.pAdapters.ToInt64() + i * sz), typeof(ADAPTERINFO))).hAdapter);
                handles = list.ToArray();
            }
            finally { Marshal.FreeHGlobal(e.pAdapters); }
            openedAt = DateTime.UtcNow;
        }

        static void Close()
        {
            if (handles == null) return;
            foreach (uint h in handles) { CLOSEADAPTER c = new CLOSEADAPTER { hAdapter = h }; try { D3DKMTCloseAdapter(ref c); } catch { } }
            handles = null;
        }
    }

    // ------------------------------------------------------------------ metrics (shared by all displays)
    class Metrics
    {
        [StructLayout(LayoutKind.Sequential)]
        class MEMORYSTATUSEX
        {
            public uint dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            public uint dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }
        [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX m);

        public double UpBps, DownBps;
        public float Cpu = -1, Gpu = -1;
        public float CpuTemp = -1, GpuTemp = -1;
        public int RamPct = -1;
        public double RamUsedGB, RamTotalGB;
        public int BatteryPct = -1;
        public string BatteryStatus = "";
        public bool BatteryLow;

        PerformanceCounter cpuCounter;
        readonly Dictionary<string, long[]> netPrev = new Dictionary<string, long[]>();
        readonly Stopwatch netClock = Stopwatch.StartNew();
        double netPrevTime;
        Dictionary<string, CounterSample> gpuPrev = new Dictionary<string, CounterSample>();
        bool gpuAvailable = true, thermalAvailable = true;

        public Metrics()
        {
            try { cpuCounter = new PerformanceCounter("Processor Information", "% Processor Utility", "_Total"); cpuCounter.NextValue(); }
            catch
            {
                try { cpuCounter = new PerformanceCounter("Processor", "% Processor Time", "_Total"); cpuCounter.NextValue(); }
                catch { cpuCounter = null; }
            }
        }

        public void Update()
        {
            UpdateNetwork();
            try { if (cpuCounter != null) Cpu = Math.Min(100f, Math.Max(0f, cpuCounter.NextValue())); } catch { Cpu = -1; }
            UpdateGpu();
            UpdateRam();
            if (Settings.ShowTemps) { UpdateCpuTemp(); GpuTemp = GpuTemperature.Read(); }
            UpdateBattery();
        }

        static bool SkipInterface(NetworkInterface ni)
        {
            if (ni.OperationalStatus != OperationalStatus.Up) return true;
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback || ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) return true;
            string d = (ni.Description + " " + ni.Name).ToLowerInvariant();
            string[] skip = { "virtual", "hyper-v", "vmware", "virtualbox", "pseudo", "loopback", "npcap", "filter", "vethernet", "wsl" };
            foreach (string s in skip) if (d.Contains(s)) return true;
            return false;
        }

        void UpdateNetwork()
        {
            double now = netClock.Elapsed.TotalSeconds;
            double dt = now - netPrevTime;
            long up = 0, down = 0;
            HashSet<string> seen = new HashSet<string>();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (SkipInterface(ni)) continue;
                    long sent, recv;
                    try { IPInterfaceStatistics st = ni.GetIPStatistics(); sent = st.BytesSent; recv = st.BytesReceived; }
                    catch { continue; }
                    seen.Add(ni.Id);
                    long[] prev;
                    if (netPrev.TryGetValue(ni.Id, out prev))
                    {
                        up += Math.Max(0, sent - prev[0]);
                        down += Math.Max(0, recv - prev[1]);
                    }
                    netPrev[ni.Id] = new long[] { sent, recv };
                }
            }
            catch { }
            List<string> gone = new List<string>();
            foreach (string id in netPrev.Keys) if (!seen.Contains(id)) gone.Add(id);
            foreach (string id in gone) netPrev.Remove(id);

            if (netPrevTime > 0 && dt > 0.05) { UpBps = up / dt; DownBps = down / dt; }
            netPrevTime = now;
        }

        // Matches Task Manager: per engine, sum utilisation of all processes; GPU % = busiest engine.
        void UpdateGpu()
        {
            if (!gpuAvailable) return;
            try
            {
                PerformanceCounterCategory cat = new PerformanceCounterCategory("GPU Engine");
                InstanceDataCollection util = cat.ReadCategory()["Utilization Percentage"];
                if (util == null) { Gpu = -1; return; }

                Dictionary<string, float> perEngine = new Dictionary<string, float>();
                Dictionary<string, CounterSample> next = new Dictionary<string, CounterSample>();
                foreach (InstanceData d in util.Values)
                {
                    string name = d.InstanceName;
                    CounterSample s = d.Sample;
                    next[name] = s;
                    CounterSample p;
                    if (!gpuPrev.TryGetValue(name, out p)) continue;
                    float v = CounterSample.Calculate(p, s);
                    if (float.IsNaN(v) || v < 0) continue;
                    int i = name.IndexOf("luid_", StringComparison.Ordinal);
                    string key = i >= 0 ? name.Substring(i) : name;
                    float cur;
                    perEngine.TryGetValue(key, out cur);
                    perEngine[key] = cur + v;
                }
                gpuPrev = next;
                float max = 0;
                foreach (float v in perEngine.Values) if (v > max) max = v;
                Gpu = Math.Min(100f, max);
            }
            catch (InvalidOperationException) { gpuAvailable = false; Gpu = -1; }
            catch { Gpu = -1; }
        }

        void UpdateRam()
        {
            try
            {
                MEMORYSTATUSEX m = new MEMORYSTATUSEX();
                if (!GlobalMemoryStatusEx(m)) { RamPct = -1; return; }
                RamPct = (int)m.dwMemoryLoad;
                RamTotalGB = m.ullTotalPhys / 1073741824.0;
                RamUsedGB = (m.ullTotalPhys - m.ullAvailPhys) / 1073741824.0;
            }
            catch { RamPct = -1; }
        }

        // ACPI thermal zone - readable without admin rights. Close to, but not exactly, the CPU package temperature.
        void UpdateCpuTemp()
        {
            if (!thermalAvailable) { CpuTemp = -1; return; }
            try
            {
                PerformanceCounterCategory cat = new PerformanceCounterCategory("Thermal Zone Information");
                InstanceDataCollection col = cat.ReadCategory()["Temperature"];
                float max = -1;
                if (col != null)
                    foreach (InstanceData d in col.Values)
                    {
                        float c = d.RawValue - 273.15f;
                        if (c > 0 && c < 150 && c > max) max = c;
                    }
                CpuTemp = max;
            }
            catch (InvalidOperationException) { thermalAvailable = false; CpuTemp = -1; }
            catch { CpuTemp = -1; }
        }

        void UpdateBattery()
        {
            PowerStatus ps = SystemInformation.PowerStatus;
            if ((ps.BatteryChargeStatus & BatteryChargeStatus.NoSystemBattery) != 0 ||
                ps.BatteryChargeStatus == BatteryChargeStatus.Unknown)
            {
                BatteryPct = -1; BatteryStatus = "AC power"; BatteryLow = false; return;
            }
            BatteryPct = (int)Math.Round(ps.BatteryLifePercent * 100);
            bool plugged = ps.PowerLineStatus == PowerLineStatus.Online;
            bool charging = (ps.BatteryChargeStatus & BatteryChargeStatus.Charging) != 0;
            if (charging) BatteryStatus = "Charging";
            else if (plugged) BatteryStatus = BatteryPct >= 95 ? "Full" : "Plugged in";
            else if (ps.BatteryLifeRemaining > 0)
            {
                TimeSpan t = TimeSpan.FromSeconds(ps.BatteryLifeRemaining);
                BatteryStatus = t.TotalHours >= 1 ? string.Format("{0}h {1:00}m", (int)t.TotalHours, t.Minutes) : string.Format("{0}m left", t.Minutes);
            }
            else BatteryStatus = "On battery";
            BatteryLow = !plugged && BatteryPct <= 20;
        }
    }

    // ------------------------------------------------------------------ taskbars and what's on them
    class TaskbarInfo
    {
        public IntPtr Hwnd;
        public bool Primary;
        public string Device;      // e.g. \\.\DISPLAY1
        public Rectangle Bar;
    }

    class TaskbarLayout
    {
        public int AppsLeft, AppsRight, LeftEdge, TrayLeft;

        public bool SameAs(TaskbarLayout o)
        {
            return o != null && o.AppsLeft == AppsLeft && o.AppsRight == AppsRight && o.LeftEdge == LeftEdge && o.TrayLeft == TrayLeft;
        }

        public static List<TaskbarInfo> EnumTaskbars()
        {
            List<TaskbarInfo> list = new List<TaskbarInfo>();
            IntPtr p = Native.FindWindow("Shell_TrayWnd", null);
            if (p != IntPtr.Zero) Add(list, p, true);
            IntPtr s = IntPtr.Zero;
            while ((s = Native.FindWindowEx(IntPtr.Zero, s, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
                Add(list, s, false);
            return list;
        }

        static void Add(List<TaskbarInfo> list, IntPtr h, bool primary)
        {
            Rectangle r = Native.WindowRect(h);
            if (r.Width <= 0 || r.Height <= 0) return;
            list.Add(new TaskbarInfo { Hwnd = h, Primary = primary, Bar = r, Device = Screen.FromRectangle(r).DeviceName });
        }

        // UI Automation read of Start / app icons / Widgets / tray positions. Runs on a background thread.
        public static TaskbarLayout Read(IntPtr hwnd, Rectangle bar)
        {
            try
            {
                CacheRequest cr = new CacheRequest();
                cr.Add(AutomationElement.ClassNameProperty);
                cr.Add(AutomationElement.AutomationIdProperty);
                cr.Add(AutomationElement.BoundingRectangleProperty);
                AutomationElementCollection found;
                using (cr.Activate())
                {
                    AutomationElement root = AutomationElement.FromHandle(hwnd);
                    found = root.FindAll(TreeScope.Descendants, Condition.TrueCondition);
                }

                int appsLeft = int.MaxValue, appsRight = int.MinValue, trayLeft = int.MaxValue, leftEdge = bar.Left;
                foreach (AutomationElement el in found)
                {
                    string cls = el.GetCachedPropertyValue(AutomationElement.ClassNameProperty) as string ?? "";
                    string id = el.GetCachedPropertyValue(AutomationElement.AutomationIdProperty) as string ?? "";
                    object ro = el.GetCachedPropertyValue(AutomationElement.BoundingRectangleProperty);
                    if (!(ro is System.Windows.Rect)) continue;
                    System.Windows.Rect r = (System.Windows.Rect)ro;
                    if (r.IsEmpty || r.Width <= 0) continue;
                    int l = (int)r.Left, rt = (int)r.Right;

                    if (id == "WidgetsButton")
                    {
                        if (l < bar.Left + bar.Width / 4) leftEdge = Math.Max(leftEdge, rt);
                    }
                    else if (cls == "Taskbar.TaskListButtonAutomationPeer" || id == "StartButton" || id == "SearchButton" || id == "TaskViewButton")
                    {
                        appsLeft = Math.Min(appsLeft, l);
                        appsRight = Math.Max(appsRight, rt);
                    }
                    else if (cls.StartsWith("SystemTray.", StringComparison.Ordinal) || cls == "TrayNotifyWnd")
                    {
                        if (l > bar.Left + bar.Width / 2) trayLeft = Math.Min(trayLeft, l);
                    }
                }
                if (appsLeft == int.MaxValue && trayLeft == int.MaxValue) return null;
                return new TaskbarLayout
                {
                    AppsLeft = appsLeft == int.MaxValue ? -1 : appsLeft,
                    AppsRight = appsRight == int.MinValue ? -1 : appsRight,
                    TrayLeft = trayLeft == int.MaxValue ? -1 : trayLeft,
                    LeftEdge = leftEdge
                };
            }
            catch { return null; }
        }
    }

    // ------------------------------------------------------------------ the app: one overlay per chosen display
    class MonitorApp : ApplicationContext
    {
        public class DisplayEntry { public string Device, Name; public bool Primary, HasTaskbar; }

        public readonly Metrics Metrics = new Metrics();
        readonly Control invoker = new Control();
        readonly System.Windows.Forms.Timer dataTimer = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer zTimer = new System.Windows.Forms.Timer();
        readonly System.Threading.Timer layoutTimer;
        readonly Dictionary<IntPtr, Overlay> overlays = new Dictionary<IntPtr, Overlay>();
        readonly ConcurrentDictionary<IntPtr, TaskbarLayout> layouts = new ConcurrentDictionary<IntPtr, TaskbarLayout>();
        volatile TaskbarInfo[] layoutTargets = new TaskbarInfo[0];
        int layoutBusy;

        public MonitorApp()
        {
            Settings.Load();
            invoker.CreateControl();
            Metrics.Update();
            Sync();
            RedrawAll();

            dataTimer.Interval = 1000;
            dataTimer.Tick += delegate { Metrics.Update(); Sync(); RedrawAll(); };
            dataTimer.Start();
            zTimer.Interval = 250;
            zTimer.Tick += delegate { foreach (Overlay o in overlays.Values) o.KeepOnTop(); };
            zTimer.Start();
            layoutTimer = new System.Threading.Timer(delegate { RefreshLayouts(); }, null, 0, 2000);
        }

        // ---------- which displays
        public bool IsEnabled(string device, bool primary)
        {
            switch (Settings.Displays)
            {
                case DisplayMode.All: return true;
                case DisplayMode.Selected: return Settings.SelectedDisplays.Contains(device);
                default: return primary;
            }
        }

        public List<DisplayEntry> ListDisplays()
        {
            HashSet<string> withBar = new HashSet<string>();
            foreach (TaskbarInfo t in TaskbarLayout.EnumTaskbars()) withBar.Add(t.Device);
            List<Screen> screens = new List<Screen>(Screen.AllScreens);
            screens.Sort(delegate(Screen a, Screen b) { return a.Primary != b.Primary ? (a.Primary ? -1 : 1) : a.Bounds.X.CompareTo(b.Bounds.X); });
            List<DisplayEntry> list = new List<DisplayEntry>();
            int n = 2;
            foreach (Screen s in screens)
                list.Add(new DisplayEntry
                {
                    Device = s.DeviceName,
                    Primary = s.Primary,
                    HasTaskbar = withBar.Contains(s.DeviceName),
                    Name = (s.Primary ? "Main display" : "Display " + (n++)) + "  (" + s.Bounds.Width + " \u00D7 " + s.Bounds.Height + ")"
                });
            return list;
        }

        public void SetDisplayMode(DisplayMode mode)
        {
            Settings.Displays = mode;
            SettingsChanged();
        }

        public void ToggleDisplay(string device)
        {
            List<string> on = new List<string>();
            foreach (DisplayEntry d in ListDisplays())
                if (d.HasTaskbar && IsEnabled(d.Device, d.Primary)) on.Add(d.Device);
            if (on.Contains(device)) on.Remove(device); else on.Add(device);
            if (on.Count == 0) { System.Media.SystemSounds.Beep.Play(); return; }   // keep at least one, or there'd be nothing left to right-click
            Settings.Displays = DisplayMode.Selected;
            Settings.SelectedDisplays = on;
            SettingsChanged();
        }

        public void SettingsChanged()
        {
            Settings.Save();
            Sync();
            RedrawAll();
            ThreadPool.QueueUserWorkItem(delegate { RefreshLayouts(); });
        }

        public void Quit()
        {
            dataTimer.Stop(); zTimer.Stop(); layoutTimer.Dispose();
            foreach (Overlay o in new List<Overlay>(overlays.Values)) o.Close();
            ExitThread();
        }

        // ---------- keep one overlay per enabled taskbar
        void Sync()
        {
            List<TaskbarInfo> bars = TaskbarLayout.EnumTaskbars();
            List<TaskbarInfo> enabled = new List<TaskbarInfo>();
            foreach (TaskbarInfo t in bars) if (IsEnabled(t.Device, t.Primary)) enabled.Add(t);
            if (enabled.Count == 0)                       // safety net: e.g. the selected monitor was unplugged
                foreach (TaskbarInfo t in bars) if (t.Primary) enabled.Add(t);

            HashSet<IntPtr> keep = new HashSet<IntPtr>();
            foreach (TaskbarInfo t in enabled)
            {
                keep.Add(t.Hwnd);
                Overlay o;
                if (overlays.TryGetValue(t.Hwnd, out o)) { o.Info = t; continue; }
                o = new Overlay(this, t);
                overlays[t.Hwnd] = o;
                o.Show();
            }
            foreach (IntPtr h in new List<IntPtr>(overlays.Keys))
                if (!keep.Contains(h)) { overlays[h].Close(); overlays.Remove(h); TaskbarLayout gone; layouts.TryRemove(h, out gone); }

            // The main taskbar's "left of tray" spot is known without UI Automation; everything else needs it.
            List<TaskbarInfo> targets = new List<TaskbarInfo>();
            foreach (TaskbarInfo t in enabled)
                if (!(t.Primary && overlays[t.Hwnd].Position == Placement.LeftOfTray)) targets.Add(t);
            layoutTargets = targets.ToArray();
        }

        public void RedrawAll()
        {
            IntPtr fg = Native.GetForegroundWindow();
            string fullscreenDevice = FullscreenDevice(fg);
            bool light = LightTheme();
            foreach (Overlay o in overlays.Values)
            {
                TaskbarLayout l;
                layouts.TryGetValue(o.Info.Hwnd, out l);
                o.Redraw(Metrics, l, light, fullscreenDevice == o.Info.Device);
            }
        }

        void RefreshLayouts()
        {
            if (Interlocked.Exchange(ref layoutBusy, 1) == 1) return;
            try
            {
                bool changed = false;
                foreach (TaskbarInfo t in layoutTargets)
                {
                    Rectangle bar = Native.WindowRect(t.Hwnd);
                    if (bar.IsEmpty) continue;
                    TaskbarLayout l = TaskbarLayout.Read(t.Hwnd, bar);
                    if (l == null) continue;
                    TaskbarLayout old;
                    if (!layouts.TryGetValue(t.Hwnd, out old) || !l.SameAs(old)) changed = true;
                    layouts[t.Hwnd] = l;
                }
                if (changed && invoker.IsHandleCreated) invoker.BeginInvoke((MethodInvoker)RedrawAll);
            }
            finally { Interlocked.Exchange(ref layoutBusy, 0); }
        }

        // Device name of the screen where a fullscreen app/game is in front, or null.
        string FullscreenDevice(IntPtr fg)
        {
            if (fg == IntPtr.Zero) return null;
            foreach (Overlay o in overlays.Values) if (o.IsHandleCreated && o.Handle == fg) return null;
            StringBuilder sb = new StringBuilder(256);
            Native.GetClassName(fg, sb, sb.Capacity);
            string c = sb.ToString();
            if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd") return null;
            Rectangle r = Native.WindowRect(fg);
            Screen s = Screen.FromHandle(fg);
            return r.Contains(s.Bounds) ? s.DeviceName : null;
        }

        static bool LightTheme()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    object v = k == null ? null : k.GetValue("SystemUsesLightTheme");
                    return v is int && (int)v == 1;
                }
            }
            catch { return false; }
        }
    }

    // ------------------------------------------------------------------ one readout window on one taskbar
    class Overlay : Form
    {
        class Cell { public string Label = "", Value = "", Template = ""; public Color Color; public bool Secondary; }
        class Column { public Cell[] Rows; public string Action; public float GapBefore; public float X, W; }

        readonly MonitorApp app;
        public TaskbarInfo Info;
        readonly DisplaySettings ds;
        float scale = 1;

        bool mouseDown, dragging; int downCursorX, dragStartOffset;
        bool shown = true;
        int lastX, lastBaseX;
        List<Column> lastColumns = new List<Column>();

        ToolStripMenuItem posMenu, displaysMenu, tempsItem, ramItem;

        public Placement Position { get { return ds.Position; } }

        public Overlay(MonitorApp app, TaskbarInfo info)
        {
            this.app = app;
            Info = info;
            ds = Settings.ForDisplay(info.Device, info.Primary);
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(info.Bar.Left, info.Bar.Top);   // create the window on its own monitor
            Size = new Size(1, 1);
            Text = "Taskbar Monitor";
            BuildMenu();

            MouseDown += OnMouseDownHandler;
            MouseMove += OnMouseMoveHandler;
            MouseUp += OnMouseUpHandler;
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST;
                return cp;
            }
        }

        // ---------- right-click menu
        void BuildMenu()
        {
            ContextMenuStrip menu = new ContextMenuStrip();

            posMenu = new ToolStripMenuItem("Position on this display");
            string[] names = { "Left of tray (by the clock)", "Right of app icons", "Left of app icons (by Start)", "Left edge of taskbar" };
            for (int i = 0; i < names.Length; i++)
            {
                Placement p = (Placement)i;
                ToolStripMenuItem item = new ToolStripMenuItem(names[i]);
                item.Click += delegate { ds.Position = p; ds.OffsetX = 0; Settings.SaveDisplay(Info.Device, ds); app.SettingsChanged(); };
                posMenu.DropDownItems.Add(item);
            }
            posMenu.DropDownItems.Add(new ToolStripSeparator());
            posMenu.DropDownItems.Add("Undo drag adjustment", null, delegate { ds.OffsetX = 0; Settings.SaveDisplay(Info.Device, ds); app.SettingsChanged(); });

            displaysMenu = new ToolStripMenuItem("Displays");
            displaysMenu.DropDownItems.Add("-");   // filled when the menu opens

            tempsItem = new ToolStripMenuItem("Show temperatures");
            tempsItem.Click += delegate { Settings.ShowTemps = !Settings.ShowTemps; app.SettingsChanged(); };
            ramItem = new ToolStripMenuItem("Show RAM");
            ramItem.Click += delegate { Settings.ShowRam = !Settings.ShowRam; app.SettingsChanged(); };

            menu.Items.Add(displaysMenu);
            menu.Items.Add(posMenu);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(tempsItem);
            menu.Items.Add(ramItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Open Task Manager", null, delegate { Launch("taskmgr.exe"); });
            menu.Items.Add("Hide until next sign-in", null, delegate { app.Quit(); });

            menu.Opening += delegate
            {
                // Size the menu for this monitor's scaling.
                float dpi = Native.DpiOf(Info.Hwnd);
                Font font = new Font("Segoe UI", 9f * dpi / Native.SystemDpi);
                menu.Font = font; posMenu.DropDown.Font = font; displaysMenu.DropDown.Font = font;

                for (int i = 0; i < 4; i++) ((ToolStripMenuItem)posMenu.DropDownItems[i]).Checked = (int)ds.Position == i;
                posMenu.DropDownItems[5].Enabled = ds.OffsetX != 0;
                tempsItem.Checked = Settings.ShowTemps;
                ramItem.Checked = Settings.ShowRam;
                FillDisplaysMenu();
            };
            ContextMenuStrip = menu;
        }

        void FillDisplaysMenu()
        {
            ToolStripItemCollection items = displaysMenu.DropDownItems;
            items.Clear();

            ToolStripMenuItem mainOnly = new ToolStripMenuItem("Main display only");
            mainOnly.Checked = Settings.Displays == DisplayMode.MainOnly;
            mainOnly.Click += delegate { app.SetDisplayMode(DisplayMode.MainOnly); };
            ToolStripMenuItem all = new ToolStripMenuItem("All displays");
            all.Checked = Settings.Displays == DisplayMode.All;
            all.Click += delegate { app.SetDisplayMode(DisplayMode.All); };
            items.Add(mainOnly);
            items.Add(all);
            items.Add(new ToolStripSeparator());

            bool missingTaskbar = false;
            foreach (MonitorApp.DisplayEntry d in app.ListDisplays())
            {
                string device = d.Device;
                ToolStripMenuItem item = new ToolStripMenuItem(d.Name + (d.Device == Info.Device ? "  \u2190 this one" : "") + (d.HasTaskbar ? "" : "  (no taskbar)"));
                item.Checked = d.HasTaskbar && app.IsEnabled(d.Device, d.Primary);
                item.Enabled = d.HasTaskbar;
                item.Click += delegate { app.ToggleDisplay(device); };
                items.Add(item);
                if (!d.HasTaskbar) missingTaskbar = true;
            }
            if (missingTaskbar)
            {
                items.Add(new ToolStripSeparator());
                items.Add("Show taskbar on all displays\u2026", null, delegate { Launch("ms-settings:taskbar"); });
            }
        }

        static void Launch(string target)
        {
            try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch { }
        }

        // ---------- placement
        public void KeepOnTop()
        {
            if (!shown || dragging || !IsHandleCreated) return;
            Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }

        void SetShown(bool v)
        {
            if (v == shown) return;
            shown = v;
            Native.ShowWindow(Handle, v ? Native.SW_SHOWNA : Native.SW_HIDE);
        }

        int TrayLeft(Rectangle bar, TaskbarLayout l)
        {
            if (Info.Primary)
            {
                IntPtr notify = Native.FindWindowEx(Info.Hwnd, IntPtr.Zero, "TrayNotifyWnd", null);
                Rectangle n = notify != IntPtr.Zero ? Native.WindowRect(notify) : Rectangle.Empty;
                if (n.Width > 0 && n.Left > bar.Left) return n.Left;
            }
            if (l != null && l.TrayLeft > 0) return l.TrayLeft;
            return bar.Right - (int)((Info.Primary ? 300 : 120) * scale);       // fallback guess
        }

        int BaseX(Rectangle bar, TaskbarLayout l, int w)
        {
            int gap = (int)(8 * scale);
            switch (ds.Position)
            {
                case Placement.RightOfApps: if (l != null && l.AppsRight > 0) return l.AppsRight + gap; break;
                case Placement.LeftOfApps: if (l != null && l.AppsLeft > 0) return l.AppsLeft - w - gap; break;
                case Placement.LeftEdge: return (l != null ? l.LeftEdge : bar.Left) + gap;
            }
            return TrayLeft(bar, l) - w - gap;
        }

        // ---------- content
        static string Speed(double b)
        {
            if (b < 1024) return b.ToString("0") + " B/s";
            b /= 1024;
            if (b < 1000) return b.ToString(b < 100 ? "0.0" : "0") + " KB/s";
            b /= 1024;
            if (b < 1000) return b.ToString(b < 100 ? "0.0" : "0") + " MB/s";
            b /= 1024;
            return b.ToString("0.0") + " GB/s";
        }

        static string Pct(float v) { return v < 0 ? "--" : ((int)Math.Round(v)).ToString() + "%"; }
        static string Temp(float v) { return v < 0 ? "--" : ((int)Math.Round(v)).ToString() + "\u00B0C"; }
        static Cell C(string label, string value, string template, Color color) { return new Cell { Label = label, Value = value, Template = template, Color = color }; }
        static Cell S(string value, string template, Color color) { return new Cell { Value = value, Template = template, Color = color, Secondary = true }; }

        List<Column> BuildColumns(Metrics m, Color main, Color dim, Color hot, Color good)
        {
            float colGap = 12 * scale, tight = 6 * scale;
            List<Column> cols = new List<Column>();

            cols.Add(new Column
            {
                Rows = new[] { C("\u2191", Speed(m.UpBps), "999.9 KB/s", main), C("\u2193", Speed(m.DownBps), "999.9 KB/s", main) },
                Action = "ms-settings:network-status"
            });
            cols.Add(new Column
            {
                GapBefore = colGap,
                Rows = new[] { C("CPU", Pct(m.Cpu), "100%", m.Cpu >= 85 ? hot : main), C("GPU", Pct(m.Gpu), "100%", m.Gpu >= 85 ? hot : main) },
                Action = "taskmgr.exe"
            });
            if (Settings.ShowTemps)
                cols.Add(new Column
                {
                    GapBefore = tight,
                    Rows = new[] { C("", Temp(m.CpuTemp), "100\u00B0C", m.CpuTemp >= 90 ? hot : main), C("", Temp(m.GpuTemp), "100\u00B0C", m.GpuTemp >= 85 ? hot : main) },
                    Action = "taskmgr.exe"
                });
            if (Settings.ShowRam)
                cols.Add(new Column
                {
                    GapBefore = colGap,
                    Rows = new[] { C("RAM", Pct(m.RamPct), "100%", m.RamPct >= 90 ? hot : main),
                                   S(m.RamPct < 0 ? "--" : m.RamUsedGB.ToString("0.0") + " GB", "99.9 GB", dim) },
                    Action = "taskmgr.exe"
                });
            Color statusColor = m.BatteryStatus == "Charging" ? good : (m.BatteryLow ? hot : dim);
            cols.Add(new Column
            {
                GapBefore = colGap,
                Rows = new[] { C("BAT", m.BatteryPct < 0 ? "--" : m.BatteryPct + "%", "100%", m.BatteryLow ? hot : main),
                               S(m.BatteryStatus, "Plugged in", statusColor) },
                Action = "ms-settings:batterysaver"
            });
            return cols;
        }

        // ---------- drawing
        public void Redraw(Metrics m, TaskbarLayout layout, bool light, bool fullscreenHere)
        {
            if (!IsHandleCreated) return;
            Rectangle bar = Native.WindowRect(Info.Hwnd);
            if (bar.IsEmpty || bar.Width <= bar.Height || fullscreenHere) { SetShown(false); return; }
            Info.Bar = bar;
            scale = Native.DpiOf(Info.Hwnd) / 96f;

            Color main = light ? Color.FromArgb(255, 20, 20, 20) : Color.FromArgb(255, 255, 255, 255);
            Color dim = light ? Color.FromArgb(255, 90, 90, 90) : Color.FromArgb(255, 175, 175, 175);
            Color hot = light ? Color.FromArgb(255, 200, 40, 20) : Color.FromArgb(255, 255, 110, 90);
            Color good = light ? Color.FromArgb(255, 20, 130, 50) : Color.FromArgb(255, 110, 220, 130);

            List<Column> cols = BuildColumns(m, main, dim, hot, good);
            int h = bar.Height;

            using (Font f = new Font("Segoe UI", 11.5f * scale, FontStyle.Regular, GraphicsUnit.Pixel))
            using (Font fb = new Font("Segoe UI Semibold", 11.5f * scale, FontStyle.Regular, GraphicsUnit.Pixel))
            using (Bitmap measureBmp = new Bitmap(1, 1))
            using (Graphics mg = Graphics.FromImage(measureBmp))
            {
                StringFormat sf = StringFormat.GenericTypographic;
                float pad = 6 * scale, labelGap = 4 * scale;

                // Column widths come from fixed templates so the readout doesn't jitter as numbers change.
                float x = pad;
                foreach (Column col in cols)
                {
                    float lw = 0, vw = 0;
                    foreach (Cell c in col.Rows)
                    {
                        if (c.Label.Length > 0) lw = Math.Max(lw, mg.MeasureString(c.Label, f, 1000, sf).Width);
                        Font vf = c.Secondary ? f : fb;
                        vw = Math.Max(vw, Math.Max(mg.MeasureString(c.Template, vf, 1000, sf).Width, mg.MeasureString(c.Value, vf, 1000, sf).Width));
                    }
                    x += col.GapBefore;
                    col.X = x;
                    col.W = lw + (lw > 0 ? labelGap : 0) + vw;
                    x += col.W;
                }
                int w = (int)Math.Ceiling(x + pad);

                float lineH = f.GetHeight();
                float rowGap = 1 * scale;
                float top = (h - (lineH * 2 + rowGap)) / 2f;
                float[] rowY = { top, top + lineH + rowGap };

                int baseX = BaseX(bar, layout, w);
                int wx = Math.Max(bar.Left, Math.Min(bar.Right - w, baseX + ds.OffsetX));

                using (Bitmap bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.FromArgb(1, 0, 0, 0));   // alpha 1 = invisible but still clickable/draggable
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.SmoothingMode = SmoothingMode.AntiAlias;

                    using (Brush lb = new SolidBrush(dim))
                        foreach (Column col in cols)
                            for (int r = 0; r < col.Rows.Length; r++)
                            {
                                Cell c = col.Rows[r];
                                if (c.Label.Length > 0) g.DrawString(c.Label, f, lb, col.X, rowY[r], sf);
                                Font vf = c.Secondary ? f : fb;
                                float vw = g.MeasureString(c.Value, vf, 1000, sf).Width;
                                using (Brush vb = new SolidBrush(c.Color))
                                    g.DrawString(c.Value, vf, vb, col.X + col.W - vw, rowY[r], sf);   // right-aligned
                            }

                    ApplyBitmap(bmp, wx, bar.Top);
                }
                lastX = wx; lastBaseX = baseX;
                lastColumns = cols;
            }
            SetShown(true);
            KeepOnTop();
        }

        void ApplyBitmap(Bitmap bmp, int x, int y)
        {
            IntPtr screen = Native.GetDC(IntPtr.Zero);
            IntPtr mem = Native.CreateCompatibleDC(screen);
            IntPtr hbmp = bmp.GetHbitmap(Color.FromArgb(0));
            IntPtr old = Native.SelectObject(mem, hbmp);
            try
            {
                Native.POINT dst = new Native.POINT(x, y), src = new Native.POINT(0, 0);
                Native.SIZE size = new Native.SIZE(bmp.Width, bmp.Height);
                Native.BLENDFUNCTION blend = new Native.BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
                Native.UpdateLayeredWindow(Handle, screen, ref dst, ref size, mem, ref src, 0, ref blend, 2 /*ULW_ALPHA*/);
            }
            finally
            {
                Native.SelectObject(mem, old);
                Native.DeleteObject(hbmp);
                Native.DeleteDC(mem);
                Native.ReleaseDC(IntPtr.Zero, screen);
            }
        }

        // ---------- mouse: click a section to open its tool, drag to fine-tune the position
        Column HitTest(int localX)
        {
            float half = 6 * scale;
            foreach (Column c in lastColumns)
                if (localX >= c.X - half && localX <= c.X + c.W + half) return c;
            return null;
        }

        void OnMouseDownHandler(object s, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            mouseDown = true; dragging = false;
            downCursorX = Cursor.Position.X; dragStartOffset = ds.OffsetX;
            Capture = true;
        }

        void OnMouseMoveHandler(object s, MouseEventArgs e)
        {
            if (!mouseDown)
            {
                Cursor = HitTest(e.X) != null ? Cursors.Hand : Cursors.Default;
                return;
            }
            int dx = Cursor.Position.X - downCursorX;
            if (!dragging && Math.Abs(dx) < 5 * scale) return;     // small wobble still counts as a click
            dragging = true;
            Cursor = Cursors.SizeWE;
            ds.OffsetX = dragStartOffset + dx;
            app.RedrawAll();
        }

        void OnMouseUpHandler(object s, MouseEventArgs e)
        {
            if (!mouseDown) return;
            mouseDown = false; Capture = false;
            if (dragging)
            {
                dragging = false;
                ds.OffsetX = lastX - lastBaseX;    // keep the offset that actually took effect (after clamping)
                Settings.SaveDisplay(Info.Device, ds);
                Cursor = Cursors.Default;
                return;
            }
            Column hit = HitTest(e.X);
            if (hit != null) Launch(hit.Action);
        }
    }
}
