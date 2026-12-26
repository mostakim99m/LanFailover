// LAN Failover - system tray app, .NET Framework 4.8 / C# 5 compatible (csc v4.0.30319)
// Fails over from LAN to a backup adapter (USB modem/cellular or Wi-Fi) by changing
// IPv4 interface metrics. No adapter is ever disabled. LAN health is verified with a probe
// (TCP 443 by default, or ICMP) bound to the LAN source IP, pinned to the LAN gateway by
// temporary host routes.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("LAN Failover")]
[assembly: AssemblyProduct("LAN Failover")]
[assembly: AssemblyCompany("Mostakim Alam")]
[assembly: AssemblyCopyright("Developed by Mostakim Alam")]
[assembly: AssemblyVersion("1.1.0.0")]
[assembly: AssemblyFileVersion("1.1.0.0")]

namespace LanFailover
{
    static class Program
    {
        public const string ExitEventName = "LanFailoverTray_Exit";

        [STAThread]
        static void Main(string[] args)
        {
            // "LanFailover.exe --exit" asks the running copy to exit cleanly (used by the installer).
            if (args.Length > 0 && args[0].ToLowerInvariant() == "--exit")
            {
                try
                {
                    using (EventWaitHandle ev = EventWaitHandle.OpenExisting(ExitEventName)) ev.Set();
                    using (Mutex wait = new Mutex(false, "LanFailoverTray_SingleInstance"))
                    {
                        try { if (wait.WaitOne(15000)) wait.ReleaseMutex(); }
                        catch (AbandonedMutexException) { }
                    }
                }
                catch (Exception) { }
                return;
            }
            bool created;
            using (Mutex m = new Mutex(true, "LanFailoverTray_SingleInstance", out created))
            {
                if (!created)
                {
                    MessageBox.Show("LAN Failover is already running (check the system tray).", "LAN Failover");
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm());
            }
        }
    }

    // ------------------------------------------------------------ settings
    class Settings
    {
        public string LanId = "";
        public string BackupId = "";
        public bool BackupIsWifi = false;
        public bool ShowAll = false;
        public int IntervalSec = 5;
        public int FailThreshold = 3;
        public int RecoverThreshold = 5;
        public int TimeoutMs = 1500;
        public string Targets = "1.1.1.1,8.8.8.8,9.9.9.9";
        public string BackupTarget = "208.67.222.222";
        public bool AutoFailback = true;
        public int PrimaryMetric = 10;
        public int SecondaryMetric = 500;
        public bool AutoStart = false;
        public bool StartMinimized = false;
        public bool CloseToTray = true;
        public bool Notify = true;
        public bool RestoreOnExit = true;
        public bool Monitoring = true;
        public int Mode = 0; // 0 auto, 1 force LAN, 2 force backup
        public int ProbeMethod = 1; // 0 ICMP ping, 1 TCP 443 connect (default), 2 ICMP then TCP
        public bool ResetConnections = true;
        public int ThemeMode = 0; // 0 auto (Windows), 1 light, 2 dark

        public static string Dir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LanFailover"); }
        }
        public static string FilePath { get { return Path.Combine(Dir, "settings.ini"); } }

        public static Settings Load()
        {
            Settings s = new Settings();
            try
            {
                if (File.Exists(FilePath))
                {
                    Dictionary<string, string> d = new Dictionary<string, string>();
                    foreach (string line in File.ReadAllLines(FilePath))
                    {
                        int i = line.IndexOf('=');
                        if (i > 0) d[line.Substring(0, i).Trim()] = line.Substring(i + 1).Trim();
                    }
                    foreach (FieldInfo f in typeof(Settings).GetFields(BindingFlags.Public | BindingFlags.Instance))
                    {
                        string v;
                        if (d.TryGetValue(f.Name, out v))
                        {
                            try { f.SetValue(s, Convert.ChangeType(v, f.FieldType, CultureInfo.InvariantCulture)); }
                            catch (Exception) { }
                        }
                    }
                }
            }
            catch (Exception) { }
            if (s.IntervalSec < 2) s.IntervalSec = 2;
            if (s.FailThreshold < 1) s.FailThreshold = 1;
            if (s.RecoverThreshold < 1) s.RecoverThreshold = 1;
            return s;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                StringBuilder sb = new StringBuilder();
                foreach (FieldInfo f in typeof(Settings).GetFields(BindingFlags.Public | BindingFlags.Instance))
                    sb.AppendLine(f.Name + "=" + Convert.ToString(f.GetValue(this), CultureInfo.InvariantCulture));
                File.WriteAllText(FilePath, sb.ToString());
            }
            catch (Exception) { }
        }
    }

    // ------------------------------------------------------------ network helpers
    class AdapterItem
    {
        public string Id, Name, Desc, Kind;
        public IPAddress Ip, Gateway;
        public int Index;
        public bool Up;
        public override string ToString()
        {
            return Name + "  -  " + Desc + "  (" + (Ip != null ? Ip.ToString() : "no IPv4") + ")" + (Up ? "" : "  [down]");
        }
    }

    static class Net
    {
        [DllImport("iphlpapi.dll", SetLastError = true)]
        static extern IntPtr IcmpCreateFile();
        [DllImport("iphlpapi.dll", SetLastError = true)]
        static extern bool IcmpCloseHandle(IntPtr h);
        [DllImport("iphlpapi.dll", SetLastError = true)]
        static extern uint IcmpSendEcho2Ex(IntPtr h, IntPtr ev, IntPtr apc, IntPtr ctx, uint src, uint dst,
            byte[] data, ushort size, IntPtr opts, byte[] reply, uint replySize, uint timeout);

        static string SysExe(string name) { return Path.Combine(Environment.SystemDirectory, name); }

        public static int Run(string file, string args, out string output)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(file, args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    string o = p.StandardOutput.ReadToEnd();
                    string e = p.StandardError.ReadToEnd();
                    p.WaitForExit(10000);
                    output = (o + e).Trim();
                    return p.ExitCode;
                }
            }
            catch (Exception ex) { output = ex.Message; return -1; }
        }

        // metric 0 = automatic metric
        public static bool SetMetric(int ifIndex, int metric, out string output)
        {
            return Run(SysExe("netsh.exe"), "interface ipv4 set interface interface=" + ifIndex + " metric=" + metric, out output) == 0;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct ForwardRow
        {
            public uint Dest, Mask, Policy, NextHop, IfIndex, Type, Proto, Age, NextHopAS, Metric1, Metric2, Metric3, Metric4, Metric5;
        }
        [DllImport("iphlpapi.dll")]
        static extern uint CreateIpForwardEntry(ref ForwardRow r);
        [DllImport("iphlpapi.dll")]
        static extern uint DeleteIpForwardEntry(ref ForwardRow r);
        [DllImport("iphlpapi.dll")]
        static extern uint GetBestInterface(uint dest, out uint ifIndex);
        [DllImport("iphlpapi.dll")]
        static extern uint GetIpForwardTable(IntPtr table, ref int size, bool order);

        static List<ForwardRow> Routes()
        {
            var list = new List<ForwardRow>();
            int size = 0;
            GetIpForwardTable(IntPtr.Zero, ref size, false);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                size += 4096;
                IntPtr buf = Marshal.AllocHGlobal(size);
                try
                {
                    uint rc = GetIpForwardTable(buf, ref size, false);
                    if (rc == 122) continue;
                    if (rc != 0) return list;
                    int n = Marshal.ReadInt32(buf), rs = Marshal.SizeOf(typeof(ForwardRow));
                    for (int i = 0; i < n; i++) list.Add((ForwardRow)Marshal.PtrToStructure(new IntPtr(buf.ToInt64() + 4 + i * rs), typeof(ForwardRow)));
                    return list;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            return list;
        }

        static ForwardRow MakeRow(IPAddress dst, IPAddress gw, int ifIndex)
        {
            ForwardRow r = new ForwardRow();
            r.Dest = BitConverter.ToUInt32(dst.GetAddressBytes(), 0);
            r.Mask = 0xFFFFFFFF;
            r.NextHop = BitConverter.ToUInt32(gw.GetAddressBytes(), 0);
            r.IfIndex = (uint)ifIndex;
            r.Type = 4; r.Proto = 3; r.Metric1 = 1;
            r.Metric2 = r.Metric3 = r.Metric4 = r.Metric5 = 0xFFFFFFFF;
            return r;
        }

        // Pins dst to the adapter. The route's metric must be at least the adapter's interface metric (Windows
        // refuses it otherwise, error 87): with metric 1 the pin was never made, so a probe "through the LAN"
        // could follow the backup's route instead, and the LAN looked dead after it had come back.
        public static bool AddHostRoute(IPAddress dst, IPAddress gw, int ifIndex)
        {
            ForwardRow r = MakeRow(dst, gw, ifIndex);
            uint m = 1;
            foreach (ForwardRow x in Routes())
                if (x.IfIndex == (uint)ifIndex && x.Dest == 0 && x.Mask == 0 && x.Metric1 > m) m = x.Metric1;
            r.Metric1 = m;
            uint rc = CreateIpForwardEntry(ref r);
            if (rc == 87) { r.Metric1 = 9999; rc = CreateIpForwardEntry(ref r); }
            return rc == 0 || rc == 5010; // 5010: already there
        }

        // Removes the pin, and any pin to dst left behind on any adapter (for example with an old gateway after
        // the router came back), which would otherwise send the probe the wrong way for good.
        public static void DelHostRoute(IPAddress dst, IPAddress gw, int ifIndex)
        {
            uint d = BitConverter.ToUInt32(dst.GetAddressBytes(), 0);
            foreach (ForwardRow x in Routes())
            {
                if (x.Dest != d || x.Mask != 0xFFFFFFFF || x.Proto != 3) continue;
                ForwardRow y = x;
                DeleteIpForwardEntry(ref y);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct TcpRow { public uint State, LocalAddr, LocalPort, RemoteAddr, RemotePort; }
        [DllImport("iphlpapi.dll")]
        static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int af, int tableClass, uint reserved);
        [DllImport("iphlpapi.dll")]
        static extern uint SetTcpEntry(ref TcpRow row);

        // Reset ESTABLISHED IPv4 TCP connections whose local address is `local`.
        // Existing connections never change adapter on their own; resetting them makes
        // apps reconnect through the currently preferred adapter. Returns how many were reset.
        public static int ResetTcpOn(IPAddress local)
        {
            uint la = BitConverter.ToUInt32(local.GetAddressBytes(), 0);
            int count = 0, size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 5, 0); // 5 = TCP_TABLE_OWNER_PID_ALL
            for (int attempt = 0; attempt < 3; attempt++)
            {
                size += 8192;
                IntPtr buf = Marshal.AllocHGlobal(size);
                try
                {
                    uint rc = GetExtendedTcpTable(buf, ref size, false, 2, 5, 0);
                    if (rc == 122) continue; // buffer too small, retry with the new size
                    if (rc != 0) return count;
                    int n = Marshal.ReadInt32(buf);
                    for (int i = 0; i < n; i++)
                    {
                        IntPtr row = new IntPtr(buf.ToInt64() + 4 + i * 24);
                        uint state = (uint)Marshal.ReadInt32(row, 0);
                        uint laddr = (uint)Marshal.ReadInt32(row, 4);
                        if (state != 5 || laddr != la) continue; // 5 = ESTABLISHED
                        TcpRow r = new TcpRow();
                        r.State = 12; // DELETE_TCB
                        r.LocalAddr = laddr;
                        r.LocalPort = (uint)Marshal.ReadInt32(row, 8);
                        r.RemoteAddr = (uint)Marshal.ReadInt32(row, 12);
                        r.RemotePort = (uint)Marshal.ReadInt32(row, 16);
                        if (SetTcpEntry(ref r) == 0) count++;
                    }
                    return count;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            return count;
        }

        // Which interface Windows would use right now for general internet traffic.
        public static int BestInterface(IPAddress dst)
        {
            uint idx;
            if (GetBestInterface(BitConverter.ToUInt32(dst.GetAddressBytes(), 0), out idx) == 0) return (int)idx;
            return -1;
        }

        static readonly string[] VirtualKeys = { "virtual", "vmware", "vethernet", "hyper-v", "vpn", "tap-windows", "bluetooth",
            "wi-fi direct", "pseudo", "loopback", "wan miniport", "npcap", "teredo", "isatap", "tailscale", "zerotier", "wireguard" };
        static readonly string[] CellKeys = { "rndis", "remote ndis", "modem", "mobile broadband", "wwan", " lte ", " 4g ", " 5g ",
            "cellular", "huawei", "tether", "android", "iphone", "ncm" };

        static string Kind(NetworkInterface n)
        {
            string d = " " + (n.Name + " " + n.Description).ToLowerInvariant() + " ";
            foreach (string k in VirtualKeys) if (d.Contains(k)) return "Virtual";
            int t = (int)n.NetworkInterfaceType;
            if (n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) return "Wi-Fi";
            if (n.NetworkInterfaceType == NetworkInterfaceType.Ppp || n.NetworkInterfaceType == NetworkInterfaceType.Wman || t == 243 || t == 244)
                return "Cellular";
            foreach (string k in CellKeys) if (d.Contains(k)) return "Cellular";
            if (n.NetworkInterfaceType == NetworkInterfaceType.Ethernet || n.NetworkInterfaceType == NetworkInterfaceType.GigabitEthernet
                || n.NetworkInterfaceType == NetworkInterfaceType.FastEthernetT || n.NetworkInterfaceType == NetworkInterfaceType.FastEthernetFx) return "Ethernet";
            return "Other";
        }

        static AdapterItem Build(NetworkInterface n)
        {
            try
            {
                IPInterfaceProperties p = n.GetIPProperties();
                IPv4InterfaceProperties v4 = p.GetIPv4Properties();
                if (v4 == null) return null;
                AdapterItem a = new AdapterItem();
                a.Id = n.Id; a.Name = n.Name; a.Desc = n.Description; a.Kind = Kind(n);
                a.Index = v4.Index;
                a.Up = n.OperationalStatus == OperationalStatus.Up;
                foreach (UnicastIPAddressInformation u in p.UnicastAddresses)
                {
                    if (u.Address.AddressFamily == AddressFamily.InterNetwork && !u.Address.ToString().StartsWith("169.254"))
                    { a.Ip = u.Address; break; }
                }
                foreach (GatewayIPAddressInformation g in p.GatewayAddresses)
                {
                    if (g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))
                    { a.Gateway = g.Address; break; }
                }
                return a;
            }
            catch (Exception) { return null; }
        }

        public static List<AdapterItem> All()
        {
            List<AdapterItem> list = new List<AdapterItem>();
            foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.NetworkInterfaceType == NetworkInterfaceType.Loopback || n.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                AdapterItem a = Build(n);
                if (a != null) list.Add(a);
            }
            return list;
        }

        public static AdapterItem Find(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            foreach (AdapterItem a in All()) if (a.Id == id) return a;
            return null;
        }

        // ICMP echo bound to a source IP. Returns round-trip ms or -1.
        public static int Ping(IPAddress src, IPAddress dst, int timeout)
        {
            IntPtr h = IcmpCreateFile();
            if (h == IntPtr.Zero || h == new IntPtr(-1)) return -1;
            try
            {
                byte[] data = Encoding.ASCII.GetBytes("LanFailoverProbe0123456789abcd");
                byte[] reply = new byte[512];
                uint n = IcmpSendEcho2Ex(h, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    BitConverter.ToUInt32(src.GetAddressBytes(), 0), BitConverter.ToUInt32(dst.GetAddressBytes(), 0),
                    data, (ushort)data.Length, IntPtr.Zero, reply, (uint)reply.Length, (uint)timeout);
                if (n == 0) return -1;
                if (BitConverter.ToUInt32(reply, 4) != 0) return -1; // IP_SUCCESS only
                return (int)BitConverter.ToUInt32(reply, 8);
            }
            finally { IcmpCloseHandle(h); }
        }

        // TCP connect bound to a source IP (attributed to this app, so firewalls can whitelist it).
        // A refused connection still proves the path is up.
        public static int TcpProbe(IPAddress src, IPAddress dst, int port, int timeout)
        {
            Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            Stopwatch sw = Stopwatch.StartNew();
            try
            {
                s.Bind(new IPEndPoint(src, 0));
                IAsyncResult ar = s.BeginConnect(new IPEndPoint(dst, port), null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeout)) return -1;
                s.EndConnect(ar);
                return (int)sw.ElapsedMilliseconds;
            }
            catch (SocketException se)
            {
                if (se.ErrorCode == 10061) return (int)sw.ElapsedMilliseconds;
                return -1;
            }
            catch (Exception) { return -1; }
            finally { s.Close(); }
        }

        public static List<IPAddress> ParseTargets(string s)
        {
            List<IPAddress> l = new List<IPAddress>();
            if (s == null) return l;
            foreach (string p in s.Split(new char[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                IPAddress a;
                if (IPAddress.TryParse(p.Trim(), out a) && a.AddressFamily == AddressFamily.InterNetwork) l.Add(a);
            }
            return l;
        }
    }

    static class Theme
    {
        public static bool Dark;
        public static Color Bg, Surface, Input, Border, Text, Strong, Muted, Btn, BtnText, HeaderBg;

        public static void Init(int mode)
        {
            bool dark = mode == 2;
            if (mode == 0)
            {
                try
                {
                    object v = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1);
                    dark = (v is int) && ((int)v == 0);
                }
                catch (Exception) { }
            }
            Dark = dark;
            if (dark)
            {
                Bg = Color.FromArgb(26, 29, 37); Surface = Color.FromArgb(35, 40, 50); Input = Color.FromArgb(46, 52, 65);
                Border = Color.FromArgb(58, 65, 80); Text = Color.FromArgb(200, 206, 218); Strong = Color.FromArgb(240, 243, 248);
                Muted = Color.FromArgb(150, 158, 172); Btn = Color.FromArgb(54, 60, 75); BtnText = Color.FromArgb(225, 230, 240);
                HeaderBg = Color.FromArgb(20, 23, 30);
            }
            else
            {
                Bg = Color.FromArgb(243, 244, 247); Surface = Color.White; Input = Color.White;
                Border = Color.FromArgb(218, 222, 230); Text = Color.FromArgb(62, 68, 82); Strong = Color.FromArgb(24, 29, 40);
                Muted = Color.FromArgb(118, 125, 140); Btn = Color.FromArgb(228, 232, 239); BtnText = Color.FromArgb(55, 61, 75);
                HeaderBg = Color.White;
            }
        }
    }

    class ThemeColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground { get { return Theme.Surface; } }
        public override Color ImageMarginGradientBegin { get { return Theme.Surface; } }
        public override Color ImageMarginGradientMiddle { get { return Theme.Surface; } }
        public override Color ImageMarginGradientEnd { get { return Theme.Surface; } }
        public override Color MenuBorder { get { return Theme.Border; } }
        public override Color MenuItemBorder { get { return Theme.Border; } }
        public override Color MenuItemSelected { get { return Theme.Btn; } }
        public override Color MenuItemSelectedGradientBegin { get { return Theme.Btn; } }
        public override Color MenuItemSelectedGradientEnd { get { return Theme.Btn; } }
        public override Color SeparatorDark { get { return Theme.Border; } }
        public override Color SeparatorLight { get { return Theme.Surface; } }
        public override Color CheckBackground { get { return Color.FromArgb(0, 95, 170); } }
        public override Color CheckSelectedBackground { get { return Color.FromArgb(0, 110, 195); } }
        public override Color CheckPressedBackground { get { return Color.FromArgb(0, 110, 195); } }
    }

    class CheckResult
    {
        public AdapterItem Lan, Bk;
        public int LanMs = -1, BkMs = -1;
        public string LanErr, BkErr;
    }

    // ------------------------------------------------------------ small UI controls
    class BufPanel : Panel
    {
        public BufPanel() { DoubleBuffered = true; }
    }

    class Card : Panel
    {
        public Label TitleLbl, StatusLbl, Body;
        public Color Stripe = Color.Gray;
        public Card(string title, int w, int h)
        {
            DoubleBuffered = true;
            BackColor = Theme.Surface;
            Size = new Size(w, h);
            TitleLbl = new Label(); TitleLbl.Text = title; TitleLbl.ForeColor = Theme.Strong; TitleLbl.Font = new Font("Segoe UI Semibold", 11.5F);
            TitleLbl.SetBounds(18, 10, w - 150, 26); TitleLbl.BackColor = Theme.Surface;
            StatusLbl = new Label(); StatusLbl.TextAlign = ContentAlignment.MiddleRight; StatusLbl.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            StatusLbl.SetBounds(w - 130, 10, 116, 26); StatusLbl.BackColor = Theme.Surface;
            Body = new Label(); Body.SetBounds(18, 46, w - 34, h - 56); Body.BackColor = Theme.Surface;
            Body.ForeColor = Theme.Text; Body.Font = new Font("Segoe UI", 9.25F);
            Controls.Add(TitleLbl); Controls.Add(StatusLbl); Controls.Add(Body);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (Pen p = new Pen(Theme.Border)) e.Graphics.DrawRectangle(p, 0, 0, Width - 1, Height - 1);
            using (Brush b = new SolidBrush(Stripe)) e.Graphics.FillRectangle(b, 0, 0, 5, Height);
        }
    }

    // ------------------------------------------------------------ main form
    class MainForm : Form
    {
        static Color Bg { get { return Theme.Bg; } }
        static Color Dark { get { return Theme.HeaderBg; } }
        static readonly Color Accent = Color.FromArgb(0, 120, 212);
        static readonly Color Green = Color.FromArgb(34, 160, 80);
        static readonly Color Orange = Color.FromArgb(235, 130, 20);
        static readonly Color Red = Color.FromArgb(214, 56, 56);
        static Color Gray { get { return Theme.Muted; } }

        Settings S;
        AdapterItem lan, bk;
        bool activeBackup, busy, exiting, shownOnce, wantVisible = true;
        int failStreak, okStreak, lanMs = -1, bkMs = -1, checks, failovers, lanState = -1, bkState = -1;
        string lanErr, bkErr, lastSwitchText = "never", lastEvent = "";
        bool backupWarned;
        List<int> hist = new List<int>();
        System.Windows.Forms.Timer timer;
        List<AdapterItem> allAdapters = new List<AdapterItem>();

        // ui
        BufPanel header, graph;
        Color headerColor = Gray;
        Label hTitle, hSub, lblStats, lblEvent;
        Panel pgDash, pgSet, pgLog, pgAbout;
        Button navDash, navSet, navLog, navAbout, btnAuto, btnLan, btnBk, btnCheck, btnPause;
        Card cardLan, cardBk;
        RichTextBox rtb;
        NotifyIcon tray;
        ToolStripMenuItem miAuto, miLan, miBk, miPause;
        Icon icoLan, icoBk, icoBad, icoOff;
        ComboBox cbLan, cbBk, cbProbe, cbTheme;
        RadioButton rbUsb, rbWifi;
        CheckBox chkAll, chkFailback, chkAuto, chkMin, chkClose, chkNotify, chkRestore, chkReset;
        NumericUpDown numInt, numFail, numRec, numTmo, numPri, numSec;
        TextBox txtTargets, txtBkTarget;
        Label lblSaved;

        [DllImport("user32.dll", EntryPoint = "SetClassLongPtr")]
        static extern IntPtr SetClassLongPtr64(IntPtr h, int idx, IntPtr v);
        [DllImport("user32.dll", EntryPoint = "SetClassLong")]
        static extern int SetClassLong32(IntPtr h, int idx, int v);
        [DllImport("gdi32.dll")]
        static extern IntPtr CreateSolidBrush(int rgb);

        // Window-class background brush = what Windows paints before our own painting runs.
        // Default is white, which is the flash seen on restore. Make it the theme colour.
        void ClassBrush(Control c)
        {
            EventHandler h = delegate
            {
                try
                {
                    IntPtr br = CreateSolidBrush(ColorTranslator.ToWin32(Theme.Bg));
                    if (IntPtr.Size == 8) SetClassLongPtr64(c.Handle, -10, br); else SetClassLong32(c.Handle, -10, br.ToInt32());
                }
                catch (Exception) { }
            };
            if (c.IsHandleCreated) h(c, EventArgs.Empty);
            c.HandleCreated += h;
        }

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        static extern int SetWindowTheme(IntPtr hwnd, string app, string idlist);

        void DarkScroll(Control c)
        {
            if (!Theme.Dark) return;
            EventHandler h = delegate { try { SetWindowTheme(c.Handle, "DarkMode_Explorer", null); } catch (Exception) { } };
            if (c.IsHandleCreated) h(c, EventArgs.Empty);
            c.HandleCreated += h;
        }

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int val, int size);

        static string LogPath { get { return Path.Combine(Settings.Dir, "failover.log"); } }

        public MainForm()
        {
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            S = Settings.Load();
            Theme.Init(S.ThemeMode);
            S.AutoStart = AutostartExists();
            activeBackup = S.Mode == 2;
            wantVisible = !S.StartMinimized;

            Text = "LAN Failover";
            Font = new Font("Segoe UI", 9F);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(760, 600);
            DoubleBuffered = true;
            BackColor = Bg; ForeColor = Theme.Text;

            icoLan = MakeIcon(Green, "L"); icoBk = MakeIcon(Orange, "B");
            icoBad = MakeIcon(Red, "!"); icoOff = MakeIcon(Gray, "?");
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch (Exception) { Icon = icoLan; }

            BuildHeader(); BuildNav(); BuildDashboard(); BuildSettings(); BuildLog(); BuildAbout(); BuildTray();
            ShowPage(0);

            timer = new System.Windows.Forms.Timer();
            timer.Interval = S.IntervalSec * 1000;
            timer.Tick += delegate { CheckNow(); };

            FormClosing += OnClosing;
            Shown += OnShown;
            ClassBrush(this); ClassBrush(pgDash); ClassBrush(pgSet); ClassBrush(pgLog); ClassBrush(pgAbout);
            IntPtr h = Handle; // force handle creation so BeginInvoke works while hidden

            Thread exitWatch = new Thread(delegate()
            {
                try
                {
                    using (EventWaitHandle ev = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ExitEventName))
                    {
                        ev.WaitOne();
                        BeginInvoke(new MethodInvoker(ExitApp));
                    }
                }
                catch (Exception) { }
            });
            exitWatch.IsBackground = true;
            exitWatch.Start();
        }

        protected override void SetVisibleCore(bool value)
        {
            if (!shownOnce) { shownOnce = true; if (!wantVisible) value = false; }
            base.SetVisibleCore(value);
        }

        void OnShown(object sender, EventArgs e) { Startup(); }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { int tv = 1; DwmSetWindowAttribute(Handle, 3, ref tv, 4); } catch (Exception) { } // no min/restore animation
            if (Theme.Dark) { int dv = 1; try { DwmSetWindowAttribute(Handle, 20, ref dv, 4); DwmSetWindowAttribute(Handle, 19, ref dv, 4); } catch (Exception) { } }
            if (!startedUp && !Visible) { BeginInvoke(new MethodInvoker(Startup)); }
        }

        bool startedUp;
        void Startup()
        {
            if (startedUp) return;
            startedUp = true;
            Log("LAN Failover started. Mode: " + ModeText() + ".", 0);
            if (S.AutoStart) { string o; if (CreateAutostartTask(out o) != 0) Log("Could not update the autostart task: " + o, 2); }
            if (S.LanId == "") Log("No adapters configured yet - open Settings.", 2);
            else ApplyMetricsNow();
            UpdateUi();
            timer.Start();
            CheckNow();
        }

        // ---------------------------------------------------------- icons
        static Icon MakeIcon(Color c, string letter)
        {
            using (Bitmap b = new Bitmap(32, 32))
            using (Graphics g = Graphics.FromImage(b))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                using (Brush br = new SolidBrush(c)) g.FillEllipse(br, 1, 1, 30, 30);
                using (Font f = new Font("Segoe UI", 17, FontStyle.Bold, GraphicsUnit.Pixel))
                {
                    SizeF sz = g.MeasureString(letter, f);
                    g.DrawString(letter, f, Brushes.White, (32 - sz.Width) / 2f + 1, (32 - sz.Height) / 2f + 1);
                }
                return Icon.FromHandle(b.GetHicon());
            }
        }

        // ---------------------------------------------------------- ui helpers
        Label Lbl(Control p, string t, int x, int y, int w, int h, float size, FontStyle st, Color c)
        {
            Label l = new Label();
            l.Text = t; l.SetBounds(x, y, w, h); l.ForeColor = c;
            l.Font = new Font("Segoe UI", size, st);
            p.Controls.Add(l);
            return l;
        }

        Button Btn(Control p, string t, int x, int y, int w, int h, EventHandler ev)
        {
            Button b = new Button();
            b.Text = t; b.SetBounds(x, y, w, h);
            b.FlatStyle = FlatStyle.Flat; b.FlatAppearance.BorderSize = 0;
            b.BackColor = Accent; b.ForeColor = Color.White; b.Cursor = Cursors.Hand;
            b.Font = new Font("Segoe UI Semibold", 9F);
            b.Click += ev;
            p.Controls.Add(b);
            return b;
        }

        NumericUpDown Num(Control p, int x, int y, int w, int min, int max, int val)
        {
            NumericUpDown n = new NumericUpDown();
            n.SetBounds(x, y, w, 24); n.Minimum = min; n.Maximum = max; n.Value = Math.Max(min, Math.Min(max, val));
            p.Controls.Add(n);
            return n;
        }

        CheckBox Chk(Control p, string t, int x, int y, int w)
        {
            CheckBox c = new CheckBox();
            c.Text = t; c.SetBounds(x, y, w, 24); c.BackColor = Color.Transparent;
            p.Controls.Add(c);
            return c;
        }

        void Head(Control p, string t, int y)
        {
            Lbl(p, t, 16, y, 400, 24, 11F, FontStyle.Bold, Accent);
            Panel line = new Panel(); line.SetBounds(16, y + 26, 700, 1); line.BackColor = Theme.Border;
            p.Controls.Add(line);
        }

        Panel NewPage()
        {
            Panel p = new BufPanel();
            p.SetBounds(0, 128, 760, 472); p.BackColor = Bg; p.Visible = false;
            Controls.Add(p);
            return p;
        }

        // ---------------------------------------------------------- header / nav
        void BuildHeader()
        {
            header = new BufPanel();
            header.SetBounds(0, 0, 760, 88); header.BackColor = Dark;
            header.Paint += delegate(object s, PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (Brush glow = new SolidBrush(Color.FromArgb(60, headerColor))) e.Graphics.FillEllipse(glow, 20, 18, 52, 52);
                using (Brush b = new SolidBrush(headerColor)) e.Graphics.FillEllipse(b, 30, 28, 32, 32);
            };
            hTitle = Lbl(header, "Starting...", 90, 14, 640, 36, 19F, FontStyle.Bold, Theme.Strong);
            hTitle.BackColor = Color.Transparent;
            hSub = Lbl(header, "", 92, 52, 640, 22, 9.5F, FontStyle.Regular, Theme.Muted);
            hSub.BackColor = Color.Transparent;
            Controls.Add(header);
        }

        void BuildNav()
        {
            Panel nav = new BufPanel();
            nav.SetBounds(0, 88, 760, 40); nav.BackColor = Theme.Surface;
            navDash = NavBtn(nav, "Dashboard", 8, 0); navSet = NavBtn(nav, "Settings", 124, 1); navLog = NavBtn(nav, "Log", 240, 2); navAbout = NavBtn(nav, "About", 356, 3);
            Controls.Add(nav);
        }

        Button NavBtn(Panel p, string t, int x, int idx)
        {
            Button b = new Button();
            b.Text = t; b.SetBounds(x, 0, 116, 40); b.FlatStyle = FlatStyle.Flat; b.FlatAppearance.BorderSize = 0;
            b.Font = new Font("Segoe UI Semibold", 10F); b.Cursor = Cursors.Hand; b.BackColor = Theme.Surface; b.FlatAppearance.MouseOverBackColor = Theme.Btn;
            b.Click += delegate { ShowPage(idx); };
            p.Controls.Add(b);
            return b;
        }

        void ShowPage(int i)
        {
            pgDash.Visible = i == 0; pgSet.Visible = i == 1; pgLog.Visible = i == 2; pgAbout.Visible = i == 3;
            Button[] bs = { navDash, navSet, navLog, navAbout };
            for (int k = 0; k < 4; k++) { bs[k].ForeColor = k == i ? Accent : Theme.Text; }
            if (i == 1) PopulateAdapters();
        }

        // ---------------------------------------------------------- dashboard
        void BuildDashboard()
        {
            pgDash = NewPage();
            cardLan = new Card("LAN (primary)", 360, 156); cardLan.Location = new Point(16, 14);
            cardBk = new Card("Backup", 360, 156); cardBk.Location = new Point(384, 14);
            pgDash.Controls.Add(cardLan); pgDash.Controls.Add(cardBk);

            Lbl(pgDash, "SWITCHING", 16, 182, 200, 18, 8F, FontStyle.Bold, Gray);
            btnAuto = Btn(pgDash, "Automatic", 16, 202, 120, 34, delegate { SetMode(0); });
            btnLan = Btn(pgDash, "Force LAN", 142, 202, 120, 34, delegate { SetMode(1); });
            btnBk = Btn(pgDash, "Force Backup", 268, 202, 130, 34, delegate { SetMode(2); });
            btnCheck = Btn(pgDash, "Check now", 560, 202, 92, 34, delegate { CheckNow(); });
            btnPause = Btn(pgDash, "Pause", 658, 202, 86, 34, delegate { TogglePause(); });

            lblStats = Lbl(pgDash, "", 16, 250, 728, 22, 9.25F, FontStyle.Regular, Theme.Text);
            Lbl(pgDash, "LAN PROBE LATENCY (last 60 checks, red = failed)", 16, 284, 500, 18, 8F, FontStyle.Bold, Gray);
            graph = new BufPanel();
            graph.SetBounds(16, 304, 728, 120); graph.BackColor = Theme.Surface;
            graph.Paint += PaintGraph;
            pgDash.Controls.Add(graph);
            lblEvent = Lbl(pgDash, "", 16, 436, 728, 22, 9F, FontStyle.Italic, Gray);
        }

        void PaintGraph(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            int w = graph.Width, h = graph.Height;
            using (Pen p = new Pen(Theme.Border)) g.DrawRectangle(p, 0, 0, w - 1, h - 1);
            if (hist.Count == 0)
            {
                g.DrawString("Waiting for first check...", Font, Brushes.Gray, 14, 14);
                return;
            }
            float bw = (w - 20) / 60f;
            int start = 60 - hist.Count;
            for (int i = 0; i < hist.Count; i++)
            {
                float x = 10 + (start + i) * bw;
                int ms = hist[i];
                if (ms < 0)
                {
                    using (Brush b = new SolidBrush(Red)) g.FillRectangle(b, x, 8, Math.Max(2f, bw - 2), h - 16);
                }
                else
                {
                    float bh = Math.Max(4f, Math.Min(ms, 200) / 200f * (h - 24));
                    Color c = ms < 80 ? Green : (ms < 200 ? Orange : Red);
                    using (Brush b = new SolidBrush(c)) g.FillRectangle(b, x, h - 8 - bh, Math.Max(2f, bw - 2), bh);
                }
            }
        }

        // ---------------------------------------------------------- settings page
        void BuildSettings()
        {
            pgSet = NewPage();
            Panel sc = new BufPanel();
            sc.SetBounds(0, 0, 760, 420); sc.AutoScroll = true; sc.BackColor = Bg;
            pgSet.Controls.Add(sc);

            Head(sc, "Adapters", 10);
            Lbl(sc, "LAN adapter (primary) - never disabled, only its metric changes", 16, 44, 600, 18, 9F, FontStyle.Regular, Theme.Text);
            cbLan = new ComboBox(); cbLan.SetBounds(16, 64, 690, 24); cbLan.DropDownStyle = ComboBoxStyle.DropDownList; sc.Controls.Add(cbLan);

            Lbl(sc, "Backup type", 16, 100, 120, 18, 9F, FontStyle.Regular, Theme.Text);
            rbUsb = new RadioButton(); rbUsb.Text = "USB Modem / Cellular"; rbUsb.SetBounds(16, 120, 190, 24); sc.Controls.Add(rbUsb);
            rbWifi = new RadioButton(); rbWifi.Text = "Wi-Fi"; rbWifi.SetBounds(220, 120, 90, 24); sc.Controls.Add(rbWifi);
            chkAll = Chk(sc, "Show all adapters", 330, 120, 150);
            rbUsb.CheckedChanged += delegate { PopulateAdapters(); };
            chkAll.CheckedChanged += delegate { PopulateAdapters(); };
            Btn(sc, "Refresh", 606, 116, 100, 28, delegate { PopulateAdapters(); });

            Lbl(sc, "Backup adapter", 16, 152, 200, 18, 9F, FontStyle.Regular, Theme.Text);
            cbBk = new ComboBox(); cbBk.SetBounds(16, 172, 690, 24); cbBk.DropDownStyle = ComboBoxStyle.DropDownList; sc.Controls.Add(cbBk);

            Head(sc, "Failure detection", 214);
            Lbl(sc, "Check every (seconds)", 16, 252, 160, 20, 9F, FontStyle.Regular, Theme.Text);
            numInt = Num(sc, 190, 250, 70, 2, 600, S.IntervalSec);
            Lbl(sc, "Fail after (bad checks)", 300, 252, 150, 20, 9F, FontStyle.Regular, Theme.Text);
            numFail = Num(sc, 470, 250, 70, 1, 50, S.FailThreshold);
            Lbl(sc, "Fail back after (good checks)", 16, 286, 170, 20, 9F, FontStyle.Regular, Theme.Text);
            numRec = Num(sc, 190, 284, 70, 1, 100, S.RecoverThreshold);
            Lbl(sc, "Ping timeout (ms)", 300, 286, 150, 20, 9F, FontStyle.Regular, Theme.Text);
            numTmo = Num(sc, 470, 284, 70, 200, 10000, S.TimeoutMs);
            Lbl(sc, "Probe", 560, 286, 44, 20, 9F, FontStyle.Regular, Theme.Text);
            cbProbe = new ComboBox(); cbProbe.SetBounds(606, 284, 100, 24); cbProbe.DropDownStyle = ComboBoxStyle.DropDownList;
            cbProbe.Items.Add("ICMP ping"); cbProbe.Items.Add("TCP 443"); cbProbe.Items.Add("ICMP + TCP");
            sc.Controls.Add(cbProbe);

            Lbl(sc, "LAN probe targets (IPv4, comma separated; any reply = LAN is online)", 16, 322, 600, 18, 9F, FontStyle.Regular, Theme.Text);
            txtTargets = new TextBox(); txtTargets.SetBounds(16, 342, 690, 24); sc.Controls.Add(txtTargets);
            Lbl(sc, "Backup probe target (checked via the backup adapter)", 16, 376, 400, 18, 9F, FontStyle.Regular, Theme.Text);
            txtBkTarget = new TextBox(); txtBkTarget.SetBounds(16, 396, 300, 24); sc.Controls.Add(txtBkTarget);
            chkFailback = Chk(sc, "Automatically fail back to LAN when it recovers", 336, 396, 370);

            Head(sc, "Interface metrics (lower = preferred)", 438);
            Lbl(sc, "Preferred adapter", 16, 476, 140, 20, 9F, FontStyle.Regular, Theme.Text);
            numPri = Num(sc, 160, 474, 80, 1, 9999, S.PrimaryMetric);
            Lbl(sc, "Standby adapter", 300, 476, 140, 20, 9F, FontStyle.Regular, Theme.Text);
            numSec = Num(sc, 440, 474, 80, 2, 9999, S.SecondaryMetric);
            Lbl(sc, "Both adapters stay enabled; only their IPv4 interface metric is swapped.", 16, 504, 690, 20, 8.5F, FontStyle.Italic, Gray);

            Head(sc, "Application", 540);
            chkAuto = Chk(sc, "Start with Windows (admin scheduled task, no UAC prompt)", 16, 576, 450);
            chkMin = Chk(sc, "Start hidden in the system tray", 16, 604, 450);
            chkClose = Chk(sc, "Close button hides to tray instead of exiting", 16, 632, 450);
            chkNotify = Chk(sc, "Show tray notifications on switch", 16, 660, 450);
            chkRestore = Chk(sc, "Restore automatic interface metrics when exiting", 16, 688, 450);
            chkReset = Chk(sc, "Reset old TCP connections after a switch (moves open sites to the new path)", 16, 716, 600);
            Lbl(sc, "Theme", 500, 579, 50, 20, 9F, FontStyle.Regular, Theme.Text);
            cbTheme = new ComboBox(); cbTheme.SetBounds(556, 576, 150, 24); cbTheme.DropDownStyle = ComboBoxStyle.DropDownList;
            cbTheme.Items.Add("Auto (Windows)"); cbTheme.Items.Add("Light"); cbTheme.Items.Add("Dark");
            sc.Controls.Add(cbTheme);
            Lbl(sc, "applies after restart", 556, 604, 150, 18, 8.5F, FontStyle.Italic, Theme.Muted);
            sc.AutoScrollMinSize = new Size(0, 760);
            DarkScroll(sc);

            Panel bar = new BufPanel(); bar.SetBounds(0, 420, 760, 52); bar.BackColor = Theme.Surface;
            Btn(bar, "Save && Apply", 16, 10, 140, 32, SaveSettings);
            lblSaved = Lbl(bar, "", 170, 17, 560, 20, 9F, FontStyle.Regular, Green);
            pgSet.Controls.Add(bar);

            LoadUi();
            StyleInputs(pgSet);
        }

        void StyleInputs(Control root)
        {
            foreach (Control c in root.Controls)
            {
                if (c is ComboBox) { ComboBox cb = (ComboBox)c; cb.FlatStyle = FlatStyle.Flat; cb.BackColor = Theme.Input; cb.ForeColor = Theme.Strong; DarkScroll(cb); }
                else if (c is TextBox || c is NumericUpDown) { c.BackColor = Theme.Input; c.ForeColor = Theme.Strong; }
                else if (c is CheckBox || c is RadioButton) { c.ForeColor = Theme.Text; }
                if (c.HasChildren) StyleInputs(c);
            }
        }

        void LoadUi()
        {
            rbWifi.Checked = S.BackupIsWifi; rbUsb.Checked = !S.BackupIsWifi; chkAll.Checked = S.ShowAll;
            txtTargets.Text = S.Targets; txtBkTarget.Text = S.BackupTarget; chkFailback.Checked = S.AutoFailback;
            cbProbe.SelectedIndex = (S.ProbeMethod >= 0 && S.ProbeMethod <= 2) ? S.ProbeMethod : 0;
            cbTheme.SelectedIndex = (S.ThemeMode >= 0 && S.ThemeMode <= 2) ? S.ThemeMode : 0;
            chkAuto.Checked = S.AutoStart; chkMin.Checked = S.StartMinimized; chkClose.Checked = S.CloseToTray;
            chkNotify.Checked = S.Notify; chkRestore.Checked = S.RestoreOnExit; chkReset.Checked = S.ResetConnections;
        }

        void PopulateAdapters()
        {
            string selL = (cbLan.SelectedItem as AdapterItem) != null ? ((AdapterItem)cbLan.SelectedItem).Id : S.LanId;
            string selB = (cbBk.SelectedItem as AdapterItem) != null ? ((AdapterItem)cbBk.SelectedItem).Id : S.BackupId;
            allAdapters = Net.All();
            cbLan.Items.Clear(); cbBk.Items.Clear();
            foreach (AdapterItem a in allAdapters)
            {
                if (chkAll.Checked || a.Kind == "Ethernet") cbLan.Items.Add(a);
                bool ok = chkAll.Checked || (rbWifi.Checked ? a.Kind == "Wi-Fi" : (a.Kind == "Cellular" || a.Kind == "Ethernet"));
                if (ok) cbBk.Items.Add(a);
            }
            SelectById(cbLan, selL); SelectById(cbBk, selB);
        }

        static void SelectById(ComboBox cb, string id)
        {
            foreach (object o in cb.Items) if (((AdapterItem)o).Id == id) { cb.SelectedItem = o; return; }
        }

        void SaveSettings(object sender, EventArgs e)
        {
            AdapterItem nl = cbLan.SelectedItem as AdapterItem;
            AdapterItem nb = cbBk.SelectedItem as AdapterItem;
            if (nl == null) { MessageBox.Show("Please choose the LAN adapter.", "LAN Failover"); return; }
            if (nb != null && nb.Id == nl.Id) { MessageBox.Show("LAN and backup must be different adapters.", "LAN Failover"); return; }
            if (numPri.Value >= numSec.Value) { MessageBox.Show("Preferred metric must be lower than standby metric.", "LAN Failover"); return; }
            if (Net.ParseTargets(txtTargets.Text).Count == 0) { MessageBox.Show("Enter at least one valid IPv4 probe target.", "LAN Failover"); return; }
            if (Net.ParseTargets(txtBkTarget.Text).Count == 0) { MessageBox.Show("Enter a valid IPv4 backup probe target.", "LAN Failover"); return; }

            string newB = nb == null ? "" : nb.Id;
            if (S.LanId != nl.Id || S.BackupId != newB) { RestoreAuto(); }

            S.LanId = nl.Id; S.BackupId = newB; S.BackupIsWifi = rbWifi.Checked; S.ShowAll = chkAll.Checked;
            S.IntervalSec = (int)numInt.Value; S.FailThreshold = (int)numFail.Value; S.RecoverThreshold = (int)numRec.Value;
            S.TimeoutMs = (int)numTmo.Value; S.ProbeMethod = cbProbe.SelectedIndex < 0 ? 0 : cbProbe.SelectedIndex; S.Targets = txtTargets.Text.Trim(); S.BackupTarget = txtBkTarget.Text.Trim();
            S.AutoFailback = chkFailback.Checked; S.PrimaryMetric = (int)numPri.Value; S.SecondaryMetric = (int)numSec.Value;
            bool wantAuto = chkAuto.Checked;
            bool themeChanged = S.ThemeMode != cbTheme.SelectedIndex;
            S.ThemeMode = cbTheme.SelectedIndex < 0 ? 0 : cbTheme.SelectedIndex;
            S.StartMinimized = chkMin.Checked; S.CloseToTray = chkClose.Checked; S.Notify = chkNotify.Checked; S.RestoreOnExit = chkRestore.Checked; S.ResetConnections = chkReset.Checked;
            if (wantAuto != S.AutoStart) { S.AutoStart = wantAuto; SetAutostart(wantAuto); }
            S.Save();

            timer.Interval = S.IntervalSec * 1000;
            failStreak = 0; okStreak = 0; backupWarned = false;
            ApplyMetricsNow();
            Log("Settings saved. LAN=" + nl.Name + ", Backup=" + (nb == null ? "(none)" : nb.Name) + ".", 1);
            lblSaved.Text = "Saved and applied at " + DateTime.Now.ToString("HH:mm:ss") + (themeChanged ? "  (restart the app to apply the theme)" : "");
            UpdateUi();
            CheckNow();
        }

        // ---------------------------------------------------------- log page
        void BuildLog()
        {
            pgLog = NewPage();
            rtb = new RichTextBox();
            rtb.SetBounds(16, 12, 728, 402); rtb.ReadOnly = true; rtb.BackColor = Theme.Surface;
            rtb.ForeColor = Theme.Text; rtb.Font = new Font("Consolas", 9F); rtb.BorderStyle = BorderStyle.None;
            pgLog.Controls.Add(rtb);
            DarkScroll(rtb);
            Btn(pgLog, "Clear", 16, 424, 90, 30, delegate { rtb.Clear(); });
            Btn(pgLog, "Copy all", 112, 424, 90, 30, delegate { if (rtb.TextLength > 0) Clipboard.SetText(rtb.Text); });
            Btn(pgLog, "Open log file", 208, 424, 110, 30, delegate
            {
                try { if (File.Exists(LogPath)) Process.Start(LogPath); } catch (Exception) { }
            });
        }

        void BuildAbout()
        {
            pgAbout = NewPage();
            Card c = new Card("LAN Failover", 728, 340);
            c.Location = new Point(16, 14);
            c.Stripe = Accent;
            c.TitleLbl.SetBounds(100, 18, 420, 36); c.TitleLbl.Font = new Font("Segoe UI Semibold", 18F);
            Version av = Assembly.GetExecutingAssembly().GetName().Version;
            c.StatusLbl.Text = "Version " + av.Major + "." + av.Minor; c.StatusLbl.ForeColor = Theme.Muted;
            c.Body.SetBounds(100, 62, 610, 120);
            c.Body.Text = "Automatic LAN-to-backup internet failover for Windows.\r\n\r\n"
                + "-  Switches traffic with IPv4 interface metrics; no adapter is ever disabled.\r\n"
                + "-  Verifies real LAN internet with probes sent through the LAN adapter.\r\n"
                + "-  Backup can be a USB modem / cellular adapter or Wi-Fi.\r\n"
                + "-  Runs quietly in the system tray.";
            PictureBox pic = new PictureBox();
            pic.SetBounds(18, 18, 64, 64); pic.SizeMode = PictureBoxSizeMode.Zoom; pic.BackColor = Theme.Surface;
            try { pic.Image = Icon.ToBitmap(); } catch (Exception) { }
            c.Controls.Add(pic);
            Label dev = new Label();
            dev.Text = "Developed by Mostakim Alam"; dev.Font = new Font("Segoe UI Semibold", 13F);
            dev.ForeColor = Accent; dev.BackColor = Theme.Surface; dev.SetBounds(18, 214, 680, 30);
            c.Controls.Add(dev);
            Button open = Btn(c, "Open data folder", 18, 270, 150, 32, delegate
            {
                try { Directory.CreateDirectory(Settings.Dir); Process.Start(Settings.Dir); } catch (Exception) { }
            });
            open.BackColor = Theme.Btn; open.ForeColor = Theme.BtnText;
            pgAbout.Controls.Add(c);
        }

        public void Log(string msg, int level)
        {
            if (InvokeRequired) { BeginInvoke(new MethodInvoker(delegate { Log(msg, level); })); return; }
            Color c;
            if (Theme.Dark) c = level == 1 ? Color.FromArgb(90, 210, 130) : level == 2 ? Color.FromArgb(255, 180, 70)
                : level == 3 ? Color.FromArgb(255, 110, 110) : Theme.Text;
            else c = level == 1 ? Color.FromArgb(28, 140, 70) : level == 2 ? Color.FromArgb(190, 105, 0)
                : level == 3 ? Color.FromArgb(200, 40, 40) : Theme.Text;
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg;
            rtb.SelectionStart = rtb.TextLength; rtb.SelectionLength = 0; rtb.SelectionColor = c;
            rtb.SelectedText = line + "\n";
            rtb.SelectionStart = rtb.TextLength; rtb.ScrollToCaret();
            if (rtb.TextLength > 300000) { rtb.Select(0, 100000); rtb.SelectedText = ""; }
            lastEvent = "Last event: " + msg;
            if (lblEvent != null) lblEvent.Text = lastEvent;
            try
            {
                Directory.CreateDirectory(Settings.Dir);
                FileInfo fi = new FileInfo(LogPath);
                if (fi.Exists && fi.Length > 1024 * 1024) fi.Delete();
                File.AppendAllText(LogPath, line + "\r\n");
            }
            catch (Exception) { }
        }

        // ---------------------------------------------------------- tray
        void BuildTray()
        {
            ContextMenuStrip m = new ContextMenuStrip();
            m.BackColor = Theme.Surface; m.ForeColor = Theme.Strong;
            ToolStripProfessionalRenderer rend = new ToolStripProfessionalRenderer(new ThemeColors());
            rend.RoundedEdges = false;
            m.Renderer = rend;
            ToolStripMenuItem open = new ToolStripMenuItem("Open LAN Failover");
            open.Font = new Font(open.Font, FontStyle.Bold);
            open.Click += delegate { ShowWindow(); };
            miAuto = new ToolStripMenuItem("Automatic mode"); miAuto.Click += delegate { SetMode(0); };
            miLan = new ToolStripMenuItem("Force LAN"); miLan.Click += delegate { SetMode(1); };
            miBk = new ToolStripMenuItem("Force Backup"); miBk.Click += delegate { SetMode(2); };
            miPause = new ToolStripMenuItem("Pause auto-switching"); miPause.Click += delegate { TogglePause(); };
            ToolStripMenuItem chk = new ToolStripMenuItem("Check now"); chk.Click += delegate { CheckNow(); };
            ToolStripMenuItem exit = new ToolStripMenuItem("Exit"); exit.Click += delegate { ExitApp(); };
            m.Items.Add(open); m.Items.Add(new ToolStripSeparator());
            m.Items.Add(miAuto); m.Items.Add(miLan); m.Items.Add(miBk); m.Items.Add(new ToolStripSeparator());
            m.Items.Add(miPause); m.Items.Add(chk); m.Items.Add(new ToolStripSeparator()); m.Items.Add(exit);
            tray = new NotifyIcon();
            tray.ContextMenuStrip = m; tray.Icon = icoOff; tray.Text = "LAN Failover"; tray.Visible = true;
            tray.DoubleClick += delegate { ShowWindow(); };
        }

        void ShowWindow()
        {
            if (!Visible)
            {
                Opacity = 0; // paint fully before showing, avoids flicker when restoring from tray
                Show();
                WindowState = FormWindowState.Normal;
                Refresh();
                Opacity = 1;
            }
            else if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }

        void OnClosing(object sender, FormClosingEventArgs e)
        {
            // A hidden window cannot be closed by the user, so a close then comes from
            // outside (installer, taskkill) and really ends the app.
            if (!exiting && e.CloseReason == CloseReason.UserClosing && S.CloseToTray && Visible)
            {
                e.Cancel = true; Hide();
                if (S.Notify) tray.ShowBalloonTip(2500, "LAN Failover", "Still running in the system tray.", ToolTipIcon.Info);
                return;
            }
            // The app really ends here (Exit, close without tray, sign-out or shutdown): clean up the same way.
            if (!exiting)
            {
                exiting = true;
                timer.Stop();
                if (S.RestoreOnExit) RestoreAuto();
                tray.Visible = false;
            }
        }

        void ExitApp()
        {
            if (exiting) return;
            exiting = true;
            timer.Stop();
            if (S.RestoreOnExit) { RestoreAuto(); Log("Restored automatic interface metrics.", 0); }
            tray.Visible = false;
            Application.Exit();
        }

        // ---------------------------------------------------------- engine
        void CheckNow()
        {
            if (busy || exiting || S.LanId == "") { if (S.LanId == "") UpdateUi(); return; }
            busy = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                CheckResult r;
                try { r = Probe(); }
                catch (Exception ex) { r = new CheckResult(); r.LanErr = "probe error: " + ex.Message; }
                try { BeginInvoke(new MethodInvoker(delegate { busy = false; Handle2(r); })); }
                catch (Exception) { busy = false; }
            });
        }

        CheckResult Probe()
        {
            CheckResult r = new CheckResult();
            r.Lan = Net.Find(S.LanId);
            r.Bk = Net.Find(S.BackupId);
            List<IPAddress> lt = Net.ParseTargets(S.Targets);
            List<IPAddress> bt = Net.ParseTargets(S.BackupTarget);
            r.LanMs = Test(r.Lan, lt, out r.LanErr);
            if (S.BackupId != "") r.BkMs = Test(r.Bk, bt, out r.BkErr); else r.BkErr = "no backup adapter selected";
            return r;
        }

        int Test(AdapterItem a, List<IPAddress> targets, out string err)
        {
            err = null;
            if (a == null) { err = "adapter not found"; return -1; }
            if (!a.Up || a.Ip == null) { err = "adapter disconnected / no IPv4"; return -1; }
            if (a.Gateway == null) { err = "no default gateway"; return -1; }
            if (targets.Count == 0) { err = "no valid probe targets"; return -1; }
            foreach (IPAddress t in targets)
            {
                // Pin the target to this adapter ONLY while probing, so normal traffic
                // (DNS, browsers) to the same IP is never forced onto a dead adapter.
                Net.DelHostRoute(t, a.Gateway, a.Index);
                Net.AddHostRoute(t, a.Gateway, a.Index);
                int ms;
                try { ms = ProbeOnce(a.Ip, t); }
                finally { Net.DelHostRoute(t, a.Gateway, a.Index); }
                if (ms >= 0) return ms;
            }
            err = "no reply from probe target(s)";
            return -1;
        }

        int ProbeOnce(IPAddress src, IPAddress dst)
        {
            int ms = -1;
            if (S.ProbeMethod != 1) ms = Net.Ping(src, dst, S.TimeoutMs);
            if (ms < 0 && S.ProbeMethod != 0) ms = Net.TcpProbe(src, dst, 443, S.TimeoutMs);
            // On the backup, a LAN that came back must not be missed: try the other method too before it counts.
            if (ms < 0 && activeBackup)
                ms = S.ProbeMethod == 1 ? Net.Ping(src, dst, S.TimeoutMs) : S.ProbeMethod == 0 ? Net.TcpProbe(src, dst, 443, S.TimeoutMs) : -1;
            return ms;
        }

        void Handle2(CheckResult r)
        {
            lan = r.Lan; bk = r.Bk; lanMs = r.LanMs; bkMs = r.BkMs; lanErr = r.LanErr; bkErr = r.BkErr;
            checks++;
            hist.Add(lanMs); if (hist.Count > 60) hist.RemoveAt(0);
            bool lanOk = lanMs >= 0;
            if (lanOk) { okStreak++; failStreak = 0; } else { failStreak++; okStreak = 0; }

            int ls = lanOk ? 1 : 0;
            if (ls != lanState)
            {
                if (lanState != -1 || !lanOk)
                    Log(lanOk ? "LAN internet OK (" + lanMs + " ms)." : "LAN probe failed: " + lanErr, lanOk ? 1 : 2);
                lanState = ls;
            }
            int bs = bkMs >= 0 ? 1 : 0;
            if (bs != bkState)
            {
                if (S.BackupId != "") Log(bkMs >= 0 ? "Backup path healthy (" + bkMs + " ms)." : "Backup path unavailable: " + bkErr, bkMs >= 0 ? 1 : 2);
                bkState = bs;
            }

            if (S.Monitoring && S.Mode == 0)
            {
                if (!activeBackup)
                {
                    if (!lanOk && failStreak >= S.FailThreshold)
                    {
                        if (S.BackupId == "") { if (!backupWarned) { Log("LAN is down but no backup adapter is configured.", 3); backupWarned = true; } }
                        else if (bkMs >= 0) { SwitchTo(true, "LAN failed " + failStreak + " checks (" + lanErr + ")"); }
                        else if (!backupWarned) { Log("LAN is down but the backup has no internet either - staying on LAN.", 3); backupWarned = true; }
                    }
                }
                else if (S.AutoFailback && lanOk && okStreak >= S.RecoverThreshold)
                {
                    SwitchTo(false, "LAN recovered (" + okStreak + " good checks)");
                }
                if (lanOk) backupWarned = false;
            }
            UpdateUi();
        }

        void ApplyMetricsNow()
        {
            AdapterItem l = Net.Find(S.LanId), b = Net.Find(S.BackupId);
            string o;
            if (l != null) Net.SetMetric(l.Index, activeBackup ? S.SecondaryMetric : S.PrimaryMetric, out o);
            if (b != null) Net.SetMetric(b.Index, activeBackup ? S.PrimaryMetric : S.SecondaryMetric, out o);
        }

        void RestoreAuto()
        {
            string o;
            AdapterItem l = Net.Find(S.LanId), b = Net.Find(S.BackupId);
            if (l != null) Net.SetMetric(l.Index, 0, out o);
            if (b != null) Net.SetMetric(b.Index, 0, out o);
        }

        void SwitchTo(bool toBackup, string reason)
        {
            if (toBackup && S.BackupId == "") { Log("Cannot switch: no backup adapter selected.", 3); return; }
            AdapterItem l = Net.Find(S.LanId), b = Net.Find(S.BackupId);
            // A removed USB LAN adapter is not listed at all; failing over must still work then.
            if (l == null && !toBackup) { Log("Cannot switch: LAN adapter not found.", 3); return; }
            if (toBackup && b == null) { Log("Cannot switch: the backup adapter is not connected.", 3); return; }
            string o1 = "", o2 = "";
            bool ok = true;
            // set the new preferred adapter first so there is no gap without a default route
            if (toBackup)
            {
                ok &= Net.SetMetric(b.Index, S.PrimaryMetric, out o1);
                if (l != null) ok &= Net.SetMetric(l.Index, S.SecondaryMetric, out o2);
            }
            else
            {
                ok &= Net.SetMetric(l.Index, S.PrimaryMetric, out o1);
                if (b != null) ok &= Net.SetMetric(b.Index, S.SecondaryMetric, out o2);
            }
            if (!ok) { Log("Metric change failed (run as Administrator?): " + o1 + " " + o2, 3); return; }
            activeBackup = toBackup;
            lastSwitchText = DateTime.Now.ToString("HH:mm:ss");
            if (toBackup) failovers++;
            failStreak = 0; okStreak = 0;
            string msg = toBackup ? "FAILOVER to backup - " + reason : "FAILBACK to LAN - " + reason;
            Log(msg, toBackup ? 2 : 1);
            string fo;
            Net.Run(Path.Combine(Environment.SystemDirectory, "ipconfig.exe"), "/flushdns", out fo);
            AdapterItem want = toBackup ? b : l;
            int best = Net.BestInterface(IPAddress.Parse("198.51.100.1"));
            if (want != null && best >= 0)
            {
                if (best == want.Index) Log("Verified: Windows now routes internet via " + want.Name + ".", 1);
                else Log("WARNING: Windows still routes internet via interface #" + best + ", not " + want.Name + ". Check that adapter's gateway/route metric (route print).", 3);
            }
            if (S.ResetConnections)
            {
                AdapterItem old = toBackup ? l : b;
                if (old != null && old.Ip != null)
                {
                    int n = Net.ResetTcpOn(old.Ip);
                    Log("Reset " + n + " open TCP connection(s) that still used " + old.Name + " (apps will reconnect on the new path).", 0);
                }
            }
            if (S.Notify) tray.ShowBalloonTip(4000, toBackup ? "Switched to backup" : "Back on LAN", reason, toBackup ? ToolTipIcon.Warning : ToolTipIcon.Info);
            UpdateUi();
        }

        void SetMode(int m)
        {
            S.Mode = m; S.Save();
            if (m == 1 && activeBackup) SwitchTo(false, "manual");
            else if (m == 2 && !activeBackup)
            {
                if (bkMs < 0) Log("Forcing backup although it currently has no internet.", 2);
                SwitchTo(true, "manual");
            }
            else if (m == 0) { failStreak = 0; okStreak = 0; Log("Automatic mode enabled.", 0); }
            UpdateUi();
        }

        void TogglePause()
        {
            S.Monitoring = !S.Monitoring; S.Save();
            Log(S.Monitoring ? "Auto-switching resumed." : "Auto-switching paused (probing continues).", 0);
            UpdateUi();
        }

        string ProbeName() { return S.ProbeMethod == 0 ? "ICMP ping" : (S.ProbeMethod == 1 ? "TCP 443" : "ICMP / TCP"); }
        string ModeText() { return S.Mode == 0 ? "Automatic" : (S.Mode == 1 ? "Forced LAN" : "Forced Backup"); }
        string BackupName() { return S.BackupIsWifi ? "Wi-Fi" : "USB / Cellular"; }
        static string Cut(string s, int n) { return s.Length <= n ? s : s.Substring(0, n - 1) + "..."; }

        // ---------------------------------------------------------- autostart (scheduled task)
        bool AutostartExists() { string o; return Net.Run("schtasks", "/Query /TN LanFailover", out o) == 0; }

        // The task is made from XML because "schtasks /Create /SC ONLOGON" keeps Windows' defaults:
        // no start on battery, stopped when the laptop goes on battery, and killed after 72 hours.
        static int CreateAutostartTask(out string o)
        {
            string user = System.Security.Principal.WindowsIdentity.GetCurrent().Name;
            string xml = "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n"
                + "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n"
                + "  <RegistrationInfo><Description>Starts LAN Failover at sign-in</Description></RegistrationInfo>\r\n"
                + "  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + System.Security.SecurityElement.Escape(user) + "</UserId></LogonTrigger></Triggers>\r\n"
                + "  <Principals><Principal id=\"Author\"><UserId>" + System.Security.SecurityElement.Escape(user) + "</UserId>"
                + "<LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>\r\n"
                + "  <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>"
                + "<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>"
                + "<ExecutionTimeLimit>PT0S</ExecutionTimeLimit><Priority>7</Priority></Settings>\r\n"
                + "  <Actions Context=\"Author\"><Exec><Command>" + System.Security.SecurityElement.Escape(Application.ExecutablePath) + "</Command></Exec></Actions>\r\n"
                + "</Task>\r\n";
            string file = Path.Combine(Path.GetTempPath(), "LanFailover-task.xml");
            try
            {
                File.WriteAllText(file, xml, Encoding.Unicode);
                return Net.Run("schtasks", "/Create /TN LanFailover /XML \"" + file + "\" /F", out o);
            }
            catch (Exception ex) { o = ex.Message; return -1; }
            finally { try { File.Delete(file); } catch (Exception) { } }
        }

        void SetAutostart(bool on)
        {
            string o; int rc;
            if (on)
            {
                rc = CreateAutostartTask(out o);
                Log(rc == 0 ? "Autostart enabled (scheduled task)." : "Autostart failed: " + o, rc == 0 ? 1 : 3);
            }
            else
            {
                rc = Net.Run("schtasks", "/Delete /TN LanFailover /F", out o);
                Log("Autostart disabled.", 0);
            }
        }

        // ---------------------------------------------------------- UI refresh
        void StyleModeBtn(Button b, bool on)
        {
            b.BackColor = on ? Accent : Theme.Btn;
            b.ForeColor = on ? Color.White : Theme.BtnText;
        }

        void UpdateUi()
        {
            string title, sub; Color c; Icon ico;
            bool lanOk = lanMs >= 0;
            if (S.LanId == "") { c = Gray; title = "Setup required"; sub = "Open Settings and choose your LAN and backup adapters."; ico = icoOff; }
            else if (activeBackup) { c = Orange; title = "Failover active - using " + BackupName(); sub = "LAN stays enabled with a higher metric and is monitored for recovery."; ico = icoBk; }
            else if (checks == 0) { c = Gray; title = "Checking LAN..."; sub = "Running the first probe through the LAN."; ico = icoOff; }
            else if (!lanOk) { c = Red; title = "LAN has no internet"; sub = "Failed checks: " + failStreak + " of " + S.FailThreshold + " (" + lanErr + ")"; ico = icoBad; }
            else { c = Green; title = "Online via LAN"; sub = "LAN probe (" + ProbeName() + "): " + lanMs + " ms"; ico = icoLan; }
            if (S.LanId != "") sub += "   |   Mode: " + ModeText() + (S.Monitoring ? "" : " (auto-switch paused)");
            if (S.LanId != "" && !S.Monitoring) ico = icoOff;
            headerColor = c; hTitle.Text = title; hSub.Text = sub; header.Invalidate();
            tray.Icon = ico; tray.Text = Cut("LAN Failover - " + title, 63);

            // cards
            string pri = "metric " + S.PrimaryMetric, sec = "metric " + S.SecondaryMetric;
            FillCard(cardLan, lan, lanMs, lanErr, activeBackup ? "Standby (" + sec + ")" : "Active (" + pri + ")", Red, S.LanId == "");
            cardBk.TitleLbl.Text = "Backup - " + BackupName();
            FillCard(cardBk, bk, bkMs, bkErr, activeBackup ? "Active (" + pri + ")" : "Standby (" + sec + ")", Orange, S.BackupId == "");

            StyleModeBtn(btnAuto, S.Mode == 0); StyleModeBtn(btnLan, S.Mode == 1); StyleModeBtn(btnBk, S.Mode == 2);
            btnPause.Text = S.Monitoring ? "Pause" : "Resume";
            btnPause.BackColor = S.Monitoring ? Theme.Btn : Orange;
            btnPause.ForeColor = S.Monitoring ? Theme.BtnText : Color.White;
            btnCheck.BackColor = Theme.Btn; btnCheck.ForeColor = Theme.BtnText;
            miAuto.Checked = S.Mode == 0; miLan.Checked = S.Mode == 1; miBk.Checked = S.Mode == 2; miPause.Checked = !S.Monitoring;

            lblStats.Text = "Bad streak " + failStreak + "/" + S.FailThreshold + "     Good streak " + okStreak + "/" + S.RecoverThreshold
                + "     Failovers " + failovers + "     Last switch " + lastSwitchText + "     Checks " + checks;
            graph.Invalidate();
            if (lastEvent != "") lblEvent.Text = lastEvent;
        }

        void FillCard(Card cd, AdapterItem a, int ms, string err, string role, Color badColor, bool notSet)
        {
            string st; Color sc;
            if (notSet || a == null && checks == 0) { st = "NOT SET"; sc = Gray; }
            else if (a == null) { st = "NOT FOUND"; sc = badColor; }
            else if (!a.Up) { st = "DISCONNECTED"; sc = badColor; }
            else if (ms >= 0) { st = "INTERNET OK"; sc = Green; }
            else if (checks == 0) { st = "CHECKING"; sc = Gray; }
            else { st = "NO INTERNET"; sc = badColor; }
            cd.StatusLbl.Text = st; cd.StatusLbl.ForeColor = sc; cd.Stripe = sc; cd.Invalidate();
            if (a == null) { cd.Body.Text = "Adapter: -"; return; }
            cd.Body.Text = "Adapter:   " + Cut(a.Name, 36) + "\r\n"
                + "IP:           " + (a.Ip != null ? a.Ip.ToString() : "-") + "     Gateway: " + (a.Gateway != null ? a.Gateway.ToString() : "-") + "\r\n"
                + "Probe:      " + (ms >= 0 ? ms + " ms (" + ProbeName() + ")" : (err ?? "-")) + "\r\n"
                + "Role:         " + role;
        }
    }
}
