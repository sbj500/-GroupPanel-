using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Accessibility;

namespace GroupPanelApp
{
    // 通过 MSAA (oleacc) 读取任务栏每个按钮的名字与精确屏幕坐标，实现：
    // 鼠标悬停分组图标自动弹出、鼠标移出延时收起、定位在对应分组图标正上方
    public class TaskbarWatcher
    {
        private GroupManager mgr;

        [DllImport("oleacc.dll")] private static extern int AccessibleObjectFromWindow(IntPtr hwnd, uint dwId, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IAccessible acc);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string cls, string name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string name);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT pt);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X; public int Y; }

        private class TbBtn
        {
            public string Name;
            public Rectangle Rect;
        }

        private List<TbBtn> buttons = new List<TbBtn>();
        private DateTime lastMsaaFetch = DateTime.MinValue;

        private string hoverGroupName = null;
        private DateTime hoverStart = DateTime.MinValue;
        private DateTime leaveStart = DateTime.MinValue;

        // 用户在任务栏点击/外部点击关闭弹窗后，暂时抑制悬停自动重弹，直到鼠标离开任务栏（与原生菜单一致）
        private bool hoverBlockedUntilLeaveTb = false;
        private string suppressedGroup = null;
        private bool lastTickInTaskbar = false;
        private int tickN = 0;

        private MethodInfo mName;
        private MethodInfo mLoc;
        private IntPtr cachedTl = IntPtr.Zero;
        private IAccessible cachedAcc = null;
        private readonly Guid IID_IAccessible = new Guid("618736E0-3C3D-11CF-810C-00AA00389B71");

        public TaskbarWatcher(GroupManager mgr)
        {
            this.mgr = mgr;
            mName = typeof(IAccessible).GetMethod("get_accName", new Type[] { typeof(object) });
            mLoc = typeof(IAccessible).GetMethod("accLocation");
        }

        public static Rectangle GetTaskbarRect()
        {
            IntPtr tray = FindWindow("Shell_TrayWnd", null);
            if (tray != IntPtr.Zero)
            {
                Win32.RECT r;
                if (Win32.GetWindowRect(tray, out r)) return new Rectangle(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
            }
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Rectangle b = Screen.PrimaryScreen.Bounds;
            return new Rectangle(b.Left, wa.Bottom, b.Width, Math.Max(20, b.Bottom - wa.Bottom));
        }

        private static IntPtr GetTaskListHwnd()
        {
            IntPtr tray = FindWindow("Shell_TrayWnd", null);
            if (tray == IntPtr.Zero) return IntPtr.Zero;
            IntPtr rb = FindWindowEx(tray, IntPtr.Zero, "ReBarWindow32", null);
            IntPtr sw = rb != IntPtr.Zero ? FindWindowEx(rb, IntPtr.Zero, "MSTaskSwWClass", null) : IntPtr.Zero;
            if (sw == IntPtr.Zero) sw = FindWindowEx(tray, IntPtr.Zero, "MSTaskSwWClass", null);
            IntPtr tl = sw != IntPtr.Zero ? FindWindowEx(sw, IntPtr.Zero, "MSTaskListWClass", null) : IntPtr.Zero;
            if (tl == IntPtr.Zero) tl = FindWindowEx(tray, IntPtr.Zero, "MSTaskListWClass", null);
            return tl;
        }

        private void RefreshButtons(bool force)
        {
            if (!force && (DateTime.Now - lastMsaaFetch).TotalMilliseconds < 200) return;
            lastMsaaFetch = DateTime.Now;

            IntPtr tl = GetTaskListHwnd();
            if (tl == IntPtr.Zero) { buttons.Clear(); return; }

            try
            {
                if (cachedAcc == null || tl != cachedTl)
                {
                    Guid iid = IID_IAccessible;
                    IAccessible acc = null;
                    int hr = AccessibleObjectFromWindow(tl, 0xFFFFFFFC, ref iid, out acc);
                    if (hr != 0 || acc == null) { cachedAcc = null; return; }
                    cachedAcc = acc;
                    cachedTl = tl;
                }

                IAccessible root = cachedAcc;
                int count = (int)typeof(IAccessible).GetMethod("get_accChildCount").Invoke(root, null);
                List<TbBtn> next = new List<TbBtn>();
                HashSet<string> seen = new HashSet<string>();

                for (int i = 1; i <= count; i++)
                {
                    try
                    {
                        string name = mName.Invoke(root, new object[] { (object)i }) as string;
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        object[] la = new object[] { 0, 0, 0, 0, (object)i };
                        mLoc.Invoke(root, la);
                        int l = Convert.ToInt32(la[0]), t = Convert.ToInt32(la[1]), w = Convert.ToInt32(la[2]), h = Convert.ToInt32(la[3]);
                        if (w < 20 || h < 10) continue;
                        string key = l.ToString() + "_" + t.ToString() + "_" + w.ToString();
                        if (seen.Contains(key)) continue;
                        seen.Add(key);
                        next.Add(new TbBtn { Name = name.Trim(), Rect = new Rectangle(l, t, w, h) });
                    }
                    catch { }
                }
                buttons = next;
            }
            catch
            {
                // COM 引用失效（如 explorer 重启），下次重连
                cachedAcc = null;
                cachedTl = IntPtr.Zero;
            }
        }

        public static bool MatchGroupButtonName(string btnName, string groupName)
        {
            if (string.IsNullOrEmpty(btnName) || string.IsNullOrEmpty(groupName)) return false;
            string s = btnName.Trim();
            string g = groupName.Trim();
            if (string.Equals(s, g, StringComparison.OrdinalIgnoreCase)) return true;
            if (s.StartsWith(g + " - ", StringComparison.OrdinalIgnoreCase)) return true;
            if (s.StartsWith(g + ".exe", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public GroupDef MatchGroupForButtonText(string btnName)
        {
            if (string.IsNullOrEmpty(btnName)) return null;
            List<GroupDef> sorted = new List<GroupDef>(mgr.Groups);
            sorted.Sort(delegate(GroupDef a, GroupDef b) { return b.name.Length.CompareTo(a.name.Length); });
            foreach (GroupDef g in sorted)
            {
                if (MatchGroupButtonName(btnName, g.name)) return g;
            }
            return null;
        }

        public Rectangle FindGroupButtonRect(string groupName)
        {
            RefreshButtons(false);
            Rectangle r = Rectangle.Empty;
            foreach (TbBtn b in buttons)
            {
                if (MatchGroupButtonName(b.Name, groupName))
                {
                    if (r.IsEmpty || b.Rect.Left < r.Left) r = b.Rect;
                }
            }
            return r;
        }

        public GroupDef FindGroupAtPoint(int px, int py)
        {
            RefreshButtons(false);
            Rectangle tb = GetTaskbarRect();
            if (py < tb.Y - 8 || py > tb.Bottom + 6) return null;
            foreach (TbBtn b in buttons)
            {
                if (px >= b.Rect.Left && px <= b.Rect.Right)
                {
                    return MatchGroupForButtonText(b.Name);
                }
            }
            return null;
        }

        public void SuppressUntilLeaveTaskbar()
        {
            hoverBlockedUntilLeaveTb = true;
            suppressedGroup = null;
            leaveStart = DateTime.MinValue;
            hoverStart = DateTime.MinValue;
            hoverGroupName = null;
        }

        public void SuppressCurrentHover(string groupName)
        {
            suppressedGroup = groupName;
            leaveStart = DateTime.MinValue;
            hoverStart = DateTime.MinValue;
            hoverGroupName = null;
        }

        private bool IsPointInsideOwnMenu(Point pt)
        {
            try
            {
                foreach (ContextMenuStrip m in Program.openMenus)
                {
                    if (m == null || m.IsDisposed || !m.Visible || !m.IsHandleCreated) continue;
                    Win32.RECT r;
                    if (Win32.GetWindowRect(m.Handle, out r))
                    {
                        if (pt.X >= r.Left - 4 && pt.X <= r.Right + 4 && pt.Y >= r.Top - 4 && pt.Y <= r.Bottom + 4) return true;
                    }
                }
            }
            catch { }
            return false;
        }

        public void Tick()
        {
            try
            {
                POINT cp;
                if (!GetCursorPos(out cp)) return;
                Point pt = new Point(cp.X, cp.Y);
                Rectangle tb = GetTaskbarRect();
                bool inTb = pt.X >= tb.X && pt.X <= tb.Right && pt.Y >= tb.Y - 4 && pt.Y <= tb.Bottom + 6;

                if (!inTb)
                {
                    hoverBlockedUntilLeaveTb = false;
                    suppressedGroup = null;
                }

                // 只有鼠标在任务栏上、弹窗可见或首次尚无按钮缓存时才刷新任务栏按钮的 MSAA 数据；
                // 鼠标在其它位置（如操作垂直标签栏）时跳过昂贵的跨进程 MSAA 查询，避免抢占 UI 线程造成鼠标迟滞
                bool popupShowing = Program.popup != null && !Program.popup.IsDisposed && Program.popup.Visible;
                bool justEnteredTb = inTb && !lastTickInTaskbar;
                lastTickInTaskbar = inTb;
                tickN++;
                // 弹窗打开时按钮缓存改为 ~300ms 刷新一次（原每 100ms 调一次 MSAA 遍历，弹窗悬停时鼠标发涩）；
                // 尚无按钮缓存时也只每 5 个 tick 重试一次，避免任务栏枚举失败时空转
                bool popupNeedRefresh = popupShowing && (tickN % 3 == 0);
                bool emptyRetry = buttons.Count == 0 && (tickN % 5 == 0);
                if (inTb || justEnteredTb || popupNeedRefresh || emptyRetry) RefreshButtons(justEnteredTb);
                if (popupShowing && (tickN % 2 == 0)) SuppressSystemPopupsNearPopup();

                GroupDef hoverG = null;
                Rectangle hoverR = Rectangle.Empty;
                if (inTb && Program.HoverEnabled && !hoverBlockedUntilLeaveTb)
                {
                    foreach (TbBtn b in buttons)
                    {
                        if (cp.X >= b.Rect.Left && cp.X <= b.Rect.Right && cp.Y >= b.Rect.Top - 4 && cp.Y <= b.Rect.Bottom + 4)
                        {
                            GroupDef g = MatchGroupForButtonText(b.Name);
                            if (g != null && (suppressedGroup == null || !string.Equals(g.name, suppressedGroup, StringComparison.OrdinalIgnoreCase)))
                            {
                                hoverG = g; hoverR = b.Rect;
                            }
                            break;
                        }
                    }
                }

                // 若鼠标重新移到另一个未被抑制的分组按钮上，取消之前的整栏抑制
                if (inTb && !hoverBlockedUntilLeaveTb && hoverG != null && suppressedGroup != null && !string.Equals(hoverG.name, suppressedGroup, StringComparison.OrdinalIgnoreCase))
                {
                    suppressedGroup = null;
                }

                DateTime now = DateTime.Now;

                // 1) 悬停弹出
                if (hoverG != null && Program.popup != null)
                {
                    leaveStart = DateTime.MinValue;
                    string key = hoverG.name + "@" + hoverR.X.ToString();
                    if (hoverGroupName != key)
                    {
                        hoverGroupName = key;
                        hoverStart = now;
                    }
                    else if ((now - hoverStart).TotalMilliseconds >= 80)
                    {
                        Program.ShowGroupAboveButton(hoverG, hoverR, true);
                        hoverStart = now; // ShowAboveRect 对已显示的同组悬停有快速返回，不会重复 Rebuild
                    }
                }
                else
                {
                    hoverGroupName = null;
                }

                // 2) 悬停弹出的自动收起（仅对 ShownByHover 的弹窗生效；手动点开的不自动关）
                if (Program.popup != null && Program.popup.Visible && Program.popup.ShownByHover && Program.HoverEnabled)
                {
                    if (Program.AnyModalDialogOpen() || Program.popup.IsSuspended || ((GetAsyncKeyState(0x01) & 0x8000) != 0))
                    {
                        leaveStart = DateTime.MinValue;
                        return;
                    }

                    Win32.RECT pr;
                    Win32.GetWindowRect(Program.popup.Handle, out pr);
                    bool insidePopup = cp.X >= pr.Left - 12 && cp.X <= pr.Right + 12 && cp.Y >= pr.Top - 10 && cp.Y <= pr.Bottom + 14;

                    // 对应分组在任务栏上的按钮区域（横向对齐弹窗的分组图标；同时允许按钮上方到弹窗底部的连接走廊）
                    Rectangle curBtn = FindGroupButtonRect(Program.popup.CurrentGroupName);
                    if (curBtn.IsEmpty) curBtn = Program.popup.CurrentButtonRect;
                    bool insideBtnOrBridge = false;
                    if (!curBtn.IsEmpty)
                    {
                        int bx1 = curBtn.Left - 6, bx2 = curBtn.Right + 6;
                        int byTop = Math.Min(curBtn.Top - 6, pr.Bottom);
                        int byBot = tb.Bottom + 4;
                        if (cp.X >= bx1 && cp.X <= bx2 && cp.Y >= byTop && cp.Y <= byBot) insideBtnOrBridge = true;
                    }

                    bool insideMenu = IsPointInsideOwnMenu(pt);
                    if (insidePopup || insideBtnOrBridge || insideMenu)
                    {
                        leaveStart = DateTime.MinValue;
                    }
                    else
                    {
                        if (leaveStart == DateTime.MinValue) leaveStart = now;
                        else if ((now - leaveStart).TotalMilliseconds >= 600)
                        {
                            leaveStart = DateTime.MinValue;
                            Program.popup.Hide();
                        }
                    }
                }
            }
            catch { }
        }

        // 当液态玻璃分组弹窗打开时，把出现在弹窗附近的系统缩略图预览框与小 Tooltip 隐藏掉，避免遮挡大菜单
        // 只作用于弹窗周边区域，绝不影响其他软件的正常提示与缩略图
        private void SuppressSystemPopupsNearPopup()
        {
            try
            {
                if (Program.popup == null || Program.popup.IsDisposed || !Program.popup.Visible) return;
                Win32.RECT pr;
                if (!Win32.GetWindowRect(Program.popup.Handle, out pr)) return;

                Rectangle zone = new Rectangle(pr.Left - 150, pr.Top - 40, (pr.Right - pr.Left) + 300, (pr.Bottom - pr.Top) + 260);
                List<IntPtr> toHide = new List<IntPtr>();

                EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
                {
                    if (hWnd == Program.popup.Handle) return true;
                    if (!Win32.IsWindowVisible(hWnd)) return true;
                    System.Text.StringBuilder sb = new System.Text.StringBuilder(64);
                    GetClassName(hWnd, sb, 64);
                    string cls = sb.ToString();
                    if (cls == "ThumbnailDeviceHelperWnd" || cls == "TaskListThumbnailWnd" || cls == "tooltips_class32")
                    {
                        Win32.RECT r;
                        if (Win32.GetWindowRect(hWnd, out r))
                        {
                            Rectangle wr = new Rectangle(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
                            if (wr.Width > 0 && wr.Height > 0 && zone.IntersectsWith(wr)) toHide.Add(hWnd);
                        }
                    }
                    return true;
                }, IntPtr.Zero);

                foreach (IntPtr h in toHide)
                {
                    try { ShowWindow(h, 0); } catch { } // SW_HIDE，不销毁窗口，关闭弹窗后系统恢复正常
                }
            }
            catch { }
        }
    }
}
