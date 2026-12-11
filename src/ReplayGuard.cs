// 回放守护 (Replay Guard)
// Keeps NVIDIA Instant Replay on: when protected content makes NVIDIA turn it
// off, this presses the Instant Replay toggle hotkey to turn it back on.
// One process: background guard loop + tray icon + status window.
//   ReplayGuard.exe               open the window (or bring the running one to front)
//   ReplayGuard.exe --background  start hidden in the tray (used at logon)
//   ReplayGuard.exe --snapshot x.png  render the window to a PNG and exit (for checking)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("回放守护")]
[assembly: AssemblyProduct("回放守护")]
[assembly: AssemblyDescription("自动重新开启 NVIDIA 即时回放")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace ReplayGuard
{
    enum ReplayState { Unknown, On, Off }

    class LogEntry
    {
        public DateTime Time;
        public string Kind;   // START, OFF, ON, BACK, BLOCKED, ERROR
        public string Text;
    }

    class Status
    {
        public ReplayState State;
        public string Reason;
        public bool Busy;
        public string PauseReason;     // why pulling is paused (Apple Music, an AI agent using the computer...), or null
        public DateTime StartedAt, LastCheck, NextTry;
        public int Version;
        public List<LogEntry> Entries;
        public int TodayOff, TodayOn, WeekOn;
        public string Blocker;          // friendly name of what blocks capture, or null
        public bool BlockerConfirmed;   // named by NVIDIA's own log (vs. only suspected)
    }

    // What NVIDIA's CaptureCore.log says about the current capture service session
    class NvLogInfo
    {
        public bool? Flag;        // Instant Replay switch: true = on, false = off, null = unknown
        public int BlockPid;      // PID NVIDIA named as running protected content (0 = none)
        public string BlockApp;   // that app's exe name without extension
    }

    static class NvLog
    {
        const string LogFile = @"C:\ProgramData\NVIDIA Corporation\ShadowPlay\CaptureCore.log";
        static readonly System.Text.RegularExpressions.Regex Container =
            new System.Text.RegularExpressions.Regex(@"\]\[CNTNR:\s*(\d+):");
        static readonly System.Text.RegularExpressions.Regex Protected =
            new System.Text.RegularExpressions.Regex(@"Protected Content is running by PID:\s*(\d+)\s+App:(.+?)\s*$");

        public static NvLogInfo Read()
        {
            NvLogInfo info = new NvLogInfo();
            string text;
            try
            {
                using (FileStream fs = new FileStream(LogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long start = Math.Max(0, fs.Length - 768 * 1024);
                    fs.Seek(start, SeekOrigin.Begin);
                    byte[] buf = new byte[fs.Length - start];
                    int read = 0, n;
                    while (read < buf.Length && (n = fs.Read(buf, read, buf.Length - read)) > 0) read += n;
                    text = Encoding.UTF8.GetString(buf, 0, read);
                }
            }
            catch { return info; }

            string[] lines = text.Split('\n');
            // Only trust lines from the capture server that is running now. Several NVIDIA container
            // processes write here; the capture server is the one that logs "CoProc = ..." when it
            // starts (its PID changes on restart). Fall back to whoever logged the switch last.
            string current = null, lastFlagPid = null;
            for (int i = lines.Length - 1; i >= 0 && current == null; i--)
            {
                System.Text.RegularExpressions.Match m = Container.Match(lines[i]);
                if (!m.Success) continue;
                if (lines[i].Contains("CoProc = ")) current = m.Groups[1].Value;
                else if (lastFlagPid == null && lines[i].Contains("DVR Active = ")) lastFlagPid = m.Groups[1].Value;
            }
            if (current == null) current = lastFlagPid;
            if (current == null) return info;

            foreach (string line in lines)
            {
                System.Text.RegularExpressions.Match m = Container.Match(line);
                if (!m.Success || m.Groups[1].Value != current) continue;
                if (line.Contains("DVR Active = true") || line.Contains("cmd: (IR_START)")) info.Flag = true;
                else if (line.Contains("DVR Active = false") || line.Contains("cmd: (IR_STOP)")) info.Flag = false;
                if (line.Contains("Starting DVR capture")) { info.BlockPid = 0; info.BlockApp = null; }
                System.Text.RegularExpressions.Match p = Protected.Match(line);
                if (p.Success)
                {
                    info.BlockPid = int.Parse(p.Groups[1].Value);
                    info.BlockApp = Path.GetFileNameWithoutExtension(p.Groups[2].Value.Trim());
                }
            }
            return info;
        }
    }

    // Windows that forbid screen capture (SetWindowDisplayAffinity) make NVIDIA treat the desktop as protected
    static class CaptureBlockers
    {
        delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc f, IntPtr l);
        [DllImport("user32.dll")] static extern bool GetWindowDisplayAffinity(IntPtr h, out uint a);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint p);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);

        public static List<string> FindProcessNames()
        {
            List<uint> pids = new List<uint>();
            uint self = (uint)Process.GetCurrentProcess().Id;
            EnumWindows(delegate (IntPtr h, IntPtr l)
            {
                uint a, p;
                // Hidden ones don't stop NVIDIA (e.g. ChatGPT keeps its agent overlay hidden when idle)
                if (IsWindowVisible(h) && GetWindowDisplayAffinity(h, out a) && a != 0)
                {
                    GetWindowThreadProcessId(h, out p);
                    if (p != self && !pids.Contains(p)) pids.Add(p);
                }
                return true;
            }, IntPtr.Zero);

            List<string> names = new List<string>();
            foreach (uint p in pids)
            {
                try
                {
                    string n = Process.GetProcessById((int)p).ProcessName;
                    if (!names.Contains(n)) names.Add(n);
                }
                catch { }
            }
            return names;
        }

        public static bool IsAlive(int pid, string name)
        {
            if (pid <= 0) return false;
            try
            {
                Process p = Process.GetProcessById(pid);
                return name == null || string.Equals(p.ProcessName, name, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        public static string Friendly(string proc)
        {
            string n = proc.ToLowerInvariant();
            if (n.StartsWith("codex-computer-use")) return "ChatGPT 电脑操控";
            if (n == "claude") return "Claude 电脑操控";
            if (n == "applemusic") return "Apple Music";
            if (n == "chrome") return "Chrome 视频";
            if (n == "msedge") return "Edge 视频";
            if (n == "firefox") return "Firefox 视频";
            return proc;
        }
    }

    static class Native
    {
        [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] public static extern bool AllowSetForegroundWindow(int pid);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);
    }

    // ------------------------------------------------------------------ guard

    class Guard
    {
        const string RegPath = @"Software\NVIDIA Corporation\Global\ShadowPlay\NVSPCAPS";
        const int MaxEntries = 1000;

        public int CheckSeconds = 30;
        public int MaxBackoffSeconds = 600;
        public event Action Changed;

        readonly string logPath;
        readonly object sync = new object();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly List<LogEntry> entries = new List<LogEntry>();

        ReplayState state = ReplayState.Unknown;
        string reason = "尚未检查";
        bool busy, forceNow, offLogged;
        string pauseReason;
        int offStreak, failures, version;
        DateTime startedAt = DateTime.Now, lastCheck = DateTime.MinValue, nextTry = DateTime.MinValue;
        string blocker, heldBy;
        bool blockerConfirmed;
        DateTime heldSince = DateTime.MinValue;
        const int SuspectGraceMinutes = 10;   // after this, stop trusting an unconfirmed suspect

        public Guard(string logPath) { this.logPath = logPath; }

        public void Start()
        {
            LoadLog();
            startedAt = DateTime.Now;
            Add("START", "");
            Thread t = new Thread(Loop);
            t.IsBackground = true;
            t.Start();
        }

        public void CheckNow()
        {
            lock (sync) forceNow = true;
            wake.Set();
        }

        // For --snapshot: read the log and current state without logging anything.
        public void LoadAndProbe()
        {
            LoadLog();
            pauseReason = DetectPause();
            if (Probe() == ReplayState.Off && pauseReason == null)
            {
                NvLogInfo nv = NvLog.Read();
                List<string> sus = CaptureBlockers.FindProcessNames();
                lock (sync)
                {
                    if (nv.BlockApp != null && CaptureBlockers.IsAlive(nv.BlockPid, nv.BlockApp))
                    { blocker = CaptureBlockers.Friendly(nv.BlockApp); blockerConfirmed = true; }
                    else if (sus.Count > 0) blocker = CaptureBlockers.Friendly(sus[0]);
                }
            }
        }

        public Status GetStatus()
        {
            lock (sync)
            {
                Status s = new Status();
                s.State = state; s.Reason = reason; s.Busy = busy;
                s.PauseReason = pauseReason;
                s.StartedAt = startedAt; s.LastCheck = lastCheck; s.NextTry = nextTry;
                s.Version = version;
                s.Blocker = blocker; s.BlockerConfirmed = blockerConfirmed;
                s.Entries = new List<LogEntry>(entries);
                DateTime today = DateTime.Today, week = DateTime.Today.AddDays(-6);
                foreach (LogEntry e in entries)
                {
                    if (e.Time >= today && e.Kind == "OFF") s.TodayOff++;
                    if (e.Time >= today && e.Kind == "ON") s.TodayOn++;
                    if (e.Time >= week && e.Kind == "ON") s.WeekOn++;
                }
                return s;
            }
        }

        void Loop()
        {
            while (true)
            {
                bool force;
                lock (sync) { force = forceNow; forceNow = false; }
                try { Tick(force); }
                catch (Exception ex) { Add("ERROR", ex.Message); }
                wake.WaitOne(CheckSeconds * 1000);
            }
        }

        ReplayState Probe()
        {
            ReplayState s;
            string why;
            if (Process.GetProcessesByName("NVIDIA Overlay").Length == 0)
            {
                s = ReplayState.Unknown; why = "NVIDIA App 未运行";
            }
            else
            {
                s = QueryEncoder();
                why = s == ReplayState.Unknown ? "读不到显卡状态" : null;
            }
            lock (sync) { state = s; reason = why; lastCheck = DateTime.Now; version++; }
            Raise();
            return s;
        }

        void Tick(bool force)
        {
            ReplayState s = Probe();
            bool paused = UpdatePause(DetectPause());
            if (s == ReplayState.Unknown) { lock (sync) offStreak = 0; return; }

            if (s == ReplayState.On)
            {
                bool wasOff;
                lock (sync)
                {
                    wasOff = offLogged; offLogged = false; offStreak = 0; failures = 0; nextTry = DateTime.MinValue;
                    blocker = null; heldBy = null; heldSince = DateTime.MinValue; version++;
                }
                if (wasOff) Add("BACK", "");
                return;
            }

            bool firstOff; int streak; DateTime next;
            lock (sync)
            {
                if (!paused) offStreak++;
                firstOff = !offLogged; offLogged = true;
                streak = offStreak; next = nextTry;
            }
            if (firstOff) Add("OFF", "");
            if (paused) return;

            // Who is blocking? NVIDIA's own log names it for sure; capture-forbidding windows are suspects.
            NvLogInfo nv = NvLog.Read();
            string found = null; bool confirmed = false;
            if (nv.BlockApp != null && CaptureBlockers.IsAlive(nv.BlockPid, nv.BlockApp))
            {
                found = CaptureBlockers.Friendly(nv.BlockApp); confirmed = true;
            }
            else
            {
                List<string> suspects = CaptureBlockers.FindProcessNames();
                if (suspects.Count > 0)
                {
                    List<string> names = new List<string>();
                    foreach (string p in suspects) names.Add(CaptureBlockers.Friendly(p));
                    found = string.Join("、", names.ToArray());
                }
            }
            lock (sync) { blocker = found; blockerConfirmed = confirmed; version++; }
            Raise();

            if (nv.Flag == true)
            {
                // NVIDIA's switch is ON but nothing is recording: something is blocking it.
                // Pressing the toggle now would only switch it OFF, so wait.
                bool trustSuspect = found != null && (confirmed || heldSince == DateTime.MinValue ||
                                    DateTime.Now - heldSince < TimeSpan.FromMinutes(SuspectGraceMinutes));
                if (found != null)
                {
                    bool newHold;
                    lock (sync)
                    {
                        newHold = heldBy != found;
                        if (newHold) { heldBy = found; heldSince = DateTime.Now; }
                    }
                    if (newHold)
                        Add("HELD", (confirmed ? "" : "可能是 ") + found);
                }
                if (trustSuspect && !force) return;

                // No (believable) reason found: restart Instant Replay (off, then on)
                if (!force && (streak < 2 || DateTime.Now < next)) return;
                RunPress(true, found);
            }
            else
            {
                // Switch is OFF (NVIDIA turned it off) or unknown: turn it on
                if (!force && (streak < 2 || DateTime.Now < next)) return;
                RunPress(false, found);
            }
        }

        static bool IsAppleMusicRunning()
        {
            Process[] processes = Process.GetProcessesByName("AppleMusic");
            foreach (Process process in processes) process.Dispose();
            return processes.Length > 0;
        }

        // Don't press any keys while Apple Music runs, or while some program has a window that
        // forbids screen capture (an AI agent using the computer shows one): NVIDIA can't record
        // then anyway, and a simulated hotkey could land in the middle of the agent's work.
        static string DetectPause()
        {
            if (IsAppleMusicRunning()) return "Apple Music";
            List<string> names = new List<string>();
            foreach (string p in CaptureBlockers.FindProcessNames()) names.Add(CaptureBlockers.Friendly(p));
            return names.Count > 0 ? string.Join("、", names.ToArray()) : null;
        }

        bool UpdatePause(string reason)
        {
            string old;
            lock (sync)
            {
                if (pauseReason == reason) return reason != null;
                old = pauseReason;
                pauseReason = reason;
                offStreak = 0;
                failures = 0;
                nextTry = DateTime.MinValue;
                blocker = null;
                blockerConfirmed = false;
                heldBy = null;
                heldSince = DateTime.MinValue;
            }
            if (reason != null) Add("PAUSED", reason);
            else Add("RESUMED", old + " 已退出");
            return reason != null;
        }

        // Presses the toggle so that NVIDIA's switch ends up ON, then checks whether recording started.
        void RunPress(bool restart, string found)
        {
            lock (sync) { busy = true; version++; }
            Raise();
            try
            {
                byte[] keys = GetToggleKeys();
                if (restart)
                {
                    if (!SendChord(keys)) return;   // switch off
                    Thread.Sleep(3000);
                }
                if (!SendChord(keys)) return;       // switch on
                Thread.Sleep(2500);
                if (NvLog.Read().Flag == false)
                {
                    if (!SendChord(keys)) return;   // that press switched it off
                    Thread.Sleep(2500);
                }
                Thread.Sleep(5000);
            }
            finally
            {
                lock (sync) { busy = false; }
                Raise();
            }
            if (UpdatePause(DetectPause())) return;
            ReplayState s = Probe();

            if (s == ReplayState.On)
            {
                lock (sync)
                {
                    offLogged = false; offStreak = 0; failures = 0; nextTry = DateTime.MinValue;
                    blocker = null; heldBy = null; heldSince = DateTime.MinValue;
                }
                Add("ON", restart ? "重启了回放" : "");
            }
            else
            {
                int f, wait;
                lock (sync)
                {
                    failures++;
                    f = failures;
                    wait = (int)Math.Min(MaxBackoffSeconds, 60.0 * Math.Pow(2, Math.Min(f - 1, 10)));
                    nextTry = DateTime.Now.AddSeconds(wait);
                }
                Add("BLOCKED", string.Format("第 {0} 次，{1}后重试", f, FormatWait(wait)));
            }
        }

        static ReplayState QueryEncoder()
        {
            try
            {
                string smi = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvidia-smi.exe");
                ProcessStartInfo psi = new ProcessStartInfo(smi, "--query-gpu=encoder.stats.sessionCount --format=csv,noheader");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                using (Process p = Process.Start(psi))
                {
                    string output = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(10000);
                    int n;
                    string first = output.Split('\n')[0].Trim();
                    if (int.TryParse(first, out n)) return n > 0 ? ReplayState.On : ReplayState.Off;
                }
            }
            catch { }
            return ReplayState.Unknown;
        }

        static byte[] GetToggleKeys()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RegPath))
                {
                    int count = BitConverter.ToInt32((byte[])k.GetValue("IRToggleHKeyCount"), 0);
                    List<byte> keys = new List<byte>();
                    for (int i = 0; i < count; i++)
                        keys.Add((byte)BitConverter.ToInt32((byte[])k.GetValue("IRToggleHKey" + i), 0));
                    if (keys.Count > 0) return keys.ToArray();
                }
            }
            catch { }
            return new byte[] { 0x12, 0x10, 0x79 }; // default Alt+Shift+F10
        }

        bool SendChord(byte[] keys)
        {
            if (UpdatePause(DetectPause())) return false;
            foreach (byte k in keys) { Native.keybd_event(k, 0, 0, UIntPtr.Zero); Thread.Sleep(30); }
            Thread.Sleep(60);
            for (int i = keys.Length - 1; i >= 0; i--) { Native.keybd_event(keys[i], 0, 2, UIntPtr.Zero); Thread.Sleep(30); }
            return true;
        }

        void Add(string kind, string text)
        {
            LogEntry e = new LogEntry();
            e.Time = DateTime.Now; e.Kind = kind; e.Text = text;
            lock (sync)
            {
                entries.Add(e);
                if (entries.Count > MaxEntries) entries.RemoveRange(0, entries.Count - MaxEntries);
                version++;
                try
                {
                    if (File.Exists(logPath) && new FileInfo(logPath).Length > 512 * 1024)
                    {
                        string old = logPath + ".old";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(logPath, old);
                    }
                    File.AppendAllText(logPath,
                        e.Time.ToString("yyyy-MM-dd HH:mm:ss") + "\t" + kind + "\t" + text + "\r\n",
                        new UTF8Encoding(false));
                }
                catch { }
            }
            Raise();
        }

        void LoadLog()
        {
            List<LogEntry> loaded = new List<LogEntry>();
            foreach (string file in new string[] { logPath + ".old", logPath })
            {
                if (!File.Exists(file)) continue;
                try
                {
                    foreach (string line in File.ReadAllLines(file, Encoding.UTF8))
                    {
                        string[] parts = line.Split('\t');
                        DateTime t;
                        if (parts.Length < 3) continue;
                        if (!DateTime.TryParseExact(parts[0], "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out t)) continue;
                        LogEntry e = new LogEntry();
                        e.Time = t; e.Kind = parts[1]; e.Text = parts[2];
                        loaded.Add(e);
                    }
                }
                catch { }
            }
            if (loaded.Count > MaxEntries) loaded.RemoveRange(0, loaded.Count - MaxEntries);
            lock (sync) { entries.Clear(); entries.AddRange(loaded); version++; }
        }

        void Raise()
        {
            Action h = Changed;
            if (h != null) h();
        }

        public static string FormatWait(int seconds)
        {
            if (seconds < 60) return seconds + " 秒";
            return (seconds / 60) + " 分钟";
        }
    }

    // --------------------------------------------------------------- autostart

    static class Autostart
    {
        static string LinkPath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), Program.AppName + ".lnk"); }
        }

        public static bool IsEnabled() { return File.Exists(LinkPath); }

        public static void Set(bool on)
        {
            if (on) Shortcut.Create(LinkPath, Application.ExecutablePath, "--background");
            else if (File.Exists(LinkPath)) File.Delete(LinkPath);
        }
    }

    static class Shortcut
    {
        public static void Create(string linkPath, string target, string args)
        {
            Type t = Type.GetTypeFromProgID("WScript.Shell");
            object shell = Activator.CreateInstance(t);
            object lnk = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { linkPath });
            Type lt = lnk.GetType();
            lt.InvokeMember("TargetPath", BindingFlags.SetProperty, null, lnk, new object[] { target });
            lt.InvokeMember("Arguments", BindingFlags.SetProperty, null, lnk, new object[] { args });
            lt.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, lnk, new object[] { Path.GetDirectoryName(target) });
            lt.InvokeMember("IconLocation", BindingFlags.SetProperty, null, lnk, new object[] { target + ",0" });
            lt.InvokeMember("Description", BindingFlags.SetProperty, null, lnk, new object[] { "自动重新开启 NVIDIA 即时回放" });
            lt.InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
        }
    }

    // ------------------------------------------------------------------- UI

    class MainForm : Form
    {
        static readonly Color COn = Color.FromArgb(34, 150, 75);
        static readonly Color COff = Color.FromArgb(214, 110, 20);
        static readonly Color CUnknown = Color.FromArgb(150, 150, 150);
        static readonly Color CPanel = Color.FromArgb(245, 247, 250);
        static readonly Color CMuted = Color.FromArgb(105, 110, 118);

        readonly Guard guard;
        readonly float k;
        readonly Panel header, bottom;
        readonly Label stateLabel, subLabel, statsLabel, listTitle;
        readonly ListView list;
        readonly CheckBox autoBox;
        readonly Button checkBtn, logBtn;
        readonly NotifyIcon tray;
        readonly System.Windows.Forms.Timer timer;
        readonly Icon appIcon;

        Color dotColor = CUnknown;
        int shownVersion = -1;
        ReplayState trayState = (ReplayState)(-1);
        IntPtr trayHandle = IntPtr.Zero;
        bool reallyExit;

        int S(float v) { return (int)Math.Round(v * k); }

        public MainForm(Guard guard, bool withTray)
        {
            this.guard = guard;
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) k = g.DpiX / 96f;

            Text = Program.AppName;
            Font = new Font("Microsoft YaHei UI", 9f);
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(S(580), S(470));
            MinimumSize = new Size(S(440), S(360));
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.White;
            try { appIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); Icon = appIcon; } catch { }

            // Header: status dot + big state line + details
            header = new Panel();
            header.Dock = DockStyle.Top;
            header.Height = S(104);
            header.BackColor = CPanel;
            header.Paint += PaintHeader;

            stateLabel = new Label();
            stateLabel.AutoSize = true;
            stateLabel.Font = new Font("Microsoft YaHei UI", 15f, FontStyle.Bold);
            stateLabel.Location = new Point(S(46), S(14));

            subLabel = new Label();
            subLabel.AutoSize = true;
            subLabel.ForeColor = CMuted;
            subLabel.Location = new Point(S(48), S(52));

            statsLabel = new Label();
            statsLabel.AutoSize = true;
            statsLabel.ForeColor = CMuted;
            statsLabel.Location = new Point(S(48), S(74));

            header.Controls.Add(stateLabel);
            header.Controls.Add(subLabel);
            header.Controls.Add(statsLabel);

            listTitle = new Label();
            listTitle.Dock = DockStyle.Top;
            listTitle.Height = S(34);
            listTitle.Padding = new Padding(S(14), S(10), 0, 0);
            listTitle.Text = "最近记录";
            listTitle.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);

            list = new ListView();
            list.Dock = DockStyle.Fill;
            list.View = View.Details;
            list.FullRowSelect = true;
            list.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            list.BorderStyle = BorderStyle.None;
            list.Columns.Add("时间", S(140));
            list.Columns.Add("事件", S(96));
            list.Columns.Add("说明", S(300));
            list.Resize += delegate { FitColumns(); };

            bottom = new Panel();
            bottom.Dock = DockStyle.Bottom;
            bottom.Height = S(54);
            bottom.BackColor = CPanel;

            checkBtn = new Button();
            checkBtn.Text = "立即检查";
            checkBtn.Size = new Size(S(96), S(30));
            checkBtn.Location = new Point(S(14), S(12));
            checkBtn.Click += delegate { guard.CheckNow(); };

            logBtn = new Button();
            logBtn.Text = "打开日志";
            logBtn.Size = new Size(S(96), S(30));
            logBtn.Location = new Point(S(118), S(12));
            logBtn.Click += delegate { OpenLog(); };

            autoBox = new CheckBox();
            autoBox.Text = "开机自启";
            autoBox.AutoSize = true;
            autoBox.Checked = Autostart.IsEnabled();
            autoBox.CheckedChanged += AutoChanged;

            bottom.Controls.Add(checkBtn);
            bottom.Controls.Add(logBtn);
            bottom.Controls.Add(autoBox);
            bottom.Resize += delegate { PlaceAutoBox(); };

            // Fill control first so it docks last
            Controls.Add(list);
            Controls.Add(listTitle);
            Controls.Add(header);
            Controls.Add(bottom);

            if (withTray)
            {
                tray = new NotifyIcon();
                tray.Text = Program.AppName;
                tray.Icon = appIcon;
                tray.Visible = true;
                tray.DoubleClick += delegate { ShowFromTray(); };
                ContextMenuStrip menu = new ContextMenuStrip();
                menu.Items.Add("打开窗口", null, delegate { ShowFromTray(); });
                menu.Items.Add("立即检查", null, delegate { guard.CheckNow(); });
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add("退出（停止守护）", null, delegate { ExitApp(); });
                tray.ContextMenuStrip = menu;
            }

            timer = new System.Windows.Forms.Timer();
            timer.Interval = 1000;
            timer.Tick += delegate { UpdateView(); };
            timer.Start();

            PlaceAutoBox();
            FitColumns();
            UpdateView();
        }

        void PlaceAutoBox()
        {
            autoBox.Location = new Point(bottom.ClientSize.Width - autoBox.Width - S(16),
                                         (bottom.ClientSize.Height - autoBox.Height) / 2);
        }

        void FitColumns()
        {
            if (list.Columns.Count < 3) return;
            int rest = list.ClientSize.Width - list.Columns[0].Width - list.Columns[1].Width - S(4);
            list.Columns[2].Width = Math.Max(S(120), rest);
        }

        void PaintHeader(object sender, PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            int d = S(16);
            int y = stateLabel.Top + (stateLabel.Height - d) / 2;
            using (SolidBrush b = new SolidBrush(dotColor))
                e.Graphics.FillEllipse(b, S(20), y, d, d);
            using (Pen p = new Pen(Color.FromArgb(60, dotColor), S(4)))
                e.Graphics.DrawEllipse(p, S(20) - S(2), y - S(2), d + S(4), d + S(4));
            using (Pen line = new Pen(Color.FromArgb(228, 231, 236)))
                e.Graphics.DrawLine(line, 0, header.Height - 1, header.Width, header.Height - 1);
        }

        public void UpdateView()
        {
            Status s = guard.GetStatus();
            DateTime now = DateTime.Now;

            string stateText; Color c;
            if (s.Busy) { stateText = "即时回放：正在重新开启…"; c = COff; }
            else if (s.State == ReplayState.On) { stateText = "即时回放：已开启"; c = COn; }
            else if (s.State == ReplayState.Off && s.Blocker != null)
            {
                stateText = s.BlockerConfirmed ? "即时回放：被阻止" : "即时回放：可能被阻止"; c = COff;
            }
            else if (s.State == ReplayState.Off) { stateText = "即时回放：已关闭"; c = COff; }
            else { stateText = "即时回放：状态未知"; c = CUnknown; }

            List<string> sub = new List<string>();
            if (s.PauseReason != null)
                sub.Add(s.PauseReason + " 运行中，暂停拉起");
            else if (s.State == ReplayState.Off && s.Blocker != null && !s.Busy)
                sub.Add("阻止者：" + s.Blocker);
            else if (s.State == ReplayState.Unknown && s.Reason != null)
                sub.Add(s.Reason);
            else
                sub.Add("守护已运行 " + FormatSpan(now - s.StartedAt));
            if (s.State == ReplayState.Off && !s.Busy && s.PauseReason == null && s.NextTry > now)
                sub.Add(s.NextTry.ToString("HH:mm") + " 重试");
            if (s.LastCheck != DateTime.MinValue) sub.Add(s.LastCheck.ToString("HH:mm:ss") + " 检查");
            string subText = string.Join("  ·  ", sub.ToArray());
            string statsText = string.Format("今天被关 {0} 次，拉起 {1} 次  ·  近 7 天拉起 {2} 次", s.TodayOff, s.TodayOn, s.WeekOn);

            if (stateLabel.Text != stateText) stateLabel.Text = stateText;
            stateLabel.ForeColor = c == CUnknown ? CMuted : c;
            if (subLabel.Text != subText) subLabel.Text = subText;
            if (statsLabel.Text != statsText) statsLabel.Text = statsText;
            if (dotColor != c) { dotColor = c; header.Invalidate(); }

            if (s.Version != shownVersion)
            {
                shownVersion = s.Version;
                FillList(s.Entries);
            }
            UpdateTray(s);
        }

        void FillList(List<LogEntry> entries)
        {
            list.BeginUpdate();
            list.Items.Clear();
            for (int i = entries.Count - 1; i >= 0 && list.Items.Count < 300; i--)
            {
                LogEntry e = entries[i];
                if (e.Kind == "START") continue;   // noise; still kept in the log file
                ListViewItem item = new ListViewItem(e.Time.ToString("MM-dd HH:mm:ss"));
                item.SubItems.Add(KindName(e.Kind));
                item.SubItems.Add(ShortText(e));
                item.UseItemStyleForSubItems = false;
                Color kc = KindColor(e.Kind);
                item.SubItems[1].ForeColor = kc;
                item.SubItems[0].ForeColor = CMuted;
                list.Items.Add(item);
            }
            list.EndUpdate();
        }

        // Also tidies entries written by older versions, which used long sentences
        static string ShortText(LogEntry e)
        {
            string t = e.Text ?? "";
            switch (e.Kind)
            {
                case "OFF":
                case "BACK":
                    return "";
                case "ON":
                    return t.Contains("重启") ? "重启了回放" : "";
                case "BLOCKED":
                {
                    System.Text.RegularExpressions.Match n = System.Text.RegularExpressions.Regex.Match(t, @"第 (\d+) 次");
                    System.Text.RegularExpressions.Match w = System.Text.RegularExpressions.Regex.Match(t, @"(\d+ (?:分钟|秒))后");
                    if (n.Success && w.Success) return "第 " + n.Groups[1].Value + " 次，" + w.Groups[1].Value + "后重试";
                    return t;
                }
                case "HELD":
                {
                    System.Text.RegularExpressions.Match m = System.Text.RegularExpressions.Regex.Match(t, @"^(可能)?被 (.+?) 阻止");
                    if (m.Success)
                    {
                        string who = System.Text.RegularExpressions.Regex.Replace(m.Groups[2].Value, @"（[^）]*）", "");
                        return (m.Groups[1].Success ? "可能是 " : "") + who;
                    }
                    return t;
                }
                default:
                    return t;
            }
        }

        static string KindName(string kind)
        {
            switch (kind)
            {
                case "START": return "守护启动";
                case "OFF": return "被关闭";
                case "ON": return "已拉起";
                case "BACK": return "自行恢复";
                case "BLOCKED": return "拉起失败";
                case "HELD": return "被阻止";
                case "PAUSED": return "暂停拉起";
                case "RESUMED": return "恢复守护";
                case "ERROR": return "错误";
                default: return kind;
            }
        }

        static Color KindColor(string kind)
        {
            switch (kind)
            {
                case "ON":
                case "BACK": return COn;
                case "OFF":
                case "BLOCKED":
                case "HELD":
                case "ERROR": return COff;
                default: return CMuted;
            }
        }

        void UpdateTray(Status s)
        {
            if (tray == null) return;
            ReplayState st = s.Busy ? ReplayState.Off : s.State;
            string tip = Program.AppName + " · " + (s.PauseReason != null ? "已暂停拉起" :
                         st == ReplayState.On ? "即时回放已开启" :
                         st == ReplayState.Off ? (s.Blocker != null ? "即时回放被阻止" : "即时回放已关闭") : "状态未知");
            if (tray.Text != tip) tray.Text = tip;
            if (st == trayState || appIcon == null) return;
            trayState = st;

            int size = SystemInformation.SmallIconSize.Width;
            using (Bitmap bmp = new Bitmap(size, size))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (Icon small = new Icon(appIcon, size, size)) g.DrawIcon(small, new Rectangle(0, 0, size, size));
                    if (st != ReplayState.On)
                    {
                        // Badge in the corner when replay is not running
                        int d = Math.Max(6, size * 7 / 16);
                        Rectangle r = new Rectangle(size - d, size - d, d - 1, d - 1);
                        using (SolidBrush b = new SolidBrush(st == ReplayState.Off ? COff : CUnknown)) g.FillEllipse(b, r);
                        using (Pen p = new Pen(Color.White, Math.Max(1f, size / 16f))) g.DrawEllipse(p, r);
                    }
                }
                IntPtr h = bmp.GetHicon();
                tray.Icon = Icon.FromHandle(h);
                if (trayHandle != IntPtr.Zero) Native.DestroyIcon(trayHandle);
                trayHandle = h;
            }
        }

        void AutoChanged(object sender, EventArgs e)
        {
            try { Autostart.Set(autoBox.Checked); }
            catch (Exception ex)
            {
                MessageBox.Show(this, "设置开机自启失败：" + ex.Message, Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                autoBox.CheckedChanged -= AutoChanged;
                autoBox.Checked = Autostart.IsEnabled();
                autoBox.CheckedChanged += AutoChanged;
            }
        }

        void OpenLog()
        {
            try { Process.Start("notepad.exe", "\"" + Program.LogPath + "\""); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, Program.AppName); }
        }

        public void ShowFromTray()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            Native.SetForegroundWindow(Handle);
            UpdateView();
        }

        void ExitApp()
        {
            reallyExit = true;
            if (tray != null) tray.Visible = false;
            Application.Exit();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (tray != null && !reallyExit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;   // keep guarding in the tray
                Hide();
                return;
            }
            base.OnFormClosing(e);
        }

        static string FormatSpan(TimeSpan t)
        {
            if (t.TotalMinutes < 1) return "不到 1 分钟";
            if (t.TotalHours < 1) return (int)t.TotalMinutes + " 分钟";
            if (t.TotalDays < 1) return (int)t.TotalHours + " 小时 " + t.Minutes + " 分";
            return (int)t.TotalDays + " 天 " + t.Hours + " 小时";
        }
    }

    // ---------------------------------------------------------------- program

    static class Program
    {
        public const string AppName = "回放守护";
        public static string LogPath;
        static Mutex mutex;

        [STAThread]
        static void Main(string[] args)
        {
            bool background = false;
            string snapshot = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--background") background = true;
                else if (args[i] == "--snapshot" && i + 1 < args.Length) snapshot = args[++i];
            }

            try { Native.SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            LogPath = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "replay-guard.log");

            if (snapshot != null) { Snapshot(snapshot); return; }

            bool created;
            mutex = new Mutex(true, @"Local\ReplayGuardApp_7f3c", out created);
            EventWaitHandle showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\ReplayGuardShow_7f3c");
            if (!created)
            {
                // Already running: ask that copy to show its window
                if (!background) { Native.AllowSetForegroundWindow(-1); showEvent.Set(); }
                return;
            }

            Guard guard = new Guard(LogPath);
            MainForm form = new MainForm(guard, true);
            IntPtr unused = form.Handle;   // create the window handle so BeginInvoke works while hidden
            guard.Changed += delegate
            {
                try { form.BeginInvoke(new Action(form.UpdateView)); } catch { }
            };

            Thread waiter = new Thread(delegate ()
            {
                while (true)
                {
                    showEvent.WaitOne();
                    try { form.BeginInvoke(new Action(form.ShowFromTray)); } catch { }
                }
            });
            waiter.IsBackground = true;
            waiter.Start();

            guard.Start();
            if (!background) form.Show();
            Application.Run();
            GC.KeepAlive(mutex);
        }

        static void Snapshot(string path)
        {
            Guard guard = new Guard(LogPath);
            guard.LoadAndProbe();
            MainForm f = new MainForm(guard, false);
            f.StartPosition = FormStartPosition.Manual;
            f.Location = new Point(-5000, -5000);
            f.ShowInTaskbar = false;
            f.Show();
            f.UpdateView();
            Application.DoEvents();
            using (Bitmap bmp = new Bitmap(f.Width, f.Height))
            {
                f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height));
                bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            }
            f.Close();
        }
    }
}
