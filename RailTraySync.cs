using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("RailTraySync")]
[assembly: AssemblyDescription("Event-driven system tray icon synchronizer for Windows RemoteApp (RAIL) sessions")]
[assembly: AssemblyProduct("RailTraySync")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace RailTraySync
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            if (args != null && args.Length > 0 &&
                string.Equals(args[0], "--once", StringComparison.OrdinalIgnoreCase))
            {
                uint msg = NativeMethods.RegisterWindowMessage("TaskbarCreated");
                if (msg != 0)
                {
                    NativeMethods.PostMessage(NativeMethods.HWND_BROADCAST, msg, IntPtr.Zero, IntPtr.Zero);
                }
                return;
            }

            bool createdNew;
            using (Mutex mutex = new Mutex(true, "Local\\RailTraySync_SingleInstance", out createdNew))
            {
                if (!createdNew)
                {
                    return;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TraySyncContext());
            }
        }
    }

    internal sealed class TraySyncContext : ApplicationContext
    {
        private readonly HiddenHostWindow _hostWindow;
        private readonly uint _wmTaskbarCreated;
        private readonly NativeMethods.WinEventDelegate _winEventDelegate;
        private IntPtr _winEventHook;
        private readonly HashSet<uint> _seenPids = new HashSet<uint>();
        private readonly System.Windows.Forms.Timer _cleanupTimer;
        private readonly string _logPath;

        private static readonly HashSet<string> ExcludedProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "RailTraySync",
            "rdpshell",
            "rdpinit",
            "rdpclip",
            "explorer",
            "dwm",
            "csrss",
            "winlogon",
            "conhost",
            "cmd",
            "powershell",
            "pwsh",
            "wscript",
            "cscript",
            "ctfmon",
            "SearchUI",
            "SearchApp",
            "ShellExperienceHost",
            "StartMenuExperienceHost",
            "TextInputHost",
            "ApplicationFrameHost",
            "SystemSettings",
            "taskmgr",
            "vmtoolsd",
            "vmwaretray",
            "vmwareuser"
        };

        public TraySyncContext()
        {
            _logPath = Path.Combine(Path.GetTempPath(), "RailTraySync.log");
            _wmTaskbarCreated = NativeMethods.RegisterWindowMessage("TaskbarCreated");

            Log(string.Format("Started (PID={0}, Session={1}, WM_TaskbarCreated=0x{2:X})",
                Process.GetCurrentProcess().Id,
                Process.GetCurrentProcess().SessionId,
                _wmTaskbarCreated));

            SeedExistingProcesses();

            _hostWindow = new HiddenHostWindow(OnSessionChanged);
            if (!NativeMethods.WTSRegisterSessionNotification(_hostWindow.Handle, NativeMethods.NOTIFY_FOR_THIS_SESSION))
            {
                Log("Warning: WTSRegisterSessionNotification failed, err=" + Marshal.GetLastWin32Error());
            }

            _winEventDelegate = new NativeMethods.WinEventDelegate(OnWinEvent);
            _winEventHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_OBJECT_SHOW,
                NativeMethods.EVENT_OBJECT_SHOW,
                IntPtr.Zero,
                _winEventDelegate,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);

            if (_winEventHook == IntPtr.Zero)
            {
                Log("Error: SetWinEventHook failed, err=" + Marshal.GetLastWin32Error());
            }

            _cleanupTimer = new System.Windows.Forms.Timer();
            _cleanupTimer.Interval = 300000; // 5 minutes
            _cleanupTimer.Tick += delegate { CleanupExitedPids(); };
            _cleanupTimer.Start();

            // Initial broadcast shortly after startup to sync apps launched alongside this daemon
            ScheduleAction(2000, delegate
            {
                BroadcastTaskbarCreated("startup");
            });
        }

        private void SeedExistingProcesses()
        {
            try
            {
                Process[] procs = Process.GetProcesses();
                for (int i = 0; i < procs.Length; i++)
                {
                    try
                    {
                        _seenPids.Add((uint)procs[i].Id);
                    }
                    catch { }
                    finally
                    {
                        procs[i].Dispose();
                    }
                }
            }
            catch { }
        }

        private void CleanupExitedPids()
        {
            try
            {
                HashSet<uint> alive = new HashSet<uint>();
                Process[] procs = Process.GetProcesses();
                for (int i = 0; i < procs.Length; i++)
                {
                    try
                    {
                        alive.Add((uint)procs[i].Id);
                    }
                    catch { }
                    finally
                    {
                        procs[i].Dispose();
                    }
                }
                _seenPids.IntersectWith(alive);
            }
            catch { }
        }

        private void OnSessionChanged(int eventCode)
        {
            if (eventCode == NativeMethods.WTS_REMOTE_CONNECT ||
                eventCode == NativeMethods.WTS_SESSION_UNLOCK)
            {
                Log("Session event detected: " + eventCode + ", scheduling broadcast refresh");
                ScheduleAction(2500, delegate
                {
                    BroadcastTaskbarCreated("session_event_" + eventCode);
                });
            }
        }

        private void OnWinEvent(
            IntPtr hWinEventHook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime)
        {
            if (idObject != NativeMethods.OBJID_WINDOW || idChild != NativeMethods.CHILDID_SELF || hwnd == IntPtr.Zero)
            {
                return;
            }

            if (NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT) != hwnd)
            {
                return;
            }

            if (!NativeMethods.IsWindowVisible(hwnd))
            {
                return;
            }

            uint pid;
            NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
            if (pid == 0 || _seenPids.Contains(pid))
            {
                return;
            }

            _seenPids.Add(pid);

            string procName = null;
            string procDir = null;
            try
            {
                using (Process p = Process.GetProcessById((int)pid))
                {
                    procName = p.ProcessName;
                    try
                    {
                        string exePath = p.MainModule != null ? p.MainModule.FileName : null;
                        if (!string.IsNullOrEmpty(exePath))
                        {
                            procDir = Path.GetDirectoryName(exePath);
                        }
                    }
                    catch { }
                }
            }
            catch
            {
                return;
            }

            if (string.IsNullOrEmpty(procName) || ExcludedProcesses.Contains(procName))
            {
                return;
            }

            Log(string.Format("New GUI process detected: {0} (PID={1})", procName, pid));

            // Targeted refresh at 2.5s and 6.0s for the new app (and sibling processes in same folder)
            ScheduleAction(2500, delegate
            {
                RefreshProcessGroup(pid, procName, procDir, "t+2.5s");
            });

            ScheduleAction(6000, delegate
            {
                RefreshProcessGroup(pid, procName, procDir, "t+6.0s");
            });
        }

        private void RefreshProcessGroup(uint primaryPid, string primaryName, string primaryDir, string tag)
        {
            if (_wmTaskbarCreated == 0)
            {
                return;
            }

            HashSet<uint> targetPids = new HashSet<uint>();
            targetPids.Add(primaryPid);

            bool allowDirGroup = false;
            if (!string.IsNullOrEmpty(primaryDir))
            {
                string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                allowDirGroup = string.IsNullOrEmpty(winDir) ||
                    !primaryDir.StartsWith(winDir, StringComparison.OrdinalIgnoreCase);
            }

            try
            {
                Process[] procs = Process.GetProcesses();
                for (int i = 0; i < procs.Length; i++)
                {
                    Process p = procs[i];
                    try
                    {
                        uint pid = (uint)p.Id;
                        if (pid == primaryPid)
                        {
                            continue;
                        }

                        if (string.Equals(p.ProcessName, primaryName, StringComparison.OrdinalIgnoreCase))
                        {
                            targetPids.Add(pid);
                            continue;
                        }

                        if (allowDirGroup)
                        {
                            try
                            {
                                string exePath = p.MainModule != null ? p.MainModule.FileName : null;
                                if (!string.IsNullOrEmpty(exePath) &&
                                    exePath.StartsWith(primaryDir, StringComparison.OrdinalIgnoreCase))
                                {
                                    targetPids.Add(pid);
                                }
                            }
                            catch { }
                        }
                    }
                    catch { }
                    finally
                    {
                        p.Dispose();
                    }
                }
            }
            catch { }

            int sentCount = 0;

            // 1. All top-level windows (visible and hidden) belonging to targetPids
            NativeMethods.EnumWindows(delegate(IntPtr h, IntPtr lParam)
            {
                uint wPid;
                NativeMethods.GetWindowThreadProcessId(h, out wPid);
                if (targetPids.Contains(wPid))
                {
                    NativeMethods.PostMessage(h, _wmTaskbarCreated, IntPtr.Zero, IntPtr.Zero);
                    sentCount++;
                }
                return true;
            }, IntPtr.Zero);

            // 2. Message-only windows belonging to targetPids
            IntPtr msgWnd = IntPtr.Zero;
            while (true)
            {
                msgWnd = NativeMethods.FindWindowEx(NativeMethods.HWND_MESSAGE, msgWnd, null, null);
                if (msgWnd == IntPtr.Zero)
                {
                    break;
                }
                uint wPid;
                NativeMethods.GetWindowThreadProcessId(msgWnd, out wPid);
                if (targetPids.Contains(wPid))
                {
                    NativeMethods.PostMessage(msgWnd, _wmTaskbarCreated, IntPtr.Zero, IntPtr.Zero);
                    sentCount++;
                }
            }

            Log(string.Format("Targeted TaskbarCreated [{0}] -> {1} (PIDs={2}, Windows={3})",
                tag, primaryName, targetPids.Count, sentCount));
        }

        private void BroadcastTaskbarCreated(string reason)
        {
            if (_wmTaskbarCreated == 0)
            {
                return;
            }
            NativeMethods.PostMessage(NativeMethods.HWND_BROADCAST, _wmTaskbarCreated, IntPtr.Zero, IntPtr.Zero);
            Log("Broadcast TaskbarCreated (" + reason + ")");
        }

        private void ScheduleAction(int delayMs, Action action)
        {
            System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
            timer.Interval = delayMs;
            timer.Tick += delegate
            {
                timer.Stop();
                timer.Dispose();
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    Log("Scheduled action error: " + ex.Message);
                }
            };
            timer.Start();
        }

        private void Log(string message)
        {
            try
            {
                FileInfo fi = new FileInfo(_logPath);
                if (fi.Exists && fi.Length > 204800)
                {
                    File.Delete(_logPath);
                }
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " | " + message + Environment.NewLine;
                File.AppendAllText(_logPath, line, Encoding.UTF8);
            }
            catch { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_winEventHook != IntPtr.Zero)
                {
                    NativeMethods.UnhookWinEvent(_winEventHook);
                    _winEventHook = IntPtr.Zero;
                }
                if (_cleanupTimer != null)
                {
                    _cleanupTimer.Stop();
                    _cleanupTimer.Dispose();
                }
                if (_hostWindow != null)
                {
                    NativeMethods.WTSUnRegisterSessionNotification(_hostWindow.Handle);
                    _hostWindow.DestroyHandle();
                }
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class HiddenHostWindow : NativeWindow
    {
        private readonly Action<int> _onSessionChanged;

        public HiddenHostWindow(Action<int> onSessionChanged)
        {
            _onSessionChanged = onSessionChanged;
            CreateParams cp = new CreateParams();
            cp.Caption = "RailTraySyncHostWindow";
            CreateHandle(cp);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == NativeMethods.WM_WTSSESSION_CHANGE && _onSessionChanged != null)
            {
                _onSessionChanged(m.WParam.ToInt32());
            }
            base.WndProc(ref m);
        }
    }

    internal static class NativeMethods
    {
        public static readonly IntPtr HWND_BROADCAST = new IntPtr(0xffff);
        public static readonly IntPtr HWND_MESSAGE = new IntPtr(-3);

        public const uint EVENT_OBJECT_SHOW = 0x8002;
        public const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        public const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

        public const int OBJID_WINDOW = 0;
        public const int CHILDID_SELF = 0;
        public const uint GA_ROOT = 2;

        public const int WM_WTSSESSION_CHANGE = 0x02B1;
        public const int NOTIFY_FOR_THIS_SESSION = 0;
        public const int WTS_REMOTE_CONNECT = 0x3;
        public const int WTS_SESSION_UNLOCK = 0x8;

        public delegate void WinEventDelegate(
            IntPtr hWinEventHook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime);

        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern uint RegisterWindowMessage(string lpString);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWinEventHook(
            uint eventMin,
            uint eventMax,
            IntPtr hmodWinEventProc,
            WinEventDelegate lpfnWinEventProc,
            uint idProcess,
            uint idThread,
            uint dwFlags);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        [DllImport("user32.dll")]
        public static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        public static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string lpszClass, string lpszWindow);

        [DllImport("wtsapi32.dll", SetLastError = true)]
        public static extern bool WTSRegisterSessionNotification(IntPtr hWnd, int dwFlags);

        [DllImport("wtsapi32.dll", SetLastError = true)]
        public static extern bool WTSUnRegisterSessionNotification(IntPtr hWnd);
    }
}
