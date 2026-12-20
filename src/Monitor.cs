using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace KHHotfix
{
    internal sealed class TrackedProcess
    {
        static readonly HashSet<string> GameNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "KINGDOM HEARTS FINAL MIX", "KINGDOM HEARTS Re_Chain of Memories", "KINGDOM HEARTS II FINAL MIX",
            "KINGDOM HEARTS Birth by Sleep FINAL MIX", "KINGDOM HEARTS Theater"
        };

        public readonly int Pid;
        public readonly string Name, ImagePath;
        public readonly bool OwnsHandle, IsGame, IsHangWatched;
        public readonly DateTime FirstSeenUtc = DateTime.UtcNow;
        public IntPtr Handle;
        public bool HadWindow, WindowGoneLogged, Exited, KilledByHotfix, FixDone;
        public int FixAttempts;
        public LoadingGuard Loading;
        public DateTime LastVisibleUtc = DateTime.UtcNow, HungSinceUtc = DateTime.MinValue, ExitedUtc;
        public uint ExitCode;
        public string KillReason;
        readonly List<KeyValuePair<DateTime, long>> cpu = new List<KeyValuePair<DateTime, long>>();

        public TrackedProcess(int pid, string imagePath, IntPtr handle, bool ownsHandle)
        {
            Pid = pid;
            ImagePath = imagePath;
            Name = Path.GetFileNameWithoutExtension(imagePath);
            Handle = handle;
            OwnsHandle = ownsHandle;
            IsGame = GameNames.Contains(Name);
            IsHangWatched = IsGame || Name.Equals("KINGDOM HEARTS HD 1.5+2.5 Launcher", StringComparison.OrdinalIgnoreCase);
        }

        public string Label { get { return Name + ".exe (pid " + Pid + ")"; } }

        public static bool IsGameName(string name) { return name != null && GameNames.Contains(name); }

        public void SampleCpu(DateTime now)
        {
            long t = Native.CpuTime(Handle);
            if (t < 0) return;
            cpu.Add(new KeyValuePair<DateTime, long>(now, t));
            cpu.RemoveAll(s => (now - s.Key).TotalSeconds > 60);
        }

        // CPU seconds used during the last `seconds`, or -1 if there is not enough history yet.
        public double CpuSecondsOver(double seconds, DateTime now)
        {
            if (cpu.Count < 2) return -1;
            KeyValuePair<DateTime, long>? baseline = null;
            foreach (var s in cpu) { if ((now - s.Key).TotalSeconds >= seconds) baseline = s; else break; }
            if (baseline == null) return -1;
            return (cpu[cpu.Count - 1].Value - baseline.Value.Value) / 1e7;
        }
    }

    internal static class CrashCodes
    {
        public const uint KilledByHotfix = 0x4B48; // "KH"

        public static bool IsCrash(uint c)
        {
            if (c == 0xC000013A || c == KilledByHotfix) return false;
            return c >= 0xC0000000 || c == 0xE0434352 || c == 0x80000003 || (c & 0xFFFF0000) == 0x887A0000;
        }

        public static string Describe(uint c)
        {
            switch (c)
            {
                case 0x35: return " (Steam could not provide the licence - e.g. locked by Steam Family)";
                case 0xC0000005: return " (access violation)";
                case 0xC0000374: return " (heap corruption)";
                case 0xC0000409: return " (stack buffer overrun / fail-fast)";
                case 0xC00000FD: return " (stack overflow)";
                case 0xC0000017: return " (out of memory)";
                case 0xC000012D: return " (commit limit reached)";
                case 0xC000001D: return " (illegal instruction)";
                case 0xC0000142: return " (DLL initialization failed)";
                case 0xC000041D: return " (fatal exception in a user callback)";
                case 0xC0000602: return " (fail-fast exception)";
                case 0xE0434352: return " (unhandled .NET exception)";
                case 0x80000003: return " (breakpoint)";
                case 0x887A0005: return " (DXGI_ERROR_DEVICE_REMOVED - GPU driver reset)";
                case 0x887A0006: return " (DXGI_ERROR_DEVICE_HUNG - GPU hang)";
                case 0x887A0007: return " (DXGI_ERROR_DEVICE_RESET)";
                case 0x887A0020: return " (DXGI_ERROR_DRIVER_INTERNAL_ERROR)";
                case KilledByHotfix: return " (terminated by KHHotfix)";
                default: return "";
            }
        }

        // The five games hand their exit code to the collection's bootstrapper, which acts on it (see GameFixes). The
        // bootstrapper, the Launcher and WaitTitleProject.exe give these codes no known meaning.
        public static string DescribeExit(uint c, bool game)
        {
            if (game && c == 0x100) return " (Quit Game)";
            if (game && c == 1) return " (back to its title screen)";
            if (game && c == 0) return " (back to the collection menu)";
            return Describe(c);
        }
    }

    // What an event of Windows (or a report folder of Windows Error Reporting) says about a KH program.
    internal enum EventKind { Crash, Hang, Note }

    internal sealed class WinEvent
    {
        public DateTime Time;
        public string Provider = "", Text = "";
        public int Id;
        public string[] Data = new string[0];   // the event's values (EventData): unlike Text, never translated

        bool IsWer { get { return Id == 1001 && Provider.Equals("Windows Error Reporting", StringComparison.OrdinalIgnoreCase); } }

        // Windows Error Reporting (1001) keeps its event name (APPCRASH, AppHangB1, RADAR_PRE_LEAK_64, ...) in EventName and
        // the program in P1; Application Error (1000) and Application Hang (1002) keep the program in AppName.
        public string EventName { get { return IsWer ? Value(2) : ""; } }
        public string App { get { return IsWer ? Value(5) : Id == 1000 || Id == 1002 ? Value(0) : ""; } }
        public EventKind Kind { get { return Events.Classify(Provider, Id, Data); } }

        string Value(int i) { return i < Data.Length && Data[i] != null ? Data[i].Trim() : ""; }

        // "Windows Error Reporting RADAR_PRE_LEAK_64 for KINGDOM HEARTS Re_Chain of Memories.exe at 21:12:40"
        public string Describe()
        {
            string name = EventName.Length > 0 ? " " + EventName : " event " + Id.ToString(CultureInfo.InvariantCulture);
            return Provider + name + (App.Length > 0 ? " for " + App : "") + " at " + Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        }

        public string Format(string remark)
        {
            return string.Format(CultureInfo.InvariantCulture, "[{0:yyyy-MM-dd HH:mm:ss}] {1} / event {2}{3}", Time, Provider, Id, remark == null ? "" : " (" + remark + ")")
                + Environment.NewLine + Text.Trim() + Environment.NewLine + Environment.NewLine;
        }
    }

    internal static class Events
    {
        static readonly HashSet<string> WerCrashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "APPCRASH", "BEX", "BEX64", "CLR20r3", "MoAppCrash", "MoBEX" };

        // Events with one of `ids` logged since `sinceLocal` whose text names one of `needles`.
        public static List<WinEvent> Read(string log, int[] ids, DateTime sinceLocal, string[] needles)
        {
            var list = new List<WinEvent>();
            try
            {
                string ts = sinceLocal.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
                string idFilter = string.Join(" or ", ids.Select(i => "EventID=" + i.ToString(CultureInfo.InvariantCulture)));
                string xpath = "*[System[(" + idFilter + ") and TimeCreated[@SystemTime>='" + ts + "']]]";
                using (var reader = new EventLogReader(new EventLogQuery(log, PathType.LogName, xpath)))
                {
                    for (EventRecord r = reader.ReadEvent(); r != null; r = reader.ReadEvent())
                    {
                        using (r)
                        {
                            string[] data;
                            try { data = r.Properties.Select(p => Convert.ToString(p.Value, CultureInfo.InvariantCulture)).ToArray(); }
                            catch { data = new string[0]; }
                            string msg = null;
                            try { msg = r.FormatDescription(); } catch { }
                            if (string.IsNullOrEmpty(msg)) msg = string.Join(" | ", data);
                            if (!needles.Any(n => msg.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0)) continue;
                            list.Add(new WinEvent { Time = r.TimeCreated ?? DateTime.MinValue, Provider = r.ProviderName ?? "", Id = r.Id, Text = msg, Data = data });
                        }
                    }
                }
            }
            catch (Exception ex) { Log.Info("Event log '" + log + "' not readable: " + ex.Message); }
            return list;
        }

        public static string Query(string log, int[] ids, DateTime sinceLocal, string[] needles)
        {
            return string.Concat(Read(log, ids, sinceLocal, needles).Select(e => e.Format(null)));
        }

        // Crashes and hangs of a KH program. Everything else Windows logs about one is a note, e.g. its check for a possible
        // memory leak (RADAR_PRE_LEAK_64) or a hang that ended by itself (AppHangTransient). Decided by the event's values:
        // its text is in the language of Windows.
        public static EventKind Classify(string provider, int id, IList<string> data)
        {
            if (id == 1000 && Is(provider, "Application Error") || id == 1026 && Is(provider, ".NET Runtime")) return EventKind.Crash;
            if (id == 1002 && Is(provider, "Application Hang")) return EventKind.Hang;
            if (id == 1001 && Is(provider, "Windows Error Reporting")) return WerKind(data != null && data.Count > 2 ? data[2] : null);
            return EventKind.Note;
        }

        // A report of Windows Error Reporting by its event name (event 1001: EventName, Report.wer: EventType).
        public static EventKind WerKind(string name)
        {
            name = (name ?? "").Trim();
            if (WerCrashes.Contains(name)) return EventKind.Crash;
            if ((name.StartsWith("AppHang", StringComparison.OrdinalIgnoreCase) || name.StartsWith("MoAppHang", StringComparison.OrdinalIgnoreCase))
                && name.IndexOf("Transient", StringComparison.OrdinalIgnoreCase) < 0) return EventKind.Hang;
            return EventKind.Note;
        }

        // A report folder of Windows Error Reporting by the event type in its Report.wer, or by the start of its name
        // (AppCrash_..., AppHang_...) when that cannot be read.
        public static EventKind WerReportKind(string dir)
        {
            string type = null;
            try
            {
                string file = Path.Combine(dir, "Report.wer");
                if (File.Exists(file))
                    type = File.ReadAllLines(file).Where(l => l.StartsWith("EventType=", StringComparison.OrdinalIgnoreCase)).Select(l => l.Substring(10)).FirstOrDefault();
            }
            catch { }
            if (type == null)
            {
                string name = Path.GetFileName(dir.TrimEnd('\\'));
                int cut = name.IndexOf('_');
                type = cut > 0 ? name.Substring(0, cut) : name;
            }
            return WerKind(type);
        }

        static bool Is(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
    }

    // Message-only window that receives the global hotkeys (panic Ctrl+Alt+K, bug report Ctrl+Alt+B).
    internal sealed class HotkeyWindow : NativeWindow, IDisposable
    {
        const int WM_HOTKEY = 0x0312;
        readonly List<int> registered = new List<int>();
        public event Action<int> Pressed;

        public HotkeyWindow()
        {
            var cp = new CreateParams();
            cp.Parent = new IntPtr(-3); // HWND_MESSAGE
            CreateHandle(cp);
        }

        public bool Register(int id, string spec)
        {
            uint mods = 0x4000; // MOD_NOREPEAT
            Keys key = Keys.None;
            foreach (string raw in spec.Split('+'))
            {
                string t = raw.Trim().ToLowerInvariant();
                if (t == "ctrl" || t == "control") mods |= 0x2;
                else if (t == "alt") mods |= 0x1;
                else if (t == "shift") mods |= 0x4;
                else if (t == "win") mods |= 0x8;
                else if (!Enum.TryParse(raw.Trim(), true, out key)) return false;
            }
            if (key == Keys.None) return false;
            if (!Native.RegisterHotKey(Handle, id, mods, (uint)key)) return false;
            registered.Add(id);
            return true;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY)
            {
                Action<int> h = Pressed;
                if (h != null) h(m.WParam.ToInt32());
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            foreach (int id in registered) Native.UnregisterHotKey(Handle, id);
            registered.Clear();
            if (Handle != IntPtr.Zero) DestroyHandle();
        }
    }
}
