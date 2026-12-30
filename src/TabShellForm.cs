using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace GroupPanelApp
{
    // 高精度动画节拍器：multimedia timer (timeSetEvent 10ms, 分辨率 1ms) 回调只 PostMessage 到目标窗口，
    // UI 线程通过 WndProc 收到 WM_TICK 后再执行动画帧；实测约 100 帧/秒（平均间隔 10.00ms）。
    // 普通 WinForms Timer 的 WM_TIMER 粒度约 15.6ms 且会被消息队列合并（仅 ~45-60fps），无法做到 99fps。
    internal sealed class GpAnimClock
    {
        public const int WM_TICK = 0x8000 + 0x321; // WM_APP 自定义消息
        public const int WM_FOLLOW_TICK = 0x8000 + 0x322; // 窗口跟随专用节拍消息（与动画消息分开，互不干扰）
        private delegate void TimerProc(uint uTimerID, uint uMsg, IntPtr dwUser, IntPtr dw1, IntPtr dw2);
        [DllImport("winmm.dll")] private static extern uint timeSetEvent(uint uDelay, uint uResolution, TimerProc lpTimeProc, IntPtr dwUser, uint fuEvent);
        [DllImport("winmm.dll")] private static extern uint timeKillEvent(uint uTimerID);
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        private TimerProc proc; // 必须保持引用，否则回调委托被 GC 回收
        private uint tid = 0;
        private IntPtr hwnd = IntPtr.Zero;
        private int tickPending = 0; // 合并积压：上一帧还没处理完时不再投递新帧，避免消息队列堆积导致动画越播越慢/拖尾
        private System.Windows.Forms.Timer fallback;
        private readonly int msgId;
        public event EventHandler Tick;
        public bool Running { get { return tid != 0 || (fallback != null && fallback.Enabled); } }

        public GpAnimClock() : this(WM_TICK) { }
        public GpAnimClock(int customMsgId) { msgId = customMsgId; }

        public void Start(Control target, int intervalMs)
        {
            if (Running || target == null || !target.IsHandleCreated) return;
            hwnd = target.Handle;
            tickPending = 0;
            proc = OnMmTimer;
            try { tid = timeSetEvent((uint)intervalMs, 1, proc, hwnd, 1); } catch { tid = 0; }
            if (tid == 0)
            {
                // 回退：普通 WinForms 定时器（保证功能可用）
                fallback = new System.Windows.Forms.Timer { Interval = intervalMs };
                fallback.Tick += delegate { Dispatch(); };
                fallback.Start();
            }
        }

        private void OnMmTimer(uint id, uint msg, IntPtr user, IntPtr w, IntPtr l)
        {
            if (hwnd == IntPtr.Zero) return;
            // 只有队列里没有待处理的帧时才投递下一帧：UI 线程偶发卡一下时丢弃积压帧，动画按真实时间准时结束
            if (System.Threading.Interlocked.Exchange(ref tickPending, 1) != 0) return;
            if (!PostMessage(hwnd, (uint)msgId, IntPtr.Zero, IntPtr.Zero)) tickPending = 0;
        }

        public void Dispatch()
        {
            System.Threading.Interlocked.Exchange(ref tickPending, 0);
            EventHandler h = Tick;
            if (h != null) h(this, EventArgs.Empty);
        }

        public void Stop()
        {
            if (tid != 0) { try { timeKillEvent(tid); } catch { } tid = 0; }
            if (fallback != null) { try { fallback.Stop(); fallback.Dispose(); } catch { } fallback = null; }
        }
    }

    // 本模块专用 Win32 声明（独立于其他文件，避免常量重名）
    internal static class ShellWin32
    {
        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }

        public const int GWL_STYLE = -16;
        public const int GWL_EXSTYLE = -20;
        public const int GWLP_HWNDPARENT = -8;
        public const uint GW_OWNER = 4;
        public const uint GA_ROOT = 2;

        public const long WS_CHILD = 0x40000000L;
        public const long WS_VISIBLE = 0x10000000L;
        public const long WS_EX_APPWINDOW = 0x00040000L;
        public const long WS_EX_TOOLWINDOW = 0x00000080L;

        public const int SW_HIDE = 0;
        public const int SW_SHOWNORMAL = 1;
        public const int SW_SHOW = 5;
        public const int SW_MINIMIZE = 6;
        public const int SW_RESTORE = 9;

        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOZORDER = 0x0004;
        public const uint SWP_NOACTIVATE = 0x0010;
        public const uint SWP_FRAMECHANGED = 0x0020;
        public const uint SWP_SHOWWINDOW = 0x0040;

        public const uint WM_NCHITTEST = 0x0084;
        public const uint WM_MOUSEACTIVATE = 0x0021;
        public const int MA_NOACTIVATE = 3;
        public const int HTCAPTION = 2;
        public const int HTCLIENT = 1;

        [DllImport("user32.dll")] public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll")] public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
        [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vKey);
        // 所有跨进程窗口移动/改尺寸统一在 PerMonitorV2(-4) 线程上下文下执行，杜绝掉成 96 DPI 位图拉伸模糊
        public static void SafeMove(IntPtr hWnd, int x, int y, uint extraFlags)
        {
            IntPtr prev = SetThreadDpiAwarenessContext(new IntPtr(-4));
            try { SetWindowPos(hWnd, IntPtr.Zero, x, y, 0, 0, 0x0001 | extraFlags); } catch { }
            finally { SetThreadDpiAwarenessContext(prev); }
        }
        public static void SafeMoveSize(IntPtr hWnd, int x, int y, int w, int h, uint extraFlags)
        {
            IntPtr prev = SetThreadDpiAwarenessContext(new IntPtr(-4));
            try { SetWindowPos(hWnd, IntPtr.Zero, x, y, w, h, extraFlags); } catch { }
            finally { SetThreadDpiAwarenessContext(prev); }
        }
        [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr hWnd, int X, int Y, int nWidth, int nHeight, bool bRepaint);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
        public const int SW_MAXIMIZE = 3;
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern bool IsZoomed(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);
        [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT pt);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        // DWM 可见窗口框（不含不可见边框/阴影）：让标签栏与用户肉眼看到的窗口严格等宽对齐
        [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);
        public const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

        public static Rectangle GetVisibleFrameRect(IntPtr hwnd)
        {
            RECT r;
            try
            {
                if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out r, Marshal.SizeOf(typeof(RECT))) == 0)
                {
                    Rectangle v = new Rectangle(r.L, r.T, r.R - r.L, r.B - r.T);
                    if (v.Width > 50 && v.Height > 50) return v;
                }
            }
            catch { }
            RECT fr;
            GetWindowRect(hwnd, out fr);
            return new Rectangle(fr.L, fr.T, fr.R - fr.L, fr.B - fr.T);
        }

        // WinEvent 系统级窗口位置/尺寸变化事件：拖动软件窗口时实时跟随，替代轮询消除分离与掉帧
        public delegate void WinEventProc(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);
        [DllImport("user32.dll")] public static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventProc lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);
        [DllImport("user32.dll")] public static extern bool UnhookWinEvent(IntPtr hWinEventHook);
        public const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
        public const uint EVENT_SYSTEM_MINIMIZESTART = 0x0016;
        public const uint EVENT_SYSTEM_MINIMIZEEND = 0x0017;
        public const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        public const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
    }

    // 单个标签数据（对应一个分组快捷方式或一个被合并进来的运行窗口）
    public class ShellTabItem
    {
        public ItemDef RefItem = null;
        public IntPtr Hwnd = IntPtr.Zero;
        public string Title = "";
        public bool Managed = false; // 是否纳入本标签栏的「显示/隐藏编队」
        public bool Launching = false;
        public bool IsParkedOffscreen = false;
        public DateTime LaunchTime = DateTime.MinValue;
        public HashSet<IntPtr> PreLaunchHwnds = null; // 启动前桌面窗口快照（用于通用差集识别新打开窗口）
        public HashSet<int> PreLaunchPids = null; // 启动前进程快照（差集认窗时必须同时是新进程，防止误收编无关窗口）
        public Rectangle LastNormalRect = Rectangle.Empty;
        public Bitmap IconBmp = null;
        // 可见性跟踪：只有「曾经真正显示过」且「持续不可见超过数秒」才认定用户主动收托盘，杜绝 PWA 启动/切换过渡被误判导致整组误收起
        public bool HasBeenVisible = false;
        public DateTime LastVisibleTime = DateTime.MinValue;
        public bool Pinned = false; // 固定标签：垂直标签栏中固定到顶部固定区（只显示图标）
        public DateTime BoundTime = DateTime.MinValue;

        public bool IsWindowAlive { get { return Hwnd != IntPtr.Zero && ShellWin32.IsWindow(Hwnd); } }
        public string DisplayName
        {
            get
            {
                if (!string.IsNullOrEmpty(Title)) return Title;
                return RefItem != null ? RefItem.name : "标签";
            }
        }
    }

    // 全局标签栏调度管理器：负责按分组复用唯一标签栏、窗口归属去重、外部窗口拖入合并
    public static class TabShellManager
    {
        private static Dictionary<string, TabShellForm> barsByGroup = new Dictionary<string, TabShellForm>(StringComparer.OrdinalIgnoreCase);
        private static List<TabShellForm> openBars = new List<TabShellForm>();
        private static Dictionary<IntPtr, TabShellForm> hwndOwner = new Dictionary<IntPtr, TabShellForm>();

        private static int downX, downY;
        private static IntPtr downHwnd = IntPtr.Zero;
        private static bool downEligible = false;

        public static bool IsManagedHwnd(IntPtr h)
        {
            if (h == IntPtr.Zero) return false;
            TabShellForm f;
            if (hwndOwner.TryGetValue(h, out f))            {
                if (f != null && !f.IsDisposed) return true;
                hwndOwner.Remove(h);
            }
            return false;
        }

        public static void RegisterHwnd(IntPtr h, TabShellForm f)
        {
            if (h != IntPtr.Zero && f != null) hwndOwner[h] = f;
        }

        public static void UnregisterHwnd(IntPtr h, TabShellForm f)
        {
            if (h != IntPtr.Zero && hwndOwner.ContainsKey(h) && hwndOwner[h] == f) hwndOwner.Remove(h);
        }

        // 查询某软件是否已被标签栏托管且窗口仍存活（含 SW_HIDE 的后台标签）：供社交面板「运行中」徽章与正在运行列表使用
        public static List<IntPtr> GetAliveManagedWindows(ItemDef it)
        {
            List<IntPtr> output = new List<IntPtr>();
            if (it == null) return output;
            foreach (TabShellForm f in new List<TabShellForm>(openBars))
            {
                if (f == null || f.IsDisposed) continue;
                f.CollectAliveWindowsForItem(it, output);
            }
            return output;
        }

        // 激活被标签栏托管的某个软件窗口（含后台隐藏标签）：显示标签栏并切换到对应标签
        public static bool ActivateManagedWindow(IntPtr h)
        {
            TabShellForm f;
            if (h == IntPtr.Zero || !hwndOwner.TryGetValue(h, out f) || f == null || f.IsDisposed) return false;
            try
            {
                f.BeginInvoke((Action)delegate { f.ActivateTabByHwnd(h); });
                return true;
            }
            catch { return false; }
        }

        public static TabShellForm GetOrCreateBar(GroupManager mgr, GroupDef group)
        {
            if (mgr == null || group == null) return null;
            EnsureLocationHook();
            TabShellForm f;
            if (barsByGroup.TryGetValue(group.name, out f) && f != null && !f.IsDisposed)
            {
                f.UpdateGroup(group);
                return f;
            }
            f = new TabShellForm(mgr, group);
            barsByGroup[group.name] = f;
            if (!openBars.Contains(f)) openBars.Add(f);
            f.Disposed += delegate
            {
                openBars.Remove(f);
                TabShellForm dummy;
                if (barsByGroup.TryGetValue(group.name, out dummy) && dummy == f) barsByGroup.Remove(group.name);
            };
            return f;
        }

        // 从分组删除条目前调用：解除标签托管、恢复任务栏图标，并清理额外的进程追踪，避免删除后仍被守护逻辑隐藏
        public static void ReleaseItem(GroupManager mgr, GroupDef group, ItemDef it)
        {
            if (mgr == null || it == null) return;
            try
            {
                List<IntPtr> wins = mgr.FindItemWindows(it);
                foreach (IntPtr h in wins)
                {
                    try { uint pid; ShellWin32.GetWindowThreadProcessId(h, out pid); mgr.ExtraTrackedPids.Remove((int)pid); } catch { }
                }
            }
            catch { }
            // 先清掉旧版隐藏记录，再解除标签；顺序不能反，否则旧记录可能把 TOOLWINDOW 重新写回去
            try { mgr.RestoreAllHidden(); } catch { }
            try
            {
                TabShellForm f;
                if (group != null && barsByGroup.TryGetValue(group.name, out f) && f != null && !f.IsDisposed)
                {
                    f.ReleaseItemToStandalone(it);
                }
            }
            catch { }
        }

        // 持久化「独立窗口名单」（程序目录 standalone_items.txt）：名单内的项独立打开不合并；其余所有分组项一律自动合并适配！
        private static string StandaloneFile { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "standalone_items.txt"); } }
        private static List<string> standaloneCache = null;

        public static List<string> GetStandaloneNames()
        {
            if (standaloneCache != null) return standaloneCache;
            standaloneCache = new List<string>();
            try
            {
                if (File.Exists(StandaloneFile))
                {
                    string[] lines = File.ReadAllLines(StandaloneFile, Encoding.UTF8);
                    foreach (string ln in lines) { string s = (ln ?? "").Trim(); if (s.Length > 0 && !standaloneCache.Contains(s)) standaloneCache.Add(s); }
                }
                else
                {
                    // 首次运行默认独立名单：微信、飞书（用户可右键随时修改）
                    standaloneCache.Add("微信");
                    standaloneCache.Add("飞书");
                    SaveStandaloneNames();
                }
            }
            catch { if (standaloneCache.Count == 0) { standaloneCache.Add("微信"); standaloneCache.Add("飞书"); } }
            return standaloneCache;
        }

        private static void SaveStandaloneNames()
        {
            try { File.WriteAllLines(StandaloneFile, standaloneCache.ToArray(), Encoding.UTF8); } catch { }
        }

        public static bool IsStandaloneName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            foreach (string s in GetStandaloneNames()) if (string.Equals(s, name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public static bool ShouldMergeItem(ItemDef it)
        {
            if (it == null || it.type == "url") return false;
            return !IsStandaloneName(it.name);
        }

        // 切换某项的默认打开模式（持久化记住）：standalone=true 独立窗口（任务栏正常显示图标），false 合并进标签栏
        public static void SetItemStandaloneMode(GroupManager mgr, ItemDef it, bool standalone)
        {
            if (it == null || mgr == null) return;
            List<string> list = GetStandaloneNames();
            int idx = -1;
            for (int i = 0; i < list.Count; i++) if (string.Equals(list[i], it.name, StringComparison.OrdinalIgnoreCase)) { idx = i; break; }

            List<IntPtr> wins = new List<IntPtr>();
            try { wins = mgr.FindItemWindows(it); } catch { }

            if (standalone)
            {
                if (idx < 0) list.Add(it.name);
                it.track = false; // 让原版 TickHideWindows 不再隐藏它的任务栏图标
                if (idx >= 0) { }
                // 把已打开窗口从所有标签栏释放并恢复任务栏图标
                foreach (IntPtr h in wins)
                {
                    foreach (TabShellForm f in new List<TabShellForm>(openBars))
                    {
                        try { if (f != null && !f.IsDisposed) f.DetachHwndToStandalone(h); } catch { }
                    }
                    RestoreAppWindowStyle(h);
                    try { uint pid; ShellWin32.GetWindowThreadProcessId(h, out pid); mgr.ExtraTrackedPids.Remove((int)pid); } catch { }
                    try { ShellWin32.ShowWindow(h, ShellWin32.SW_SHOW); ShellWin32.SetForegroundWindow(h); } catch { }
                }
                foreach (IntPtr h in wins) RestoreAppWindowStyle(h);
            }
            else
            {
                if (idx >= 0) list.RemoveAt(idx);
                it.track = true; // 合并进标签栏时不占任务栏
            }
            SaveStandaloneNames();
            try { mgr.Save(); mgr.RestoreAllHidden(); } catch { }
            if (!standalone && wins.Count > 0)
            {
                foreach (IntPtr h in wins) { EnsureToolWindowStyle(h); try { uint pid; ShellWin32.GetWindowThreadProcessId(h, out pid); mgr.ExtraTrackedPids.Remove((int)pid); } catch { } }
            }
        }

        public static void RestoreAppWindowStyle(IntPtr h)
        {
            if (h == IntPtr.Zero || !ShellWin32.IsWindow(h)) return;
            try
            {
                long ex = ShellWin32.GetWindowLongPtr(h, ShellWin32.GWL_EXSTYLE).ToInt64();
                long nex = (ex & ~ShellWin32.WS_EX_TOOLWINDOW) | ShellWin32.WS_EX_APPWINDOW;
                if (nex != ex)
                {
                    ShellWin32.SetWindowLongPtr(h, ShellWin32.GWL_EXSTYLE, new IntPtr(nex));
                    ShellWin32.SafeMoveSize(h, 0, 0, 0, 0, 0x0002 | ShellWin32.SWP_NOSIZE | ShellWin32.SWP_NOZORDER | ShellWin32.SWP_NOACTIVATE | ShellWin32.SWP_FRAMECHANGED);
                }
            }
            catch { }
        }

        // 快照桌面所有主窗口句柄（用于启动前后差集对比，通用识别新打开的软件/PWA窗口）
        public static HashSet<IntPtr> SnapshotMainWindows()
        {
            HashSet<IntPtr> set = new HashSet<IntPtr>();
            try
            {
                uint myPid = (uint)Process.GetCurrentProcess().Id;
                foreach (IntPtr h in NativeHelper.GetAllTopWindows())
                {
                    if (ShellWin32.GetWindow(h, ShellWin32.GW_OWNER) != IntPtr.Zero) continue;
                    uint pid; ShellWin32.GetWindowThreadProcessId(h, out pid);
                    if (pid == myPid) continue;
                    string cl = NativeHelper.GetClassNameSafe(h);
                    if (IsAuxWindowClass(cl)) continue;
                    if (cl == "GROUPYCTRL" || cl.StartsWith("Shell_", StringComparison.Ordinal)) continue;
                    ShellWin32.RECT r; ShellWin32.GetWindowRect(h, out r);
                    bool iconic = ShellWin32.IsIconic(h);
                    if (!iconic && (r.R - r.L < 200 || r.B - r.T < 120)) continue;
                    string title = (NativeHelper.GetWindowTextSafe(h) ?? "").Trim();
                    if (title.Length == 0 && cl != "Chrome_WidgetWin_1") continue;
                    set.Add(h);
                }
            }
            catch { }
            return set;
        }

        // 通用宽松查找：找桌面上标题与指定名称高度匹配的未托管主窗口（解决如 X 这类窗口已打开但未绑上的情况）
        public static List<IntPtr> FindWindowsByTitleLoose(string itemName)
        {
            List<IntPtr> res = new List<IntPtr>();
            if (string.IsNullOrEmpty(itemName)) return res;
            string n = itemName.Trim();
            foreach (IntPtr h in SnapshotMainWindows())
            {
                if (IsManagedHwnd(h)) continue;
                if (IsExcludedWindow(h)) continue;
                string t = (NativeHelper.GetWindowTextSafe(h) ?? "").Trim();
                if (t.Length == 0) continue;
                bool match = string.Equals(t, n, StringComparison.OrdinalIgnoreCase)
                    || t.StartsWith(n + " - ", StringComparison.OrdinalIgnoreCase)
                    || t.EndsWith(" - " + n, StringComparison.OrdinalIgnoreCase)
                    || t.EndsWith(" / " + n, StringComparison.OrdinalIgnoreCase)
                    || t.StartsWith(n + " / ", StringComparison.OrdinalIgnoreCase);
                if (match) res.Add(h);
            }
            return res;
        }

        // 通用启动差集匹配：从启动前快照里不存在的新窗口中，找出属于当前启动项的窗口
        public static HashSet<int> SnapshotProcessIds()
        {
            HashSet<int> set = new HashSet<int>();
            try { foreach (Process p in Process.GetProcesses()) { try { set.Add(p.Id); } catch { } } } catch { }
            return set;
        }

        public static IntPtr FindNewWindowByDiff(HashSet<IntPtr> before, ItemDef it, List<IntPtr> excludeHwnds, HashSet<int> beforePids)
        {
            if (before == null || it == null) return IntPtr.Zero;
            List<IntPtr> cands = new List<IntPtr>();
            foreach (IntPtr h in SnapshotMainWindows())
            {
                if (before.Contains(h)) continue;
                if (excludeHwnds != null && excludeHwnds.Contains(h)) continue;
                if (IsManagedHwnd(h) || IsExcludedWindow(h)) continue;
                string t = (NativeHelper.GetWindowTextSafe(h) ?? "").Trim();
                string cl = NativeHelper.GetClassNameSafe(h);
                if (t == "实时字幕" || cl == "Progman" || cl == "WorkerW") continue;
                // 不接收托盘小窗/悬浮小组件：宽度或高度太小或非主窗口风格
                long ex = ShellWin32.GetWindowLongPtr(h, ShellWin32.GWL_EXSTYLE).ToInt64();

                cands.Add(h);
            }
            if (cands.Count == 0) return IntPtr.Zero;
            // 优先按网页应用 app-id / 窗口 AppUserModelID 精准匹配（Yandex / Edge / Chrome 的 PWA 窗口标题可能与快捷方式名不同）
            foreach (IntPtr h in cands)
            {
                if (GroupManager.WindowMatchesItemAppId(it, h)) return h;
            }
            // 优先选标题匹配项名称的候选
            foreach (IntPtr h in cands)
            {
                string t = NativeHelper.GetWindowTextSafe(h) ?? "";
                if (GroupManager.TitleMatchesItem(it, t)) return h;
            }
            // 其次选包含项名称的候选（项名长度>=2防 X 单字符误配）
            if (it.name.Length >= 2)
            {
                foreach (IntPtr h in cands)
                {
                    string t = NativeHelper.GetWindowTextSafe(h) ?? "";
                    if (t.IndexOf(it.name, StringComparison.OrdinalIgnoreCase) >= 0) return h;
                }
            }
            // 若差集只有唯一一个新主窗口，还必须同时是「本次启动新产生的进程」才认定（否则像抖音等无关新窗口会被误收编）
            if (cands.Count == 1 && beforePids != null)
            {
                uint cpid; ShellWin32.GetWindowThreadProcessId(cands[0], out cpid);
                if (!beforePids.Contains((int)cpid)) return cands[0];
            }
            return IntPtr.Zero;
        }

        public static bool IsExcludedWindow(IntPtr h)
        {
            if (h == IntPtr.Zero || !ShellWin32.IsWindow(h)) return false;
            string title = (NativeHelper.GetWindowTextSafe(h) ?? "").Trim();
            if (IsStandaloneName(title)) return true;
            uint pid; ShellWin32.GetWindowThreadProcessId(h, out pid);
            try
            {
                using (Process p = Process.GetProcessById((int)pid))
                {
                    string pn = p.ProcessName ?? "";
                    // 进程名精确等于独立名单某项名称时（如 weixin / feishu），视为独立窗口
                    foreach (string sn in GetStandaloneNames()) if (string.Equals(pn, sn, StringComparison.OrdinalIgnoreCase)) return true;
                    string low = pn.ToLowerInvariant();
                    if (IsStandaloneName("微信") && (low == "weixin" || low == "wechat")) return true;
                    if (IsStandaloneName("飞书") && (low == "feishu" || low == "lark")) return true;
                }
            }
            catch { }
            return false;
        }

        // 从面板点击某个软件：微信/飞书直接原版独立打开；其余合并到该分组标签栏并切换激活
        public static void OpenOrActivateItem(GroupManager mgr, GroupDef group, ItemDef item, IntPtr preferredHwnd)
        {
            if (item == null || group == null) return;
            if (item.type == "url") { mgr.OpenItem(item, IntPtr.Zero); return; }
            if (!ShouldMergeItem(item)) { OpenStandalone(mgr, group, item); return; }
            // 已在标签栏里的后台标签：直接切回该标签，不重复启动新窗口
            if (preferredHwnd != IntPtr.Zero && ActivateManagedWindow(preferredHwnd)) return;

            EnsureLocationHook();
            TabShellForm f = GetOrCreateBar(mgr, group);
            if (f == null) return;
            f.ShowAndActivateItem(item, preferredHwnd);
        }

        // 打开/唤起该分组的标签栏（并把分组内已在运行的软件收进标签）
        public static void ShowGroupBar(GroupManager mgr, GroupDef group, bool mergeAllRunning)
        {
            TabShellForm f = GetOrCreateBar(mgr, group);
            if (f == null) return;
            f.ShowBarAndSync(mergeAllRunning);
        }

        public static void CollapseAllBars()
        {
            foreach (TabShellForm f in new List<TabShellForm>(openBars))
            {
                try { if (f != null && !f.IsDisposed && f.Visible) f.CollapseGroupToBackground(); } catch { }
            }
        }

        // 全局 WinEvent 钩子：任一被托管软件窗口移动/缩放，立即通知对应标签栏实时跟随
        private static IntPtr locHook = IntPtr.Zero;
        private static ShellWin32.WinEventProc locHookProc = null;
        private static IntPtr minHook = IntPtr.Zero;
        private static ShellWin32.WinEventProc minHookProc = null;

        public static void EnsureLocationHook()
        {
            if (locHook == IntPtr.Zero)
            {
                locHookProc = new ShellWin32.WinEventProc(OnLocationChanged);
                locHook = ShellWin32.SetWinEventHook(ShellWin32.EVENT_OBJECT_LOCATIONCHANGE, ShellWin32.EVENT_OBJECT_LOCATIONCHANGE,
                    IntPtr.Zero, locHookProc, 0, 0, ShellWin32.WINEVENT_OUTOFCONTEXT | ShellWin32.WINEVENT_SKIPOWNPROCESS);
            }
            if (minHook == IntPtr.Zero)
            {
                minHookProc = new ShellWin32.WinEventProc(OnMinimizeChanged);
                minHook = ShellWin32.SetWinEventHook(ShellWin32.EVENT_SYSTEM_MINIMIZESTART, ShellWin32.EVENT_SYSTEM_MINIMIZEEND,
                    IntPtr.Zero, minHookProc, 0, 0, ShellWin32.WINEVENT_OUTOFCONTEXT | ShellWin32.WINEVENT_SKIPOWNPROCESS);
            }
        }

        // 最小化/还原事件：不再依赖 300ms 轮询，立即收起或贴回标签栏
        private static void OnMinimizeChanged(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
        {
            if (hwnd == IntPtr.Zero) return;
            OnLocationChanged(IntPtr.Zero, ShellWin32.EVENT_OBJECT_LOCATIONCHANGE, hwnd, 0, 0, thread, time);
        }

        private static void OnLocationChanged(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
        {
            if (hwnd == IntPtr.Zero || idObject != 0 || idChild != 0) return; // 只关心窗口本身
            TabShellForm f;
            if (!hwndOwner.TryGetValue(hwnd, out f) || f == null || f.IsDisposed) return;
            f.lastFollowEvent = DateTime.Now; // 拖动期间让后台轮询让路，保证 UI 线程只处理跟随
            // 拖动高频事件下去重：最多保留一个待处理跟随消息，避免 UI 队列堆积造成掉帧
            if (System.Threading.Interlocked.Exchange(ref f.followPending, 1) == 1) return;
            try { f.BeginInvoke((Action)delegate { f.followPending = 0; f.OnManagedWindowMoved(hwnd); }); }
            catch { f.followPending = 0; }
        }

        // 以普通独立窗口方式打开：若该软件已收在某个标签栏中，先解除标签托管，再按原版方式正常显示
        public static void OpenStandalone(GroupManager mgr, GroupDef group, ItemDef item)
        {
            if (mgr == null || item == null) return;
            // 先找出该软件所有窗口并从所在标签栏中释放（不隐藏窗口，直接摆到桌面）
            List<IntPtr> wins = FindWindowsForItem(mgr, item, true);
            foreach (IntPtr h in wins)
            {
                foreach (TabShellForm f in new List<TabShellForm>(openBars))
                {
                    try { if (f != null && !f.IsDisposed) f.DetachHwndToStandalone(h); } catch { }
                }
            }
            mgr.OpenItem(item, IntPtr.Zero);
        }

        // 外部窗口拖入合并到指定标签栏
        public static void OnGlobalMouse(int msgId, int px, int py)
        {
            try
            {
                if (msgId == 0x0201) // 按下
                {
                    downEligible = false;
                    downHwnd = IntPtr.Zero;
                    downX = px; downY = py;

                    ShellWin32.POINT pt; pt.X = px; pt.Y = py;
                    IntPtr w = ShellWin32.WindowFromPoint(pt);
                    if (w == IntPtr.Zero) return;
                    IntPtr root = ShellWin32.GetAncestor(w, ShellWin32.GA_ROOT);
                    if (root != IntPtr.Zero) w = root;

                    uint pid; ShellWin32.GetWindowThreadProcessId(w, out pid);
                    if (pid == (uint)Process.GetCurrentProcess().Id) return; // 本程序（标签栏/面板）不触发外部合并

                    StringBuilder sb = new StringBuilder(128);
                    ShellWin32.GetClassName(w, sb, 128);
                    string cls = sb.ToString();
                    if (cls == "Progman" || cls == "WorkerW" || cls.StartsWith("Shell_") || cls == "GROUPYCTRL") return;

                    ShellWin32.RECT r; ShellWin32.GetWindowRect(w, out r);
                    int ww = r.R - r.L, hh = r.B - r.T;
                    if (!ShellWin32.IsWindowVisible(w) || ww < 220 || hh < 140) return;

                    int capH = Program.S(46);
                    if (py < r.T - 4 || py > r.T + capH) return; // 必须在标题栏区域按下

                    if (IsExcludedWindow(w)) return;
                    downHwnd = w;
                    downEligible = true;
                }
                else if (msgId == 0x0202) // 松开
                {
                    if (!downEligible || downHwnd == IntPtr.Zero || !ShellWin32.IsWindow(downHwnd)) return;
                    downEligible = false;
                    int dx = px - downX, dy = py - downY;
                    if ((long)dx * dx + (long)dy * dy < 20L * 20L) return;

                    IntPtr targetHwnd = downHwnd;
                    foreach (TabShellForm f in new List<TabShellForm>(openBars))
                    {
                        if (f == null || f.IsDisposed || !f.Visible) continue;
                        Rectangle br = new Rectangle(f.Left, f.Top, f.Width, f.Height);
                        if (px >= br.Left - 10 && px <= br.Right + 10 && py >= br.Top - 10 && py <= br.Bottom + 10)
                        {
                            TabShellForm tf = f;
                            tf.BeginInvoke((Action)delegate { tf.MergeExternalWindow(targetHwnd); });
                            break;
                        }
                    }
                }
            }
            catch { }
        }

        // ---------- 跨标签栏共享的窗口查找工具 ----------

        private static Dictionary<uint, string> procNameCache = new Dictionary<uint, string>();
        private static DateTime procCacheTime = DateTime.MinValue;
        private static Dictionary<string, List<uint>> nameToPids = new Dictionary<string, List<uint>>(StringComparer.OrdinalIgnoreCase);

        private static void RefreshProcNames()
        {
            if ((DateTime.Now - procCacheTime).TotalSeconds < 1.0) return;
            procCacheTime = DateTime.Now;
            procNameCache.Clear();
            nameToPids.Clear();
            try
            {
                foreach (Process p in Process.GetProcesses())
                {
                    try
                    {
                        procNameCache[(uint)p.Id] = p.ProcessName;
                        List<uint> l;
                        if (!nameToPids.TryGetValue(p.ProcessName, out l)) { l = new List<uint>(); nameToPids[p.ProcessName] = l; }
                        l.Add((uint)p.Id);
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            }
            catch { }
        }

        public static HashSet<string> GetProcNamesForItem(ItemDef it)
        {
            HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (it == null) return names;
            if (!string.IsNullOrEmpty(it.trackExe)) names.Add(it.trackExe);
            if (names.Count == 0 && !string.IsNullOrEmpty(it.path))
            {
                string ext = Path.GetExtension(it.path).ToLowerInvariant();
                if (ext == ".lnk")
                {
                    try
                    {
                        string a, ic;
                        string t = NativeHelper.ResolveShortcutTarget(it.path, out a, out ic);
                        if (!string.IsNullOrEmpty(t)) names.Add(Path.GetFileNameWithoutExtension(t));
                    }
                    catch { }
                }
                else names.Add(Path.GetFileNameWithoutExtension(it.path));
            }
            List<string> extra = new List<string>();
            foreach (string n in names)
            {
                string u = n.ToLowerInvariant();
                if (u == "msedge_proxy") extra.Add("msedge");
                else if (u == "chrome_proxy") extra.Add("chrome");
                else if (u == "browser_proxy" || u == "yandexbrowser_proxy") extra.Add("browser");
                else if (u == "weixin") extra.Add("WeChat");
            }
            foreach (string e in extra) names.Add(e);
            return names;
        }

        public static bool IsAuxWindowClass(string cl)
        {
            if (string.IsNullOrEmpty(cl)) return false;
            string l = cl.ToLowerInvariant();
            string[] bad = { "tray", "message", "ime", "msctfime", "sogou", "soys_", "sous_", "savebits", "crashpad", "tooltips_class32", "static", "hwndwrapper", "groupy", "progman", "workerw", "shell_traywnd", "systray", "chrome_widgetwin_0", "corewindow" };
            foreach (string b in bad) if (l.Contains(b)) return true;
            return false;
        }

        // 查找某分组项对应的主窗口（包含可见、最小化、以及被 SW_HIDE 收进标签后台的窗口）
        public static List<IntPtr> FindWindowsForItem(GroupManager mgr, ItemDef it, bool includeHiddenByUs)
        {
            List<IntPtr> result = new List<IntPtr>();
            if (it == null) return result;

            // 1) 原版精准查找（可见窗口，已处理 PWA 无地址栏 + 标题匹配）
            List<IntPtr> vis = new List<IntPtr>();
            try { vis = mgr.FindItemWindows(it); } catch { }
            foreach (IntPtr h in vis) if (!result.Contains(h)) result.Add(h);

            // 2) 补充最小化或被本标签栏 SW_HIDE 隐藏的窗口
            RefreshProcNames();
            HashSet<string> names = GetProcNamesForItem(it);
            HashSet<uint> normalPids = new HashSet<uint>();
            HashSet<uint> sharedPids = new HashSet<uint>();
            foreach (string n in names)
            {
                bool sh = GroupManager.IsSharedHostName(n);
                List<uint> ids;
                if (nameToPids.TryGetValue(n, out ids))
                {
                    foreach (uint id in ids) { if (sh) sharedPids.Add(id); else normalPids.Add(id); }
                }
            }
            if (normalPids.Count == 0 && sharedPids.Count == 0) return result;

            foreach (IntPtr h in NativeHelper.GetAllTopWindows())
            {
                if (result.Contains(h)) continue;
                uint pid; ShellWin32.GetWindowThreadProcessId(h, out pid);
                bool inN = normalPids.Contains(pid), inS = sharedPids.Contains(pid);
                if (!inN && !inS) continue;
                if (ShellWin32.GetWindow(h, ShellWin32.GW_OWNER) != IntPtr.Zero) continue;

                string cl = NativeHelper.GetClassNameSafe(h);
                if (IsAuxWindowClass(cl)) continue;

                string title = NativeHelper.GetWindowTextSafe(h) ?? "";
                if (title.Trim() == "实时字幕") continue;

                ShellWin32.RECT r; ShellWin32.GetWindowRect(h, out r);
                int w = r.R - r.L, ht = r.B - r.T;
                if (w < 200 || ht < 120) continue;

                if (inS)
                {
                    // 优先按窗口 AppUserModelID 精准匹配网页应用 app-id（Yandex / Edge / Chrome 通用，不依赖标题、不走 UIA）
                    bool byApp = GroupManager.WindowMatchesItemAppId(it, h);
                    if (!byApp)
                    {
                        if (cl != "Chrome_WidgetWin_1" && cl != "Chrome_WidgetWin_2") continue;
                        if (cl == "Chrome_WidgetWin_2")
                        {
                            // Chrome_WidgetWin_2 是 Chromium 原生 PWA/应用窗口类，直接按标题匹配即可（含单字符名称精确匹配）
                            if (!GroupManager.TitleMatchesPwaWindow(it, title) && !GroupManager.TitleMatchesItem(it, title)) continue;
                        }
                        else
                        {
                            if (!GroupManager.TitleMatchesPwaWindow(it, title) && !GroupManager.TitleMatchesItem(it, title) && !title.StartsWith(it.name + "（")) continue;
                            try { if (!IsManagedHwnd(h) && !mgr.IsNoOmniboxPwaWindow(h)) continue; } catch { continue; }
                        }
                    }
                }
                else
                {
                    if (string.IsNullOrEmpty(title) && cl.IndexOf("Chrome_WidgetWin", StringComparison.OrdinalIgnoreCase) < 0) continue;
                }
                result.Add(h);
            }
            return result;
        }

        // 枚举桌面当前正在运行的软件主窗口（供「从运行窗口添加标签」对话框使用）
        public static List<TabShellWinInfo> EnumerateRunningWindows()
        {
            List<TabShellWinInfo> list = new List<TabShellWinInfo>();
            RefreshProcNames();
            HashSet<IntPtr> seen = new HashSet<IntPtr>();

            foreach (IntPtr h in NativeHelper.GetAllTopWindows())
            {
                if (seen.Contains(h)) continue;
                if (ShellWin32.GetWindow(h, ShellWin32.GW_OWNER) != IntPtr.Zero) continue;

                uint pid; ShellWin32.GetWindowThreadProcessId(h, out pid);
                if (pid == (uint)Process.GetCurrentProcess().Id) continue;

                string cl = NativeHelper.GetClassNameSafe(h);
                if (IsAuxWindowClass(cl)) continue;

                string title = (NativeHelper.GetWindowTextSafe(h) ?? "").Trim();
                if (title == "实时字幕") continue;

                ShellWin32.RECT r; ShellWin32.GetWindowRect(h, out r);
                int w = r.R - r.L, ht = r.B - r.T;
                bool iconic = ShellWin32.IsIconic(h);
                if (!iconic && (w < 220 || ht < 140)) continue;
                if (!iconic && !ShellWin32.IsWindowVisible(h)) continue;

                string pName;
                if (!procNameCache.TryGetValue(pid, out pName)) continue;
                if (string.IsNullOrEmpty(title) && cl != "Chrome_WidgetWin_1" && cl.IndexOf("Qt", StringComparison.Ordinal) != 0) continue;

                string procLower = pName.ToLowerInvariant();
                if (procLower == "msedge" || procLower == "chrome")
                {
                    // 普通浏览器窗口若被 Groupy 合并或有地址栏，也允许用户自己勾选添加（只跳过完全无标题辅助窗）
                    if (title.Length == 0) continue;
                }

                string exe = "";
                try
                {
                    using (Process p = Process.GetProcessById((int)pid)) { exe = p.MainModule.FileName; }
                }
                catch { }

                string disp = title;
                if (disp.Length > 24) disp = disp.Substring(0, 24);

                TabShellWinInfo info = new TabShellWinInfo { Hwnd = h, ProcessName = pName, ExePath = exe, Title = title, SuggestedName = string.IsNullOrEmpty(title) ? pName : title.Split(new string[] { " - " }, StringSplitOptions.None)[0] };
                if (info.SuggestedName.Length > 20) info.SuggestedName = disp;
                list.Add(info);
                seen.Add(h);
            }
            return list;
        }

        public static void EnsureToolWindowStyle(IntPtr h)
        {
            try
            {
                if (h == IntPtr.Zero || !ShellWin32.IsWindow(h)) return;
                long ex = ShellWin32.GetWindowLongPtr(h, ShellWin32.GWL_EXSTYLE).ToInt64();
                long nex = (ex | ShellWin32.WS_EX_TOOLWINDOW) & ~ShellWin32.WS_EX_APPWINDOW;
                if (nex != ex)
                {
                    ShellWin32.SetWindowLongPtr(h, ShellWin32.GWL_EXSTYLE, new IntPtr(nex));
                    ShellWin32.SetWindowPos(h, IntPtr.Zero, 0, 0, 0, 0, ShellWin32.SWP_NOMOVE | ShellWin32.SWP_NOSIZE | ShellWin32.SWP_NOZORDER | ShellWin32.SWP_NOACTIVATE | ShellWin32.SWP_FRAMECHANGED);
                }
            }
            catch { }
        }

        public static void ForceFocusWindow(IntPtr h)
        {
            if (h == IntPtr.Zero || !ShellWin32.IsWindow(h)) return;
            try
            {
                // 先用原版 ForceForeground（内部有 SetForeground 与置顶技巧），若窗口仍最小化则再 SW_RESTORE 一次
                NativeHelper.ForceForeground(h);
                if (ShellWin32.IsIconic(h)) ShellWin32.ShowWindow(h, ShellWin32.SW_RESTORE);
            }
            catch
            {
                try { ShellWin32.ShowWindow(h, ShellWin32.SW_SHOW); ShellWin32.SetForegroundWindow(h); } catch { }
            }
        }
    }

    public class TabShellWinInfo
    {
        public IntPtr Hwnd;
        public string ProcessName;
        public string ExePath;
        public string Title;
        public string SuggestedName;
    }

    // 浏览器式标签栏窗口：常驻显示在当前激活软件窗口正上方，不占用系统任务栏位置
    public class TabShellForm : Form
    {
        private GroupManager mgr;
        private GroupDef group;
        private List<ShellTabItem> tabs = new List<ShellTabItem>();

        private int activeIndex = -1;
        private int hoverIndex = -1;
        private int hoverCloseIndex = -1;
        private int hoverBtn = 0; // 1=添加,2=最小化,3=铺满切换,4=收起
        private List<Rectangle> tabRects = new List<Rectangle>();
        private List<Rectangle> tabCloseRects = new List<Rectangle>();
        private List<int> tabMapIndex = new List<int>(); // 绘制位置 -> tabs 索引（支持超出折叠到 >> 菜单）
        private Rectangle moreRect = Rectangle.Empty;
        private Rectangle badgeRect = Rectangle.Empty;
        private Rectangle btnPlusRect, btnMinRect, btnFitRect, btnCloseRect;
        private bool hasOverflow = false;

        // 标签拖拽排序 / 拖出拆分
        private bool draggingTab = false;
        private bool dragMoved = false;
        private int dragPosIdx = -1;
        private Point downMousePt = Point.Empty;
        private ShellTabItem dragItemObj = null;
        private int dragOffsetInTab = 0;
        private HashSet<string> closedTabKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private string TabKeyOf(ShellTabItem t) { return (t != null && t.RefItem != null) ? t.RefItem.name : (t != null ? t.Title : ""); }

        // 标签栏整体拖动
        private bool draggingBar = false;
        private Point barDragOffset = Point.Empty;

        // 编队统一尺寸位置（软件窗口显示区域，标签栏紧贴其上沿）
        private Rectangle unifiedWinRect = Rectangle.Empty;
        private bool unifiedMaximized = false;
        private bool suppressAutoMinHide = false;

        private Timer watchTimer;
        private int tickCounter = 0;
        private int discoveryCursor = 0;
        private ToolTip tip;

        public int BarH { get { return Program.S(44); } }

        // ---------- 垂直标签栏（Edge 风格：左侧竖排、可固定、可缩小为窄图标栏） ----------
        private bool verticalMode = false;
        private bool verticalPinned = true;        // 固定：保持展开；取消固定后鼠标移开自动缩为图标栏
        private bool verticalCollapsed = false;    // 缩小为窄图标栏
        private int verticalWidthLogical = 196;    // 展开宽度（逻辑像素，随 DPI/界面缩放）

        // ----- 垂直栏展开/收起平滑动画（高精度时钟 ~99fps） -----
        private float verticalAnimWidth = -1f;          // 动画中的当前宽度（逻辑像素），-1 表示未在动画
        private bool verticalAnimating = false;
        private bool verticalAnimExpanding = true;
        private bool verticalLayoutCollapsed = false;   // 布局/绘制使用的收起态（收起动画结束后才切换布局，避免内容瞬间跳变）
        private float vAnimFrom = 0f, vAnimTo = 0f;
        private double vAnimStartMs = 0;
        private int vAnimDurationMs = 170;
        private int vAnimBarX, vAnimBarY, vAnimBarH; // 动画期间固定的上/左/高（只有宽度在变，不再每帧查 DWM/重算布局）
        private GpAnimClock vAnimFrameClock;
        private bool vAnimHiResOn = false;
        private readonly Stopwatch vAnimWatch = Stopwatch.StartNew();
        // 垂直栏绘制热路径字体缓存（避免动画每帧创建/销毁 Font）
        private Font vBadgeExpF, vBadgeColF, vNameF, vNorF, vHintF;
        private HashSet<string> pinnedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private Rectangle btnPinRect = Rectangle.Empty;
        private Rectangle btnCollapseRect = Rectangle.Empty;
        private Rectangle pinAreaRect = Rectangle.Empty;
        private Rectangle tabAreaRect = Rectangle.Empty;
        private int vScroll = 0;
        private int vContentH = 0;
        private int vPinnedInRects = 0;
        private Timer autoCollapseTimer;
        private bool dragOrigPinned = false;
        private string VerticalConfigPath { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tabbar_vertical.cfg"); } }
        private string PinnedConfigPath { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tabbar_pinned.txt"); } }
        private string ContainerConfigPath { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tabbar_container.cfg"); } }
        private Timer containerSaveTimer;

        // 记住上次的容器窗口大小/位置/铺满状态（重启后恢复）
        private void LoadContainerState()
        {
            try
            {
                if (!File.Exists(ContainerConfigPath)) return;
                Dictionary<string, string> kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string line in File.ReadAllLines(ContainerConfigPath))
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0) kv[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                }
                string v;
                int x, y, w, h, ox, oy;
                if (kv.TryGetValue("usecustom", out v) && v == "1")
                {
                    string sx, sy, sw, sh;
                    if (kv.TryGetValue("x", out sx) && kv.TryGetValue("y", out sy) && kv.TryGetValue("w", out sw) && kv.TryGetValue("h", out sh)
                        && int.TryParse(sx, out x) && int.TryParse(sy, out y) && int.TryParse(sw, out w) && int.TryParse(sh, out h)
                        && w >= 400 && h >= 200)
                    {
                        Rectangle wa = Screen.PrimaryScreen.WorkingArea;
                        if (x > wa.Left - w + 200 && x < wa.Right - 200 && y > wa.Top - h + 100 && y < wa.Bottom - 100)
                        {
                            useCustomWinRect = true;
                            customWinRect = new Rectangle(x, y, w, h);
                        }
                    }
                }
                if (kv.TryGetValue("full", out v)) unifiedFullWidth = (v == "1");
                if (kv.TryGetValue("offsetx", out v) && int.TryParse(v, out ox)) unifiedOffsetX = Math.Max(-4000, Math.Min(4000, ox));
                if (kv.TryGetValue("offsety", out v) && int.TryParse(v, out oy)) unifiedOffsetY = Math.Max(-4000, Math.Min(4000, oy));
            }
            catch { }
        }

        private void ScheduleSaveContainerState()
        {
            try
            {
                if (containerSaveTimer == null)
                {
                    containerSaveTimer = new Timer { Interval = 500 };
                    containerSaveTimer.Tick += delegate { containerSaveTimer.Stop(); SaveContainerState(); };
                }
                containerSaveTimer.Stop();
                containerSaveTimer.Start();
            }
            catch { }
        }

        private void SaveContainerState()
        {
            try
            {
                Rectangle r = customWinRect;
                string txt = "usecustom=" + (useCustomWinRect ? "1" : "0")
                    + "\r\nx=" + r.X + "\r\ny=" + r.Y + "\r\nw=" + r.Width + "\r\nh=" + r.Height
                    + "\r\nfull=" + (unifiedFullWidth ? "1" : "0")
                    + "\r\noffsetx=" + unifiedOffsetX + "\r\noffsety=" + unifiedOffsetY + "\r\n";
                File.WriteAllText(ContainerConfigPath, txt, Encoding.UTF8);
            }
            catch { }
        }

        public bool VerticalMode { get { return verticalMode; } }
        // 视觉宽度（鼠标悬停时未固定栏会临时展开）
        public int VerticalBarWidth
        {
            get
            {
                if (verticalAnimWidth > 0f)
                    return Math.Max(Program.S(40), (int)Math.Round(verticalAnimWidth * Program.DpiScale));
                int w = Program.S(verticalCollapsed ? 48 : verticalWidthLogical);
                return Math.Max(Program.S(40), w);
            }
        }
        // 占位宽度：固定状态按当前宽度占用窗口左侧空间；未固定时始终只占窄图标栏宽度，
        // 悬停展开以覆盖窗口左侧的方式浮出，绝不移动/缩放被管理的软件窗口（避免卡顿与跳变）
        private int VerticalReserveWidth
        {
            get { return verticalPinned ? VerticalBarWidth : Math.Max(Program.S(40), Program.S(48)); }
        }

        private void LoadVerticalState()
        {
            try
            {
                if (File.Exists(VerticalConfigPath))
                {
                    foreach (string line in File.ReadAllLines(VerticalConfigPath))
                    {
                        string[] kv = line.Split('=');
                        if (kv.Length != 2) continue;
                        string k = kv[0].Trim().ToLowerInvariant();
                        string v = kv[1].Trim();
                        if (k == "vertical") verticalMode = (v == "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase));
                        else if (k == "pinned") verticalPinned = !(v == "0" || string.Equals(v, "false", StringComparison.OrdinalIgnoreCase));
                        else if (k == "collapsed") verticalCollapsed = (v == "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase));
                        else if (k == "width") { int w; if (int.TryParse(v, out w)) verticalWidthLogical = Math.Max(140, Math.Min(320, w)); }
                    }
                }
                else
                {
                    verticalMode = true; // 新版本默认启用 Edge 风格垂直标签栏（右键标签栏可切回顶部横向）
                }
            }
            catch { }
            try
            {
                if (File.Exists(PinnedConfigPath))
                    foreach (string s in File.ReadAllLines(PinnedConfigPath))
                    {
                        string t = (s ?? "").Trim();
                        if (t.Length > 0) pinnedKeys.Add(t);
                    }
            }
            catch { }
        }

        private void SaveVerticalState()
        {
            try
            {
                string txt = "vertical=" + (verticalMode ? "1" : "0") + "\r\npinned=" + (verticalPinned ? "1" : "0")
                    + "\r\ncollapsed=" + (verticalCollapsed ? "1" : "0") + "\r\nwidth=" + verticalWidthLogical + "\r\n";
                File.WriteAllText(VerticalConfigPath, txt, Encoding.UTF8);
            }
            catch { }
        }

        private void SavePinnedState()
        {
            try
            {
                List<string> list = new List<string>(pinnedKeys);
                File.WriteAllLines(PinnedConfigPath, list.ToArray(), Encoding.UTF8);
            }
            catch { }
        }

        private bool IsPinnedKey(string key)
        {
            return !string.IsNullOrEmpty(key) && pinnedKeys.Contains(key);
        }

        // 切换固定：固定标签在垂直栏中始终排到顶部固定区
        private void SetPinned(ShellTabItem tp, bool pin)
        {
            if (tp == null) return;
            tp.Pinned = pin;
            string key = TabKeyOf(tp);
            if (!string.IsNullOrEmpty(key))
            {
                if (pin) pinnedKeys.Add(key); else pinnedKeys.Remove(key);
                SavePinnedState();
            }
            ComputeTabRects();
            Invalidate();
        }

        public void SetVerticalMode(bool on)
        {
            if (verticalMode == on) return;
            if (verticalAnimating) StopVerticalWidthAnim(false);
            verticalMode = on;
            useCustomWinRect = false; // 切换方向后重新回到标准容器布局
            unifiedOffsetX = 0; unifiedOffsetY = 0;
            vScroll = 0;
            SaveVerticalState();
            ScheduleSaveContainerState();
            RelayoutBarAndActive();
        }

        private void SetVerticalPinned(bool pin)
        {
            if (verticalPinned == pin) return;
            if (verticalAnimating) StopVerticalWidthAnim(true);
            verticalPinned = pin;
            SaveVerticalState();
            RelayoutBarAndActive();
        }

        // 仅改变标签栏自身宽度（不移动/不缩放被管理的软件窗口）：未固定时悬停展开、移开收起用
        private void ResizeBarOnly()
        {
            ComputeTabRects();
            if (this.Visible)
            {
                if (activeIndex >= 0 && activeIndex < tabs.Count && tabs[activeIndex].IsWindowAlive && !ShellWin32.IsIconic(tabs[activeIndex].Hwnd))
                {
                    Rectangle tb = ComputeBarRectAbove(tabs[activeIndex].Hwnd);
                    ShellWin32.SafeMoveSize(this.Handle, tb.X, tb.Y, tb.Width, tb.Height, ShellWin32.SWP_NOACTIVATE | ShellWin32.SWP_SHOWWINDOW);
                }
                else
                {
                    this.SetBounds(this.Left, this.Top, verticalMode ? VerticalBarWidth : this.Width, this.Height);
                }
            }
            Invalidate();
        }

        // 竖向栏宽度平滑过渡：不移动/缩放被管理软件窗口，只让标签栏自身宽度以 ~99fps 缓动展开/收起
        // 展开时内容按展开布局绘制、随窗口宽度向右逐渐露出；收起时保持展开布局被逐渐裁剪，结束再切窄栏布局，避免内容跳变
        private void StartVerticalWidthAnim(bool expanding, int durationMs)
        {
            if (!verticalMode) { return; }
            float target = expanding ? verticalWidthLogical : 48f;
            float cur = verticalAnimWidth > 0f ? verticalAnimWidth : (this.Width / (float)Program.DpiScale);
            verticalAnimExpanding = expanding;
            verticalLayoutCollapsed = false; // 过渡期间统一按展开布局绘制/裁剪
            vAnimFrom = cur;
            vAnimTo = target;
            vAnimDurationMs = Math.Max(90, durationMs);
            vAnimStartMs = vAnimWatch.Elapsed.TotalMilliseconds;
            verticalAnimWidth = cur;
            verticalAnimating = true; // 先置位：下面 ComputeTabRects 才会按展开宽度算布局（而不是按当前窄窗口宽度）
            // 布局只在这里算一次；动画期间 tabRects 保持展开布局不变，每帧只改窗口宽度并重绘
            ComputeTabRects();
            if (Math.Abs(cur - target) < 0.3f)
            {
                StopVerticalWidthAnim(true);
                return;
            }
            // 缓存本次动画固定的左/上/高（宽度变化不改变它们），之后每帧不再查 DWM、不再重算布局
            vAnimBarX = this.Left; vAnimBarY = this.Top; vAnimBarH = this.Height;
            if (activeIndex >= 0 && activeIndex < tabs.Count && tabs[activeIndex].IsWindowAlive && !ShellWin32.IsIconic(tabs[activeIndex].Hwnd))
            {
                Rectangle tb = ComputeBarRectAbove(tabs[activeIndex].Hwnd);
                vAnimBarX = tb.X; vAnimBarY = tb.Y; vAnimBarH = tb.Height;
            }
            if (vAnimFrameClock == null)
            {
                vAnimFrameClock = new GpAnimClock();
                vAnimFrameClock.Tick += VerticalAnimTick;
            }
            if (!vAnimHiResOn) { try { Win32.timeBeginPeriod(1); vAnimHiResOn = true; } catch { } }
            vAnimFrameClock.Start(this, 10);
            ApplyVerticalAnimFrame();
        }

        private void VerticalAnimTick(object sender, EventArgs e)
        {
            if (!verticalMode || !verticalAnimating) { StopVerticalWidthAnim(true); return; }
            double elapsed = vAnimWatch.Elapsed.TotalMilliseconds - vAnimStartMs;
            float t = (float)Math.Max(0.0, Math.Min(1.0, elapsed / vAnimDurationMs));
            // easeOutSine：第一帧就有响应（不拖沓），中段顺滑，收尾自然减速停稳；往返同一条曲线，衔接一致
            float ease = (float)Math.Sin(t * Math.PI / 2.0);
            verticalAnimWidth = vAnimFrom + (vAnimTo - vAnimFrom) * ease;
            ApplyVerticalAnimFrame();
            if (t >= 1f) StopVerticalWidthAnim(true);
        }

        private void ApplyVerticalAnimFrame()
        {
            if (!this.Visible) return;
            int nw = VerticalBarWidth;
            if (this.Left != vAnimBarX || this.Top != vAnimBarY || this.Width != nw || this.Height != vAnimBarH)
                ShellWin32.SafeMoveSize(this.Handle, vAnimBarX, vAnimBarY, nw, vAnimBarH, ShellWin32.SWP_NOZORDER | ShellWin32.SWP_NOACTIVATE | ShellWin32.SWP_SHOWWINDOW);
            Invalidate();
        }

        private void StopVerticalWidthAnim(bool finish)
        {
            verticalAnimating = false;
            verticalAnimWidth = -1f;
            if (vAnimFrameClock != null) vAnimFrameClock.Stop();
            if (vAnimHiResOn) { try { Win32.timeEndPeriod(1); } catch { } vAnimHiResOn = false; }
            if (!finish) return;
            verticalLayoutCollapsed = verticalCollapsed;
            ComputeTabRects();
            if (this.Visible)
            {
                if (activeIndex >= 0 && activeIndex < tabs.Count && tabs[activeIndex].IsWindowAlive && !ShellWin32.IsIconic(tabs[activeIndex].Hwnd))
                {
                    Rectangle tb = ComputeBarRectAbove(tabs[activeIndex].Hwnd);
                    if (this.Left != tb.X || this.Top != tb.Y || this.Width != tb.Width || this.Height != tb.Height)
                        ShellWin32.SafeMoveSize(this.Handle, tb.X, tb.Y, tb.Width, tb.Height, ShellWin32.SWP_NOACTIVATE | ShellWin32.SWP_SHOWWINDOW);
                }
                else
                {
                    int nw = verticalMode ? VerticalBarWidth : this.Width;
                    if (this.Width != nw) this.SetBounds(this.Left, this.Top, nw, this.Height);
                }
            }
            Invalidate();
        }

        private void ToggleVerticalCollapsed()
        {
            int oldW = VerticalBarWidth;
            verticalCollapsed = !verticalCollapsed;
            int newW = VerticalBarWidth;
            SaveVerticalState();
            if (!verticalPinned)
            {
                // 未固定：软件窗口始终按窄栏宽度占位，展开/收起只改标签栏自身宽度，绝不触碰软件窗口
                StartVerticalWidthAnim(!verticalCollapsed, verticalCollapsed ? 155 : 185);
                return;
            }
            if (useCustomWinRect)
            {
                // 保持窗口右边缘不动，仅调整左边缘与宽度以容纳新的侧栏宽度
                int dx = oldW - newW;
                if (customWinRect.Width - dx >= 400)
                    customWinRect = new Rectangle(customWinRect.X + dx, customWinRect.Y, customWinRect.Width - dx, customWinRect.Height);
                ScheduleSaveContainerState();
            }
            RelayoutBarAndActive();
        }

        private void RelayoutBarAndActive()
        {
            ComputeTabRects();
            if (this.Visible && activeIndex >= 0 && activeIndex < tabs.Count && tabs[activeIndex].IsWindowAlive)
            {
                LayoutActivePair(tabs[activeIndex], true);
            }
            else if (this.Visible)
            {
                Rectangle winR, barR;
                GetUnifiedRects(out winR, out barR);
                this.SetBounds(barR.X, barR.Y, barR.Width, barR.Height);
            }
            Invalidate();
        }

        public TabShellForm(GroupManager manager, GroupDef g)
        {
            mgr = manager;
            group = g;
            this.Text = g.name + " - 标签栏";
            this.ShowInTaskbar = false; // 绝不在系统任务栏显示标签栏自身图标，只保留「社交」入口图标
            this.FormBorderStyle = FormBorderStyle.None;
            this.StartPosition = FormStartPosition.Manual;
            this.TopMost = false;
            this.DoubleBuffered = true;
            this.KeyPreview = true;
            this.BackColor = Color.FromArgb(232, 241, 253);
            this.Font = F(9.5f, FontStyle.Regular);
            LoadVerticalState();
            LoadContainerState(); // 恢复上次记住的窗口大小/位置
            if (!verticalPinned) verticalCollapsed = true; // 未固定时默认收起为窄图标栏，悬停临时展开（Edge 行为）
            verticalLayoutCollapsed = verticalCollapsed;
            // 垂直栏绘制字体缓存（尺寸在启动时确定）
            vBadgeExpF = F(10f, FontStyle.Bold);
            vBadgeColF = F(9.5f, FontStyle.Bold);
            vNameF = F(9f, FontStyle.Bold);
            vNorF = F(9f, FontStyle.Regular);
            vHintF = F(8.5f, FontStyle.Regular);

            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            int bw = Math.Min(wa.Width - 40, Program.S(1040));
            int bh = verticalMode ? Program.S(480) : BarH;
            this.Width = verticalMode ? VerticalBarWidth : bw;
            this.Height = bh;
            this.Left = wa.Left + (wa.Width - this.Width) / 2;
            this.Top = wa.Top + Program.S(60);

            int ww = Math.Min(wa.Width - Program.S(80), Program.S(1120));
            int wh = Math.Min(wa.Height - BarH - Program.S(40), Program.S(720));
            unifiedWinRect = new Rectangle(wa.Left + (wa.Width - ww) / 2, wa.Top + BarH + Program.S(16), ww, wh);

            tip = new ToolTip { InitialDelay = 500, ReshowDelay = 200 };
            watchTimer = new Timer { Interval = 300 };
            watchTimer.Tick += WatchTimerTick;
        }

        public void UpdateGroup(GroupDef g) { if (g != null) group = g; }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW：即使 Owner 是可见窗口也不显示任务栏图标
                // 不设 WS_EX_TOPMOST：标签栏层级跟随软件窗口，切到别的应用时随软件退后，不盖住用户正在用的窗口
                cp.ExStyle |= 0x00080000; // WS_EX_LAYERED（不启用透明度，仅加速重绘可选）
                cp.ExStyle &= ~0x00080000;
                return cp;
            }
        }

        private Font F(float pt, FontStyle st)
        {
            int px = (int)Math.Round(pt * 4f / 3f * Program.DpiScale);
            if (px < 12) px = 12;
            return new Font("Microsoft YaHei", px, st, GraphicsUnit.Pixel);
        }

        // 阻止点击标签栏抢走正在输入的软件焦点（切标签时由程序主动把焦点交给目标软件）
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == GpAnimClock.WM_TICK)
            {
                try { if (vAnimFrameClock != null && vAnimFrameClock.Running) vAnimFrameClock.Dispatch(); } catch { }
                return;
            }
            if (m.Msg == GpAnimClock.WM_FOLLOW_TICK)
            {
                try { if (followFrameClock != null && followFrameClock.Running) followFrameClock.Dispatch(); } catch { }
                return;
            }
            if (m.Msg == ShellWin32.WM_MOUSEACTIVATE)
            {
                m.Result = new IntPtr(ShellWin32.MA_NOACTIVATE);
                return;
            }
            base.WndProc(ref m);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == (Keys.Control | Keys.Tab))
            {
                CycleTab(1);
                return true;
            }
            if (keyData == (Keys.Control | Keys.Shift | Keys.Tab))
            {
                CycleTab(-1);
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        public void CycleTab(int dir)
        {
            if (tabs.Count < 2) return;
            int next = activeIndex;
            for (int step = 0; step < tabs.Count; step++)
            {
                next = (next + dir + tabs.Count) % tabs.Count;
                if (tabs[next].RefItem != null) break;
            }
            if (next >= 0 && next < tabs.Count && next != activeIndex) ActivateTab(next);
        }

        // ---------- 对外操作入口 ----------

        public void ShowAndActivateItem(ItemDef item, IntPtr preferredHwnd)
        {
            if (item != null && !TabShellManager.ShouldMergeItem(item))
            {
                TabShellManager.OpenStandalone(mgr, group, item);
                return;
            }
            if (item != null) closedTabKeys.Remove(item.name);
            EnsureStaticTabsFromGroup();

            ShellTabItem found = null;
            foreach (ShellTabItem t in tabs) if (t.RefItem != null && ReferenceEquals(t.RefItem, item)) { found = t; break; }
            if (found == null)
            {
                found = new ShellTabItem { RefItem = item, Title = item.name, Pinned = IsPinnedKey(item.name) };
                tabs.Add(found);
            }

            if (preferredHwnd != IntPtr.Zero && ShellWin32.IsWindow(preferredHwnd) && !TabShellManager.IsManagedHwnd(preferredHwnd))
            {
                found.Hwnd = preferredHwnd;
                found.Managed = true;
            }

            int idx = tabs.IndexOf(found);
            if (!watchTimer.Enabled) watchTimer.Start();
            ComputeTabRects();
            if (!this.Visible) this.Show();
            ActivateTab(idx);
        }

        public void ShowBarAndSync(bool mergeAllRunning)
        {
            EnsureStaticTabsFromGroup();
            if (mergeAllRunning) MergeGroupRunningIntoTabs();

            // 若当前没有激活标签，优先挑一个正在运行的标签激活
            if (activeIndex < 0 || activeIndex >= tabs.Count)
            {
                activeIndex = FindFirstRunningTabIndex();
            }

            if (!watchTimer.Enabled) watchTimer.Start();
            ComputeTabRects();
            if (!this.Visible) this.Show();

            if (activeIndex >= 0 && activeIndex < tabs.Count) ActivateTab(activeIndex);
            else
            {
                // 没有可运行标签时，把标签栏显示在工作区上方附近，供用户点标签启动或拖入窗口
                Point near = new Point(Screen.PrimaryScreen.WorkingArea.Left + Program.S(120), Screen.PrimaryScreen.WorkingArea.Top + Program.S(40));
                this.SetBounds(near.X, near.Y, verticalMode ? VerticalBarWidth : this.Width, verticalMode ? Program.S(480) : BarH);
                Invalidate();
            }
        }

        private int FindFirstRunningTabIndex()
        {
            for (int i = 0; i < tabs.Count; i++) if (tabs[i].IsWindowAlive || FindTabHwnd(tabs[i]) != IntPtr.Zero) return i;
            return tabs.Count > 0 ? 0 : -1;
        }

        // 把分组内的快捷方式补齐为静态标签（这样静态+活动标签都在标签栏里）
        private void EnsureStaticTabsFromGroup()
        {
            if (group == null || group.items == null) return;
            foreach (ItemDef it in group.items)
            {
                if (it == null || string.IsNullOrEmpty(it.name)) continue;
                if (it.type == "url") continue;
                if (!TabShellManager.ShouldMergeItem(it)) continue;
                if (closedTabKeys.Contains(it.name)) continue;
                bool exists = false;
                foreach (ShellTabItem t in tabs) if (t.RefItem != null && ReferenceEquals(t.RefItem, it)) { exists = true; break; }
                if (!exists) tabs.Add(new ShellTabItem { RefItem = it, Title = it.name, Managed = false, Pinned = IsPinnedKey(it.name) });
                else foreach (ShellTabItem t in tabs) if (t.RefItem != null && ReferenceEquals(t.RefItem, it)) { t.Pinned = IsPinnedKey(it.name); break; }
            }
            // 反向清理：分组里已被用户删除的项对应标签（若未打开窗口）也移除
            for (int i = tabs.Count - 1; i >= 0; i--)
            {
                ShellTabItem t = tabs[i];
                if (t.RefItem != null && !group.items.Contains(t.RefItem) && !t.IsWindowAlive && tabs.Count > 1) tabs.RemoveAt(i);
            }
            if (activeIndex >= tabs.Count) activeIndex = tabs.Count - 1;
        }

        public void MergeGroupRunningIntoTabs()
        {
            EnsureStaticTabsFromGroup();
            bool changed = false;
            foreach (ShellTabItem t in tabs)
            {
                if (!t.IsWindowAlive && t.RefItem != null)
                {
                    IntPtr h = FindTabHwnd(t);
                    if (h != IntPtr.Zero)
                    {
                        t.Hwnd = h;
                        t.Managed = true;
                        t.Launching = false;
                        TabShellManager.RegisterHwnd(h, this);
                        TabShellManager.EnsureToolWindowStyle(h);
                        changed = true;
                    }
                }
            }
            if (changed)
            {
                // 把新并入的非激活窗口先收进后台，保持标签栏整洁
                for (int i = 0; i < tabs.Count; i++)
                {
                    if (i != activeIndex && tabs[i].Managed && tabs[i].IsWindowAlive)
                    {
                        ParkWindowOffscreen(tabs[i]);
                    }
                }
            }
            ComputeTabRects();
            Invalidate();
        }

        // 外部拖入任意运行窗口合并为本标签栏的一个标签
        public void MergeExternalWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !ShellWin32.IsWindow(hwnd) || hwnd == this.Handle) return;
            if (ShellWin32.GetWindow(hwnd, ShellWin32.GW_OWNER) != IntPtr.Zero) return;
            if (TabShellManager.IsExcludedWindow(hwnd)) return;

            string cl = NativeHelper.GetClassNameSafe(hwnd);
            if (TabShellManager.IsAuxWindowClass(cl)) return;

            // 已在本标签栏中则直接切换
            for (int i = 0; i < tabs.Count; i++) if (tabs[i].Hwnd == hwnd) { ActivateTab(i); return; }

            // 若在别的标签栏中，先从原标签栏移出（不关闭窗口）
            foreach (Form f in Application.OpenForms)
            {
                TabShellForm other = f as TabShellForm;
                if (other != null && other != this && !other.IsDisposed) other.ReleaseHwndFromOtherBar(hwnd);
            }

            uint pid; ShellWin32.GetWindowThreadProcessId(hwnd, out pid);
            string procName = "", exePath = "";
            try { using (Process p = Process.GetProcessById((int)pid)) { procName = p.ProcessName; try { exePath = p.MainModule.FileName; } catch { } } } catch { }

            string title = (NativeHelper.GetWindowTextSafe(hwnd) ?? "").Trim();
            ItemDef matched = null;
            foreach (ItemDef it in group.items)
            {
                if (it.type != "app") continue;
                if (!string.IsNullOrEmpty(exePath) && !string.IsNullOrEmpty(it.path) && string.Equals(it.path, exePath, StringComparison.OrdinalIgnoreCase)) { matched = it; break; }
            }

            string dispName = procName.Length > 0 ? procName : "窗口";
            if (title.Length > 0)
            {
                int sep = title.IndexOf(" - ");
                dispName = sep > 0 ? title.Substring(0, sep) : title;
                if (dispName.Length > 12) dispName = dispName.Substring(0, 12);
            }

            if (matched == null)
            {
                // 自动加入当前分组，这样下次社交面板里也能直接点开它
                ItemDef ni = new ItemDef { type = "app", name = dispName, path = exePath, trackExe = procName, track = true, cat = "" };
                group.items.Add(ni);
                try { mgr.Save(); } catch { }
                matched = ni;
            }

            ShellTabItem nt = new ShellTabItem { RefItem = matched, Title = dispName, Hwnd = hwnd, Managed = true, Pinned = IsPinnedKey(matched != null ? matched.name : dispName) };
            if (TabShellManager.IsManagedHwnd(hwnd)) TabShellManager.UnregisterHwnd(hwnd, null);
            tabs.Add(nt);
            TabShellManager.RegisterHwnd(hwnd, this);
            TabShellManager.EnsureToolWindowStyle(hwnd);

            if (!watchTimer.Enabled) watchTimer.Start();
            if (!this.Visible) this.Show();
            ComputeTabRects();
            ActivateTab(tabs.Count - 1);
        }

        // 从分组移除条目时，释放该条目的全部运行窗口；未运行的静态标签也一并删除
        public void ReleaseItemToStandalone(ItemDef it)
        {
            if (it == null) return;
            List<IntPtr> wins = new List<IntPtr>();
            CollectAliveWindowsForItem(it, wins);
            foreach (IntPtr h in wins) DetachHwndToStandalone(h);
            for (int i = tabs.Count - 1; i >= 0; i--)
            {
                ShellTabItem t = tabs[i];
                bool match = ReferenceEquals(t.RefItem, it);
                if (!match && t.RefItem != null && string.Equals(t.RefItem.name, it.name, StringComparison.OrdinalIgnoreCase)) match = true;
                if (!match && string.Equals(t.Title, it.name, StringComparison.OrdinalIgnoreCase)) match = true;
                if (match && !t.IsWindowAlive) tabs.RemoveAt(i);
            }
            if (activeIndex >= tabs.Count) activeIndex = tabs.Count - 1;
            ComputeTabRects();
            Invalidate();
        }

        // 解除某窗口的标签托管并让它独立显示到桌面（从右键「以普通独立窗口打开」调用）
        public void DetachHwndToStandalone(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            for (int i = 0; i < tabs.Count; i++)
            {
                if (tabs[i].Hwnd == hwnd)
                {
                    TabShellManager.UnregisterHwnd(hwnd, this);
                    tabs[i].Hwnd = IntPtr.Zero;
                    tabs[i].Managed = false;
                    tabs[i].Launching = false;
                    tabs.RemoveAt(i); // 移出标签栏，避免后台定时器再次把它拉回标签模式
                    if (activeIndex >= tabs.Count) activeIndex = tabs.Count - 1;
                    ComputeTabRects();
                    Invalidate();

                    ShellWin32.RECT rr0; ShellWin32.GetWindowRect(hwnd, out rr0);
                    int tx = (rr0.L < -10000) ? (Screen.PrimaryScreen.WorkingArea.Left + Program.S(120)) : rr0.L;
                    int ty = (rr0.L < -10000) ? (Screen.PrimaryScreen.WorkingArea.Top + Program.S(60)) : rr0.T;
                    TabShellManager.RestoreAppWindowStyle(hwnd);
                    try { uint pid; ShellWin32.GetWindowThreadProcessId(hwnd, out pid); mgr.ExtraTrackedPids.Remove((int)pid); } catch { }
                    ShellWin32.SafeMove(hwnd, tx, ty, ShellWin32.SWP_NOZORDER | ShellWin32.SWP_NOACTIVATE | ShellWin32.SWP_SHOWWINDOW);
                    ShellWin32.ShowWindow(hwnd, ShellWin32.SW_SHOW);
                    if (ShellWin32.IsIconic(hwnd)) ShellWin32.ShowWindow(hwnd, ShellWin32.SW_RESTORE);
                    ForceRedrawWindow(hwnd);
                    return;
                }
            }
        }

        private void ReleaseHwndFromOtherBar(IntPtr hwnd)
        {
            for (int i = 0; i < tabs.Count; i++)
            {
                if (tabs[i].Hwnd == hwnd)
                {
                    ShellTabItem t = tabs[i];
                    t.Hwnd = IntPtr.Zero;
                    t.Managed = false;
                    TabShellManager.UnregisterHwnd(hwnd, this);
                    tabs.RemoveAt(i);
                    if (activeIndex >= tabs.Count) activeIndex = tabs.Count - 1;
                    ComputeTabRects();
                    Invalidate();
                    return;
                }
            }
        }

        private IntPtr FindTabHwnd(ShellTabItem t)
        {
            if (t == null) return IntPtr.Zero;
            if (t.IsWindowAlive) return t.Hwnd;
            if (t.RefItem == null) return IntPtr.Zero;
            List<IntPtr> wins = TabShellManager.FindWindowsForItem(mgr, t.RefItem, true);
            foreach (IntPtr h in wins)
            {
                if (h == this.Handle) continue;
                bool usedByOtherTabInMe = false;
                foreach (ShellTabItem other in tabs) if (!ReferenceEquals(other, t) && other.Hwnd == h) { usedByOtherTabInMe = true; break; }
                if (usedByOtherTabInMe) continue;

                bool ownedByOtherBar = TabShellManager.IsManagedHwnd(h);
                if (ownedByOtherBar) continue;
                return h;
            }
            // 通用兜底：精确规则没找到时，用标题宽松匹配（解决 X 等已打开窗口未识别的情况）
            if (t.RefItem != null)
            {
                List<IntPtr> loose = TabShellManager.FindWindowsByTitleLoose(t.RefItem.name);
                foreach (IntPtr h in loose)
                {
                    if (h == this.Handle || TabShellManager.IsManagedHwnd(h)) continue;
                    bool used = false;
                    foreach (ShellTabItem other in tabs) if (!ReferenceEquals(other, t) && other.Hwnd == h) { used = true; break; }
                    if (!used) return h;
                }
            }
            return IntPtr.Zero;
        }

        // ---------- 标签切换核心（不 SetParent，保持各软件原生顶层窗口不变，只切换显示与贴合位置） ----------

        // 供社交面板运行状态判定：收集本标签栏中该软件的存活窗口（后台隐藏标签也算运行中）
        public void CollectAliveWindowsForItem(ItemDef it, List<IntPtr> output)
        {
            if (it == null || output == null) return;
            foreach (ShellTabItem t in tabs)
            {
                if (!t.IsWindowAlive) continue;
                bool match = ReferenceEquals(t.RefItem, it);
                if (!match && t.RefItem != null && string.Equals(t.RefItem.name, it.name, StringComparison.OrdinalIgnoreCase)) match = true;
                if (!match && string.Equals(t.Title, it.name, StringComparison.OrdinalIgnoreCase)) match = true;
                if (match && !output.Contains(t.Hwnd)) output.Add(t.Hwnd);
            }
        }

        // 供社交面板「正在运行」列表点击：显示标签栏并切到该句柄对应标签（后台隐藏标签会重新显示）
        public void ActivateTabByHwnd(IntPtr h)
        {
            for (int i = 0; i < tabs.Count; i++)
            {
                if (tabs[i].Hwnd == h && tabs[i].IsWindowAlive)
                {
                    if (!this.Visible) this.Show();
                    ActivateTab(i);
                    return;
                }
            }
        }

        private void ActivateTab(int index)        {
            if (index < 0 || index >= tabs.Count) return;

            // 清理失效句柄
            foreach (ShellTabItem t in tabs)
            {
                if (t.Hwnd != IntPtr.Zero && !ShellWin32.IsWindow(t.Hwnd))
                {
                    TabShellManager.UnregisterHwnd(t.Hwnd, this);
                    t.Hwnd = IntPtr.Zero;
                    t.Managed = false;
                    t.Launching = false;
                }
            }

            // 把旧激活标签的软件记一下位置（用于拆出时还原）
            if (activeIndex >= 0 && activeIndex < tabs.Count) RememberWindowRect(tabs[activeIndex]);

            activeIndex = index;
            ShellTabItem cur = tabs[index];

            // 先立刻高亮新标签并同步重绘：不等后面的窗口显隐/前台切换完成，点击视觉零延迟
            ComputeTabRects();
            Invalidate();
            Update();

            // 看看是否已有现成窗口可绑定
            if (!cur.IsWindowAlive && cur.RefItem != null)
            {
                IntPtr h = FindTabHwnd(cur);
                if (h != IntPtr.Zero)
                {
                    cur.Hwnd = h;
                    cur.Managed = true;
                    TabShellManager.RegisterHwnd(h, this);
                }
            }

            if (cur.IsWindowAlive)
            {
                cur.Managed = true;
                cur.Launching = false;
                TabShellManager.RegisterHwnd(cur.Hwnd, this);
                TabShellManager.EnsureToolWindowStyle(cur.Hwnd);

                if (!this.Visible) this.Show();
                LayoutActivePair(cur, true); // 内部已 Show + 定位 + ForceFocusWindow
                // 新标签已显示并置前后再隐藏其他标签窗口：减少切换时先黑屏等待的时间
                ParkOtherTabs(index);
            }
            else
            {
                // 尚未运行（静态标签）：先隐藏旧窗口再显示标签栏（放在屏幕上方不遮挡处），随后启动并轮询自动合并
                ParkOtherTabs(index);
                Rectangle wa = Screen.FromPoint(this.Location).WorkingArea;
                if (this.Top < wa.Top || this.Top + this.Height > wa.Bottom || this.Left + this.Width < wa.Left || this.Left > wa.Right)
                {
                    this.SetBounds(wa.Left + (wa.Width - this.Width) / 2, wa.Top + Program.S(60), verticalMode ? VerticalBarWidth : this.Width, verticalMode ? Program.S(480) : BarH);
                }
                if (!this.Visible) this.Show();

                if (cur.RefItem != null && !cur.Launching)
                {
                    cur.Launching = true;
                    cur.LaunchTime = DateTime.Now;
                    cur.PreLaunchHwnds = TabShellManager.SnapshotMainWindows();
                    cur.PreLaunchPids = TabShellManager.SnapshotProcessIds();
                    try { mgr.OpenItem(cur.RefItem, IntPtr.Zero); } catch { }
                }
            }

            if (!watchTimer.Enabled) watchTimer.Start();
            ComputeTabRects();
            Invalidate();
        }

        // 隐藏除 keepIndex 以外已纳入编队的标签窗口（后台继续运行、不占任务栏）
        private void ParkOtherTabs(int keepIndex)
        {
            for (int i = 0; i < tabs.Count; i++)
            {
                if (i != keepIndex && tabs[i].Managed && tabs[i].IsWindowAlive)
                {
                    ParkWindowOffscreen(tabs[i]);
                }
            }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);

        private void ForceRedrawWindow(IntPtr h)
        {
            if (h == IntPtr.Zero || !ShellWin32.IsWindow(h)) return;
            // 仅异步标脏（不 RDW_UPDATENOW 同步等重绘），避免切换标签时阻塞 UI 线程；UPDATENOW 0x0100 已去掉
            try { RedrawWindow(h, IntPtr.Zero, IntPtr.Zero, 0x0485); } catch { }
        }

        // 非激活标签原生隐藏（SW_HIDE）：完全不显示 → 零左下角横条、零任务栏图标、不被系统压缩移位；下次 SW_SHOW 秒回原窗口
        private void ParkHwndOffscreen(IntPtr h, int slot)
        {
            if (h == IntPtr.Zero || !ShellWin32.IsWindow(h)) return;
            try
            {
                TabShellManager.EnsureToolWindowStyle(h);
                ShellWin32.ShowWindow(h, 0); // SW_HIDE
            }
            catch { }
        }

        private void ParkWindowOffscreen(ShellTabItem t)
        {
            if (t == null || !t.IsWindowAlive) return;
            if (!t.IsParkedOffscreen) RememberWindowRect(t);
            int idx = tabs.IndexOf(t);
            ParkHwndOffscreen(t.Hwnd, idx >= 0 ? idx : 0);
            t.IsParkedOffscreen = true;
        }

        private void RememberWindowRect(ShellTabItem t)
        {
            if (t == null || !t.IsWindowAlive || t.IsParkedOffscreen || ShellWin32.IsIconic(t.Hwnd)) return;
            ShellWin32.RECT r; ShellWin32.GetWindowRect(t.Hwnd, out r);
            if (r.R - r.L >= 200 && r.B - r.T >= 120 && r.L > -10000) t.LastNormalRect = new Rectangle(r.L, r.T, r.R - r.L, r.B - r.T);
        }

        // 统一容器偏移（拖动标签栏空白处整体平移时累计，切换标签后所有软件保持相同容器位置与大小）
        private int unifiedOffsetX = 0;
        private int unifiedOffsetY = 0;
        private bool unifiedFullWidth = false;
        // 用户手动调整激活窗口后采纳的自定义容器矩形：标签栏实时跟随其宽度与位置，切换标签时其他软件对齐到该尺寸
        private bool useCustomWinRect = false;
        private Rectangle customWinRect = Rectangle.Empty;

        private void GetUnifiedRects(out Rectangle winR, out Rectangle barR)
        {
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            int bh = BarH;
            int vbw = VerticalReserveWidth;
            if (useCustomWinRect && customWinRect.Width >= 400 && customWinRect.Height >= 200)
            {
                winR = customWinRect;
                if (verticalMode)
                {
                    if (winR.X < wa.Left + vbw) winR.X = wa.Left + vbw;
                    if (winR.Y < wa.Top) winR.Y = wa.Top;
                    barR = new Rectangle(winR.X - vbw, winR.Y, vbw, winR.Height);
                }
                else
                {
                    // 用户自定义容器：完全跟随用户调整后的窗口矩形，标签栏同宽贴在其正上方
                    barR = new Rectangle(winR.X, winR.Y - bh, winR.Width, bh);
                }
                return;
            }
            int cw, cx, cy, ch;
            if (verticalMode)
            {
                if (unifiedFullWidth)
                {
                    // 铺满模式：垂直栏在左、软件紧贴其右直到工作区底部与右边缘
                    cx = wa.Left;
                    cy = wa.Top;
                    cw = wa.Width;
                    ch = wa.Height;
                }
                else
                {
                    int marginX = Program.S(28);
                    int topPad = Program.S(10);
                    cw = Math.Max(800, wa.Width - marginX * 2);
                    cx = wa.Left + marginX;
                    cy = wa.Top + topPad;
                    ch = Math.Max(400, wa.Height - topPad * 2);
                }
                cx += unifiedOffsetX;
                cy += unifiedOffsetY;
                int vMinX = wa.Left - cw + Program.S(200);
                int vMaxX = wa.Right - Program.S(200);
                if (cx < vMinX) { unifiedOffsetX += (vMinX - cx); cx = vMinX; }
                if (cx > vMaxX) { unifiedOffsetX -= (cx - vMaxX); cx = vMaxX; }
                int vMinY = wa.Top - ch + Program.S(120);
                int vMaxY = wa.Bottom - Program.S(120);
                if (cy < vMinY) { unifiedOffsetY += (vMinY - cy); cy = vMinY; }
                if (cy > vMaxY) { unifiedOffsetY -= (cy - vMaxY); cy = vMaxY; }
                int winW = Math.Max(Program.S(420), cw - vbw);
                barR = new Rectangle(cx, cy, vbw, ch);
                winR = new Rectangle(cx + vbw, cy, winW, ch);
                return;
            }
            if (unifiedFullWidth)
            {
                // 铺满模式：横向铺满工作区，标签栏在最顶、软件紧贴其下直到工作区底部
                cx = wa.Left;
                cy = wa.Top + bh;
                cw = wa.Width;
                ch = Math.Max(200, wa.Height - bh);
            }
            else
            {
                // 标准统一容器模式：固定统一宽高，标签栏与软件同宽同左边界、严丝合缝拼成一个整体
                int marginX = Program.S(28); // 约 35 物理像素边距
                cw = Math.Max(800, wa.Width - marginX * 2);
                cx = wa.Left + marginX;
                int topPad = Program.S(10);
                ch = Math.Max(400, wa.Height - topPad - bh - Program.S(16));
                cy = wa.Top + topPad + bh;
            }
            cx += unifiedOffsetX;
            cy += unifiedOffsetY;
            // 限制整体容器不拖出屏幕左右和顶部
            int minX = wa.Left - cw + Program.S(200);
            int maxX = wa.Right - Program.S(200);
            if (cx < minX) { unifiedOffsetX += (minX - cx); cx = minX; }
            if (cx > maxX) { unifiedOffsetX -= (cx - maxX); cx = maxX; }
            int minY = wa.Top - bh + Program.S(6);
            int maxY = wa.Bottom - bh - Program.S(80);
            if (cy - bh < minY) { int d = minY - (cy - bh); unifiedOffsetY += d; cy += d; }
            if (cy > maxY) { int d = cy - maxY; unifiedOffsetY -= d; cy -= d; }

            barR = new Rectangle(cx, cy - bh, cw, bh);
            winR = new Rectangle(cx, cy, cw, ch);
        }

        private void ComputeBarForWindow(Rectangle winR, out Rectangle barR)
        {
            Rectangle wa = Screen.FromRectangle(winR).WorkingArea;
            if (verticalMode)
            {
                int bw = VerticalBarWidth;
                int bx = winR.Left - bw;
                if (bx < wa.Left) bx = wa.Left;
                barR = new Rectangle(bx, winR.Top, bw, winR.Height);
                return;
            }
            int bw2 = Math.Max(Math.Min(winR.Width, wa.Width), Program.S(480));
            bw2 = Math.Min(bw2, wa.Width);
            int bx2 = Math.Max(wa.Left, Math.Min(winR.Left, wa.Right - bw2));
            int by = winR.Top - BarH;
            if (by < wa.Top) by = wa.Top;
            barR = new Rectangle(bx2, by, bw2, BarH);
        }

        // 标签栏矩形：严格按「肉眼可见窗口框」对齐（横向=窗口正上方等宽；垂直=窗口左侧等高）
        private Rectangle ComputeBarRectAbove(IntPtr hwnd)
        {
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            if (ShellWin32.IsZoomed(hwnd))
            {
                if (verticalMode) return new Rectangle(wa.Left, wa.Top, VerticalBarWidth, wa.Height);
                return new Rectangle(wa.Left, wa.Top, wa.Width, BarH);
            }
            Rectangle vb = ShellWin32.GetVisibleFrameRect(hwnd);
            if (verticalMode)
            {
                int bw = VerticalBarWidth;
                int bx = vb.Left - VerticalReserveWidth;
                if (bx < wa.Left) bx = wa.Left;
                int by = vb.Top;
                if (by < wa.Top) by = wa.Top;
                int bh = Math.Min(vb.Height, wa.Bottom - by);
                if (bh < 80) bh = vb.Height;
                return new Rectangle(bx, by, bw, bh);
            }
            int top = vb.Top - BarH;
            if (top < wa.Top) top = wa.Top;
            return new Rectangle(vb.Left, top, vb.Width, BarH);
        }

        // WinEvent 实时回调：用户拖动/缩放/最小化/还原激活软件窗口时，标签栏立刻跟随（不再等定时器轮询，不分离不掉帧）
        public int followPending = 0;
        public DateTime lastFollowEvent = DateTime.MinValue;
        private bool hiddenByMinimize = false;          // 标签栏是否因当前软件最小化而自动收起
        private GpAnimClock followFrameClock;           // 窗口跟随专用 10ms 节拍器（实时缩放时 100fps 持续校准）

        private void EnsureFollowClock()
        {
            if (followFrameClock == null)
            {
                followFrameClock = new GpAnimClock(GpAnimClock.WM_FOLLOW_TICK);
                followFrameClock.Tick += delegate { FollowFrameTick(); };
            }
            if (!followFrameClock.Running) followFrameClock.Start(this, 10);
        }

        private void StopFollowClock()
        {
            try { if (followFrameClock != null && followFrameClock.Running) followFrameClock.Stop(); } catch { }
        }

        private void FollowFrameTick()
        {
            if (this.IsDisposed) { StopFollowClock(); return; }
            double idle = (DateTime.Now - lastFollowEvent).TotalMilliseconds;
            if (idle > 180 && !(hiddenByMinimize && idle < 600)) { StopFollowClock(); return; }
            if (draggingBar || draggingTab) return;
            if (activeIndex < 0 || activeIndex >= tabs.Count) { StopFollowClock(); return; }
            ShellTabItem cur = tabs[activeIndex];
            if (!cur.IsWindowAlive || !cur.Managed) { StopFollowClock(); return; }

            if (ShellWin32.IsIconic(cur.Hwnd))
            {
                if (this.Visible) { hiddenByMinimize = true; this.Hide(); StopFollowClock(); }
                return;
            }
            if (hiddenByMinimize)
            {
                if (!this.Visible) { hiddenByMinimize = false; this.Show(); }
                else hiddenByMinimize = false;
            }
            if (!this.Visible) { StopFollowClock(); return; }
            SyncBarToActiveWindow(cur, false);
        }

        public void OnManagedWindowMoved(IntPtr hwnd)
        {
            lastFollowEvent = DateTime.Now;
            if (this.IsDisposed || draggingBar || draggingTab) return;
            if (activeIndex < 0 || activeIndex >= tabs.Count) return;
            ShellTabItem cur = tabs[activeIndex];
            if (cur.Hwnd != hwnd || !cur.IsWindowAlive || !cur.Managed) return;

            // 最小化：立即收起标签栏（不等 300ms 轮询）
            if (ShellWin32.IsIconic(hwnd))
            {
                if (this.Visible)
                {
                    hiddenByMinimize = true;
                    this.Hide();
                }
                StopFollowClock();
                return;
            }
            // 从最小化还原：立即把标签栏贴回窗口
            if (hiddenByMinimize)
            {
                hiddenByMinimize = false;
                if (!this.Visible) this.Show();
            }
            else if (!this.Visible) return;

            if (!SyncBarToActiveWindow(cur, true)) return;
            EnsureFollowClock();
        }

        // 把标签栏同步到当前激活软件窗口（拖动/缩放中由 WinEvent + 10ms 节拍器连续调用）
        private bool SyncBarToActiveWindow(ShellTabItem cur, bool allowSaveContainer)
        {
            if (cur == null || !cur.IsWindowAlive || !cur.Managed) return false;
            ShellWin32.RECT r;
            ShellWin32.GetWindowRect(cur.Hwnd, out r);
            int nw = r.R - r.L, nh = r.B - r.T;
            if (nw < 400 || nh < 200 || r.L < -10000 || ShellWin32.IsIconic(cur.Hwnd)) return false;

            // 采纳用户当前的窗口矩形为新容器（切换标签时其他软件对齐到这个尺寸）
            Rectangle uWinR, uBarR;
            GetUnifiedRects(out uWinR, out uBarR);
            bool deviated = Math.Abs(r.L - uWinR.X) > 2 || Math.Abs(r.T - uWinR.Y) > 2 || Math.Abs(nw - uWinR.Width) > 3 || Math.Abs(nh - uWinR.Height) > 3;
            if (deviated && !ShellWin32.IsZoomed(cur.Hwnd))
            {
                Rectangle newRect = new Rectangle(r.L, r.T, nw, nh);
                bool rectChanged = !useCustomWinRect || customWinRect != newRect;
                useCustomWinRect = true;
                customWinRect = newRect;
                if (rectChanged && allowSaveContainer) ScheduleSaveContainerState();
            }

            Rectangle target = ComputeBarRectAbove(cur.Hwnd);
            // 展开/收起动画进行中：同步刷新动画缓存的左/上/高，避免下一帧用旧高度把标签栏拉回去（消除缩小窗口时的延迟回跳）
            if (verticalAnimating) { vAnimBarX = target.X; vAnimBarY = target.Y; vAnimBarH = target.Height; }
            if (this.Left != target.X || this.Top != target.Y || this.Width != target.Width || this.Height != target.Height)
            {
                // 仅移动自身，轻量一次 SetWindowPos，避免多余重绘造成掉帧
                ShellWin32.SetWindowPos(this.Handle, IntPtr.Zero, target.X, target.Y, target.Width, target.Height,
                    ShellWin32.SWP_NOACTIVATE | ShellWin32.SWP_SHOWWINDOW);
            }
            return true;
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            if (this.Visible) hiddenByMinimize = false;
            base.OnVisibleChanged(e);
        }

        // 激活任意标签：强制把软件窗口尺寸设为容器统一尺寸（PMv2 上下文保护 DPI=120 不模糊），标签栏同宽置顶贴合
        private void LayoutActivePair(ShellTabItem cur, bool repositionWin)
        {
            if (cur == null || !cur.IsWindowAlive) return;
            cur.BoundTime = DateTime.Now; // 激活后给 6 秒显示保护期，启动/切换过渡绝不被误判为收托盘

            Rectangle winR, barR;
            GetUnifiedRects(out winR, out barR);

            suppressAutoMinHide = true;
            try
            {
                cur.IsParkedOffscreen = false;
                cur.Managed = true;
                if (ShellWin32.IsIconic(cur.Hwnd)) ShellWin32.ShowWindow(cur.Hwnd, ShellWin32.SW_RESTORE);
                ShellWin32.ShowWindow(cur.Hwnd, ShellWin32.SW_SHOW);
                TabShellManager.EnsureToolWindowStyle(cur.Hwnd);

                // 1) 取消最大化并强制统一位置和尺寸（SafeMoveSize 内切 PerMonitorV2(-4)，字体绝不模糊）
                if (ShellWin32.IsZoomed(cur.Hwnd))
                {
                    // 取消最大化后立即统一尺寸，不再 Sleep 等待，避免每次切换标签被固定拖慢 60ms
                    ShellWin32.ShowWindow(cur.Hwnd, ShellWin32.SW_RESTORE);
                }
                ShellWin32.SafeMoveSize(cur.Hwnd, winR.X, winR.Y, winR.Width, winR.Height, ShellWin32.SWP_NOZORDER | ShellWin32.SWP_SHOWWINDOW);
                ForceRedrawWindow(cur.Hwnd);

                // 2) 激活软件窗口（保证键盘输入焦点在软件里）
                TabShellManager.ForceFocusWindow(cur.Hwnd);

                // 3) 最后把标签栏放到普通 Z 序最顶（HWND_TOP = IntPtr.Zero），且位置与软件零重叠（bar.Bottom == win.Top）
                if (!this.Visible) this.Show();
                ShellWin32.SetWindowLongPtr(this.Handle, ShellWin32.GWLP_HWNDPARENT, IntPtr.Zero);
                Rectangle finalBar = ComputeBarRectAbove(cur.Hwnd);
                // 先把软件置于普通层级最前，再把标签栏置于其上：标签栏正好贴在软件上方，切走时一起退后
                ShellWin32.SetWindowPos(cur.Hwnd, IntPtr.Zero, 0, 0, 0, 0, ShellWin32.SWP_NOMOVE | ShellWin32.SWP_NOSIZE | ShellWin32.SWP_NOACTIVATE);
                ShellWin32.SetWindowPos(this.Handle, IntPtr.Zero, finalBar.X, finalBar.Y, finalBar.Width, finalBar.Height,
                    ShellWin32.SWP_NOACTIVATE | ShellWin32.SWP_SHOWWINDOW | ShellWin32.SWP_FRAMECHANGED);

                ShellWin32.SafeMoveSize(cur.Hwnd, winR.X, winR.Y, winR.Width, winR.Height, ShellWin32.SWP_NOACTIVATE | ShellWin32.SWP_SHOWWINDOW);
                this.Invalidate();
            }
            finally
            {
                Timer tt = new Timer { Interval = 600 };
                tt.Tick += delegate { suppressAutoMinHide = false; tt.Stop(); tt.Dispose(); };
                tt.Start();
            }
        }
        // ---------- 轻量后台守护：位置跟随、启动后自动合并、样式保持、外部激活同步 ----------

        private void SwitchToNextVisibleOrHide()
        {
            // 优先激活仍在标签栏中、且处于可见状态的软件
            for (int i = 0; i < tabs.Count; i++)
            {
                if (tabs[i].IsWindowAlive)
                {
                    ShellWin32.RECT r; ShellWin32.GetWindowRect(tabs[i].Hwnd, out r);
                    if (ShellWin32.IsWindowVisible(tabs[i].Hwnd) && !ShellWin32.IsIconic(tabs[i].Hwnd) && r.L > -10000 && r.T < Screen.PrimaryScreen.Bounds.Bottom - 10)
                    {
                        ActivateTab(i);
                        return;
                    }
                }
            }
            // 否则标签栏内其他仍活着但被收起的托管标签，切换显示第一个（浏览器式：关了当前标签自动切下一个标签）
            for (int i = 0; i < tabs.Count; i++)
            {
                if (tabs[i].IsWindowAlive && tabs[i].Managed)
                {
                    ActivateTab(i);
                    return;
                }
            }
            // 标签栏内已无正在运行的标签：安静收起标签栏，不占桌面
            hiddenByMinimize = false;
            StopFollowClock();
            this.Hide();
            ComputeTabRects();
            Invalidate();
        }

        private void WatchTimerTick(object sender, EventArgs e)
        {
            // 用户正在拖动/缩放窗口：WinEvent 已实时跟随，暂停 UIA 查询等重活防止卡顿掉帧
            if ((DateTime.Now - lastFollowEvent).TotalMilliseconds < 400) return;
            // 垂直栏宽度动画进行中：不跑轮询/查找（避免在动画中途插入耗时的窗口枚举导致掉帧）
            if (verticalAnimating) return;
            try
            {
                tickCounter++;
                bool dirty = false;

                // 0) 每 ~9 秒自动同步分组配置变化：用户新加入分组的软件自动出现在标签栏中（遵循合并/独立规则）
                if (tickCounter % 30 == 0 && !draggingTab && !draggingBar)
                {
                    int beforeCnt = tabs.Count;
                    EnsureStaticTabsFromGroup();
                    if (tabs.Count != beforeCnt) { ComputeTabRects(); dirty = true; }
                }

                // 1) 正在启动的标签：找到窗口自动合并；已关闭窗口的句柄清理（绝不自动重开用户关掉的软件）
                foreach (ShellTabItem tp in tabs)
                {
                    if (tp.Launching)
                    {
                        if ((DateTime.Now - tp.LaunchTime).TotalSeconds > 50)
                        {
                            bool wasActive = this.Visible && tabs.IndexOf(tp) == activeIndex;
                            bool anyOtherAlive = false, anyOtherLaunching = false;
                            foreach (ShellTabItem o in tabs)
                            {
                                if (ReferenceEquals(o, tp)) continue;
                                if (o.IsWindowAlive) anyOtherAlive = true;
                                if (o.Launching) anyOtherLaunching = true;
                            }
                            tp.Launching = false;
                            tp.PreLaunchHwnds = null;
                            tp.PreLaunchPids = null;
                            dirty = true;
                            // 启动超时仍未能收编窗口（例如被浏览器/系统拒绝）：不要留下一个悬浮空标签栏，自动切走或收起，保证可正常关闭
                            if (wasActive && (anyOtherAlive || !anyOtherLaunching)) { SwitchToNextVisibleOrHide(); return; }
                            continue;
                        }
                        if (!tp.IsWindowAlive && tp.RefItem != null)
                        {
                            IntPtr h = FindTabHwnd(tp);
                            // 通用兜底：精确查找尚未命中时，若启动在 25 秒内，用启动前后快照差集识别新弹出的主窗口
                            if (h == IntPtr.Zero && (DateTime.Now - tp.LaunchTime).TotalSeconds < 25)
                            {
                                List<IntPtr> usedHwnds = new List<IntPtr>();
                                foreach (ShellTabItem o in tabs) if (o.IsWindowAlive && !ReferenceEquals(o, tp)) usedHwnds.Add(o.Hwnd);
                                IntPtr dh = TabShellManager.FindNewWindowByDiff(tp.PreLaunchHwnds, tp.RefItem, usedHwnds, tp.PreLaunchPids);
                                if (dh != IntPtr.Zero) h = dh;
                            }
                            if (h != IntPtr.Zero)
                            {
                                tp.Hwnd = h;
                                tp.Managed = true;
                                tp.Launching = false;
                                tp.IsParkedOffscreen = false;
                                tp.PreLaunchHwnds = null;
                                tp.BoundTime = DateTime.Now;
                                TabShellManager.RegisterHwnd(h, this);
                                TabShellManager.EnsureToolWindowStyle(h);
                                dirty = true;

                                if (tabs.IndexOf(tp) == activeIndex && this.Visible)
                                {
                                    LayoutActivePair(tp, true);
                                }
                                else
                                {
                                    ParkWindowOffscreen(tp);
                                }
                            }
                        }
                        else if (tp.IsWindowAlive) { tp.Launching = false; tp.PreLaunchHwnds = null; }
                    }
                    else if (tp.Hwnd != IntPtr.Zero && !ShellWin32.IsWindow(tp.Hwnd))
                    {
                        bool wasActive = (tabs.IndexOf(tp) == activeIndex);
                        TabShellManager.UnregisterHwnd(tp.Hwnd, this);
                        tp.Hwnd = IntPtr.Zero;
                        tp.Managed = false;
                        tp.IsParkedOffscreen = false;
                        tp.Launching = false;
                        dirty = true;
                        // 若用户把当前标签软件彻底退出了，自动切到下一个仍显示在屏幕上的标签
                        if (wasActive && this.Visible) { SwitchToNextVisibleOrHide(); return; }
                    }
                }

                // 2) 当前激活标签状态同步：尊重用户的最小化、关闭、最大化，绝不对抗用户操作！
                if (activeIndex >= 0 && activeIndex < tabs.Count && this.Visible)
                {
                    ShellTabItem cur = tabs[activeIndex];
                    if (cur.IsWindowAlive && cur.Managed && !suppressAutoMinHide && !draggingBar && !draggingTab)
                    {
                        if (ShellWin32.IsIconic(cur.Hwnd))
                        {
                            // 用户点了软件最小化 → 软件保持最小化不动，标签栏同步收起（点社交面板可随时恢复）
                            hiddenByMinimize = true;
                            this.Hide();
                            StopFollowClock();
                        }
                        else
                        {
                            ShellWin32.RECT r; ShellWin32.GetWindowRect(cur.Hwnd, out r);
                            bool curVis = ShellWin32.IsWindowVisible(cur.Hwnd);
                            if (curVis && !ShellWin32.IsIconic(cur.Hwnd))
                            {
                                cur.HasBeenVisible = true;
                                cur.LastVisibleTime = DateTime.Now;
                            }
                            bool justBound = (DateTime.Now - cur.BoundTime).TotalSeconds < 6;
                            bool invisibleLong = cur.HasBeenVisible && (DateTime.Now - cur.LastVisibleTime).TotalSeconds > 3;
                            if (!curVis && r.L > -10000 && invisibleLong && !justBound && !cur.Launching)
                            {
                                // 用户点了软件右上角 × 关闭到托盘/隐藏 → 解除标签托管，绝不拉回！
                                TabShellManager.UnregisterHwnd(cur.Hwnd, this);
                                cur.Hwnd = IntPtr.Zero;
                                cur.Managed = false;
                                dirty = true;
                                SwitchToNextVisibleOrHide();
                                return;
                            }

                            Rectangle uWinR, uBarR;
                            GetUnifiedRects(out uWinR, out uBarR);
                            bool zoomed = ShellWin32.IsZoomed(cur.Hwnd);
                            Rectangle targetBar;
                            if (zoomed)
                            {
                                Rectangle wa = Screen.PrimaryScreen.WorkingArea;
                                targetBar = verticalMode
                                    ? new Rectangle(wa.Left, wa.Top, VerticalBarWidth, wa.Height)
                                    : new Rectangle(wa.Left, wa.Top, wa.Width, BarH);
                            }
                            else
                            {
                                targetBar = uBarR;
                                // 用户手动拖动/缩放激活窗口 → 采纳为新容器尺寸，标签栏实时跟随其宽度与位置（绝不再强制拉回）
                                bool deviated = (Math.Abs(r.L - uWinR.X) > Program.S(4) || Math.Abs(r.T - uWinR.Y) > Program.S(4) || Math.Abs((r.R - r.L) - uWinR.Width) > Program.S(6) || Math.Abs((r.B - r.T) - uWinR.Height) > Program.S(6));
                                if (deviated && r.R - r.L >= 400 && r.B - r.T >= 200 && r.L > -10000)
                                {
                                    Rectangle wa2 = Screen.PrimaryScreen.WorkingArea;
                                    int nx = r.L, ny = r.T, nw = r.R - r.L, nh = r.B - r.T;
                                    if (verticalMode)
                                    {
                                        // 垂直栏贴窗口左侧：保证左侧总有空间容纳标签栏（不超出屏幕左/上边）
                                        if (nx < wa2.Left + VerticalBarWidth) nx = wa2.Left + VerticalBarWidth;
                                        if (ny < wa2.Top) ny = wa2.Top;
                                        useCustomWinRect = true;
                                        customWinRect = new Rectangle(nx, ny, nw, nh);
                                        ScheduleSaveContainerState();
                                        if (ny != r.T || nx != r.L)
                                        {
                                            ShellWin32.SafeMoveSize(cur.Hwnd, nx, ny, nw, nh, ShellWin32.SWP_NOZORDER | ShellWin32.SWP_NOACTIVATE | ShellWin32.SWP_SHOWWINDOW);
                                        }
                                        targetBar = new Rectangle(nx - VerticalBarWidth, ny, VerticalBarWidth, nh);
                                    }
                                    else
                                    {
                                        // 保证标签栏始终有空间显示在窗口正上方（不超出屏幕顶）
                                        if (ny - BarH < wa2.Top) ny = wa2.Top + BarH;
                                        useCustomWinRect = true;
                                        customWinRect = new Rectangle(nx, ny, nw, nh);
                                        ScheduleSaveContainerState();
                                        if (ny != r.T || nx != r.L)
                                        {
                                            ShellWin32.SafeMoveSize(cur.Hwnd, nx, ny, nw, nh, ShellWin32.SWP_NOZORDER | ShellWin32.SWP_NOACTIVATE | ShellWin32.SWP_SHOWWINDOW);
                                        }
                                        targetBar = new Rectangle(nx, ny - BarH, nw, BarH);
                                    }
                                }
                            }
                            // 统一按肉眼可见窗口框对齐，标签栏与窗口严格等宽、不错位
                            targetBar = ComputeBarRectAbove(cur.Hwnd);
                            if (Math.Abs(this.Left - targetBar.X) > 2 || Math.Abs(this.Top - targetBar.Y) > 2 || Math.Abs(this.Width - targetBar.Width) > 2 || Math.Abs(this.Height - targetBar.Height) > 2)
                            {
                                ShellWin32.SafeMoveSize(this.Handle, targetBar.X, targetBar.Y, targetBar.Width, targetBar.Height, ShellWin32.SWP_NOACTIVATE | ShellWin32.SWP_SHOWWINDOW);
                            }
                            if (tickCounter % 4 == 0)
                            {
                                TabShellManager.EnsureToolWindowStyle(cur.Hwnd);
                                // 仅当该软件处于前台时，把标签栏提回软件正上方；切到别的应用则不抢层级、随软件退后
                                if (ShellWin32.GetForegroundWindow() == cur.Hwnd)
                                {
                                    ShellWin32.SetWindowPos(cur.Hwnd, IntPtr.Zero, 0, 0, 0, 0, ShellWin32.SWP_NOMOVE | ShellWin32.SWP_NOSIZE | ShellWin32.SWP_NOACTIVATE);
                                    ShellWin32.SetWindowPos(this.Handle, IntPtr.Zero, 0, 0, 0, 0, ShellWin32.SWP_NOMOVE | ShellWin32.SWP_NOSIZE | ShellWin32.SWP_NOACTIVATE | ShellWin32.SWP_SHOWWINDOW);
                                }
                            }
                        }
                    }
                }

                // 3) 轮询发现：每 ~1.2 秒只检查 1 个未运行标签（轮流分摊），避免一次查询全部标签阻塞 UI 线程
                if (tickCounter % 4 == 0 && tabs.Count > 0)
                {
                    if (discoveryCursor < 0 || discoveryCursor >= tabs.Count) discoveryCursor = 0;
                    int checkIdx = discoveryCursor;
                    discoveryCursor = (discoveryCursor + 1) % tabs.Count;
                    ShellTabItem tp = tabs[checkIdx];
                    if (checkIdx != activeIndex && !tp.IsWindowAlive && tp.RefItem != null && !tp.Launching)
                    {
                        IntPtr h = FindTabHwnd(tp);
                        if (h != IntPtr.Zero && ShellWin32.IsWindowVisible(h) && !ShellWin32.IsIconic(h))
                        {
                            ShellWin32.RECT rr; ShellWin32.GetWindowRect(h, out rr);
                            if (rr.L > -10000)
                            {
                                tp.Hwnd = h;
                                tp.Managed = true;
                                TabShellManager.RegisterHwnd(h, this);
                                ActivateTab(checkIdx);
                            }
                        }
                    }
                    if (activeIndex < 0 && tabs.Count > 0) dirty = true;
                }

                if (dirty) { ComputeTabRects(); Invalidate(); }
            }
            catch { }
        }
        // ---------- 标签栏收起 / 解散 ----------

        // 收起整个标签组到后台（不退出任何软件，不在任务栏冒图标）
        public void CollapseGroupToBackground()
        {
            suppressAutoMinHide = true;
            hiddenByMinimize = false;
            StopFollowClock();
            foreach (ShellTabItem t in tabs)
            {
                // 收起时同时取消仍在“启动中”的标签等待，避免后台定时器稍后又把已收起的标签栏拉起或抢绑窗口
                t.Launching = false;
                t.PreLaunchHwnds = null;
                t.PreLaunchPids = null;
                if (t.IsWindowAlive) ParkWindowOffscreen(t);
            }
            this.Hide();
            Timer tt = new Timer { Interval = 1500 };
            tt.Tick += delegate { suppressAutoMinHide = false; tt.Stop(); tt.Dispose(); };
            tt.Start();
        }

        // 解散标签栏：把收在后台的软件全部还原显示到桌面独立摆放，并退出标签栏
        public void DissolveAllToDesktop()
        {
            try { watchTimer.Stop(); } catch { }
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            int offset = 0;
            foreach (ShellTabItem t in tabs)
            {
                IntPtr h = t.Hwnd;
                if (h == IntPtr.Zero || !ShellWin32.IsWindow(h)) continue;
                TabShellManager.UnregisterHwnd(h, this);
                ShellWin32.RECT hr; ShellWin32.GetWindowRect(h, out hr);
                bool parked = (hr.L < -10000);
                if (parked)
                {
                    int tx = wa.Left + 80 + offset, ty = wa.Top + 50 + offset;
                    ShellWin32.SetWindowPos(h, IntPtr.Zero, tx, ty, 0, 0, ShellWin32.SWP_NOSIZE | ShellWin32.SWP_NOZORDER | ShellWin32.SWP_NOACTIVATE | ShellWin32.SWP_SHOWWINDOW);
                    ShellWin32.ShowWindow(h, ShellWin32.SW_SHOW);
                    if (ShellWin32.IsIconic(h)) ShellWin32.ShowWindow(h, ShellWin32.SW_RESTORE);
                    ForceRedrawWindow(h);
                }
                t.IsParkedOffscreen = false;
                offset += Program.S(36);
            }
            this.Close();
        }

        private void DetachSingleTab(ShellTabItem tp)
        {
            if (tp == null) return;
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Rectangle restoreR = tp.LastNormalRect;

            if (tp.IsWindowAlive)
            {
                TabShellManager.UnregisterHwnd(tp.Hwnd, this);
                IntPtr h = tp.Hwnd;
                if (restoreR.Width < 300 || restoreR.Height < 200) restoreR = new Rectangle(wa.Left + Program.S(120), wa.Top + Program.S(80), 800, 600);
                TabShellManager.RestoreAppWindowStyle(h);
                ShellWin32.SafeMove(h, restoreR.X, restoreR.Y, ShellWin32.SWP_NOZORDER | ShellWin32.SWP_NOACTIVATE | ShellWin32.SWP_SHOWWINDOW);
                ShellWin32.ShowWindow(h, ShellWin32.SW_SHOW);
                if (ShellWin32.IsIconic(h)) ShellWin32.ShowWindow(h, ShellWin32.SW_RESTORE);
                tp.IsParkedOffscreen = false;
                ForceRedrawWindow(h);
                TabShellManager.ForceFocusWindow(h);
            }

            // 从本标签栏移出后，本次会话内不再自动补回该标签（从社交面板主动点开可重新加入）
            string dk = TabKeyOf(tp);
            if (!string.IsNullOrEmpty(dk)) closedTabKeys.Add(dk);
            tabs.Remove(tp);
            if (activeIndex >= tabs.Count) activeIndex = tabs.Count - 1;

            ComputeTabRects();
            Invalidate();

            // 切到下一个仍在运行的标签，保持标签栏可用
            for (int i = 0; i < tabs.Count; i++) if (tabs[i].IsWindowAlive && tabs[i].Managed) { ActivateTab(i); return; }
            if (activeIndex >= 0 && activeIndex < tabs.Count) ActivateTab(activeIndex);
        }

        // ---------- 标签栏布局计算与绘制 ----------

        private void BuildBarButtonRects()
        {
            int bw = Program.S(32), bh = Program.S(28), gap = Program.S(4);
            int top = (BarH - bh) / 2;
            int right = this.Width - Program.S(10);
            btnCloseRect = new Rectangle(right - bw, top, bw, bh); right -= (bw + gap);
            btnFitRect = new Rectangle(right - bw, top, bw, bh); right -= (bw + gap);
            btnMinRect = new Rectangle(right - bw, top, bw, bh); right -= (bw + gap);
            btnPlusRect = new Rectangle(right - bw, top, bw, bh);
        }

        private void ComputeTabRects()
        {
            tabRects.Clear();
            tabCloseRects.Clear();
            tabMapIndex.Clear();
            BuildBarButtonRects();
            hasOverflow = false;
            moreRect = Rectangle.Empty;
            if (verticalMode)
            {
                ComputeVerticalTabRects();
                return;
            }

            int badgeW = Program.S(34);
            int leftStart = Program.S(8);
            int maxRight = btnPlusRect.Left - Program.S(8);
            badgeRect = new Rectangle(leftStart, (BarH - Program.S(28)) / 2, badgeW, Program.S(28));

            int availW = maxRight - (leftStart + badgeW + Program.S(6));
            if (availW < 40) return;

            // 只显示「正在运行 / 正在启动」的标签；未启动的软件不占标签位
            List<int> order = new List<int>();
            for (int i = 0; i < tabs.Count; i++)
            {
                if (tabs[i].IsWindowAlive || tabs[i].Launching) order.Add(i);
            }
            if (order.Count == 0) return;

            int maxW = Program.S(176), minW = Program.S(84), gap = Program.S(4);

            // 计算能放下多少个标签；若放不下全部，则为 >> 预留空间并弹出折叠菜单
            int fitCount = order.Count;
            int needed = fitCount * minW + Math.Max(0, fitCount - 1) * gap;
            if (needed > availW)
            {
                hasOverflow = true;
                int reserve = Program.S(46);
                int useW = Math.Max(0, availW - reserve - gap);
                fitCount = 0;
                for (int c = order.Count; c >= 1; c--)
                {
                    int need = c * minW + (c - 1) * gap;
                    if (need <= useW) { fitCount = c; break; }
                }
            }

            // 优先保证当前激活标签一定在可见位置（若激活标签在折叠区，把它提到第一个可见位）
            int activePos = order.IndexOf(activeIndex);
            if (hasOverflow && activePos >= fitCount && fitCount > 0)
            {
                order.RemoveAt(activePos);
                order.Insert(0, activeIndex);
            }

            int drawnCount = hasOverflow ? fitCount : order.Count;
            int totalUsedW = availW;
            if (hasOverflow)
            {
                int reserve = Program.S(46);
                totalUsedW = availW - reserve - gap;
            }
            int tw = drawnCount > 0 ? (totalUsedW - (drawnCount - 1) * gap) / drawnCount : 100;
            tw = Math.Max(Program.S(64), Math.Min(maxW, tw));

            int x = leftStart + badgeW + Program.S(6);
            for (int k = 0; k < drawnCount; k++)
            {
                int realIdx = order[k];
                Rectangle r = new Rectangle(x, Program.S(6), tw, BarH - Program.S(10));
                tabRects.Add(r);
                tabMapIndex.Add(realIdx);
                int cs = Program.S(20);
                tabCloseRects.Add(new Rectangle(r.Right - cs - Program.S(4), r.Top + (r.Height - cs) / 2, cs, cs));
                x += tw + gap;
            }

            if (hasOverflow)
            {
                moreRect = new Rectangle(x, Program.S(6), Program.S(44), BarH - Program.S(10));
            }
        }

        // ---------- 垂直标签栏布局（Edge 风格） ----------

        private List<int> GetVerticalOrder()
        {
            List<int> order = new List<int>();
            for (int i = 0; i < tabs.Count; i++)
                if ((tabs[i].IsWindowAlive || tabs[i].Launching) && tabs[i].Pinned) order.Add(i);
            for (int i = 0; i < tabs.Count; i++)
                if ((tabs[i].IsWindowAlive || tabs[i].Launching) && !tabs[i].Pinned) order.Add(i);
            return order;
        }

        private bool VerticalHitAllowed(int k, Point pt)
        {
            if (!verticalMode) return true;
            if (k < vPinnedInRects) return pinAreaRect.Contains(pt);
            return tabAreaRect.Contains(pt);
        }

        private void ComputeVerticalTabRects()
        {
            int w = Math.Max(1, this.ClientSize.Width);
            if (verticalAnimating && !verticalLayoutCollapsed) w = Math.Max(1, Program.S(verticalWidthLogical)); // 动画期间布局保持展开宽度，由窗口裁剪渐进露出
            int h = Math.Max(1, this.ClientSize.Height);
            bool col = verticalLayoutCollapsed;
            int pad = col ? Program.S(8) : Program.S(10);

            btnPlusRect = btnMinRect = btnFitRect = btnCloseRect = btnPinRect = btnCollapseRect = Rectangle.Empty;
            pinAreaRect = Rectangle.Empty;
            tabAreaRect = Rectangle.Empty;
            badgeRect = Rectangle.Empty;
            vPinnedInRects = 0;
            vContentH = 0;

            int headerBottom;
            if (col)
            {
                // 窄图标栏：顶部仅保留展开按钮；收起态不显示「社」分组徽标（否则看起来像另一个应用图标）
                int bs = Program.S(28);
                btnCollapseRect = new Rectangle((w - bs) / 2, Program.S(7), bs, bs);
                badgeRect = Rectangle.Empty;
                headerBottom = btnCollapseRect.Bottom + Program.S(8);
            }
            else
            {
                int badgeS = Program.S(28);
                badgeRect = new Rectangle(Program.S(10), Program.S(8), badgeS, badgeS);
                int bs = Program.S(26);
                btnCollapseRect = new Rectangle(w - Program.S(8) - bs, Program.S(9), bs, bs);
                btnPinRect = new Rectangle(btnCollapseRect.Left - Program.S(4) - bs, Program.S(9), bs, bs);
                headerBottom = Program.S(46);
            }

            // 底部工具按钮：+]添加  [□]铺满/还原  [—]收起  [×]收起
            if (col)
            {
                int bs = Program.S(26), gap = Program.S(4);
                int totalH = bs * 2 + gap;
                int fy = h - Program.S(8) - totalH;
                int leftX = (w - (bs * 2 + gap)) / 2;
                btnPlusRect = new Rectangle(leftX, fy, bs, bs);
                btnFitRect = new Rectangle(leftX + bs + gap, fy, bs, bs);
                btnMinRect = new Rectangle(leftX, fy + bs + gap, bs, bs);
                btnCloseRect = new Rectangle(leftX + bs + gap, fy + bs + gap, bs, bs);
            }
            else
            {
                int gap = Program.S(4);
                int fy = h - Program.S(8) - Program.S(28);
                int left = Program.S(8), right = w - Program.S(8);
                int bw = (right - left - gap * 3) / 4;
                bw = Math.Max(Program.S(20), bw);
                btnPlusRect = new Rectangle(left, fy, bw, Program.S(28));
                btnFitRect = new Rectangle(btnPlusRect.Right + gap, fy, bw, Program.S(28));
                btnMinRect = new Rectangle(btnFitRect.Right + gap, fy, bw, Program.S(28));
                btnCloseRect = new Rectangle(btnMinRect.Right + gap, fy, bw, Program.S(28));
            }
            int footerTop = Math.Min(btnPlusRect.Top, btnMinRect.Top) - Program.S(4);
            int bodyBottom = Math.Max(headerBottom + Program.S(36), footerTop - Program.S(4));

            List<int> order = GetVerticalOrder();
            int pinnedCount = 0;
            foreach (int i in order) if (tabs[i].Pinned) pinnedCount++;

            int y = headerBottom;
            // --- 固定区：图标瓦片网格 ---
            if (pinnedCount > 0)
            {
                int ts = col ? Program.S(36) : Program.S(34);
                int gap = Program.S(col ? 6 : 5);
                int cols = col ? 1 : Math.Max(1, (w - pad * 2 + gap) / (ts + gap));
                int rows = (pinnedCount + cols - 1) / cols;
                int gx = col ? (w - ts) / 2 : pad;
                int gridH = rows * ts + (rows - 1) * gap;
                pinAreaRect = new Rectangle(Program.S(4), y, Math.Max(1, w - Program.S(8)), gridH + Program.S(8));
                int py = y + Program.S(4);
                int k = 0;
                foreach (int idx in order)
                {
                    if (!tabs[idx].Pinned) continue;
                    int cx = col ? gx : gx + (k % cols) * (ts + gap);
                    int cyy = py + (k / cols) * (ts + gap);
                    Rectangle r = new Rectangle(cx, cyy, ts, ts);
                    tabRects.Add(r);
                    tabMapIndex.Add(idx);
                    tabCloseRects.Add(Rectangle.Empty);
                    k++;
                }
                vPinnedInRects = k;
                y = pinAreaRect.Bottom + Program.S(4);
            }

            // --- 普通运行标签列表区（可滚动） ---
            tabAreaRect = new Rectangle(0, y, w, Math.Max(0, bodyBottom - y));
            int rowH = col ? Program.S(36) : Program.S(34);
            int rowGap = col ? Program.S(6) : Program.S(3);
            int rowW = col ? rowH : (w - pad * 2);

            int totalRows = 0;
            foreach (int idx in order) if (!tabs[idx].Pinned) totalRows++;
            vContentH = totalRows > 0 ? totalRows * rowH + (totalRows - 1) * rowGap + Program.S(8) : 0;
            int maxScroll = Math.Max(0, vContentH - tabAreaRect.Height);
            if (vScroll > maxScroll) vScroll = maxScroll;
            if (vScroll < 0) vScroll = 0;

            int ty = tabAreaRect.Top + Program.S(4) - vScroll;
            foreach (int idx in order)
            {
                if (tabs[idx].Pinned) continue;
                int tx = col ? (w - rowW) / 2 : pad;
                Rectangle r = new Rectangle(tx, ty, rowW, rowH);
                if (r.Bottom > tabAreaRect.Top + 1 && r.Top < tabAreaRect.Bottom - 1)
                {
                    tabRects.Add(r);
                    tabMapIndex.Add(idx);
                    if (col)
                        tabCloseRects.Add(new Rectangle(r.Right - Program.S(17), r.Top + Program.S(1), Program.S(15), Program.S(15)));
                    else
                    {
                        int cs = Program.S(20);
                        tabCloseRects.Add(new Rectangle(r.Right - cs - Program.S(5), r.Top + (r.Height - cs) / 2, cs, cs));
                    }
                }
                ty += rowH + rowGap;
            }
        }

        private void DrawPinGlyph(Graphics g, Rectangle r, Color col)
        {
            if (r.Width <= 0 || r.Height <= 0) return;
            float s = Program.DpiScale;
            int cx = r.Left + r.Width / 2, cy = r.Top + r.Height / 2;
            using (SolidBrush b = new SolidBrush(col))
            using (Pen p = new Pen(col, Math.Max(1.4f, 1.6f * s)))
            {
                p.StartCap = LineCap.Round; p.EndCap = LineCap.Round;
                int hr = (int)Math.Round(3.2f * s);
                int hy = cy - (int)Math.Round(5.5f * s);
                g.FillEllipse(b, cx - hr, hy - hr, hr * 2, hr * 2);
                g.DrawLine(p, cx, hy + hr - (int)Math.Round(1f * s), cx, cy + (int)Math.Round(7f * s));
                g.DrawLine(p, cx - (int)Math.Round(4.5f * s), cy - (int)Math.Round(0.5f * s), cx + (int)Math.Round(4.5f * s), cy - (int)Math.Round(0.5f * s));
            }
        }

        private void DrawChevronGlyph(Graphics g, Rectangle r, bool pointRight, Color col)
        {
            if (r.Width <= 0 || r.Height <= 0) return;
            float s = Program.DpiScale;
            int cx = r.Left + r.Width / 2, cy = r.Top + r.Height / 2;
            using (Pen p = new Pen(col, Math.Max(1.5f, 1.8f * s)))
            {
                p.StartCap = LineCap.Round; p.EndCap = LineCap.Round; p.LineJoin = LineJoin.Round;
                int ax = (int)Math.Round(3.2f * s), ay = (int)Math.Round(5.5f * s);
                for (int i = 0; i < 2; i++)
                {
                    int ox = (pointRight ? 1 : -1) * (i * (int)Math.Round(3.4f * s) - (int)Math.Round(1.7f * s));
                    int x0 = cx + ox + (pointRight ? -ax : ax);
                    int x1 = cx + ox + (pointRight ? ax : -ax);
                    g.DrawLines(p, new Point[] { new Point(x0, cy - ay), new Point(x1, cy), new Point(x0, cy + ay) });
                }
            }
        }

        private void PaintVertical(Graphics g, int w, int h)
        {
            bool col = verticalLayoutCollapsed;

            // 分组徽标
            if (badgeRect.Width > 0)
            {
                using (GraphicsPath bgp = RoundRect(badgeRect, Program.S(7)))
                using (LinearGradientBrush bb = new LinearGradientBrush(badgeRect.Location, new Point(badgeRect.Right, badgeRect.Bottom), Color.FromArgb(59, 130, 246), Color.FromArgb(37, 99, 235)))
                {
                    g.FillPath(bb, bgp);
                }
                string ch = string.IsNullOrEmpty(group.name) ? "标" : group.name.Substring(0, 1);
                TextRenderer.DrawText(g, ch, col ? vBadgeColF : vBadgeExpF, badgeRect, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            }

            // 固定按钮（仅展开态显示）：已固定时蓝底白图钉
            if (!col && btnPinRect.Width > 0)
            {
                if (verticalPinned) { using (GraphicsPath gp = RoundRect(btnPinRect, Program.S(8))) using (SolidBrush b = new SolidBrush(Color.FromArgb(59, 130, 246))) g.FillPath(b, gp); }
                else if (hoverBtn == 5) { using (GraphicsPath gp = RoundRect(btnPinRect, Program.S(8))) using (SolidBrush b = new SolidBrush(Color.FromArgb(190, 213, 246))) g.FillPath(b, gp); }
                DrawPinGlyph(g, btnPinRect, verticalPinned ? Color.White : Color.FromArgb(51, 65, 85));
            }
            // 收起/展开按钮
            if (btnCollapseRect.Width > 0)
            {
                if (hoverBtn == 6) { using (GraphicsPath gp = RoundRect(btnCollapseRect, Program.S(8))) using (SolidBrush b = new SolidBrush(Color.FromArgb(190, 213, 246))) g.FillPath(b, gp); }
                DrawChevronGlyph(g, btnCollapseRect, col, Color.FromArgb(51, 65, 85));
            }

            Font nameF = vNameF;
            Font norF = vNorF;

            // 固定区图标瓦片
            for (int k = 0; k < vPinnedInRects && k < tabRects.Count; k++)
            {
                int i = tabMapIndex[k];
                if (i < 0 || i >= tabs.Count) continue;
                Rectangle r = tabRects[k];
                bool active = (i == activeIndex);
                bool hov = (k == hoverIndex);
                Color bgC = active ? Color.FromArgb(255, 255, 255) : (hov ? Color.FromArgb(212, 229, 252) : Color.FromArgb(226, 236, 250));
                using (GraphicsPath gp = RoundRect(r, Program.S(8))) using (SolidBrush b = new SolidBrush(bgC)) g.FillPath(b, gp);
                if (active)
                {
                    Rectangle ac = new Rectangle(r.Left + Program.S(2), r.Top + Program.S(8), Program.S(3), r.Height - Program.S(16));
                    using (GraphicsPath ap = RoundRect(ac, Program.S(2))) using (SolidBrush ab = new SolidBrush(Color.FromArgb(59, 130, 246))) g.FillPath(ab, ap);
                }
                int isz = Math.Min(Program.S(22), Math.Min(r.Width, r.Height) - Program.S(8));
                Image ic = GetIconForTab(tabs[i]);
                if (ic != null) g.DrawImage(ic, r.Left + (r.Width - isz) / 2, r.Top + (r.Height - isz) / 2, isz, isz);
            }

            // 固定区与普通区分隔线
            if (pinAreaRect.Height > 0)
            {
                int ly = pinAreaRect.Bottom + Program.S(1);
                using (Pen lp = new Pen(Color.FromArgb(70, 148, 178, 220), 1))
                    g.DrawLine(lp, pinAreaRect.Left + Program.S(8), ly, pinAreaRect.Right - Program.S(8), ly);
            }

            // 普通运行标签列表
            if (tabAreaRect.Width > 0 && tabAreaRect.Height > 0)
            {
                GraphicsState gs = g.Save();
                g.SetClip(tabAreaRect);
                for (int k = vPinnedInRects; k < tabRects.Count; k++)
                {
                    int i = tabMapIndex[k];
                    if (i < 0 || i >= tabs.Count) continue;
                    Rectangle r = tabRects[k];
                    ShellTabItem tp = tabs[i];
                    bool active = (i == activeIndex);
                    bool hov = (k == hoverIndex);
                    Color bgC = active ? Color.FromArgb(255, 255, 255) : (hov ? Color.FromArgb(212, 229, 252) : Color.FromArgb(226, 236, 250));
                    using (GraphicsPath gp = RoundRect(r, Program.S(col ? 10 : 8))) using (SolidBrush b = new SolidBrush(bgC)) g.FillPath(b, gp);

                    if (active)
                    {
                        Rectangle ac = col
                            ? new Rectangle(r.Left + Program.S(1), r.Top + Program.S(8), Program.S(3), r.Height - Program.S(16))
                            : new Rectangle(r.Left + Program.S(1), r.Top + Program.S(7), Program.S(3), r.Height - Program.S(14));
                        using (GraphicsPath ap = RoundRect(ac, Program.S(2))) using (SolidBrush ab = new SolidBrush(Color.FromArgb(59, 130, 246))) g.FillPath(ab, ap);
                    }

                    int isz = Program.S(col ? 22 : 20);
                    int ix = col ? r.Left + (r.Width - isz) / 2 : r.Left + Program.S(11);
                    int iy = r.Top + (r.Height - isz) / 2;
                    Image ic = GetIconForTab(tp);
                    if (ic != null) g.DrawImage(ic, ix, iy, isz, isz);

                    Rectangle cr = k < tabCloseRects.Count ? tabCloseRects[k] : Rectangle.Empty;
                    if (!col)
                    {
                        int txtW = Math.Max(8, cr.Left - (ix + isz) - Program.S(9));
                        Rectangle txtR = new Rectangle(ix + isz + Program.S(8), r.Top, txtW, r.Height);
                        Color tc = active ? Color.FromArgb(15, 23, 42) : Color.FromArgb(40, 55, 80);
                        TextRenderer.DrawText(g, tp.DisplayName, active ? nameF : norF, txtR, tc, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                    }

                    // 关闭按钮：悬停标签或悬停关闭区时显示
                    bool showClose = (k == hoverCloseIndex) || (hov && cr.Width > 0);
                    if (showClose && cr.Width > 0)
                    {
                        bool overClose = (k == hoverCloseIndex);
                        using (SolidBrush cb = new SolidBrush(overClose ? Color.FromArgb(248, 113, 113) : Color.FromArgb(224, 232, 245)))
                            g.FillEllipse(cb, cr.X, cr.Y, cr.Width, cr.Height);
                        using (Pen xp = new Pen(overClose ? Color.White : Color.FromArgb(90, 106, 130), Math.Max(1.3f, 1.5f * Program.DpiScale)))
                        {
                            xp.StartCap = LineCap.Round; xp.EndCap = LineCap.Round;
                            int pad2 = Program.S(col ? 4 : 6);
                            g.DrawLine(xp, cr.Left + pad2, cr.Top + pad2, cr.Right - pad2, cr.Bottom - pad2);
                            g.DrawLine(xp, cr.Right - pad2, cr.Top + pad2, cr.Left + pad2, cr.Bottom - pad2);
                        }
                    }
                }

                // 无运行中标签时的提示
                bool anyTab = tabRects.Count > 0 || tabs.Exists(delegate(ShellTabItem t) { return t.IsWindowAlive || t.Launching; });
                if (!anyTab && !col)
                {
                    {
                        Rectangle hr = new Rectangle(tabAreaRect.Left + Program.S(14), tabAreaRect.Top + Program.S(16), tabAreaRect.Width - Program.S(28), Program.S(60));
                        TextRenderer.DrawText(g, "暂无正在运行的标签\n点下方 + 添加，\n或右键标签栏启动软件", vHintF, hr, Color.FromArgb(110, 124, 146),
                            TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.WordBreak);
                    }
                }
                g.Restore(gs);

                // 滚动条
                int maxScroll = Math.Max(0, vContentH - tabAreaRect.Height);
                if (maxScroll > 0)
                {
                    int trackH = tabAreaRect.Height - Program.S(8);
                    int thumbH = Math.Max(Program.S(24), (int)((long)trackH * tabAreaRect.Height / Math.Max(1, vContentH)));
                    int thumbY = tabAreaRect.Top + Program.S(4) + (int)((long)(trackH - thumbH) * vScroll / maxScroll);
                    int sw = Program.S(4);
                    int sx = w - sw - Program.S(2);
                    using (GraphicsPath tp2 = RoundRect(new Rectangle(sx, thumbY, sw, thumbH), sw / 2))
                    using (SolidBrush sb2 = new SolidBrush(Color.FromArgb(120, 148, 178, 220)))
                        g.FillPath(sb2, tp2);
                }
            }

            // 底部工具按钮
            DrawCtrlBtn(g, btnPlusRect, hoverBtn == 1, 1);
            DrawCtrlBtn(g, btnMinRect, hoverBtn == 2, 2);
            DrawCtrlBtn(g, btnFitRect, hoverBtn == 3, 3);
            DrawCtrlBtn(g, btnCloseRect, hoverBtn == 4, 4);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            // 宽度动画期间布局保持不变，只重绘，避免每帧重复算布局
            if (verticalAnimating) { Invalidate(); return; }
            ComputeTabRects();
            Invalidate();
        }

        private Image GetIconForTab(ShellTabItem t)
        {
            if (t.IconBmp != null) return t.IconBmp;
            try
            {
                Bitmap bmp = null;
                if (t.RefItem != null)
                {
                    Bitmap b = mgr.GetItemBitmap(t.RefItem);
                    if (b != null) bmp = new Bitmap(b);
                }
                if (bmp == null && t.IsWindowAlive)
                {
                    uint pid; ShellWin32.GetWindowThreadProcessId(t.Hwnd, out pid);
                    string exe = "";
                    try { using (Process p = Process.GetProcessById((int)pid)) { exe = p.MainModule.FileName; } } catch { }
                    if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
                    {
                        using (Icon ic = Icon.ExtractAssociatedIcon(exe)) if (ic != null) bmp = ic.ToBitmap();
                    }
                }
                if (bmp == null) bmp = new Bitmap(SystemIcons.Application.ToBitmap());
                t.IconBmp = bmp;
            }
            catch { }
            return t.IconBmp;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;

            int w = this.ClientSize.Width, h = this.ClientSize.Height;
            Rectangle full = new Rectangle(0, 0, w - 1, h - 1);

            // 外框液态玻璃渐变底
            using (GraphicsPath gp = RoundRect(full, Program.S(10)))
            {
                using (LinearGradientBrush bg = new LinearGradientBrush(new Point(0, 0), new Point(0, h), Color.FromArgb(236, 244, 255), Color.FromArgb(218, 231, 248)))
                {
                    g.FillPath(bg, gp);
                }
                using (Pen p = new Pen(Color.FromArgb(170, 194, 226), 1)) g.DrawPath(p, gp);
            }

            ComputeTabRects();

            if (verticalMode)
            {
                PaintVertical(g, w, h);
                return;
            }

            // 左侧分组徽标
            using (GraphicsPath bgp = RoundRect(badgeRect, Program.S(7)))
            using (LinearGradientBrush bb = new LinearGradientBrush(badgeRect.Location, new Point(badgeRect.Right, badgeRect.Bottom), Color.FromArgb(59, 130, 246), Color.FromArgb(37, 99, 235)))
            {
                g.FillPath(bb, bgp);
            }
            using (Font bf = F(10f, FontStyle.Bold))
            {
                string ch = string.IsNullOrEmpty(group.name) ? "标" : group.name.Substring(0, 1);
                TextRenderer.DrawText(g, ch, bf, badgeRect, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            }

            Font nameF = F(9.5f, FontStyle.Bold);
            Font norF = F(9.5f, FontStyle.Regular);

            for (int k = 0; k < tabRects.Count; k++)
            {
                int i = tabMapIndex[k];
                if (i < 0 || i >= tabs.Count) continue;
                Rectangle r = tabRects[k];
                bool active = (i == activeIndex);
                bool hov = (k == hoverIndex); // hoverIndex 记录绘制位置 k

                Color bgC = active ? Color.FromArgb(255, 255, 255) : (hov ? Color.FromArgb(212, 229, 252) : Color.FromArgb(226, 236, 250));
                using (GraphicsPath gp = RoundRect(r, Program.S(8))) using (SolidBrush b = new SolidBrush(bgC)) g.FillPath(b, gp);

                if (active)
                {
                    Rectangle ac = new Rectangle(r.Left + Program.S(10), r.Bottom - Program.S(3), r.Width - Program.S(20), Program.S(3));
                    using (SolidBrush ab = new SolidBrush(Color.FromArgb(59, 130, 246))) g.FillRectangle(ab, ac);
                }

                ShellTabItem tp = tabs[i];
                int isz = Program.S(20);
                int ix = r.Left + Program.S(9), iy = r.Top + (r.Height - isz) / 2;
                Image ic = GetIconForTab(tp);
                if (ic != null) g.DrawImage(ic, ix, iy, isz, isz);

                Rectangle cr = tabCloseRects[k];
                int txtW = Math.Max(8, cr.Left - (ix + isz) - Program.S(9));
                Rectangle txtR = new Rectangle(ix + isz + Program.S(7), r.Top, txtW, r.Height - (active ? Program.S(3) : 0));
                Color tc = active ? Color.FromArgb(15, 23, 42) : (tp.IsWindowAlive ? Color.FromArgb(40, 55, 80) : Color.FromArgb(110, 122, 140));
                TextRenderer.DrawText(g, tp.DisplayName, active ? nameF : norF, txtR, tc, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

                // 活动运行标签在右上角画小绿点
                if (tp.IsWindowAlive)
                {
                    int dx = Math.Min(cr.Left - Program.S(9), ix + isz + txtW + Program.S(3));
                    if (dx > ix + isz) using (SolidBrush gb = new SolidBrush(Color.FromArgb(34, 197, 94))) g.FillEllipse(gb, dx, r.Top + Program.S(8), Program.S(5), Program.S(5));
                }

                // 标签 × 按钮（收回后台隐藏，绝不退出软件）
                if (k == hoverCloseIndex || (active && hov))
                {
                    using (SolidBrush cb = new SolidBrush(k == hoverCloseIndex ? Color.FromArgb(248, 113, 113) : Color.FromArgb(224, 232, 245))) g.FillEllipse(cb, cr.X, cr.Y, cr.Width, cr.Height);
                }
                using (Pen xp = new Pen(k == hoverCloseIndex ? Color.White : Color.FromArgb(110, 124, 146), Math.Max(1.4f, 1.6f * Program.DpiScale)))
                {
                    int pad = Program.S(6);
                    g.DrawLine(xp, cr.Left + pad, cr.Top + pad, cr.Right - pad, cr.Bottom - pad);
                    g.DrawLine(xp, cr.Right - pad, cr.Top + pad, cr.Left + pad, cr.Bottom - pad);
                }
            }
            nameF.Dispose();
            norF.Dispose();

            // 溢出折叠 » 按钮
            if (hasOverflow)
            {
                using (GraphicsPath gp = RoundRect(moreRect, Program.S(8))) using (SolidBrush b = new SolidBrush(Color.FromArgb(212, 227, 248))) g.FillPath(b, gp);
                using (Font mf = F(10f, FontStyle.Bold)) TextRenderer.DrawText(g, "»", mf, moreRect, Color.FromArgb(51, 65, 85), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }

            DrawCtrlBtn(g, btnPlusRect, hoverBtn == 1, 1);
            DrawCtrlBtn(g, btnMinRect, hoverBtn == 2, 2);
            DrawCtrlBtn(g, btnFitRect, hoverBtn == 3, 3);
            DrawCtrlBtn(g, btnCloseRect, hoverBtn == 4, 4);
        }

        private void DrawCtrlBtn(Graphics g, Rectangle r, bool hov, int kind)
        {
            if (hov)
            {
                Color hc = kind == 4 ? Color.FromArgb(248, 113, 113) : Color.FromArgb(190, 213, 246);
                using (GraphicsPath gp = RoundRect(r, Program.S(6))) using (SolidBrush b = new SolidBrush(hc)) g.FillPath(b, gp);
            }
            Color lc = (kind == 4 && hov) ? Color.White : Color.FromArgb(51, 65, 85);
            using (Pen p = new Pen(lc, Math.Max(1.5f, 1.8f * Program.DpiScale)))
            {
                int cx = r.Left + r.Width / 2, cy = r.Top + r.Height / 2, s = Program.S(5);
                if (kind == 1)
                {
                    g.DrawLine(p, cx - s, cy, cx + s, cy);
                    g.DrawLine(p, cx, cy - s, cx, cy + s);
                }
                else if (kind == 2)
                {
                    g.DrawLine(p, cx - s, cy + 1, cx + s, cy + 1);
                }
                else if (kind == 3)
                {
                    // 铺满/居中图标：四角框线
                    int o = 2;
                    g.DrawRectangle(p, cx - s + o, cy - s + o, s * 2 - o * 2, s * 2 - o * 2);
                }
                else
                {
                    g.DrawLine(p, cx - s + 1, cy - s + 1, cx + s - 1, cy + s - 1);
                    g.DrawLine(p, cx + s - 1, cy - s + 1, cx - s + 1, cy + s - 1);
                }
            }
        }

        private static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            GraphicsPath gp = new GraphicsPath();
            if (radius <= 0 || r.Width <= 1 || r.Height <= 1) { gp.AddRectangle(r); return gp; }
            int d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            gp.AddArc(r.X, r.Y, d, d, 180, 90);
            gp.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            gp.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            gp.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            gp.CloseFigure();
            return gp;
        }

        // ---------- 鼠标交互：切换标签、重排、拖出拆分、拖动标签栏、滚轮切换 ----------

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (verticalMode)
            {
                int maxScroll = Math.Max(0, vContentH - tabAreaRect.Height);
                if (maxScroll > 0)
                {
                    vScroll = Math.Max(0, Math.Min(maxScroll, vScroll - e.Delta / 2));
                    ComputeTabRects();
                    Invalidate();
                    return;
                }
            }
            CycleTab(e.Delta > 0 ? -1 : 1);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);

            if (e.Button == MouseButtons.Right)
            {
                for (int k = 0; k < tabRects.Count; k++)
                {
                    if (!VerticalHitAllowed(k, e.Location)) continue;
                    if (tabRects[k].Contains(e.Location))
                    {
                        ShowTabMenu(tabMapIndex[k], PointToScreen(e.Location));
                        return;
                    }
                }
                ShowBarMenu(PointToScreen(e.Location));
                return;
            }

            if (e.Button == MouseButtons.Middle)
            {
                for (int k = 0; k < tabRects.Count; k++)
                {
                    if (!VerticalHitAllowed(k, e.Location)) continue;
                    if (tabRects[k].Contains(e.Location)) { HideTabToBackground(tabs[tabMapIndex[k]]); return; }
                }
                return;
            }

            if (e.Button != MouseButtons.Left) return;
            ComputeTabRects();

            if (btnPlusRect.Contains(e.Location)) { ShowAddFromRunningDialog(); return; }
            if (btnMinRect.Contains(e.Location)) { CollapseGroupToBackground(); return; }
            if (btnCloseRect.Contains(e.Location)) { CollapseGroupToBackground(); return; }
            if (btnFitRect.Contains(e.Location)) { ToggleMaximizedUnified(); return; }
            if (btnPinRect.Width > 0 && btnPinRect.Contains(e.Location)) { SetVerticalPinned(!verticalPinned); return; }
            if (btnCollapseRect.Width > 0 && btnCollapseRect.Contains(e.Location)) { ToggleVerticalCollapsed(); return; }

            if (hasOverflow && moreRect.Contains(e.Location)) { ShowOverflowMenu(PointToScreen(new Point(moreRect.Left, moreRect.Bottom))); return; }

            for (int k = 0; k < tabRects.Count; k++)
            {
                if (!VerticalHitAllowed(k, e.Location)) continue;
                if (k < tabCloseRects.Count && tabCloseRects[k].Contains(e.Location))
                {
                    CloseTabFromBar(tabs[tabMapIndex[k]]);
                    return;
                }
                if (tabRects[k].Contains(e.Location))
                {
                    draggingTab = true;
                    dragMoved = false;
                    dragPosIdx = k;
                    dragItemObj = tabs[tabMapIndex[k]];
                    dragOrigPinned = dragItemObj.Pinned;
                    dragOffsetInTab = verticalMode ? (e.Y - tabRects[k].Top) : (e.X - tabRects[k].Left);
                    downMousePt = e.Location;
                    currentActiveObj = (activeIndex >= 0 && activeIndex < tabs.Count) ? tabs[activeIndex] : null;
                    this.Capture = true; // 按下即捕获鼠标，拖到窗口外也不丢事件
                    return;
                }
            }

            // 点在标签栏空白区域或左侧分组徽标：按住可拖动整组标签栏（加阈值，防止单击抖动被误判为拖动）
            draggingBar = true;
            barDragStarted = false;
            barDragStartPt = e.Location;
            barDragOffset = e.Location;
        }

        private bool barDragStarted = false;
        private Point barDragStartPt;

        // 浏览器式「关闭标签」：标签立即从标签栏消失，记入关闭名单不自动复活；软件默认收进后台继续运行不杀进程
        private void CloseTabFromBar(ShellTabItem tp)
        {
            if (tp == null || !tabs.Contains(tp)) return;
            string key = TabKeyOf(tp);
            if (!string.IsNullOrEmpty(key)) closedTabKeys.Add(key);

            int oldIdx = tabs.IndexOf(tp);
            bool wasActive = (oldIdx == activeIndex);
            IntPtr h = tp.IsWindowAlive ? tp.Hwnd : IntPtr.Zero;
            if (tp.IsWindowAlive && h != IntPtr.Zero)
            {
                // 先标记取消托管防止 WatchTimerTick 干扰，然后把窗口收进屏幕底边外停放（后台继续运行、不占任务栏、零屏幕可见）
                ParkHwndOffscreen(h, oldIdx);
                TabShellManager.UnregisterHwnd(h, this);
            }
            tabs.Remove(tp);
            if (activeIndex >= tabs.Count) activeIndex = tabs.Count - 1;

            if (wasActive) SwitchToNextVisibleOrHide();
            ComputeTabRects();
            Invalidate();
        }

        // 真正退出该软件进程并关闭标签（仅用户右键主动选择时调用）
        private void ExitAppAndCloseTab(ShellTabItem tp)
        {
            if (tp == null || !tabs.Contains(tp)) return;
            string key = TabKeyOf(tp);
            if (!string.IsNullOrEmpty(key)) closedTabKeys.Add(key);
            IntPtr h = tp.IsWindowAlive ? tp.Hwnd : IntPtr.Zero;
            bool wasActive = (tabs.IndexOf(tp) == activeIndex);
            tabs.Remove(tp);
            TabShellManager.UnregisterHwnd(h, this);
            if (activeIndex >= tabs.Count) activeIndex = tabs.Count - 1;

            if (h != IntPtr.Zero && ShellWin32.IsWindow(h))
            {
                try
                {
                    uint pid; ShellWin32.GetWindowThreadProcessId(h, out pid);
                    using (Process p = Process.GetProcessById((int)pid))
                    {
                        // 优先正常请求关闭主窗口，让软件自行保存/退出；共享浏览器宿主只关当前窗口绝不杀浏览器进程
                        if (GroupManager.IsSharedHostName(p.ProcessName) || !p.CloseMainWindow())
                        {
                            ShellWin32.PostMessage(h, 0x0010, IntPtr.Zero, IntPtr.Zero); // WM_CLOSE
                        }
                    }
                }
                catch { }
            }
            if (wasActive) SwitchToNextVisibleOrHide();
            ComputeTabRects();
            Invalidate();
        }

        // 重启该软件以恢复 120 DPI 高清（针对此前被旧版跨进程拉伸已降级的窗口）
        private void RestartTabAppForDpi(ShellTabItem tp)
        {
            if (tp == null || tp.RefItem == null) return;
            ItemDef it = tp.RefItem;
            IntPtr h = tp.IsWindowAlive ? tp.Hwnd : IntPtr.Zero;
            bool wasActive = (tabs.IndexOf(tp) == activeIndex);
            if (h != IntPtr.Zero && ShellWin32.IsWindow(h))
            {
                try
                {
                    uint pid; ShellWin32.GetWindowThreadProcessId(h, out pid);
                    string pn = "";
                    using (Process p = Process.GetProcessById((int)pid)) pn = p.ProcessName;
                    if (GroupManager.IsSharedHostName(pn))
                    {
                        // PWA 窗口直接关闭该窗口（绝不结束 msedge 进程，不影响用户其他浏览器网页）
                        ShellWin32.PostMessage(h, 0x0010, IntPtr.Zero, IntPtr.Zero);
                    }
                    else
                    {
                        using (Process p = Process.GetProcessById((int)pid))
                        {
                            if (!p.CloseMainWindow()) ShellWin32.PostMessage(h, 0x0010, IntPtr.Zero, IntPtr.Zero);
                        }
                    }
                }
                catch { }
            }
            int idx = tabs.IndexOf(tp);
            tp.Hwnd = IntPtr.Zero; tp.Managed = false; tp.IsParkedOffscreen = false; tp.Launching = false;
            closedTabKeys.Remove(it.name);
            // 给窗口关闭留出短暂时间，然后由启动轮询自动合并（同步延时仅一次，后台短线程执行避免卡 UI）
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                System.Threading.Thread.Sleep(1600);
                try { this.BeginInvoke((MethodInvoker)delegate { try { mgr.OpenItem(it, IntPtr.Zero); tp.Launching = true; tp.LaunchTime = DateTime.Now; if (!watchTimer.Enabled) watchTimer.Start(); if (!this.Visible) this.Show(); } catch { } }); } catch { }
            });
        }

        private void ToggleMaximizedUnified()
        {
            unifiedFullWidth = !unifiedFullWidth;
            unifiedOffsetX = 0; unifiedOffsetY = 0;
            useCustomWinRect = false; // 铺满/还原标准容器时清除用户自定义尺寸
            ScheduleSaveContainerState();
            if (activeIndex >= 0 && activeIndex < tabs.Count && tabs[activeIndex].IsWindowAlive)
            {
                LayoutActivePair(tabs[activeIndex], true);
            }
        }

        private void HideTabToBackground(ShellTabItem tp)
        {
            if (tp == null) return;
            if (tp.IsWindowAlive)
            {
                ParkWindowOffscreen(tp); // 移到屏幕外保持活跃渲染与运行状态，下次点开原句柄秒回不黑屏
                tp.Managed = true;
            }
            tp.Launching = false;

            for (int i = 0; i < tabs.Count; i++) if (tabs[i].IsWindowAlive && !tabs[i].IsParkedOffscreen) { ActivateTab(i); return; }
            for (int i = 0; i < tabs.Count; i++) if (tabs[i].IsWindowAlive) { ActivateTab(i); return; }
            this.Hide();
            ComputeTabRects();
            Invalidate();
        }

        // 垂直标签拖拽排序：只与相邻的同状态（固定/普通）标签比较中点，跟随鼠标平滑交换
        private void VerticalDragReorder(Point pt)
        {
            ComputeTabRects();
            if (dragItemObj == null || tabRects.Count != tabMapIndex.Count || tabMapIndex.Count == 0) return;
            int guard = 0;
            while (guard++ < tabs.Count + 2)
            {
                int curSlot = -1;
                for (int k = 0; k < tabMapIndex.Count; k++) if (tabs[tabMapIndex[k]] == dragItemObj) { curSlot = k; break; }
                if (curSlot < 0 || curSlot >= tabRects.Count) break;
                int curReal = tabs.IndexOf(dragItemObj);
                if (curReal < 0) break;
                int curH = tabRects[curSlot].Height;
                int dragTop = pt.Y - dragOffsetInTab;
                int dragBottom = dragTop + curH;
                bool swapped = false;
                if (curSlot > 0)
                {
                    ShellTabItem prev = tabs[tabMapIndex[curSlot - 1]];
                    int prevMid = tabRects[curSlot - 1].Top + tabRects[curSlot - 1].Height / 2;
                    if (prev.Pinned == dragOrigPinned && dragTop < prevMid)
                    {
                        int prevReal = tabMapIndex[curSlot - 1];
                        ShellTabItem tmp = tabs[curReal]; tabs[curReal] = tabs[prevReal]; tabs[prevReal] = tmp;
                        swapped = true;
                    }
                }
                if (!swapped && curSlot < tabRects.Count - 1)
                {
                    ShellTabItem next = tabs[tabMapIndex[curSlot + 1]];
                    int nextMid = tabRects[curSlot + 1].Top + tabRects[curSlot + 1].Height / 2;
                    if (next.Pinned == dragOrigPinned && dragBottom > nextMid)
                    {
                        int nextReal = tabMapIndex[curSlot + 1];
                        ShellTabItem tmp = tabs[curReal]; tabs[curReal] = tabs[nextReal]; tabs[nextReal] = tmp;
                        swapped = true;
                    }
                }
                if (!swapped) break;
                if (currentActiveObj != null) activeIndex = tabs.IndexOf(currentActiveObj);
                ComputeTabRects();
            }
            for (int k = 0; k < tabMapIndex.Count; k++) if (tabs[tabMapIndex[k]] == dragItemObj) { dragPosIdx = k; break; }
        }

        // 未固定的垂直栏：鼠标移入自动展开，移出后延迟自动缩成窄图标栏（Edge 风格）
        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            if (!verticalMode) return;
            if (autoCollapseTimer != null) autoCollapseTimer.Stop();
            if (!verticalPinned && verticalCollapsed)
            {
                verticalCollapsed = false;
                SaveVerticalState();
                // 只改标签栏自身宽度并置于普通层级最前（不激活、不移动软件窗口）：浮在窗口左侧
                ShellWin32.SetWindowPos(this.Handle, IntPtr.Zero, 0, 0, 0, 0, ShellWin32.SWP_NOMOVE | ShellWin32.SWP_NOSIZE | ShellWin32.SWP_NOACTIVATE | ShellWin32.SWP_SHOWWINDOW);
                StartVerticalWidthAnim(true, 185);
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (!verticalMode || verticalPinned || verticalCollapsed || draggingTab || draggingBar) return;
            if (autoCollapseTimer == null)
            {
                autoCollapseTimer = new Timer { Interval = 260 };
                autoCollapseTimer.Tick += delegate
                {
                    autoCollapseTimer.Stop();
                    if (!verticalPinned && !verticalCollapsed && !draggingTab && !draggingBar && !this.Bounds.Contains(Cursor.Position))
                    {
                        verticalCollapsed = true;
                        SaveVerticalState();
                        StartVerticalWidthAnim(false, 155); // 平滑缩回窄图标栏，只改标签栏自身宽度，不移动软件窗口
                    }
                };
            }
            autoCollapseTimer.Stop();
            autoCollapseTimer.Start();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);

            if (draggingTab && dragItemObj != null && tabs.Contains(dragItemObj))
            {
                if (!dragMoved && Math.Abs(e.X - downMousePt.X) + Math.Abs(e.Y - downMousePt.Y) > Program.S(4))
                {
                    dragMoved = true;
                }

                if (dragMoved)
                {
                    // 拖离标签栏（横向栏：纵向 >75px；垂直栏：横向 >75px）才视为「拖出拆分到桌面」，其余区域自由拖拉排序
                    bool outside = verticalMode
                        ? (e.X < -Program.S(75) || e.X > this.Width + Program.S(75))
                        : (e.Y < -Program.S(75) || e.Y > BarH + Program.S(75));
                    if (outside)
                    {
                        this.Cursor = Cursors.SizeAll;
                    }
                    else if (verticalMode)
                    {
                        this.Cursor = Cursors.Default;
                        VerticalDragReorder(e.Location);
                    }
                    else
                    {
                        this.Cursor = Cursors.Default;
                        ComputeTabRects();
                        if (dragItemObj != null && tabRects.Count == tabMapIndex.Count && tabMapIndex.Count > 0)
                        {
                            // 相邻交换算法：只跟紧邻左/右标签比中点，移动多少就交换多少，绝不跨位跳变或弹回
                            int guard = 0;
                            while (guard++ < tabs.Count + 2)
                            {
                                int curSlot = -1;
                                for (int k = 0; k < tabMapIndex.Count; k++) if (tabs[tabMapIndex[k]] == dragItemObj) { curSlot = k; break; }
                                if (curSlot < 0) break;

                                int curReal = tabs.IndexOf(dragItemObj);
                                int curTabW = tabRects[curSlot].Width;
                                int dragLeft = e.X - dragOffsetInTab;
                                int dragRight = dragLeft + curTabW;
                                bool swapped = false;

                                if (curSlot > 0)
                                {
                                    int leftReal = tabMapIndex[curSlot - 1];
                                    int leftMid = tabRects[curSlot - 1].Left + tabRects[curSlot - 1].Width / 2;
                                    if (dragLeft < leftMid)
                                    {
                                        ShellTabItem tmp = tabs[curReal];
                                        tabs[curReal] = tabs[leftReal];
                                        tabs[leftReal] = tmp;
                                        swapped = true;
                                    }
                                }
                                if (!swapped && curSlot < tabRects.Count - 1)
                                {
                                    int rightReal = tabMapIndex[curSlot + 1];
                                    int rightMid = tabRects[curSlot + 1].Left + tabRects[curSlot + 1].Width / 2;
                                    if (dragRight > rightMid)
                                    {
                                        ShellTabItem tmp = tabs[curReal];
                                        tabs[curReal] = tabs[rightReal];
                                        tabs[rightReal] = tmp;
                                        swapped = true;
                                    }
                                }
                                if (!swapped) break;
                                if (currentActiveObj != null) activeIndex = tabs.IndexOf(currentActiveObj);
                                ComputeTabRects();
                            }
                            for (int k = 0; k < tabMapIndex.Count; k++) if (tabs[tabMapIndex[k]] == dragItemObj) { dragPosIdx = k; break; }
                        }
                    }
                    Invalidate();
                }
                return;
            }

            if (draggingBar)
            {
                if (!barDragStarted)
                {
                    if (Math.Abs(e.X - barDragStartPt.X) + Math.Abs(e.Y - barDragStartPt.Y) <= Program.S(5)) return;
                    barDragStarted = true;
                }
                Point screenPt = PointToScreen(e.Location);
                int nx = screenPt.X - barDragOffset.X;
                int ny = screenPt.Y - barDragOffset.Y;
                int dx = nx - this.Left, dy = ny - this.Top;
                if (useCustomWinRect)
                {
                    customWinRect.X += dx; customWinRect.Y += dy;
                }
                else
                {
                    unifiedOffsetX += dx; unifiedOffsetY += dy;
                }
                Rectangle uWinR, uBarR;
                GetUnifiedRects(out uWinR, out uBarR);
                this.SetBounds(uBarR.X, uBarR.Y, uBarR.Width, uBarR.Height);
                // 当前激活软件窗口同步平移保持统一位置与尺寸
                if (activeIndex >= 0 && activeIndex < tabs.Count && tabs[activeIndex].IsWindowAlive)
                {
                    IntPtr h = tabs[activeIndex].Hwnd;
                    if (!ShellWin32.IsIconic(h)) ShellWin32.SafeMoveSize(h, uWinR.X, uWinR.Y, uWinR.Width, uWinR.Height, ShellWin32.SWP_NOZORDER | ShellWin32.SWP_NOACTIVATE);
                }
                return;
            }

            // 悬停高亮
            ComputeTabRects();
            int nhi = -1, nhc = -1, nhb = 0;
            for (int k = 0; k < tabRects.Count; k++)
            {
                if (!VerticalHitAllowed(k, e.Location)) continue;
                if (tabCloseRects[k].Contains(e.Location)) { nhi = k; nhc = k; break; }
                if (tabRects[k].Contains(e.Location)) { nhi = k; break; }
            }
            if (btnPlusRect.Contains(e.Location)) nhb = 1;
            else if (btnMinRect.Contains(e.Location)) nhb = 2;
            else if (btnFitRect.Contains(e.Location)) nhb = 3;
            else if (btnCloseRect.Contains(e.Location)) nhb = 4;
            else if (btnPinRect.Width > 0 && btnPinRect.Contains(e.Location)) nhb = 5;
            else if (btnCollapseRect.Width > 0 && btnCollapseRect.Contains(e.Location)) nhb = 6;

            if (nhi != hoverIndex || nhc != hoverCloseIndex || nhb != hoverBtn)
            {
                hoverIndex = nhi; hoverCloseIndex = nhc; hoverBtn = nhb;
                if (nhi >= 0 && nhi < tabMapIndex.Count)
                {
                    ShellTabItem tp = tabs[tabMapIndex[nhi]];
                    string s = tp.DisplayName + (tp.Pinned ? "（已固定）" : "") + (tp.IsWindowAlive ? "（正在运行）" : "（未启动，点击启动并合并）")
                        + (verticalMode
                            ? "\n单击切换 · 按住上下拖动排序 · 向左拖出拆到桌面 · 右键可固定/取消固定标签"
                            : "\n单击切换 · 按住自由拖动排序 · 向下拖出拆到桌面 · 点 × 关闭标签");
                    tip.SetToolTip(this, s);
                }
                else
                {
                    string s = "";
                    if (nhb == 1) s = "从当前运行的软件窗口添加标签";
                    else if (nhb == 2 || nhb == 4) s = "收起标签栏到后台（软件继续运行，不占系统任务栏）";
                    else if (nhb == 3) s = "最大化当前标签软件 / 还原（系统原生，不影响字体清晰度）";
                    else if (nhb == 5) s = verticalPinned ? "已固定垂直标签栏（点击取消固定，鼠标移开后自动缩成图标栏）" : "固定垂直标签栏（保持展开，不自动缩小）";
                    else if (nhb == 6) s = verticalCollapsed ? "展开垂直标签栏" : "缩小为窄图标栏";
                    tip.SetToolTip(this, s);
                }
                Invalidate();
            }
        }

        private ShellTabItem currentActiveObj = null;
        private ShellTabItem FindCurActiveItemByHwnd(ShellTabItem moved) { return currentActiveObj; }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;

            if (draggingBar) { draggingBar = false; if (barDragStarted) { barDragStarted = false; ScheduleSaveContainerState(); } return; }

            if (draggingTab)
            {
                ShellTabItem clicked = dragItemObj != null ? dragItemObj : ((dragPosIdx >= 0 && dragPosIdx < tabMapIndex.Count) ? tabs[tabMapIndex[dragPosIdx]] : null);
                bool moved = dragMoved;
                Point endPt = e.Location;

                this.Capture = false;
                this.Cursor = Cursors.Default;
                draggingTab = false;
                dragMoved = false;
                dragPosIdx = -1;
                dragItemObj = null;

                if (clicked != null)
                {
                    if (moved)
                    {
                        // 拖离标签栏超过 75px → 拆分到桌面独立显示，且不被当前标签栏自动吸回
                        bool outsideDrop = verticalMode
                            ? (endPt.X < -Program.S(75) || endPt.X > this.Width + Program.S(75))
                            : (endPt.Y < -Program.S(75) || endPt.Y > BarH + Program.S(75));
                        if (outsideDrop)
                        {
                            string ck = TabKeyOf(clicked);
                            if (!string.IsNullOrEmpty(ck)) closedTabKeys.Add(ck);
                            DetachSingleTab(clicked);
                            return;
                        }
                        if (verticalMode)
                        {
                            // 拖入顶部固定区=固定；把已固定标签拖回普通列表=取消固定
                            if (!dragOrigPinned && pinAreaRect.Height > 0 && pinAreaRect.Contains(endPt))
                            {
                                SetPinned(clicked, true);
                            }
                            else if (dragOrigPinned && tabAreaRect.Contains(endPt))
                            {
                                SetPinned(clicked, false);
                            }
                        }
                        // 仅顺序变化，保持原激活标签激活
                        ComputeTabRects();
                        Invalidate();
                    }
                    else
                    {
                        int idx = tabs.IndexOf(clicked);
                        if (idx >= 0) ActivateTab(idx);
                    }
                }
            }
            ComputeTabRects();
            Invalidate();
        }

        // ---------- 右键菜单与对话框 ----------

        private ContextMenuStrip NewMenu()
        {
            return new ContextMenuStrip { Font = F(9f, FontStyle.Regular), BackColor = Color.FromArgb(246, 249, 255), ForeColor = Color.FromArgb(30, 41, 59), ShowImageMargin = false };
        }

        private void ShowOverflowMenu(Point pt)
        {
            ContextMenuStrip m = NewMenu();
            HashSet<int> visible = new HashSet<int>(tabMapIndex);
            for (int i = 0; i < tabs.Count; i++)
            {
                if (!visible.Contains(i) && (tabs[i].IsWindowAlive || tabs[i].Launching))
                {
                    int idx = i;
                    m.Items.Add(tabs[i].DisplayName + (tabs[i].IsWindowAlive ? "（运行中）" : ""), null, delegate { ActivateTab(idx); });
                }
            }
            m.Show(pt);
        }

        private void ShowTabMenu(int index, Point pt)
        {
            if (index < 0 || index >= tabs.Count) return;
            ShellTabItem tp = tabs[index];
            ContextMenuStrip m = NewMenu();
            m.Items.Add("切到此标签（切回原窗口，不新开）", null, delegate { ActivateTab(index); });
            if (verticalMode)
            {
                m.Items.Add(tp.Pinned ? "取消固定标签（放回普通标签列表）" : "固定标签（固定到垂直栏顶部图标区）", null, delegate { SetPinned(tp, !tp.Pinned); });
            }
            m.Items.Add("关闭标签（从标签栏移除，软件收后台继续运行）", null, delegate { CloseTabFromBar(tp); });
            if (tp.IsWindowAlive)
            {
                m.Items.Add("退出此软件并关闭标签（彻底关闭该软件）", null, delegate { ExitAppAndCloseTab(tp); });
                m.Items.Add("拆分到桌面独立显示（移出标签栏，不关闭软件）", null, delegate { DetachSingleTab(tp); });
            }
            if (tp.RefItem != null)
            {
                m.Items.Add("重启此软件以恢复高清字体（关闭并重新打开）", null, delegate { RestartTabAppForDpi(tp); });
            }

            if (tp.RefItem != null)
            {
                string tkTxt = tp.RefItem.track ? "✓ 已开启：隐藏该软件的任务栏图标" : "✗ 已关闭：隐藏该软件的任务栏图标";
                m.Items.Add(tkTxt, null, delegate
                {
                    tp.RefItem.track = !tp.RefItem.track;
                    if (tp.RefItem.track) TabShellManager.EnsureToolWindowStyle(tp.Hwnd);
                    else if (tp.IsWindowAlive)
                    {
                        long ex = ShellWin32.GetWindowLongPtr(tp.Hwnd, ShellWin32.GWL_EXSTYLE).ToInt64();
                        ex = (ex & ~ShellWin32.WS_EX_TOOLWINDOW) | ShellWin32.WS_EX_APPWINDOW;
                        ShellWin32.SetWindowLongPtr(tp.Hwnd, ShellWin32.GWL_EXSTYLE, new IntPtr(ex));
                        ShellWin32.SetWindowPos(tp.Hwnd, IntPtr.Zero, 0, 0, 0, 0, ShellWin32.SWP_NOMOVE | ShellWin32.SWP_NOSIZE | ShellWin32.SWP_NOZORDER | ShellWin32.SWP_NOACTIVATE | ShellWin32.SWP_FRAMECHANGED);
                    }
                    mgr.Save();
                    try { mgr.TickHideWindows(); } catch { }
                });
            }
            m.Show(pt);
        }

        private void ShowBarMenu(Point pt)
        {
            ContextMenuStrip m = NewMenu();
            m.Items.Add(verticalMode ? "切换为顶部横向标签栏" : "切换为左侧垂直标签栏（Edge 风格，可固定/缩小）", null, delegate { SetVerticalMode(!verticalMode); });
            if (verticalMode)
            {
                m.Items.Add(verticalPinned ? "取消固定垂直栏（鼠标移开后自动缩成图标栏）" : "固定垂直栏（保持展开，不自动缩小）", null, delegate { SetVerticalPinned(!verticalPinned); });
                m.Items.Add(verticalCollapsed ? "展开垂直标签栏" : "缩小为窄图标栏", null, delegate { ToggleVerticalCollapsed(); });
            }
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("从当前运行的软件窗口添加标签…", null, delegate { ShowAddFromRunningDialog(); });
            m.Items.Add("显示全部快捷方式标签（找回已关闭的标签）", null, delegate { closedTabKeys.Clear(); EnsureStaticTabsFromGroup(); ComputeTabRects(); Invalidate(); });
            m.Items.Add("把本分组正在运行的软件全部合并进来", null, delegate { MergeGroupRunningIntoTabs(); if (activeIndex < 0) activeIndex = FindFirstRunningTabIndex(); if (activeIndex >= 0) ActivateTab(activeIndex); });
            m.Items.Add("打开分组内全部软件并合并为标签", null, delegate { LaunchAllGroupAppsAsTabs(); });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("收起标签栏到后台（所有软件保留运行）", null, delegate { CollapseGroupToBackground(); });
            m.Items.Add("解散标签栏：所有软件还原为桌面独立窗口", null, delegate { DissolveAllToDesktop(); });
            m.Show(pt);
        }

        private void LaunchAllGroupAppsAsTabs()
        {
            EnsureStaticTabsFromGroup();
            int firstIdx = -1;
            foreach (ShellTabItem t in tabs)
            {
                if (t.RefItem != null && !t.IsWindowAlive && !t.Launching)
                {
                    t.Launching = true;
                    t.LaunchTime = DateTime.Now;
                    try { mgr.OpenItem(t.RefItem, IntPtr.Zero); } catch { }
                    System.Threading.Thread.Sleep(250);
                }
                if (firstIdx < 0) firstIdx = tabs.IndexOf(t);
            }
            if (!watchTimer.Enabled) watchTimer.Start();
            if (!this.Visible) this.Show();
            ComputeTabRects();
            Invalidate();
        }

        // 从正在运行的软件窗口添加标签对话框（固定尺寸，底部按钮下方留足 26px 余量，不会贴边点不到）
        public void ShowAddFromRunningDialog()
        {
            Font fnt = F(9f, FontStyle.Regular);
            Func<int, int> S = delegate(int v) { return Program.S(v); };

            Form d = new Form
            {
                Text = "合并正在运行的软件到「" + group.name + "」标签栏",
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterScreen,
                MaximizeBox = false, MinimizeBox = false,
                ClientSize = new Size(S(700), S(520)),
                Font = fnt,
                BackColor = Color.FromArgb(245, 249, 255)
            };

            Label tipL = new Label
            {
                Left = S(18), Top = S(12), Width = S(664), Height = S(46),
                Text = "勾选要合并进标签栏的软件窗口（直接点击对应标签即可随时切回，软件不会出现在系统任务栏）。\n提示：选好后还可以直接把桌面其他软件的标题栏拖到上方标签栏来合并。"
            };
            d.Controls.Add(tipL);

            ListView lv = new ListView
            {
                Left = S(18), Top = S(64), Width = S(664), Height = S(364),
                View = View.Details, CheckBoxes = true, FullRowSelect = true, GridLines = false,
                LabelEdit = true, HideSelection = false, Font = fnt, BackColor = Color.White
            };
            lv.Columns.Add("标签显示名（可改）", S(165));
            lv.Columns.Add("进程", S(110));
            lv.Columns.Add("当前窗口标题", S(375));
            d.Controls.Add(lv);

            List<TabShellWinInfo> wins = new List<TabShellWinInfo>();
            try { wins = TabShellManager.EnumerateRunningWindows(); } catch { }
            foreach (TabShellWinInfo info in wins)
            {
                ListViewItem row = new ListViewItem(info.SuggestedName);
                row.SubItems.Add(info.ProcessName);
                string extra = TabShellManager.IsManagedHwnd(info.Hwnd) ? "  [已在标签栏中]" : "";
                row.SubItems.Add(info.Title + extra);
                row.Tag = info;
                lv.Items.Add(row);
            }

            Button btnSel = new Button { Text = "全选 / 全不选", Left = S(18), Top = S(448), Width = S(126), Height = S(40), FlatStyle = FlatStyle.Flat, BackColor = Color.White };
            btnSel.Click += delegate
            {
                bool anyUn = false;
                foreach (ListViewItem r in lv.Items) if (!r.Checked) { anyUn = true; break; }
                foreach (ListViewItem r in lv.Items) r.Checked = anyUn;
            };
            d.Controls.Add(btnSel);

            Button btnOk = new Button { Text = "合并为标签", Left = S(434), Top = S(448), Width = S(146), Height = S(40), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(59, 130, 246), ForeColor = Color.White, Font = F(9.5f, FontStyle.Bold) };
            Button btnCancel = new Button { Text = "取消", Left = S(596), Top = S(448), Width = S(86), Height = S(40), DialogResult = DialogResult.Cancel, FlatStyle = FlatStyle.Flat, BackColor = Color.White };
            d.Controls.Add(btnOk); d.Controls.Add(btnCancel);
            d.AcceptButton = btnOk; d.CancelButton = btnCancel;

            if (d.ShowDialog() != DialogResult.OK) return;

            ShellTabItem firstAdded = null;
            foreach (ListViewItem row in lv.CheckedItems)
            {
                TabShellWinInfo info = row.Tag as TabShellWinInfo;
                if (info == null) continue;
                MergeExternalWindowByInfo(info, (row.Text ?? "").Trim(), ref firstAdded);
            }
            ComputeTabRects();
            if (firstAdded != null) ActivateTab(tabs.IndexOf(firstAdded));
            else if (activeIndex >= 0 && activeIndex < tabs.Count) ActivateTab(activeIndex);
            Invalidate();
        }

        private void MergeExternalWindowByInfo(TabShellWinInfo info, string customName, ref ShellTabItem firstAdded)
        {
            if (info == null || info.Hwnd == IntPtr.Zero || !ShellWin32.IsWindow(info.Hwnd)) return;
            if (TabShellManager.IsManagedHwnd(info.Hwnd)) return;

            string nm = customName;
            if (string.IsNullOrEmpty(nm)) nm = info.SuggestedName;
            if (string.IsNullOrEmpty(nm)) nm = info.ProcessName;

            ItemDef matched = null;
            foreach (ItemDef it in group.items)
            {
                if (it.type != "app") continue;
                if (!string.IsNullOrEmpty(info.ExePath) && !string.IsNullOrEmpty(it.path) && string.Equals(it.path, info.ExePath, StringComparison.OrdinalIgnoreCase)) { matched = it; break; }
            }

            // 每个不同窗口独立成标签，若匹配到的 ItemDef 已被另一个窗口的标签占用则新建一项
            bool usedItem = false;
            if (matched != null) foreach (ShellTabItem t in tabs) if (ReferenceEquals(t.RefItem, matched)) { usedItem = true; break; }

            if (matched == null || usedItem)
            {
                ItemDef ni = new ItemDef { type = "app", name = nm, path = info.ExePath, trackExe = info.ProcessName, track = true, cat = "" };
                group.items.Add(ni);
                try { mgr.Save(); } catch { }
                matched = ni;
            }

            ShellTabItem nt = new ShellTabItem { RefItem = matched, Title = nm, Hwnd = info.Hwnd, Managed = true, Pinned = IsPinnedKey(matched != null ? matched.name : nm) };
            tabs.Add(nt);
            TabShellManager.RegisterHwnd(info.Hwnd, this);
            TabShellManager.EnsureToolWindowStyle(info.Hwnd);
            if (firstAdded == null) firstAdded = nt;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            try { if (verticalAnimating || vAnimHiResOn) StopVerticalWidthAnim(false); } catch { }
            try { if (vAnimFrameClock != null) vAnimFrameClock.Stop(); } catch { }
            StopFollowClock();
            try { watchTimer.Stop(); watchTimer.Dispose(); } catch { }
            // 关闭标签栏时绝不 SW_SHOW 拉回软件！用户自己最小化或关闭到托盘的软件保持原状；
            // 只把我们移到屏幕外停放位（-24000）的窗口用 SWP_NOSIZE 平移回桌面可见区，防止找不到窗口。
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            int off = 0;
            ShellWin32.SetWindowLongPtr(this.Handle, ShellWin32.GWLP_HWNDPARENT, IntPtr.Zero);
            foreach (ShellTabItem t in tabs)
            {
                TabShellManager.UnregisterHwnd(t.Hwnd, this);
                if (t.IsWindowAlive)
                {
                    ShellWin32.RECT hr; ShellWin32.GetWindowRect(t.Hwnd, out hr);
                    if (hr.L < -10000)
                    {
                        ShellWin32.SetWindowPos(t.Hwnd, IntPtr.Zero, wa.Left + Program.S(120) + off, wa.Top + Program.S(60) + off, 0, 0, ShellWin32.SWP_NOSIZE | ShellWin32.SWP_NOZORDER | ShellWin32.SWP_NOACTIVATE | ShellWin32.SWP_SHOWWINDOW);
                        ShellWin32.ShowWindow(t.Hwnd, ShellWin32.SW_SHOW);
                        ForceRedrawWindow(t.Hwnd);
                        off += 30;
                    }
                    t.IsParkedOffscreen = false;
                    t.Managed = false;
                }
            }
            foreach (ShellTabItem t in tabs) if (t.IconBmp != null) { t.IconBmp.Dispose(); t.IconBmp = null; }
            base.OnFormClosing(e);
        }
    }
}
