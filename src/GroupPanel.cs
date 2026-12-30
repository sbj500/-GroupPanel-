using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using Accessibility;
using System.Windows.Forms;

[assembly: AssemblyVersion("2.1.9.0")]
[assembly: AssemblyFileVersion("2.1.9.0")]
[assembly: AssemblyInformationalVersion("2.1.9")]

namespace GroupPanelApp
{
    public class ItemDef
    {
        public string name { get; set; }
        public string type { get; set; } // app / url
        public string path { get; set; } // .lnk / .exe 路径
        public string args { get; set; }
        public string url { get; set; }
        public string icon { get; set; }
        public string trackExe { get; set; } // 用于匹配进程名的 exe 基名
        public bool track { get; set; }      // 是否隐藏该软件窗口的任务栏图标
        public string cat { get; set; }      // 二级分类名（空字符串 = 未分类）
        public string appId { get; set; }    // PWA / 网页应用 app-id（用于按窗口 AppUserModelID 精准识别，兼容 Yandex 等 Chromium 浏览器）
        public ItemDef() { type = "app"; path = ""; args = ""; url = ""; name = ""; icon = ""; trackExe = ""; track = true; cat = ""; appId = ""; }
    }

    public class GroupDef
    {
        public string name { get; set; }
        public string color { get; set; }
        public List<ItemDef> items { get; set; }
        public List<string> cats { get; set; }          // 二级分类名称列表（顺序即显示顺序）
        public List<string> collapsedCats { get; set; } // 当前处于折叠状态的二级分类名
        public GroupDef() { name = "分组"; color = "#4F7CFF"; items = new List<ItemDef>(); cats = new List<string>(); collapsedCats = new List<string>(); }
    }

    static class Win32
    {
        public const int GWL_EXSTYLE = -20;
        public const long WS_EX_TOOLWINDOW = 0x80L;
        public const long WS_EX_APPWINDOW = 0x40000L;
        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_NOZORDER = 0x0004;
        public const uint SWP_NOACTIVATE = 0x0010;
        public const uint SWP_FRAMECHANGED = 0x0020;
        public const int SW_RESTORE = 9;
        public const int SW_SHOW = 5;
        public const int WM_COPYDATA = 0x004A;
        public const int WM_HOTKEY = 0x0312;
        public const uint GW_OWNER = 4;
        public const int MOD_CONTROL = 0x0002;
        public const int MOD_ALT = 0x0001;
        public const int MOD_NOREPEAT = 0x4000;

        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc enumProc, IntPtr lParam);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")] public static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")] public static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
        [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string lpClassName, string lpWindowName);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr SendMessage(IntPtr hWnd, int Msg, IntPtr wParam, ref COPYDATASTRUCT lParam);
        [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr hWnd, int id, int fsModifiers, int vk);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        [DllImport("shell32.dll")] public static extern IntPtr SHAppBarMessage(uint dwMessage, ref APPBARDATA pData);
        [StructLayout(LayoutKind.Sequential)]
        public struct APPBARDATA { public int cbSize; public IntPtr hWnd; public uint uCallbackMessage; public uint uEdge; public RECT rc; }

        [DllImport("user32.dll")] public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);
        [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr LoadLibrary(string lpFileName);
        public delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        public struct COPYDATASTRUCT
        {
            public IntPtr dwData;
            public int cbData;
            public IntPtr lpData;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbSizeFileInfo, uint uFlags);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct SHFILEINFO
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
        }
        public const uint SHGFI_ICON = 0x100;
        public const uint SHGFI_LARGEICON = 0x0;

        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr hIcon);
        [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);
        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] public static extern uint GetDpiForSystem();
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT lpPoint);
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vKey);
        [DllImport("user32.dll")] public static extern bool ReleaseCapture();
        [DllImport("winmm.dll")] public static extern uint timeBeginPeriod(uint uMilliseconds);
        [DllImport("winmm.dll")] public static extern uint timeEndPeriod(uint uMilliseconds);
        [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT pt);
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr hwnd, int gaFlags);
        [DllImport("shell32.dll")] public static extern void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);
        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X; public int Y; }
    }

    static class NativeHelper
    {
        public static string GetTitle(IntPtr hWnd)
        {
            StringBuilder sb = new StringBuilder(512);
            Win32.GetWindowText(hWnd, sb, sb.Capacity);
            return sb.ToString().Trim();
        }

        public static string GetWindowTextSafe(IntPtr h)
        {
            try { StringBuilder sb = new StringBuilder(512); Win32.GetWindowText(h, sb, sb.Capacity); return sb.ToString(); } catch { return ""; }
        }
        public static string GetClassNameSafe(IntPtr hWnd)
        {
            StringBuilder sb = new StringBuilder(128);
            Win32.GetClassName(hWnd, sb, sb.Capacity);
            return sb.ToString();
        }

        public static List<IntPtr> GetAllTopWindows()
        {
            List<IntPtr> list = new List<IntPtr>();
            Win32.EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
            {
                list.Add(hWnd);
                return true;
            }, IntPtr.Zero);
            return list;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int SHCreateItemFromParsingName(string pszPath, IntPtr pbc, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object ppv);

        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);
        [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr ExtractIconEx(string lpszFile, int nIconIndex, IntPtr[] phiconLarge, IntPtr[] phiconSmall, uint nIcons);

        [StructLayout(LayoutKind.Sequential)] public struct SIZE { public int cx, cy; public SIZE(int x, int y) { cx = x; cy = y; } }
        [StructLayout(LayoutKind.Sequential)] private struct ICONINFO { public bool fIcon; public int xHotspot, yHotspot; public IntPtr hbmMask, hbmColor; }

        [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItemImageFactory
        {
            [PreserveSig] int GetImage(SIZE size, uint flags, out IntPtr phbm);
        }

        // 高清图标提取：优先通过 IShellItemImageFactory 请求 96x96 超采样位图，避免 32x32 拉伸模糊
        public static Bitmap GetHighResBitmap(string path, int requestSize)
        {
            if (string.IsNullOrEmpty(path)) return null;
            // .ico 文件直接按大尺寸实例化，避免系统渲染成 32x32
            try
            {
                if (path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
                {
                    using (Icon ic = new Icon(path, requestSize, requestSize))
                        return ic.ToBitmap();
                }
            }
            catch { }

            // 1) IShellItemImageFactory（支持 exe/lnk/网站快捷方式/url，可拿到高清大图）
            try
            {
                Guid iid = new Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b");
                object o;
                int hr = SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out o);
                if (hr == 0 && o != null)
                {
                    IShellItemImageFactory f = (IShellItemImageFactory)o;
                    IntPtr hbm;
                    // flags=0 (SIIGBF_RESIZETOFIT) 强制渲染到指定高清尺寸
                    hr = f.GetImage(new SIZE(requestSize, requestSize), 0, out hbm);
                    if (hr == 0 && hbm != IntPtr.Zero)
                    {
                        try
                        {
                            using (Bitmap raw = Image.FromHbitmap(hbm))
                            {
                                Bitmap copy = new Bitmap(raw.Width, raw.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                                using (Graphics g = Graphics.FromImage(copy)) g.DrawImageUnscaled(raw, 0, 0);
                                return copy;
                            }
                        }
                        finally { DeleteObject(hbm); }
                    }
                    Marshal.ReleaseComObject(o);
                }
            }
            catch { }

            // 2) 回退：原有 SHGetFileInfo 大图标
            try
            {
                if (File.Exists(path))
                {
                    Icon ic = GetIcon(path);
                    if (ic != null) return ic.ToBitmap();
                }
            }
            catch { }
            return null;
        }

        public static Icon GetIcon(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    Win32.SHFILEINFO shfi = new Win32.SHFILEINFO();
                    Win32.SHGetFileInfo(path, 0, ref shfi, (uint)Marshal.SizeOf(typeof(Win32.SHFILEINFO)), Win32.SHGFI_ICON | Win32.SHGFI_LARGEICON);
                    if (shfi.hIcon != IntPtr.Zero)
                    {
                        Icon ic = (Icon)Icon.FromHandle(shfi.hIcon).Clone();
                        Win32.DestroyIcon(shfi.hIcon);
                        return ic;
                    }
                }
            }
            catch { }
            return SystemIcons.Application;
        }

        public static void WriteIconFile(string text, string hexColor, string outPath)
        {
            try
            {
                int size = 64;
                string s = string.IsNullOrEmpty(text) ? "组" : text.Substring(0, 1);
                using (Bitmap bmp = new Bitmap(size, size))
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    Color c = Color.FromArgb(79, 124, 255);
                    try { c = ColorTranslator.FromHtml(string.IsNullOrEmpty(hexColor) ? "#4F7CFF" : hexColor); } catch { }
                    using (SolidBrush b = new SolidBrush(c))
                    using (GraphicsPath gp = RoundedRect(new Rectangle(2, 2, size - 4, size - 4), 14))
                        g.FillPath(b, gp);
                    using (Font f = new Font("Microsoft YaHei", size * 0.52f, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (SolidBrush wb = new SolidBrush(Color.White))
                    {
                        SizeF sf = g.MeasureString(s, f);
                        g.DrawString(s, f, wb, (size - sf.Width) / 2f, (size - sf.Height) / 2f - 1);
                    }
                    MemoryStream ms = new MemoryStream();
                    bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                    byte[] png = ms.ToArray();
                    using (FileStream fs = new FileStream(outPath, FileMode.Create))
                    using (BinaryWriter bw = new BinaryWriter(fs))
                    {
                        bw.Write((short)0); bw.Write((short)1); bw.Write((short)1);
                        bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0);
                        bw.Write((short)32); bw.Write((short)32);
                        bw.Write(png.Length); bw.Write(22);
                        bw.Write(png);
                    }
                }
            }
            catch { }
        }

        public static GraphicsPath RoundedRect(Rectangle r, int radius)
        {
            GraphicsPath gp = new GraphicsPath();
            int d = radius * 2;
            gp.AddArc(r.X, r.Y, d, d, 180, 90);
            gp.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            gp.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            gp.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            gp.CloseFigure();
            return gp;
        }

        public static string ResolveShortcutTarget(string lnkPath, out string args, out string iconLocation)
        {
            args = ""; iconLocation = "";
            try
            {
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                object shell = Activator.CreateInstance(t);
                object sc = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
                string target = Convert.ToString(sc.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, sc, null));
                object a = sc.GetType().InvokeMember("Arguments", BindingFlags.GetProperty, null, sc, null);
                args = a == null ? "" : a.ToString();
                object ic = sc.GetType().InvokeMember("IconLocation", BindingFlags.GetProperty, null, sc, null);
                if (ic != null) iconLocation = ic.ToString();
                return target ?? "";
            }
            catch { return ""; }
        }

        // ===== 窗口 AppUserModelID 读取（用于识别 Chromium 系 PWA / 网页应用窗口：Edge / Chrome / Yandex 等） =====
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct PROPERTYKEY { public Guid fmtid; public uint pid; }

        // 手工布局 PROPVARIANT（64 位 24 字节 / 32 位 16 字节），只读取字符串型 AUMID，避免 COM Variant 自动封送不兼容
        [StructLayout(LayoutKind.Sequential)]
        private struct PROPVARIANT
        {
            public ushort vt; public ushort r1; public ushort r2; public ushort r3;
            public IntPtr p; public IntPtr p2;
        }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint cProps);
            [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
            [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
            [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT pv);
            [PreserveSig] int Commit();
        }

        [DllImport("shell32.dll", PreserveSig = true)]
        private static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore propertyStore);
        [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PROPVARIANT pv);

        private static readonly Guid IID_IPropertyStore = new Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
        private static readonly Guid FMTID_AppUserModel = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
        private static Dictionary<IntPtr, KeyValuePair<DateTime, string>> _aumidCache = new Dictionary<IntPtr, KeyValuePair<DateTime, string>>();

        public static string GetWindowAppUserModelIdRaw(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return "";
            IPropertyStore ps = null;
            try
            {
                Guid iid = IID_IPropertyStore;
                int hr = SHGetPropertyStoreForWindow(hwnd, ref iid, out ps);
                if (hr != 0 || ps == null) return "";
                PROPERTYKEY key = new PROPERTYKEY();
                key.fmtid = FMTID_AppUserModel;
                key.pid = 5; // PKEY_AppUserModel_ID
                PROPVARIANT pv;
                hr = ps.GetValue(ref key, out pv);
                if (hr != 0) return "";
                try
                {
                    if (pv.vt == 31 && pv.p != IntPtr.Zero) return Marshal.PtrToStringUni(pv.p) ?? ""; // VT_LPWSTR
                    if (pv.vt == 8 && pv.p != IntPtr.Zero) return Marshal.PtrToStringBSTR(pv.p) ?? "";  // VT_BSTR
                    return "";
                }
                finally { try { PropVariantClear(ref pv); } catch { } }
            }
            catch { return ""; }
            finally { try { if (ps != null) Marshal.ReleaseComObject(ps); } catch { } }
        }

        public static string GetWindowAppUserModelId(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return "";
            DateTime now = DateTime.Now;
            KeyValuePair<DateTime, string> kv;
            if (_aumidCache.TryGetValue(hwnd, out kv) && (now - kv.Key).TotalMilliseconds < 15000) return kv.Value;
            string id = GetWindowAppUserModelIdRaw(hwnd);
            if (_aumidCache.Count > 800) _aumidCache.Clear();
            _aumidCache[hwnd] = new KeyValuePair<DateTime, string>(now, id);
            return id;
        }

        // 从快捷方式参数中提取 --app-id=xxx（Yandex / Edge / Chrome 安装的网页应用均使用该参数）
        public static string ExtractAppId(string args)
        {
            if (string.IsNullOrEmpty(args)) return "";
            Match m = Regex.Match(args, "(?:^|\\s)--app-id(?:=|\\s+)(?:\"([^\"]+)\"|'([^']+)'|([^\\s\"']+))", RegexOptions.IgnoreCase);
            if (!m.Success) return "";
            for (int i = 1; i < m.Groups.Count; i++)
            {
                if (m.Groups[i].Success && !string.IsNullOrEmpty(m.Groups[i].Value)) return m.Groups[i].Value.Trim();
            }
            return "";
        }

        // Chromium 系网页应用窗口的 AUMID 通常形如 Chrome._crx_<appid> / MicrosoftEdge._crx_<appid> / browser._crx_<appid>
        public static bool IsChromiumWebAppAumid(IntPtr hwnd)
        {
            string aum = GetWindowAppUserModelId(hwnd);
            if (string.IsNullOrEmpty(aum)) return false;
            return aum.IndexOf("_crx_", StringComparison.OrdinalIgnoreCase) >= 0
                || aum.IndexOf("_app_", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static bool TryResolveUrlFromFile(string path, out string url)
        {
            url = null;
            try
            {
                if (path.EndsWith(".url", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (string line in File.ReadAllLines(path))
                    {
                        if (line.StartsWith("URL=", StringComparison.OrdinalIgnoreCase)) { url = line.Substring(4).Trim(); return true; }
                    }
                }
            }
            catch { }
            return false;
        }

        public static ItemDef BuildItemFromFile(string file)
        {
            ItemDef it = new ItemDef();
            it.name = Path.GetFileNameWithoutExtension(file);
            string ext = Path.GetExtension(file).ToLowerInvariant();
            string url;
            if (TryResolveUrlFromFile(file, out url))
            {
                it.type = "url"; it.url = url; it.track = false;
                string dir = Path.GetDirectoryName(file);
                string ico = Path.Combine(dir, it.name + ".ico");
                if (File.Exists(ico)) it.icon = ico;
                return it;
            }
            if (ext == ".lnk")
            {
                string args, iconLoc;
                string target = ResolveShortcutTarget(file, out args, out iconLoc);
                string icoPath = "";
                if (!string.IsNullOrEmpty(iconLoc))
                {
                    string raw = iconLoc.Split(',')[0].Trim().Trim('"');
                    if (File.Exists(raw)) icoPath = raw;
                }
                if (string.IsNullOrEmpty(icoPath) && !string.IsNullOrEmpty(target) && File.Exists(target)) icoPath = target;
                if (string.IsNullOrEmpty(icoPath)) icoPath = file;
                it.icon = icoPath;

                // 浏览器网页快捷方式 / PWA：保留原 .lnk 启动方式，默认不隐藏窗口（避免误隐藏其他浏览器窗口）
                string all = (target ?? "") + " " + (args ?? "");
                bool isBrowser = false;
                string tname = "";
                if (!string.IsNullOrEmpty(target)) tname = Path.GetFileNameWithoutExtension(target).ToLowerInvariant();
                if (tname.Contains("edge") || tname.Contains("chrome") || tname.Contains("firefox") || tname.Contains("browser") || tname.Contains("msedge_proxy"))
                    isBrowser = true;

                // PWA / 网页应用（Chrome / Edge / Yandex 等）：快捷方式带 --app-id=xxx，必须保留为独立应用窗口，不能转成普通网址
                string appId = NativeHelper.ExtractAppId(args ?? "");
                if (!string.IsNullOrEmpty(appId))
                {
                    it.type = "app";
                    it.path = file;
                    it.args = "";
                    it.trackExe = string.IsNullOrEmpty(target) ? "" : Path.GetFileNameWithoutExtension(target);
                    it.track = true;
                    it.appId = appId;
                    return it;
                }

                bool isProxyLauncher = tname == "msedge_proxy" || tname == "chrome_proxy" || tname == "browser_proxy" || tname == "yandexbrowser_proxy";
                System.Text.RegularExpressions.Match m = System.Text.RegularExpressions.Regex.Match(all, @"https?://[^\s\""'<>]+");
                if (m.Success && !isProxyLauncher)
                {
                    // 普通网页快捷方式直接走默认浏览器 URL
                    it.type = "url"; it.url = m.Groups[0].Value; it.track = false;
                    return it;
                }

                it.type = "app";
                it.path = file; // 保留原快捷方式启动，图标/参数/单实例唤醒都走原 .lnk
                it.args = "";
                it.trackExe = string.IsNullOrEmpty(target) ? "" : Path.GetFileNameWithoutExtension(target);
                it.track = true;
                return it;
            }
            it.type = "app";
            it.path = file;
            it.args = "";
            it.trackExe = Path.GetFileNameWithoutExtension(file);
            it.track = true;
            return it;
        }

        // 自绘「选择快捷方式」窗口：完全绕开系统 OpenFileDialog（避免 Listary 对话框钩子与 GoogleDrive/IDM 等外壳扩展卡顿）
        public static List<string> PickShortcuts(Form owner, string title, bool multi)
        {
            List<string> result = new List<string>();
            using (Form d = new Form())
            {
                d.Text = title;
                d.ClientSize = new Size(700, 575);
                d.FormBorderStyle = FormBorderStyle.FixedDialog;
                d.MaximizeBox = false; d.MinimizeBox = false;
                d.ShowInTaskbar = true; // 万一被别的软件遮挡或切走，任务栏里也能找到它
                d.BackColor = Color.FromArgb(30, 32, 39);
                d.ForeColor = Color.White;
                d.Font = new Font("Microsoft YaHei", 9.5f);

                Label lLoc = new Label { Text = "常用位置:", Left = 16, Top = 18, Width = 72, Height = 24, ForeColor = Color.FromArgb(210, 215, 225) };
                ComboBox cbLoc = new ComboBox { Left = 92, Top = 14, Width = 240, DropDownStyle = ComboBoxStyle.DropDownList };
                TextBox tbFolder = new TextBox { Left = 340, Top = 15, Width = 245, BackColor = Color.FromArgb(44, 47, 57), ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle };
                Button btnGo = new Button { Text = "打开目录", Left = 592, Top = 13, Width = 88, Height = 28, FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(63, 66, 78), ForeColor = Color.White };
                btnGo.FlatAppearance.BorderSize = 0;

                List<KeyValuePair<string, string>> locs = new List<KeyValuePair<string, string>>();
                string[] candDirs = new string[] {
                    @"D:\类桌面\类桌面放置",
                    Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
                    Environment.GetFolderPath(Environment.SpecialFolder.StartMenu) + @"\Programs",
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu) + @"\Programs",
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) + @"\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar"
                };
                string[] candNames = new string[] { "类桌面放置 (D:\\类桌面\\类桌面放置)", "桌面", "公共桌面", "开始菜单（当前用户）", "开始菜单（所有用户）", "任务栏已固定的快捷方式" };
                for (int i = 0; i < candDirs.Length; i++)
                {
                    string p = Environment.ExpandEnvironmentVariables(candDirs[i]);
                    if (Directory.Exists(p)) { locs.Add(new KeyValuePair<string, string>(candNames[i], p)); cbLoc.Items.Add(candNames[i]); }
                }
                if (cbLoc.Items.Count > 0) cbLoc.SelectedIndex = 0;

                Label lSearch = new Label { Text = "搜索筛选:", Left = 16, Top = 54, Width = 72, Height = 24, ForeColor = Color.FromArgb(210, 215, 225) };
                TextBox tbSearch = new TextBox { Left = 92, Top = 51, Width = 488, BackColor = Color.FromArgb(44, 47, 57), ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle };
                Label lCnt = new Label { Text = "0 项", Left = 590, Top = 54, Width = 90, Height = 24, ForeColor = Color.FromArgb(160, 168, 190) };

                ListView lv = new ListView
                {
                    Left = 16, Top = 86, Width = 664, Height = 372,
                    View = View.Details, CheckBoxes = true, FullRowSelect = true,
                    MultiSelect = true, HideSelection = false, AllowDrop = true,
                    BackColor = Color.FromArgb(24, 26, 32), ForeColor = Color.FromArgb(235, 238, 245),
                    BorderStyle = BorderStyle.FixedSingle
                };
                lv.Columns.Add("快捷方式名称", 210);
                lv.Columns.Add("所在位置 / 完整路径", 434);
                ImageList il = new ImageList { ImageSize = new Size(24, 24), ColorDepth = ColorDepth.Depth32Bit };
                lv.SmallImageList = il;
                lv.OwnerDraw = false;

                List<string[]> allEntries = new List<string[]>();
                Action<string> refreshList = null;
                Action<string> loadDir = delegate(string dir)
                {
                    allEntries.Clear();
                    il.Images.Clear();
                    tbFolder.Text = dir;
                    if (!Directory.Exists(dir)) { lCnt.Text = "目录不存在"; lv.Items.Clear(); return; }
                    try
                    {
                        List<string> files = new List<string>();
                        files.AddRange(Directory.GetFiles(dir, "*.lnk"));
                        files.AddRange(Directory.GetFiles(dir, "*.exe"));
                        files.AddRange(Directory.GetFiles(dir, "*.url"));
                        try
                        {
                            foreach (string sub in Directory.GetDirectories(dir))
                            {
                                try {
                                    files.AddRange(Directory.GetFiles(sub, "*.lnk"));
                                    files.AddRange(Directory.GetFiles(sub, "*.exe"));
                                    files.AddRange(Directory.GetFiles(sub, "*.url"));
                                } catch { }
                            }
                        } catch { }
                        files.Sort(StringComparer.OrdinalIgnoreCase);
                        foreach (string f in files)
                        {
                            allEntries.Add(new string[] { Path.GetFileNameWithoutExtension(f), f });
                        }
                    }
                    catch { }
                    lCnt.Text = allEntries.Count + " 项";
                    refreshList("");

                    tbSearch.Focus();
                };

                refreshList = delegate(string filter)
                {
                    lv.BeginUpdate();
                    lv.Items.Clear();
                    int keepImg = il.Images.Count;
                    foreach (string[] e in allEntries)
                    {
                        if (filter.Length > 0 && e[0].IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 && e[1].IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                        ListViewItem lvi = new ListViewItem(e[0]);
                        lvi.SubItems.Add(e[1]);
                        lvi.Tag = e[1];
                        try {
                            using (Icon ic = NativeHelper.GetSmallIconForFile(e[1])) {
                                int idx = il.Images.Count;
                                il.Images.Add(ic.ToBitmap());
                                lvi.ImageIndex = idx;
                            }
                        } catch { }
                        lv.Items.Add(lvi);
                    }
                    lv.EndUpdate();
                    lCnt.Text = "显示 " + lv.Items.Count + " 项";
                };

                cbLoc.SelectedIndexChanged += delegate {
                    int idx = cbLoc.SelectedIndex;
                    if (idx >= 0 && idx < locs.Count) loadDir(locs[idx].Value);
                };
                btnGo.Click += delegate { loadDir(tbFolder.Text.Trim()); };
                tbFolder.KeyDown += delegate(object s, KeyEventArgs e) { if (e.KeyCode == Keys.Enter) { loadDir(tbFolder.Text.Trim()); e.SuppressKeyPress = true; } };
                tbSearch.TextChanged += delegate { refreshList(tbSearch.Text.Trim()); };

                // 底部：手动粘贴路径 + 添加所选/取消按钮（留足底部空间，不贴窗口下沿）
                Label lPath = new Label { Text = "直接输入或粘贴路径:", Left = 16, Top = 472, Width = 138, Height = 26, ForeColor = Color.FromArgb(200, 206, 220) };
                TextBox tbManual = new TextBox { Left = 156, Top = 470, Width = 382, BackColor = Color.FromArgb(44, 47, 57), ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle };
                Button btnAddPath = new Button { Text = "选这个文件", Left = 544, Top = 468, Width = 136, Height = 30, FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(63, 66, 78), ForeColor = Color.White };
                btnAddPath.FlatAppearance.BorderSize = 0;

                Button btnOk = new Button { Text = multi ? "添加所选快捷方式" : "确定", Left = 392, Top = 516, Width = 180, Height = 36, FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(59, 130, 246), ForeColor = Color.White };
                Button btnCancel = new Button { Text = "取消", Left = 584, Top = 516, Width = 96, Height = 36, DialogResult = DialogResult.Cancel, FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(63, 66, 78), ForeColor = Color.White };
                Label lTip = new Label { Text = "提示：勾选左侧方框或选中整行后点「添加」均可", Left = 16, Top = 524, Width = 370, Height = 26, ForeColor = Color.FromArgb(150, 156, 175), Font = new Font("Microsoft YaHei", 8.5f) };
                btnOk.FlatAppearance.BorderSize = 0; btnCancel.FlatAppearance.BorderSize = 0;

                d.Controls.Add(lLoc); d.Controls.Add(cbLoc); d.Controls.Add(tbFolder); d.Controls.Add(btnGo);
                d.Controls.Add(lSearch); d.Controls.Add(tbSearch); d.Controls.Add(lCnt);
                d.Controls.Add(lv);
                d.Controls.Add(lPath); d.Controls.Add(tbManual); d.Controls.Add(btnAddPath);
                d.Controls.Add(btnOk); d.Controls.Add(btnCancel); d.Controls.Add(lTip);
                d.AcceptButton = btnOk; d.CancelButton = btnCancel;

                lv.DoubleClick += delegate {
                    if (lv.SelectedItems.Count > 0)
                    {
                        foreach (ListViewItem lvi in lv.SelectedItems) result.Add((string)lvi.Tag);
                        d.DialogResult = DialogResult.OK; d.Close();
                    }
                };
                lv.ItemCheck += delegate { /* checkboxes state read on OK */ };
                btnOk.Click += delegate {
                    foreach (ListViewItem lvi in lv.Items) if (lvi.Checked) result.Add((string)lvi.Tag);
                    if (result.Count == 0 && lv.SelectedItems.Count > 0) foreach (ListViewItem lvi in lv.SelectedItems) result.Add((string)lvi.Tag);
                    if (result.Count == 0) return;
                    d.DialogResult = DialogResult.OK; d.Close();
                };
                Action addManual = delegate {
                    string p = tbManual.Text.Trim().Trim('"');
                    if (p.Length == 0) return;
                    if (Directory.Exists(p)) { loadDir(p); tbManual.Text = ""; return; }
                    if (File.Exists(p)) { result.Add(p); d.DialogResult = DialogResult.OK; d.Close(); }
                    else { lCnt.Text = "找不到该文件/目录"; }
                };
                btnAddPath.Click += delegate { addManual(); };
                tbManual.KeyDown += delegate(object s, KeyEventArgs e) { if (e.KeyCode == Keys.Enter) { addManual(); e.SuppressKeyPress = true; e.Handled = true; } };

                lv.DragEnter += delegate(object s, DragEventArgs e) { if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy; };
                lv.DragDrop += delegate(object s, DragEventArgs e) {
                    string[] fs = e.Data.GetData(DataFormats.FileDrop) as string[];
                    if (fs != null) { result.AddRange(fs); d.DialogResult = DialogResult.OK; d.Close(); }
                };

                if (locs.Count > 0) loadDir(locs[0].Value);

                Program.ScaleFormForDpi(d);
                d.StartPosition = FormStartPosition.Manual;
                Rectangle wa = Screen.PrimaryScreen.WorkingArea;
                Win32.APPBARDATA abd = new Win32.APPBARDATA();
                abd.cbSize = Marshal.SizeOf(typeof(Win32.APPBARDATA));
                if (Win32.SHAppBarMessage(5, ref abd) != IntPtr.Zero && abd.uEdge == 3)
                    wa.Height = Math.Min(wa.Height, abd.rc.Top - wa.Top);
                d.Location = new Point(wa.Left + Math.Max(10, (wa.Width - d.Width) / 2), wa.Top + Math.Max(10, (wa.Height - d.Height) / 2));
                d.TopMost = true;

                PopupForm host = owner as PopupForm ?? (owner != null ? owner.FindForm() as PopupForm : null);
                bool held = false;
                if (host != null && host.Visible) { host.BeginHold(); held = true; }
                DialogResult dr;
                try { dr = owner != null ? d.ShowDialog(owner) : d.ShowDialog(); }
                finally { if (held) host.EndHold(); }
                return dr == DialogResult.OK ? result : new List<string>();
            }
        }

        public static void PlaceWindowInScreen(IntPtr hWnd, int width, int height)
        {
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Rectangle scr = Screen.PrimaryScreen.Bounds;
            // 工作区若被自动隐藏任务栏报成全屏，则用 ABM_GETTASKBARPOS 修正底部
            Win32.APPBARDATA abd = new Win32.APPBARDATA();
            abd.cbSize = Marshal.SizeOf(typeof(Win32.APPBARDATA));
            if (Win32.SHAppBarMessage(5, ref abd) != IntPtr.Zero)
            {
                if (abd.uEdge == 3) wa.Height = Math.Min(wa.Height, abd.rc.Top - wa.Top);
            }
            int w = Math.Min(width, wa.Width - 20);
            int h = Math.Min(height, wa.Height - 20);
            int x = wa.Left + Math.Max(10, (wa.Width - w) / 2);
            int y = wa.Top + Math.Max(10, (wa.Height - h) / 2);
            Win32.SetWindowPos(hWnd, IntPtr.Zero, x, y, w, h, Win32.SWP_NOZORDER | Win32.SWP_FRAMECHANGED);
        }

        public static Icon GetSmallIconForFile(string path)
        {
            Win32.SHFILEINFO sh = new Win32.SHFILEINFO();
            IntPtr r = Win32.SHGetFileInfo(path, 0, ref sh, (uint)Marshal.SizeOf(typeof(Win32.SHFILEINFO)), Win32.SHGFI_ICON | 1);
            if (sh.hIcon == IntPtr.Zero) return SystemIcons.Application;
            try { return (Icon)Icon.FromHandle(sh.hIcon).Clone(); }
            finally { Win32.DestroyIcon(sh.hIcon); }
        }

        // 统一居中显示模态窗口，绝不超出屏幕可视区域
        public static DialogResult ShowFormDialog(Form owner, Form d)
        {
            Program.ScaleFormForDpi(d);
            d.StartPosition = FormStartPosition.Manual;
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Win32.APPBARDATA abd = new Win32.APPBARDATA();
            abd.cbSize = Marshal.SizeOf(typeof(Win32.APPBARDATA));
            if (Win32.SHAppBarMessage(5, ref abd) != IntPtr.Zero && abd.uEdge == 3)
                wa.Height = Math.Min(wa.Height, abd.rc.Top - wa.Top);
            int x = wa.Left + Math.Max(10, (wa.Width - d.Width) / 2);
            int y = wa.Top + Math.Max(10, (wa.Height - d.Height) / 2);
            d.Location = new Point(x, y);
            d.TopMost = true;
            PopupForm host = owner as PopupForm ?? (owner != null ? owner.FindForm() as PopupForm : null);
            bool held = false;
            if (host != null && host.Visible) { host.BeginHold(); held = true; }
            try
            {
                return owner != null ? d.ShowDialog(owner) : d.ShowDialog();
            }
            finally
            {
                if (held) host.EndHold();
            }
        }

        public static void ForceForeground(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero) return;
            IntPtr fg = Win32.GetForegroundWindow();
            uint fgPid;
            uint fgTid = Win32.GetWindowThreadProcessId(fg, out fgPid);
            uint curTid = Win32.GetCurrentThreadId();
            bool attached = false;
            if (fgTid != 0 && fgTid != curTid) attached = Win32.AttachThreadInput(curTid, fgTid, true);
            if (Win32.IsIconic(hWnd)) Win32.ShowWindow(hWnd, Win32.SW_RESTORE);
            else Win32.ShowWindow(hWnd, Win32.SW_SHOW);
            Win32.BringWindowToTop(hWnd);
            Win32.SetForegroundWindow(hWnd);
            if (attached) Win32.AttachThreadInput(curTid, fgTid, false);
        }
    }

    public class GroupManager
    {
        public List<GroupDef> Groups = new List<GroupDef>();
        public HashSet<int> ExtraTrackedPids = new HashSet<int>();
        private Dictionary<IntPtr, long> originalStyles = new Dictionary<IntPtr, long>();
        public bool HideEnabled = true;
        private string configPath;
        public string BaseDir;

        public GroupManager(string baseDir)
        {
            BaseDir = baseDir;
            configPath = Path.Combine(BaseDir, "groups.json");
            Load();
        }

        public void Load()
        {
            try
            {
                if (File.Exists(configPath))
                {
                    string json = File.ReadAllText(configPath, Encoding.UTF8);
                    JavaScriptSerializer ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                    List<GroupDef> list = ser.Deserialize<List<GroupDef>>(json);
                    if (list != null)
                    {
                        // 兼容旧配置：补全 trackExe / icon 及二级分类字段
                        foreach (GroupDef g in list)
                        {
                            if (g.cats == null) g.cats = new List<string>();
                            if (g.collapsedCats == null) g.collapsedCats = new List<string>();
                            if (g.items == null) g.items = new List<ItemDef>();
                            foreach (ItemDef it in g.items)
                            {
                                if (it.cat == null) it.cat = "";
                                if (string.IsNullOrEmpty(it.trackExe) && it.type == "app")
                                {
                                    string rp = it.path;
                                    string ra, ric;
                                    if (rp.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(rp))
                                    {
                                        string target = NativeHelper.ResolveShortcutTarget(rp, out ra, out ric);
                                        if (!string.IsNullOrEmpty(target)) it.trackExe = Path.GetFileNameWithoutExtension(target);
                                    }
                                    if (string.IsNullOrEmpty(it.trackExe) && !string.IsNullOrEmpty(it.path))
                                        it.trackExe = Path.GetFileNameWithoutExtension(it.path);
                                }
                                // 旧配置兼容：自动补全网页应用 app-id（Chrome / Edge / Yandex 的 --app-id=xxx）
                                if (string.IsNullOrEmpty(it.appId) && it.type == "app" && !string.IsNullOrEmpty(it.path) && it.path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                                {
                                    try
                                    {
                                        string ra2, ric2;
                                        NativeHelper.ResolveShortcutTarget(it.path, out ra2, out ric2);
                                        it.appId = NativeHelper.ExtractAppId(ra2);
                                    }
                                    catch { }
                                }
                            }
                        }
                        Groups = list; return;
                    }
                }
            }
            catch { }
            Groups = CreateDefaults();
            Save();
        }

        public void Save()
        {
            try
            {
                JavaScriptSerializer ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                File.WriteAllText(configPath, ser.Serialize(Groups), Encoding.UTF8);
            }
            catch { }
        }

        public GroupDef FindGroup(string name)
        {
            foreach (GroupDef g in Groups) if (string.Equals(g.name, name, StringComparison.OrdinalIgnoreCase)) return g;
            return null;
        }

        private List<GroupDef> CreateDefaults()
        {
            List<GroupDef> list = new List<GroupDef>();
            GroupDef forum = new GroupDef { name = "论坛", color = "#F59E0B" };
            list.Add(forum);
            return list;
        }

        private string FindFirstFile(params string[] paths)
        {
            foreach (string p in paths) if (!string.IsNullOrEmpty(p) && File.Exists(p)) return p;
            return "";
        }

        private HashSet<string> GetTrackNamesForItem(ItemDef it)
        {
            HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(it.trackExe)) names.Add(it.trackExe);
            if (names.Count == 0 && !string.IsNullOrEmpty(it.path))
            {
                string ext = Path.GetExtension(it.path).ToLowerInvariant();
                if (ext == ".lnk")
                {
                    string a, ic;
                    string t = NativeHelper.ResolveShortcutTarget(it.path, out a, out ic);
                    if (!string.IsNullOrEmpty(t)) names.Add(Path.GetFileNameWithoutExtension(t));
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
        private Dictionary<string, List<uint>> _procByName = new Dictionary<string, List<uint>>(StringComparer.OrdinalIgnoreCase);
        private Dictionary<uint, uint> _parentMap = new Dictionary<uint, uint>();
        private DateTime _procSnapTime = DateTime.MinValue;

        private void RefreshProcSnapshot(bool force)
        {
            if (!force && (DateTime.Now - _procSnapTime).TotalMilliseconds < 1000) return;
            _procByName = new Dictionary<string, List<uint>>(StringComparer.OrdinalIgnoreCase);
            _parentMap = new Dictionary<uint, uint>();

            // 只建一次 Toolhelp 快照，同时拿进程名与父进程 PID（无需 Process.GetProcesses 主模块权限）
            IntPtr snap = CreateToolhelp32Snapshot(2, 0);
            if (snap != IntPtr.Zero && snap.ToInt64() != -1)
            {
                try
                {
                    PROCESSENTRY32 pe = new PROCESSENTRY32();
                    pe.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32));
                    if (Process32First(snap, ref pe))
                    {
                        do
                        {
                            string nm = Path.GetFileNameWithoutExtension(pe.szExeFile ?? "");
                            List<uint> l;
                            if (!_procByName.TryGetValue(nm, out l)) { l = new List<uint>(); _procByName[nm] = l; }
                            l.Add(pe.th32ProcessID);
                            if (pe.th32ParentProcessID != 0) _parentMap[pe.th32ProcessID] = pe.th32ParentProcessID;
                        } while (Process32Next(snap, ref pe));
                    }
                }
                finally { CloseHandle(snap); }
            }
            _procSnapTime = DateTime.Now;
        }

        private List<uint> GetPidsByName(string name)
        {
            List<uint> l;
            if (_procByName.TryGetValue(name, out l)) return l;
            return new List<uint>();
        }

        public static bool IsSharedHostName(string nm)
        {
            if (string.IsNullOrEmpty(nm)) return false;
            string u = nm.ToLowerInvariant();
            string[] shared = { "msedge", "msedge_proxy", "chrome", "chrome_proxy", "firefox", "360chrome", "360se", "qqbrowser", "sogouexplorer", "browser", "browser_proxy", "yandexbrowser", "yandexbrowser_proxy", "explorer" };
            foreach (string s in shared) if (u == s) return true;
            return false;
        }

        public static bool TitleMatchesItem(ItemDef it, string title)
        {
            if (it == null || string.IsNullOrEmpty(it.name) || string.IsNullOrEmpty(title)) return false;
            string t = title.Trim();
            string n = it.name.Trim();
            if (n.Length == 0 || t.Length == 0) return false;
            if (string.Equals(t, n, StringComparison.OrdinalIgnoreCase)) return true;
            if (t.StartsWith(n + " - ", StringComparison.OrdinalIgnoreCase)) return true;
            if (t.EndsWith(" - " + n, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public bool IsItemRunning(ItemDef it)
        {
            // 标签栏托管的存活窗口（含 SW_HIDE 的后台标签）优先视为运行中，避免切到后台后面板显示未运行
            try { if (TabShellManager.GetAliveManagedWindows(it).Count > 0) return true; } catch { }
            RefreshProcSnapshot(false);
            foreach (string nm in GetTrackNamesForItem(it))
            {
                if (!IsSharedHostName(nm) && GetPidsByName(nm).Count > 0) return true;
            }
            return FindItemWindows(it).Count > 0;
        }

        // 无地址栏判定缓存（UIA 查 Chromium 地址栏 AutomationId=view_1012，缓存 2 秒防频繁遍历）
        private Dictionary<IntPtr, KeyValuePair<DateTime, bool>> omniboxCache = new Dictionary<IntPtr, KeyValuePair<DateTime, bool>>();

        public static bool HasBrowserOmnibox(IntPtr h)
        {
            try
            {
                System.Windows.Automation.AutomationElement el = System.Windows.Automation.AutomationElement.FromHandle(h);
                if (el == null) return true;
                var c1 = new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.AutomationIdProperty, "view_1012");
                if (el.FindFirst(System.Windows.Automation.TreeScope.Descendants, c1) != null) return true;
                // 部分定制 Chromium 外壳的地址栏 Name 固定含「地址栏」或「Address and search」
                var c2 = new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.ControlTypeProperty, System.Windows.Automation.ControlType.Edit);
                var edits = el.FindAll(System.Windows.Automation.TreeScope.Descendants, c2);
                for (int i = 0; i < edits.Count; i++)
                {
                    string nm = edits[i].Current.Name ?? "";
                    if (nm.Contains("地址栏") || nm.IndexOf("Address and search", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                }
                return false;
            }
            catch { return true; } // 查询异常时保守视为普通窗口，绝不误隐藏
        }

        // 读取分组项对应的网页应用 app-id（优先用已保存的 appId；老配置则从 .lnk 快捷方式参数中自动补解析）
        private static Dictionary<string, KeyValuePair<DateTime, string>> _appIdCache = new Dictionary<string, KeyValuePair<DateTime, string>>(StringComparer.OrdinalIgnoreCase);
        public static string GetItemAppId(ItemDef it)
        {
            if (it == null) return "";
            if (!string.IsNullOrEmpty(it.appId)) return it.appId;
            if (string.IsNullOrEmpty(it.path)) return "";
            if (!it.path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return "";
            DateTime mtime = DateTime.MinValue;
            try { mtime = File.GetLastWriteTimeUtc(it.path); } catch { }
            KeyValuePair<DateTime, string> kv;
            if (_appIdCache.TryGetValue(it.path, out kv) && kv.Key == mtime) return kv.Value;
            string id = "";
            try
            {
                string a, ic;
                NativeHelper.ResolveShortcutTarget(it.path, out a, out ic);
                id = NativeHelper.ExtractAppId(a);
            }
            catch { }
            if (_appIdCache.Count > 500) _appIdCache.Clear();
            _appIdCache[it.path] = new KeyValuePair<DateTime, string>(mtime, id);
            return id;
        }

        // 窗口 AppUserModelID 是否包含该项的 app-id（Chromium 网页应用窗口 AUMID 形如 browser._crx_<appid> 等）
        public static bool WindowMatchesItemAppId(ItemDef it, IntPtr h)
        {
            try
            {
                string appId = GetItemAppId(it);
                if (string.IsNullOrEmpty(appId) || h == IntPtr.Zero) return false;
                string aum = NativeHelper.GetWindowAppUserModelId(h);
                if (string.IsNullOrEmpty(aum)) return false;
                return aum.IndexOf(appId, StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        public bool IsNoOmniboxPwaWindow(IntPtr h)
        {
            DateTime now = DateTime.Now;
            if (omniboxCache.ContainsKey(h) && (now - omniboxCache[h].Key).TotalSeconds < 600.0) return omniboxCache[h].Value;
            // Chromium 网页应用窗口可直接用 AppUserModelID 判定（_crx_），无需跨进程 UIA 遍历，避免 Yandex / Win11 上 UIA 慢或异常导致卡顿
            if (NativeHelper.IsChromiumWebAppAumid(h))
            {
                omniboxCache[h] = new KeyValuePair<DateTime, bool>(now, true);
                return true;
            }
            bool hasOmni = HasBrowserOmnibox(h);
            omniboxCache[h] = new KeyValuePair<DateTime, bool>(now, !hasOmni);
            return !hasOmni;
        }

        // PWA 窗口标题匹配（已确认窗口无地址栏的前提下放宽：报错页标题如 NodeSeek Network Error 也能匹配 NodeSeek）
        public static bool TitleMatchesPwaWindow(ItemDef it, string title)
        {
            if (it == null || string.IsNullOrEmpty(it.name) || string.IsNullOrEmpty(title)) return false;
            string t = title.Trim();
            string n = it.name.Trim();
            if (n.Length < 1 || t.Length == 0) return false;
            if (n.Length == 1) return string.Equals(t, n, StringComparison.OrdinalIgnoreCase); // 单字符名称（如 X）只做精确匹配防误配
            if (string.Equals(t, n, StringComparison.OrdinalIgnoreCase)) return true;
            if (t.StartsWith(n, StringComparison.OrdinalIgnoreCase)) return true;
            if (t.EndsWith(" - " + n, StringComparison.OrdinalIgnoreCase)) return true;
            // Yandex 等网页应用窗口标题常把站点名放中间（如「Входящие — Яндекс Почта」），已确认是独立应用窗口时可包含匹配
            if (t.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        // 核心：普通软件按进程匹配窗口；共享浏览器（msedge 等）只匹配「无地址栏的 PWA/应用独立窗口」且标题匹配项名——普通浏览器窗口有地址栏，100% 不会被误藏
        public List<IntPtr> FindItemWindows(ItemDef it)
        {
            List<IntPtr> result = new List<IntPtr>();
            if (it == null) return result;
            RefreshProcSnapshot(false);
            HashSet<string> names = GetTrackNamesForItem(it);
            HashSet<uint> pidsNormal = new HashSet<uint>();
            HashSet<uint> pidsShared = new HashSet<uint>();
            foreach (string nm in names)
            {
                bool shared = IsSharedHostName(nm);
                foreach (uint id in GetPidsByName(nm))
                {
                    if (shared) pidsShared.Add(id); else pidsNormal.Add(id);
                }
            }
            if (pidsNormal.Count == 0 && pidsShared.Count == 0) return MergeManagedTabWindows(it, result);

            foreach (IntPtr h in NativeHelper.GetAllTopWindows())
            {
                uint pid;
                Win32.GetWindowThreadProcessId(h, out pid);
                bool inNormal = pidsNormal.Contains(pid);
                bool inShared = pidsShared.Contains(pid);
                if (!inNormal && !inShared) continue;
                if (!IsUsableWindow(h)) continue;
                if (inShared)
                {
                    // 优先用窗口 AppUserModelID 精准匹配网页应用 app-id：不依赖标题，也不触发 UIA 地址栏探测（兼容 Yandex / Edge / Chrome / Win11）
                    bool byApp = WindowMatchesItemAppId(it, h);
                    if (!byApp)
                    {
                        // 已被标签栏托管的窗口一定是已确认过的 PWA 窗口，跳过缓慢的跨进程 UIA 地址栏探测
                        if (!TabShellManager.IsManagedHwnd(h) && !IsNoOmniboxPwaWindow(h)) continue;
                        if (!TitleMatchesPwaWindow(it, NativeHelper.GetWindowTextSafe(h))) continue;
                    }
                }
                result.Add(h);
            }
            return MergeManagedTabWindows(it, result);
        }

        // 把标签栏托管的后台隐藏窗口并入结果（去重），保证切到后台的软件仍能被面板识别与切回
        private List<IntPtr> MergeManagedTabWindows(ItemDef it, List<IntPtr> result)
        {
            try
            {
                foreach (IntPtr h in TabShellManager.GetAliveManagedWindows(it))
                {
                    if (!result.Contains(h)) result.Add(h);
                }
            }
            catch { }
            return result;
        }
        private bool IsUsableWindow(IntPtr h)
        {
            if (h == IntPtr.Zero || !Win32.IsWindow(h)) return false;
            if (!Win32.IsWindowVisible(h)) return false;
            bool iconic = Win32.IsIconic(h);
            if (!iconic && Win32.GetWindow(h, Win32.GW_OWNER) != IntPtr.Zero) return false;
            string cls = NativeHelper.GetClassNameSafe(h);
            string cl = cls.ToLowerInvariant();
            if (cl.Contains("corewindow") || cl == "applicationframewindow" || cl.Contains("ime") || cl == "tooltips_class32") return false;
            if (iconic) return true;
            Win32.RECT r; Win32.GetWindowRect(h, out r);
            int w = r.Right - r.Left, ht = r.Bottom - r.Top;
            return w >= 120 && ht >= 60;
        }
        public List<IntPtr> FindHiddenMainWindows(ItemDef it)
        {
            List<IntPtr> result = new List<IntPtr>();
            RefreshProcSnapshot(false);
            HashSet<uint> pids = new HashSet<uint>();
            HashSet<uint> sharedPids = new HashSet<uint>();
            foreach (string nm in GetTrackNamesForItem(it))
            {
                bool sh = IsSharedHostName(nm);
                foreach (uint id in GetPidsByName(nm)) { pids.Add(id); if (sh) sharedPids.Add(id); }
            }
            if (pids.Count == 0) return result;
            foreach (IntPtr h in NativeHelper.GetAllTopWindows())
            {
                uint pid; Win32.GetWindowThreadProcessId(h, out pid);
                if (!pids.Contains(pid)) continue;
                if (sharedPids.Contains(pid) && !TitleMatchesItem(it, NativeHelper.GetWindowTextSafe(h)) && !WindowMatchesItemAppId(it, h)) continue;
                if (Win32.GetWindow(h, 4) != IntPtr.Zero) continue;
                string cls = NativeHelper.GetClassNameSafe(h);
                string cl = cls.ToLowerInvariant();
                if (cl.Contains("message") || cl.Contains("trayicon") || cl.Contains("msctfime") || cl.Contains("ime") || cl.Contains("sogou") || cl.Contains("soys") || cl.Contains("groupy") || cl == "static" || cl == "tooltips_class32") continue;
                Win32.RECT r; Win32.GetWindowRect(h, out r);
                int w = r.Right - r.Left, ht = r.Bottom - r.Top;
                if (w < 200 || ht < 150) continue;
                result.Add(h);
            }
            return result;
        }
        public void OpenItem(ItemDef it, IntPtr specificHwnd)
        {
            if (specificHwnd != IntPtr.Zero && Win32.IsWindow(specificHwnd))
            {
                ActivateWindow(specificHwnd);
                return;
            }
            if (it.type == "url")
            {
                try { Process.Start(new ProcessStartInfo(it.url) { UseShellExecute = true }); } catch { }
                return;
            }
            // 1) 先找可见窗口（含最小化窗口）；2) 找不到再找被软件藏进托盘的隐藏主窗口，直接唤醒原窗口，绝不重复新开进程
            List<IntPtr> existing = FindItemWindows(it);
            if (existing.Count == 0) existing = FindHiddenMainWindows(it);
            if (existing.Count > 0)
            {
                IntPtr best = existing[0];
                foreach (IntPtr h in existing) if (!Win32.IsIconic(h) && NativeHelper.GetTitle(h).Length > 0) { best = h; break; }
                ActivateWindow(best);
                return;
            }

            if (string.IsNullOrEmpty(it.path) || !File.Exists(it.path))
            {
                List<string> picked = NativeHelper.PickShortcuts(null, "请选择「" + it.name + "」的快捷方式或程序", false);
                if (picked.Count > 0)
                {
                    ItemDef res = NativeHelper.BuildItemFromFile(picked[0]);
                    it.path = res.path; it.trackExe = res.trackExe; it.track = res.track;
                    it.appId = res.appId;
                    if (!string.IsNullOrEmpty(res.icon)) it.icon = res.icon;
                    if (string.IsNullOrEmpty(it.name)) it.name = res.name;
                    Save();
                }
                else return;
            }

            // 托盘驻留软件（进程在但无可见窗口）：启动一次原快捷方式触发单实例唤醒；未运行则正常启动
            Process p = null;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(it.path, it.args ?? "");
                psi.UseShellExecute = true;
                p = Process.Start(psi);
            }
            catch (Exception ex)
            {
                MessageBox.Show("启动失败：" + ex.Message + "\n\n路径：" + it.path, "分组容器", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            // 注意：Yandex 网页应用等快捷方式由 browser_proxy 等“启动代理”拉起后代理进程会立刻退出，
            // 此时访问 Process.ProcessName / Id 会抛「进程已退出，因此无法获得所请求的信息」；必须在独立 try 中容错，绝不能当成启动失败。
            if (p != null)
            {
                try
                {
                    bool sharedHost = IsSharedHostName(it.trackExe);
                    if (!sharedHost)
                    {
                        try { if (!p.HasExited) sharedHost = IsSharedHostName(p.ProcessName); } catch { }
                    }
                    if (!sharedHost)
                    {
                        try { if (!p.HasExited) ExtraTrackedPids.Add(p.Id); } catch { }
                    }
                }
                catch { }
                finally { try { p.Dispose(); } catch { } }
            }

            // 延迟隐藏新窗口并切到前台（托盘唤醒/冷启动可能需要 1~3 秒，最多尝试 4 次，命中一次即停）
            System.Windows.Forms.Timer t1 = new System.Windows.Forms.Timer { Interval = 1100 };
            ItemDef captured = it;
            int tries = 0;
            t1.Tick += delegate
            {
                TickHideWindows();
                List<IntPtr> w = FindItemWindows(captured);
                if (w.Count == 0) w = FindHiddenMainWindows(captured);
                if (w.Count > 0 || ++tries >= 4)
                {
                    if (w.Count > 0) ActivateWindow(w[0]);
                    t1.Stop(); t1.Dispose();
                }
            };
            t1.Start();        }

        // 切回指定窗口（支持已最小化或被设为 TOOLWINDOW 隐藏任务栏图标的窗口）：恢复显示、置前，并立即确保任务栏图标仍隐藏
        public void ActivateWindow(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero || !Win32.IsWindow(hWnd)) return;
            try
            {
                NativeHelper.ForceForeground(hWnd);
                // 兜底：若窗口恢复后尺寸异常扁小或仍停在屏外停放位，恢复到正常桌面尺寸和位置
                Win32.RECT r; Win32.GetWindowRect(hWnd, out r);
                int w = r.Right - r.Left, hh = r.Bottom - r.Top;
                if (w < 200 || hh < 120 || r.Left < -5000)
                {
                    Rectangle wa = Screen.PrimaryScreen.WorkingArea;
                    int nw = Math.Min(960, wa.Width - 80), nh = Math.Min(640, wa.Height - 80);
                    IntPtr prevCtx = Win32.SetThreadDpiAwarenessContext(new IntPtr(-4));
                    try { Win32.SetWindowPos(hWnd, IntPtr.Zero, wa.Left + (wa.Width - nw) / 2, wa.Top + (wa.Height - nh) / 2, nw, nh, 0x0040); } catch { }
                    finally { Win32.SetThreadDpiAwarenessContext(prevCtx); }
                }
                // 置顶恢复后再确保一次隐藏样式（部分应用恢复窗口时会重建扩展样式）
                TickHideWindows();
            }
            catch { }
        }

        private Dictionary<uint, string> _lastProcMap = new Dictionary<uint, string>();

        public void TickHideWindows()
        {
            if (!HideEnabled) return;
            RefreshProcSnapshot(false);
            HashSet<IntPtr> targetWins = new HashSet<IntPtr>();
            HashSet<uint> extraPids = new HashSet<uint>();

            foreach (GroupDef g in Groups)
            {
                foreach (ItemDef it in g.items)
                {
                    if (it.type != "app" || !it.track) continue;
                    foreach (IntPtr h in FindItemWindows(it)) targetWins.Add(h);

                    HashSet<uint> ownPids = new HashSet<uint>();
                    foreach (string nm in GetTrackNamesForItem(it))
                    {
                        if (IsSharedHostName(nm)) continue;
                        foreach (uint id in GetPidsByName(nm)) ownPids.Add(id);
                    }
                    if (ownPids.Count > 0)
                    {
                        bool changed = true;
                        int guard = 0;
                        while (changed && guard < 4)
                        {
                            changed = false; guard++;
                            foreach (KeyValuePair<uint, uint> kv in _parentMap)
                            {
                                if (ownPids.Contains(kv.Value) && !ownPids.Contains(kv.Key)) { ownPids.Add(kv.Key); changed = true; }
                            }
                        }
                        foreach (uint id in ownPids) extraPids.Add(id);
                    }
                }
            }
            foreach (int ep in ExtraTrackedPids) extraPids.Add((uint)ep);

            if (extraPids.Count > 0)
            {
                foreach (IntPtr h in NativeHelper.GetAllTopWindows())
                {
                    uint pid; Win32.GetWindowThreadProcessId(h, out pid);
                    if (extraPids.Contains(pid) && IsUsableWindow(h)) targetWins.Add(h);
                }
            }

            List<IntPtr> stale = new List<IntPtr>();
            foreach (KeyValuePair<IntPtr, long> kv in originalStyles)
                if (!Win32.IsWindow(kv.Key)) stale.Add(kv.Key);
            foreach (IntPtr h in stale) originalStyles.Remove(h);

            foreach (IntPtr h in targetWins)
            {
                try
                {
                    long ex = Win32.GetWindowLongPtr64(h, Win32.GWL_EXSTYLE).ToInt64();
                    if (!originalStyles.ContainsKey(h)) originalStyles[h] = ex;
                    long nex = (ex | 0x80L) & ~0x40000L;
                    if (nex != ex)
                    {
                        Win32.SetWindowLongPtr64(h, Win32.GWL_EXSTYLE, new IntPtr(nex));
                        Win32.SetWindowPos(h, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0004 | 0x0010 | 0x0020);
                    }
                    // 防止最小化窗口失去任务栏按钮后被 Windows 当作「桌面最小化占位条」摆在屏幕左下角（如 199x34 横条）
                    if (Win32.IsIconic(h))
                    {
                        Win32.RECT wr; Win32.GetWindowRect(h, out wr);
                        if (wr.Left > -10000 || wr.Top > -10000)
                        {
                            Win32.SetWindowPos(h, IntPtr.Zero, -32000, -32000, 0, 0, 0x0001 | 0x0010); // 移到系统最小化停放位（不改尺寸、不取消最小化）
                        }
                    }
                }
                catch { }
            }
        }
        private Dictionary<string, Icon> iconCache = new Dictionary<string, Icon>(StringComparer.OrdinalIgnoreCase);

        private Dictionary<string, Bitmap> bmpCache = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);

        public void ClearBitmapCache()
        {
            foreach (Bitmap b in bmpCache.Values) { try { if (b != null) b.Dispose(); } catch { } }
            bmpCache.Clear();
        }

        public Bitmap GetItemBitmap(ItemDef it)
        {
            string key = it != null ? (it.icon + "|" + it.path + "|" + it.name) : "";
            if (bmpCache.ContainsKey(key) && bmpCache[key] != null) return bmpCache[key];

            Bitmap best = null;
            try
            {
                // 1. 若配置了自定义 icon 且本身足够高清（>=64px），优先使用
                if (it != null && !string.IsNullOrEmpty(it.icon) && File.Exists(it.icon))
                {
                    best = NativeHelper.GetHighResBitmap(it.icon, 96);
                    if (best != null && best.Width < 64 && it.type != "url")
                    {
                        best.Dispose(); best = null;
                    }
                }
                // 2. 默认从程序本体 / 快捷方式 / 网页文件直接提取 96x96 高清渲染图
                if (best == null && it != null)
                {
                    string src = it.path;
                    if (!string.IsNullOrEmpty(src) && (File.Exists(src) || src.StartsWith("http", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (src.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(it.icon)) { /* 网络网址走 icon 缓存 */ }
                        else best = NativeHelper.GetHighResBitmap(src, 96);
                    }
                }
                // 3. 回退到小图标
                if (best == null)
                {
                    Icon ic = GetItemIcon(it);
                    best = ic != null ? ic.ToBitmap() : SystemIcons.Application.ToBitmap();
                }
            }
            catch { }
            if (best == null) best = SystemIcons.Application.ToBitmap();
            try { bmpCache[key] = best; } catch { }
            return best;
        }
        public Icon GetItemIcon(ItemDef it)
        {
            string key = it != null ? (it.icon + "|" + it.path) : "";
            if (iconCache.ContainsKey(key) && iconCache[key] != null) return iconCache[key];
            string src = it != null && !string.IsNullOrEmpty(it.icon) ? it.icon : (it != null ? it.path : "");
            Icon ic = NativeHelper.GetIcon(src);
            try { iconCache[key] = ic; } catch { }
            return ic;
        }

        public void EnsureDefaults()
        {
            foreach (GroupDef g in Groups)
            {
                foreach (ItemDef it in g.items)
                {
                    if (it.type == "app")
                    {
                        it.track = true;
                        if (!string.IsNullOrEmpty(it.path) && Path.GetExtension(it.path).ToLowerInvariant() == ".lnk")
                        {
                            string a, ic;
                            string t = NativeHelper.ResolveShortcutTarget(it.path, out a, out ic);
                            if (string.IsNullOrEmpty(it.trackExe) && !string.IsNullOrEmpty(t)) it.trackExe = Path.GetFileNameWithoutExtension(t);
                            if (string.IsNullOrEmpty(it.icon) || !File.Exists(it.icon))
                            {
                                string iconPath = "";
                                if (!string.IsNullOrEmpty(ic)) { string rawP = ic.Split(',')[0].Trim().Trim('"'); if (File.Exists(rawP)) iconPath = rawP; }
                                if (string.IsNullOrEmpty(iconPath)) iconPath = it.path;
                                it.icon = iconPath;
                            }
                        }
                    }
                }
            }
        }

        public void RestoreAllHidden()
        {
            foreach (KeyValuePair<IntPtr, long> kv in originalStyles)
            {
                if (!Win32.IsWindow(kv.Key)) continue;
                try
                {
                    Win32.SetWindowLongPtr64(kv.Key, Win32.GWL_EXSTYLE, new IntPtr(kv.Value));
                    Win32.SetWindowPos(kv.Key, IntPtr.Zero, 0, 0, 0, 0,
                        Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_FRAMECHANGED);
                }
                catch { }
            }
            originalStyles.Clear();
        }

        private uint GetParentPidSafe(int pid)
        {
            IntPtr snapshot = CreateToolhelp32Snapshot(2, 0);
            if (snapshot == IntPtr.Zero || snapshot.ToInt64() == -1) return 0;
            try
            {
                PROCESSENTRY32 pe = new PROCESSENTRY32();
                pe.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32));
                if (Process32First(snapshot, ref pe))
                {
                    do { if (pe.th32ProcessID == (uint)pid) return pe.th32ParentProcessID; } while (Process32Next(snapshot, ref pe));
                }
            }
            catch { }
            finally { CloseHandle(snapshot); }
            return 0;
        }

        [DllImport("kernel32.dll")] static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);
        [DllImport("kernel32.dll")] static extern bool Process32First(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);
        [DllImport("kernel32.dll")] static extern bool Process32Next(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr hObject);

        [StructLayout(LayoutKind.Sequential)]
        struct PROCESSENTRY32
        {
            public uint dwSize; public uint cntUsage; public uint th32ProcessID; public IntPtr th32DefaultHeapID;
            public uint th32ModuleID; public uint cntThreads; public uint th32ParentProcessID; public int pcPriClassBase;
            public uint dwFlags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
        }
    }

    public class HostWindow : NativeWindow
    {
        public Action<string> OnCommand;
        public Action<int> OnHotkey;
        public HostWindow()
        {
            CreateParams cp = new CreateParams();
            cp.Caption = "GroupPanelHostWindow";
            cp.Width = 0; cp.Height = 0;
            cp.Style = 0;
            CreateHandle(cp);
        }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Win32.WM_COPYDATA)
            {
                Win32.COPYDATASTRUCT cds = (Win32.COPYDATASTRUCT)Marshal.PtrToStructure(m.LParam, typeof(Win32.COPYDATASTRUCT));
                if (cds.lpData != IntPtr.Zero && cds.cbData > 0)
                {
                    string txt = Marshal.PtrToStringUni(cds.lpData);
                    if (txt != null && OnCommand != null) OnCommand(txt.TrimEnd('\0', ' '));
                }
                m.Result = (IntPtr)1;
                return;
            }
            if (m.Msg == Win32.WM_HOTKEY)
            {
                if (OnHotkey != null) OnHotkey(m.WParam.ToInt32());
            }
            base.WndProc(ref m);
        }
        public static IntPtr FindHost()
        {
            IntPtr h = Win32.FindWindow(null, "GroupPanelHostWindow");
            return h;
        }
        public static void SendCommand(string cmd)
        {
            IntPtr h = FindHost();
            if (h == IntPtr.Zero) return;
            Win32.COPYDATASTRUCT cds = new Win32.COPYDATASTRUCT();
            byte[] bytes = Encoding.Unicode.GetBytes(cmd + "\0");
            IntPtr ptr = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
            cds.lpData = ptr; cds.cbData = bytes.Length; cds.dwData = IntPtr.Zero;
            Win32.SendMessage(h, Win32.WM_COPYDATA, IntPtr.Zero, ref cds);
            Marshal.FreeHGlobal(ptr);
        }
    }

    static class Program
    {
        private static Mutex mutex;
        private static GroupManager mgr;
        internal static PopupForm popup;
        internal static TaskbarWatcher watcher;
        public static bool HoverEnabled = true;
        public static bool TabMode = true; // 标签页合并模式：从分组面板点击软件自动合并进分组标签栏（浏览器式标签切换）
        internal static DateTime lastHoverOpenTime = DateTime.MinValue;
        private static int anchorSyncTick = 0;
        private static NotifyIcon trayIcon;
        private static HostWindow hostWin; // 静态字段常驻，防止 GC 回收导致句柄销毁
        private static IntPtr mouseHookHandle = IntPtr.Zero;
        private static Win32.LowLevelMouseProc mouseHookProc; // 静态引用防止 GC
        internal static List<ContextMenuStrip> openMenus = new List<ContextMenuStrip>();

        // ---------- 可调 DPI / 界面缩放管理（持久化于 settings.json，不污染 groups.json） ----------
        public static float CustomUiScale = 0f; // 0 = 跟随系统 DPI，>0 为固定缩放倍率

        public static float SystemDpiScale
        {
            get { try { float d = Win32.GetDpiForSystem() / 96f; return d > 0.2f ? d : 1f; } catch { return 1f; } }
        }

        public static float DpiScale
        {
            get { return CustomUiScale > 0.2f ? CustomUiScale : SystemDpiScale; }
        }

        // 字体相对缩放比：跟随系统时为 1（保持 GDI+ 按物理 DPI 渲染的原生清晰度）；手动指定倍率时按比例同步缩放文字
        public static float FontScaleRatio
        {
            get { return CustomUiScale > 0.2f ? (CustomUiScale / SystemDpiScale) : 1f; }
        }

        public static int S(int px) { return (int)Math.Round(px * DpiScale); }

        private static string UiScaleConfigPath(string baseDir) { return Path.Combine(baseDir, "settings.json"); }

        public static void LoadUiScale(string baseDir)
        {
            try
            {
                string p = UiScaleConfigPath(baseDir);
                if (File.Exists(p))
                {
                    string txt = File.ReadAllText(p, Encoding.UTF8);
                    Match m = Regex.Match(txt, "\"uiScale\"\\s*:\\s*([0-9.]+)");
                    if (m.Success)
                    {
                        float v; if (float.TryParse(m.Groups[1].Value, out v)) CustomUiScale = (v >= 0.75f && v <= 2.5f) ? v : 0f;
                    }
                    Match mt = Regex.Match(txt, "\"tabMode\"\\s*:\\s*(true|false)", RegexOptions.IgnoreCase);
                    if (mt.Success) TabMode = string.Equals(mt.Groups[1].Value, "true", StringComparison.OrdinalIgnoreCase);
                    else TabMode = true; // 缺省开启标签页合并模式
                }
            }
            catch { CustomUiScale = 0f; }
        }

        public static void SaveUiAndTabSettings(string baseDir)
        {
            try
            {
                string json = "{\"uiScale\": " + CustomUiScale.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + ", \"tabMode\": " + (TabMode ? "true" : "false") + "}";
                File.WriteAllText(UiScaleConfigPath(baseDir), json, Encoding.UTF8);
            }
            catch { }
        }

        public static void SetTabMode(bool enabled, string baseDir)
        {
            TabMode = enabled;
            SaveUiAndTabSettings(baseDir);
            if (!enabled) TabShellManager.CollapseAllBars();
        }

        public static void SetUiScale(float scale, string baseDir)
        {
            CustomUiScale = (scale >= 0.75f && scale <= 2.5f) ? scale : 0f;
            SaveUiAndTabSettings(baseDir);
            // DPI 变化后清掉旧尺寸图标缓存，保证下次绘制用高清图
            try { if (mgr != null) mgr.ClearBitmapCache(); } catch { }
        }

        public static void BuildDpiMenuItems(ToolStripDropDown parent, GroupManager m)
        {
            float sysPct = SystemDpiScale;
            string sysLabel = "跟随系统 DPI（当前 " + Math.Round(sysPct * 100).ToString("0") + "%）";
            AddDpiOption(parent, sysLabel, 0f, m);
            parent.Items.Add(new ToolStripSeparator());
            AddDpiOption(parent, "100%（紧凑小巧）", 1.0f, m);
            AddDpiOption(parent, "110%", 1.1f, m);
            AddDpiOption(parent, "125%", 1.25f, m);
            AddDpiOption(parent, "150%（放大清晰）", 1.5f, m);
            AddDpiOption(parent, "175%（超大）", 1.75f, m);
            parent.Items.Add(new ToolStripSeparator());
            float curEff = DpiScale;
            ToolStripItem info = parent.Items.Add("当前有效缩放：" + Math.Round(curEff * 100).ToString("0") + "% · 图标已启用高清渲染");
            info.Enabled = false;
        }

        private static void AddDpiOption(ToolStripDropDown parent, string label, float val, GroupManager m)
        {
            ToolStripMenuItem item = new ToolStripMenuItem(label);
            item.Checked = Math.Abs(CustomUiScale - val) < 0.005f;
            item.Click += delegate
            {
                try
                {
                    SetUiScale(val, m.BaseDir);
                    bool vis = popup != null && popup.Visible;
                    if (popup != null)
                    {
                        popup.RefreshDpiScale();
                        if (!vis)
                        {
                            GroupDef g = mgr.Groups.Count > 0 ? mgr.Groups[0] : null;
                            if (g != null) popup.ShowForGroup(g, Screen.PrimaryScreen.WorkingArea.Right - 200);
                        }
                    }
                }
                catch { }
            };
            parent.Items.Add(item);
        }

        private static void ScaleChildrenDpi(Control parent, float f)
        {
            foreach (Control c in parent.Controls)
            {
                Rectangle b = c.Bounds;
                c.SetBounds((int)Math.Round(b.X * f), (int)Math.Round(b.Y * f), (int)Math.Round(b.Width * f), (int)Math.Round(b.Height * f), BoundsSpecified.X | BoundsSpecified.Y | BoundsSpecified.Width | BoundsSpecified.Height);
                ScaleChildrenDpi(c, f);
            }
        }
        public static void ScaleFormForDpi(Form d)
        {
            if (d == null) return;
            d.SuspendLayout();
            d.AutoScaleMode = AutoScaleMode.None;
            float f = DpiScale;
            Size cs = d.ClientSize;
            ScaleChildrenDpi(d, f);
            d.ClientSize = new Size((int)Math.Round(cs.Width * f), (int)Math.Round(cs.Height * f));
            d.ResumeLayout(true);
        }

        [STAThread]
        static void Main(string[] args)
        {
            try { Win32.SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { try { Win32.SetProcessDPIAware(); } catch { } }
            bool createdNew;
            mutex = new Mutex(true, "Local\\GroupPanelContainerMutex_9F31", out createdNew);
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string openGroupArg = null;
            foreach (string a in args) if (a.StartsWith("-open=")) openGroupArg = a.Substring(6).Trim('"');

            if (!createdNew)
            {
                if (!string.IsNullOrEmpty(openGroupArg)) HostWindow.SendCommand("SHOW:" + openGroupArg);
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.AddMessageFilter(new ScrollFilter());
            Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e)
            {
                try { File.AppendAllText(Path.Combine(baseDir, "异常日志.txt"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " [UI] " + e.Exception.ToString() + "\r\n\r\n", Encoding.UTF8); } catch { }
            };
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                try { File.AppendAllText(Path.Combine(baseDir, "异常日志.txt"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " [Fatal] " + Convert.ToString(e.ExceptionObject) + "\r\n\r\n", Encoding.UTF8); } catch { }
            };

            try { HoverEnabled = File.ReadAllText(Path.Combine(baseDir, "hover.cfg")).Trim() != "0"; } catch { HoverEnabled = true; }
            mgr = new GroupManager(baseDir);
            LoadUiScale(baseDir);
            mgr.EnsureDefaults();
            mgr.Save();
            GenerateEntries(mgr, false);
            popup = new PopupForm(mgr);
            watcher = new TaskbarWatcher(mgr);
            try { EnsureAutoStartDefault(); } catch { }
            hostWin = new HostWindow();
            hostWin.OnCommand += delegate(string cmd)
            {
              try {
                if (cmd.StartsWith("SHOW:") || cmd.StartsWith("TOGGLE:"))
                {
                    bool isToggle = cmd.StartsWith("TOGGLE:");
                    string body = cmd.Substring(isToggle ? 7 : 5);
                    string name = body;
                    int anchorX = 0;
                    int barIdx = body.LastIndexOf('|');
                    if (barIdx >= 0)
                    {
                        name = body.Substring(0, barIdx);
                        int.TryParse(body.Substring(barIdx + 1), out anchorX);
                    }
                    GroupDef g = mgr.FindGroup(name);
                    if (g != null && popup != null)
                    {
                        Rectangle btnR = watcher != null ? watcher.FindGroupButtonRect(g.name) : Rectangle.Empty;
                        bool sameGroupVisible = popup.Visible && !popup.IsClosingAnim && string.Equals(popup.CurrentGroupName, g.name, StringComparison.OrdinalIgnoreCase);
                        if (isToggle && sameGroupVisible)
                        {
                            if (popup.ShownByHover && (DateTime.Now - lastHoverOpenTime).TotalMilliseconds < 1500)
                            {
                                Rectangle safeR = btnR.IsEmpty ? new Rectangle(popup.Left + popup.Width / 2 - 20, TaskbarWatcher.GetTaskbarRect().Y - 50, 40, 40) : btnR;
                                popup.ShowAboveRect(g, safeR, false);
                                if (watcher != null) watcher.SuppressCurrentHover(g.name);
                            }
                            else
                            {
                                popup.Hide();
                                if (watcher != null) watcher.SuppressUntilLeaveTaskbar();
                            }
                        }
                        else
                        {
                            if (!btnR.IsEmpty) popup.ShowAboveRect(g, btnR, false);
                            else
                            {
                                if (anchorX <= 0) anchorX = Screen.PrimaryScreen.WorkingArea.Left + Screen.PrimaryScreen.WorkingArea.Width / 2;
                                popup.ShowForGroup(g, anchorX);
                            }
                            if (watcher != null) watcher.SuppressCurrentHover(g.name);
                        }
                    }
                }
                else if (cmd.StartsWith("TABSHOW:"))
                {
                    string gname = cmd.Substring(8).Trim();
                    GroupDef g = mgr.FindGroup(gname);
                    if (g != null) { if (popup != null && popup.Visible) popup.HideNow(); TabShellManager.ShowGroupBar(mgr, g, true); }
                }
                else if (cmd.StartsWith("TABOPEN:"))
                {
                    string body = cmd.Substring(8);
                    int sep = body.IndexOf('|');
                    if (sep > 0)
                    {
                        GroupDef g = mgr.FindGroup(body.Substring(0, sep).Trim());
                        string iname = body.Substring(sep + 1).Trim();
                        if (g != null)
                        {
                            foreach (ItemDef it in g.items)
                            {
                                if (string.Equals(it.name, iname, StringComparison.OrdinalIgnoreCase))
                                {
                                    if (popup != null && popup.Visible) popup.HideNow();
                                    TabShellManager.OpenOrActivateItem(mgr, g, it, IntPtr.Zero);
                                    break;
                                }
                            }
                        }
                    }
                }
                else if (cmd == "TABCOLLAPSE")
                {
                    TabShellManager.CollapseAllBars();
                }
                else if (cmd.StartsWith("OPEN:"))
                {
                    string body = cmd.Substring(5);
                    int sep = body.IndexOf('|');
                    if (sep > 0)
                    {
                        GroupDef g = mgr.FindGroup(body.Substring(0, sep));
                        if (g != null)
                        {
                            foreach (ItemDef it in g.items)
                            {
                                if (string.Equals(it.name, body.Substring(sep + 1), StringComparison.OrdinalIgnoreCase))
                                { mgr.OpenItem(it, IntPtr.Zero); break; }
                            }
                        }
                    }
                }
                else if (cmd.StartsWith("ADD:"))
                {
                    string body = cmd.Substring(4);
                    int sep = body.IndexOf('|');
                    if (sep > 0)
                    {
                        string gname = body.Substring(0, sep);
                        string fpath = body.Substring(sep + 1);
                        GroupDef g = mgr.FindGroup(gname);
                        if (g != null && File.Exists(fpath))
                        {
                            PopupForm.AddOneFileToGroup(g, fpath);
                            mgr.Save();
                            popup.ShowForGroup(g, Screen.PrimaryScreen.WorkingArea.Right - 200);
                        }
                    }
                }
                else if (cmd == "REFRESH")
                {
                    mgr.Load();
                    mgr.EnsureDefaults();
                    mgr.Save();
                    GenerateEntries(mgr, true);
                    SyncAnchors();
                    RebuildTrayMenu(trayIcon, mgr);
                    if (popup.Visible && !popup.IsClosingAnim && !string.IsNullOrEmpty(popup.CurrentGroupName))
                    {
                        GroupDef cg = mgr.FindGroup(popup.CurrentGroupName);
                        if (cg != null) popup.ShowForGroup(cg, popup.Left + popup.Width / 2); else popup.Hide();
                    }
                }
                else if (cmd.StartsWith("CATTOGGLE:"))
                {
                    string cn = cmd.Substring(10).Trim();
                    if (popup != null && !string.IsNullOrEmpty(cn)) popup.ToggleCategoryByName(cn);
                }
                else if (cmd.StartsWith("ADDCAT:"))
                {
                    string body = cmd.Substring(7);
                    int sep = body.IndexOf('|');
                    if (sep > 0)
                    {
                        GroupDef g = mgr.FindGroup(body.Substring(0, sep));
                        string cn = body.Substring(sep + 1).Trim();
                        if (g != null && cn.Length > 0)
                        {
                            g.cats = g.cats ?? new List<string>();
                            bool ex = false;
                            foreach (string x in g.cats) if (string.Equals(x, cn, StringComparison.OrdinalIgnoreCase)) ex = true;
                            if (!ex) g.cats.Add(cn);
                            mgr.Save();
                            if (popup != null) popup.Rebuild();
                        }
                    }
                }
                else if (cmd.StartsWith("SETCAT:"))
                {
                    string body = cmd.Substring(7);
                    int s1 = body.IndexOf('|');
                    int s2 = (s1 >= 0) ? body.IndexOf('|', s1 + 1) : -1;
                    if (s1 > 0 && s2 > s1)
                    {
                        GroupDef g = mgr.FindGroup(body.Substring(0, s1));
                        string iname = body.Substring(s1 + 1, s2 - s1 - 1);
                        string cname = body.Substring(s2 + 1).Trim();
                        if (g != null)
                        {
                            if (cname.Length > 0)
                            {
                                g.cats = g.cats ?? new List<string>();
                                bool ex = false;
                                foreach (string x in g.cats) if (string.Equals(x, cname, StringComparison.OrdinalIgnoreCase)) ex = true;
                                if (!ex) g.cats.Add(cname);
                            }
                            foreach (ItemDef it in g.items)
                                if (it != null && string.Equals(it.name, iname, StringComparison.OrdinalIgnoreCase)) it.cat = cname;
                            mgr.Save();
                            if (popup != null) popup.Rebuild();
                        }
                    }
                }
                else if (cmd == "RESTORE")
                {
                    mgr.RestoreAllHidden();
                }
                else if (cmd.StartsWith("THEME:"))
                {
                    popup.SetGlassTheme(cmd.Substring(6).Trim().ToLowerInvariant() == "dark");
                }
                else if (cmd == "QUIT")
                {
                    try { mgr.RestoreAllHidden(); } catch { }
                    try { StopAnchors(); } catch { }
                    trayIcon.Visible = false;
                    Application.Exit();
                    Environment.Exit(0);                }
              } catch (Exception ex) {
                  try { File.AppendAllText(Path.Combine(mgr.BaseDir, "异常日志.txt"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " [CMD] cmd=" + cmd + " " + ex.ToString() + "\r\n\r\n", Encoding.UTF8); } catch { }
              }
            };

            // 全局快捷键 Ctrl+Alt+1..9 唤出对应分组
            hostWin.OnHotkey += delegate(int id)
            {
                int idx = id - 0x9101;
                if (idx >= 0 && idx < mgr.Groups.Count)
                {
                    popup.ShowForGroup(mgr.Groups[idx], Screen.PrimaryScreen.WorkingArea.Right - 200);
                }
            };
            for (int i = 0; i < 9; i++)
                Win32.RegisterHotKey(hostWin.Handle, 0x9101 + i, Win32.MOD_CONTROL | Win32.MOD_ALT | Win32.MOD_NOREPEAT, 0x31 + i);
            InstallMouseHook();

            trayIcon = new NotifyIcon();
            string mainIco = Path.Combine(mgr.BaseDir, @"assets\main.ico");
            try { trayIcon.Icon = File.Exists(mainIco) ? new Icon(mainIco) : SystemIcons.Application; } catch { trayIcon.Icon = SystemIcons.Application; }
            trayIcon.Text = "分组文件夹（点击唤出分组）";
            trayIcon.Visible = true;
            RebuildTrayMenu(trayIcon, mgr);

            System.Windows.Forms.Timer hideTimer = new System.Windows.Forms.Timer { Interval = 900 };
            hideTimer.Tick += delegate
            {
                mgr.TickHideWindows();
                RebuildTrayMenuIfNeeded(trayIcon, mgr);
                anchorSyncTick++;
                if (anchorSyncTick % 4 == 0) SyncAnchors();
            };
            hideTimer.Start();

            System.Windows.Forms.Timer hoverTimer = new System.Windows.Forms.Timer { Interval = 100 };
            hoverTimer.Tick += delegate { if (watcher != null) watcher.Tick(); };
            hoverTimer.Start();

            SyncAnchors();

            Application.ApplicationExit += delegate
            {
                try
                {
                    if (mouseHookHandle != IntPtr.Zero) { Win32.UnhookWindowsHookEx(mouseHookHandle); mouseHookHandle = IntPtr.Zero; }
                    if (mousePollTimer != null) { try { mousePollTimer.Stop(); mousePollTimer.Dispose(); } catch { } }
                    for (int i = 0; i < 9; i++) Win32.UnregisterHotKey(hostWin.Handle, 0x9101 + i);
                    mgr.RestoreAllHidden();
                    try { StopAnchors(); } catch { }
                    trayIcon.Visible = false;
                }
                catch { }
            };

            if (!string.IsNullOrEmpty(openGroupArg))
            {
                GroupDef og = mgr.FindGroup(openGroupArg);
                if (og != null) popup.ShowForGroup(og, Screen.PrimaryScreen.WorkingArea.Right - 200);
            }

            Application.Run();
        }

        private static int lastMenuCount = -1;
        private static void RebuildTrayMenuIfNeeded(NotifyIcon ti, GroupManager m)
        {
            int sig = m.Groups.Count;
            foreach (GroupDef g in m.Groups) sig = sig * 31 + g.items.Count;
            if (sig != lastMenuCount) { lastMenuCount = sig; RebuildTrayMenu(ti, m); }
        }

        private static void RebuildTrayMenu(NotifyIcon ti, GroupManager m)
        {
            ContextMenuStrip menu = new ContextMenuStrip { Font = new Font("Microsoft YaHei", 9f) };
            for (int i = 0; i < m.Groups.Count; i++)
            {
                GroupDef captured = m.Groups[i];
                string hk = i < 9 ? "  (Ctrl+Alt+" + (i + 1).ToString() + ")" : "";
                menu.Items.Add(captured.name + hk, null, delegate { popup.ShowForGroup(captured, Screen.PrimaryScreen.WorkingArea.Right - 200); });
            }
            menu.Items.Add("新建分组…", null, delegate { CreateNewGroup(mgr, popup); });
            ToolStripMenuItem dpiTray = new ToolStripMenuItem("界面缩放（DPI）…");
            BuildDpiMenuItems(dpiTray.DropDown, m);
            menu.Items.Add(dpiTray);
            menu.Items.Add("打开任务栏入口文件夹（固定到任务栏）…", null, delegate { OpenEntriesFolder(m); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("恢复所有被隐藏的任务栏图标", null, delegate { m.RestoreAllHidden(); });
            menu.Items.Add("退出（恢复所有窗口任务栏图标）", null, delegate
            {
                m.RestoreAllHidden();
                trayIcon.Visible = false;
                Application.Exit();
                Environment.Exit(0);
            });
            ti.ContextMenuStrip = menu;
            ti.MouseClick -= TrayLeftClick;
            ti.MouseClick += TrayLeftClick;
        }

        private static void TrayLeftClick(object s, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && mgr.Groups.Count > 0)
            {
                if (popup.Visible && !popup.IsClosingAnim) popup.Hide();
                else popup.ShowForGroup(mgr.Groups[0], Screen.PrimaryScreen.WorkingArea.Right - 200);
            }
        }

        public static void RegisterMenu(ContextMenuStrip m)
        {
            if (!openMenus.Contains(m)) openMenus.Add(m);
        }
        public static void UnregisterMenu(ContextMenuStrip m)
        {
            openMenus.Remove(m);
        }
        public static void CloseAllMenus()
        {
            if (openMenus.Count == 0) return;
            List<ContextMenuStrip> copy = new List<ContextMenuStrip>(openMenus);
            foreach (ContextMenuStrip m in copy)
            {
                try { if (m != null && !m.IsDisposed) m.Close(); } catch { }
            }
            openMenus.Clear();
        }

        internal static bool AnyModalDialogOpen()
        {
            try
            {
                foreach (Form f in Application.OpenForms)
                {
                    if (f != null && !f.IsDisposed && f.Visible && f.Modal) return true;
                }
            }
            catch { }
            return false;
        }

        private static void HandleOutsideMouseDown(int px, int py)
        {
            try
            {
                if (popup == null || popup.IsDisposed || !popup.Visible) return;
                // 模态对话框开着时不从外部隐藏主弹窗，避免窗口失活打断模态框内的鼠标点击
                if (AnyModalDialogOpen()) return;

                uint myPid = (uint)Process.GetCurrentProcess().Id;
                Win32.POINT wp; wp.X = px; wp.Y = py;
                IntPtr hit = Win32.WindowFromPoint(wp);
                if (hit != IntPtr.Zero)
                {
                    uint hitPid; Win32.GetWindowThreadProcessId(hit, out hitPid);
                    IntPtr root = Win32.GetAncestor(hit, 2);
                    uint rootPid = 0; if (root != IntPtr.Zero) Win32.GetWindowThreadProcessId(root, out rootPid);
                    if (hitPid == myPid || rootPid == myPid) return;
                }

                Win32.RECT pr; Win32.GetWindowRect(popup.Handle, out pr);
                if (px >= pr.Left && px <= pr.Right && py >= pr.Top && py <= pr.Bottom) return;

                Program.CloseAllMenus();
                popup.HideNow();
            }
            catch { }
        }

        private static bool IsPointOnOwnProcessWindow(int px, int py)
        {
            try
            {
                uint myPid = (uint)Process.GetCurrentProcess().Id;
                Win32.POINT wp; wp.X = px; wp.Y = py;
                IntPtr hit = Win32.WindowFromPoint(wp);
                if (hit != IntPtr.Zero)
                {
                    uint hitPid; Win32.GetWindowThreadProcessId(hit, out hitPid);
                    IntPtr root = Win32.GetAncestor(hit, 2);
                    uint rootPid = 0; if (root != IntPtr.Zero) Win32.GetWindowThreadProcessId(root, out rootPid);
                    if (hitPid == myPid || rootPid == myPid) return true;
                }
                // 双保险：弹窗当前可见且坐标在弹窗物理矩形内
                if (popup != null && !popup.IsDisposed && popup.IsHandleCreated && Win32.IsWindowVisible(popup.Handle))
                {
                    Win32.RECT pr; Win32.GetWindowRect(popup.Handle, out pr);
                    if (px >= pr.Left && px <= pr.Right && py >= pr.Top && py <= pr.Bottom) return true;
                }
            }
            catch { }
            return false;
        }

        private static System.Windows.Forms.Timer mousePollTimer;
        private static bool pollLButtonDown = false, pollRButtonDown = false, pollMButtonDown = false;

        // 用 35ms 轻量轮询替代全局 WH_MOUSE_LL 低级鼠标钩子：
        // 低级钩子回调运行在本程序 UI 线程上，UI 线程任何耗时都会拖慢整个系统的鼠标滑动；
        // 轮询只在按键状态变化时才处理，完全不影响系统鼠标光标。
        private static void InstallMouseHook()
        {
            mousePollTimer = new System.Windows.Forms.Timer { Interval = 35 };
            mousePollTimer.Tick += delegate
            {
                try
                {
                    bool l = (Win32.GetAsyncKeyState(0x01) & 0x8000) != 0;
                    bool r = (Win32.GetAsyncKeyState(0x02) & 0x8000) != 0;
                    bool m = (Win32.GetAsyncKeyState(0x04) & 0x8000) != 0;
                    bool pvL = pollLButtonDown, pvR = pollRButtonDown, pvM = pollMButtonDown;
                    if (l == pvL && r == pvR && m == pvM) return; // 按键状态未变化时零额外开销
                    Win32.POINT cp; Win32.GetCursorPos(out cp);
                    pollLButtonDown = l; pollRButtonDown = r; pollMButtonDown = m;

                    if (l != pvL) TabShellManager.OnGlobalMouse(l ? 0x0201 : 0x0202, cp.X, cp.Y);

                    if (popup != null && !popup.IsDisposed && popup.Visible)
                    {
                        if ((l && !pvL) || (r && !pvR) || (m && !pvM))
                        {
                            if (!IsPointOnOwnProcessWindow(cp.X, cp.Y))
                            {
                                int px = cp.X, py = cp.Y;
                                if (popup.IsHandleCreated)
                                    popup.BeginInvoke((Action)delegate { HandleOutsideMouseDown(px, py); });
                            }
                        }
                    }
                }
                catch { }
            };
            mousePollTimer.Start();
        }
        struct MSLLHOOKSTRUCT { public int ptX; public int ptY; public uint mouseData; public uint flags; public uint time; public IntPtr dwExtraInfo; }

        public static void ShowGroupAboveButton(GroupDef g, Rectangle btnRect, bool fromHover)
        {
            if (g == null || popup == null || popup.IsDisposed) return;
            if (btnRect.IsEmpty || btnRect.Width < 10) popup.ShowForGroup(g, Screen.PrimaryScreen.WorkingArea.Right / 2);
            else popup.ShowAboveRect(g, btnRect, fromHover);
        }

        private static bool IsAnchorRunning(string groupName)
        {
            try
            {
                using (Mutex.OpenExisting("Local\\GroupPanelAnchorV2_" + groupName)) { return true; }
            }
            catch { return false; }
        }

        // 检测分组是否已被固定到任务栏（User Pinned\TaskBar 下有同名快捷方式）
        public static bool IsGroupPinnedToTaskbar(string groupName)
        {
            try
            {
                string pinDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
                if (Directory.Exists(pinDir))
                {
                    foreach (string f in Directory.GetFiles(pinDir, "*.lnk"))
                    {
                        string bn = Path.GetFileNameWithoutExtension(f).Trim();
                        if (string.Equals(bn, groupName, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(bn, "分组-" + groupName, StringComparison.OrdinalIgnoreCase) ||
                            bn.StartsWith(groupName + " ", StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
            }
            catch { }
            return false;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        private static void StopAnchorForGroup(string baseDir, string groupName)
        {
            if (string.IsNullOrEmpty(baseDir)) return;
            try
            {
                string safeName = string.Join("_", groupName.Split(Path.GetInvalidFileNameChars()));
                string expectedExe = Path.GetFullPath(Path.Combine(baseDir, "分组入口", safeName + ".exe"));
                List<Process> targets = new List<Process>();
                // 按进程名过滤（锚点 exe 固定为 分组入口\组名.exe），避免遍历全部进程访问 MainModule 造成数百毫秒开销
                foreach (Process pr in Process.GetProcessesByName(safeName))
                {
                    try
                    {
                        string fp = pr.MainModule != null ? pr.MainModule.FileName : "";
                        if (string.IsNullOrEmpty(fp) || !string.Equals(Path.GetFullPath(fp), expectedExe, StringComparison.OrdinalIgnoreCase)) continue;
                        // 只处理锚点进程（有窗口且标题等于组名），不影响刚点击启动的普通入口进程
                        if (pr.MainWindowHandle != IntPtr.Zero)
                        {
                            PostMessage(pr.MainWindowHandle, 0x0112, new IntPtr(0xF060), IntPtr.Zero); // WM_SYSCOMMAND SC_CLOSE 优雅关闭
                            targets.Add(pr);
                        }
                    }
                    catch { }
                }
                foreach (Process pr in targets)
                {
                    try
                    {
                        if (!pr.WaitForExit(1500)) { pr.Kill(); pr.WaitForExit(800); }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static int anchorSyncBusy = 0;

        // 锚点状态同步涉及进程启动/结束等待（StopAnchorForGroup 可阻塞 1~2 秒），
        // 必须放到后台线程执行，绝不能在 UI 线程上阻塞（否则全局鼠标/界面全部卡顿）。
        public static void SyncAnchors()
        {
            if (mgr == null) return;
            if (System.Threading.Interlocked.CompareExchange(ref anchorSyncBusy, 1, 0) != 0) return;
            string baseDir = mgr.BaseDir;
            List<string> names = new List<string>();
            try { foreach (GroupDef g in mgr.Groups) if (!string.IsNullOrWhiteSpace(g.name)) names.Add(g.name); }
            catch { }
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                try { SyncAnchorsCore(baseDir, names); }
                catch { }
                finally { System.Threading.Interlocked.Exchange(ref anchorSyncBusy, 0); }
            });
        }

        private static void SyncAnchorsCore(string baseDir, List<string> names)
        {
            try
            {
                string entryDir = Path.Combine(baseDir, "分组入口");
                foreach (string gname in names)
                {
                    // 已固定（Pin）到任务栏的分组：不再运行锚点进程，并清掉正在跑的锚点，避免合并出系统缩略图预览
                    if (IsGroupPinnedToTaskbar(gname))
                    {
                        StopAnchorForGroup(baseDir, gname);
                        continue;
                    }
                    if (IsAnchorRunning(gname)) continue;
                    string safeName = string.Join("_", gname.Split(Path.GetInvalidFileNameChars()));
                    string exe = Path.Combine(entryDir, safeName + ".exe");
                    if (File.Exists(exe))
                    {
                        try { ProcessStartInfo psi = new ProcessStartInfo(exe, "-anchor") { WorkingDirectory = entryDir, UseShellExecute = false, CreateNoWindow = true }; Process.Start(psi); } catch { }
                    }
                }
            }
            catch { }
        }

        public static void StopAnchors()
        {
            if (mgr == null) return;
            try
            {
                string prefix = Path.GetFullPath(Path.Combine(mgr.BaseDir, "分组入口")).TrimEnd('\\') + "\\";
                foreach (Process pr in Process.GetProcesses())
                {
                    try
                    {
                        string fp = pr.MainModule != null ? pr.MainModule.FileName : "";
                        if (!string.IsNullOrEmpty(fp) && Path.GetFullPath(fp).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        {
                            try { pr.Kill(); pr.WaitForExit(1000); } catch { }
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "DoubaoGroupPanelFolder";

        public static bool IsAutoStartEnabled()
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                {
                    if (key == null) return false;
                    object v = key.GetValue(RunValueName, null);
                    return v != null && v.ToString().Length > 0;
                }
            }
            catch { return false; }
        }

        public static void SetAutoStart(bool on)
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKeyPath))
                {
                    if (key == null) return;
                    if (on)
                    {
                        string exe = Application.ExecutablePath;
                        key.SetValue(RunValueName, "\"" + exe + "\"", Microsoft.Win32.RegistryValueKind.String);
                    }
                    else key.DeleteValue(RunValueName, false);
                }
            }
            catch { }
        }

        public static void EnsureAutoStartDefault()
        {
            // 首次运行默认开启开机自启动；若整个文件夹被移动后旧自启动路径已失效，则自动修正为当前位置
            using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
            {
                object v = key != null ? key.GetValue(RunValueName, null) : null;
                if (v != null)
                {
                    string sv = (v.ToString() ?? "").Trim().Trim('"');
                    string curExe = Application.ExecutablePath;
                    if (!string.IsNullOrEmpty(sv) && !string.Equals(sv, curExe, StringComparison.OrdinalIgnoreCase) && !File.Exists(sv))
                        SetAutoStart(true);
                    return;
                }
            }
            SetAutoStart(true);
        }

        public static void CreateNewGroup(GroupManager m, Form owner)
        {            Form d = new Form { Text = "新建分组", Width = 380, Height = 175, StartPosition = FormStartPosition.CenterScreen, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, Font = new Font("Microsoft YaHei", 9.5f) };
            TextBox t = new TextBox { Left = 22, Top = 24, Width = 310 };
            Button ok = new Button { Text = "确定", Left = 150, Top = 82, Width = 85, Height = 32, DialogResult = DialogResult.OK };
            Button cancel = new Button { Text = "取消", Left = 245, Top = 82, Width = 85, Height = 32, DialogResult = DialogResult.Cancel };
            d.Controls.Add(t); d.Controls.Add(ok); d.Controls.Add(cancel);
            d.AcceptButton = ok; d.CancelButton = cancel;
            if (NativeHelper.ShowFormDialog(owner, d) == DialogResult.OK && !string.IsNullOrWhiteSpace(t.Text))
            {
                string nm = t.Text.Trim();
                if (m.FindGroup(nm) != null) { MessageBox.Show("已存在同名分组"); return; }
                GroupDef ng = new GroupDef { name = nm, color = "#8B5CF6" };
                m.Groups.Add(ng);
                m.Save();
                GenerateEntries(m, false);
                lastMenuCount = -1;
                popup.ShowForGroup(ng, Screen.PrimaryScreen.WorkingArea.Right - 200);
            }
        }

        private static void OpenEntriesFolder(GroupManager m)
        {
            string dir = Path.Combine(m.BaseDir, "分组入口");
            Directory.CreateDirectory(dir);
            Process.Start("explorer.exe", dir);
        }

        public static void CreateDesktopShortcut(string groupName)
        {
            try
            {
                string baseDir = mgr.BaseDir;
                string dir = Path.Combine(baseDir, "分组入口");
                string exe = Path.Combine(dir, groupName + ".exe");
                if (!File.Exists(exe)) GenerateEntries(mgr, false);
                string ico = Path.Combine(baseDir, "assets", groupName + ".ico");
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
                string lnk = Path.Combine(desktop, "分组-" + groupName + ".lnk");
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                object shell = Activator.CreateInstance(t);
                object sc = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                Type st = sc.GetType();
                st.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { exe });
                st.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { dir });
                if (File.Exists(ico)) st.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { ico });
                st.InvokeMember("Description", BindingFlags.SetProperty, null, sc, new object[] { "分组文件夹入口：" + groupName });
                st.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
                Marshal.ReleaseComObject(sc); Marshal.ReleaseComObject(shell);
                Win32.SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
            }
            catch { }
        }

        private static string ResolveStubSource(GroupManager m)
        {
            // 1. 优先释放主程序内嵌的 LauncherStub.cs 源码到缓存目录（内容未变不重写，避免每次启动重编）
            try
            {
                Assembly asm = Assembly.GetExecutingAssembly();
                using (Stream rs = asm.GetManifestResourceStream("GroupPanel.LauncherStub.cs"))
                {
                    if (rs != null)
                    {
                        string codeText;
                        using (StreamReader sr = new StreamReader(rs, Encoding.UTF8)) codeText = sr.ReadToEnd();
                        string cacheDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GroupPanelCache");
                        Directory.CreateDirectory(cacheDir);
                        string cacheSrc = Path.Combine(cacheDir, "LauncherStub.cs");
                        bool same = false;
                        try { if (File.Exists(cacheSrc)) same = string.Equals(File.ReadAllText(cacheSrc, Encoding.UTF8), codeText, StringComparison.Ordinal); } catch { }
                        if (!same) File.WriteAllText(cacheSrc, codeText, new UTF8Encoding(true));
                        if (File.Exists(cacheSrc)) return cacheSrc;
                    }
                }
            }
            catch { }
            // 2. 回退到程序目录下 src\LauncherStub.cs
            string localSrc = Path.Combine(m.BaseDir, "src", "LauncherStub.cs");
            if (File.Exists(localSrc)) return localSrc;
            return null;
        }

        private static string ResolveCsc()
        {
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string c64 = Path.Combine(win, @"Microsoft.NET\Framework64\v4.0.30319\csc.exe");
            if (File.Exists(c64)) return c64;
            string c32 = Path.Combine(win, @"Microsoft.NET\Framework\v4.0.30319\csc.exe");
            if (File.Exists(c32)) return c32;
            return null;
        }

        public static void GenerateEntries(GroupManager m, bool force)
        {
            try
            {
                string dir = Path.Combine(m.BaseDir, "分组入口");
                string assetDir = Path.Combine(m.BaseDir, "assets");
                Directory.CreateDirectory(dir);
                Directory.CreateDirectory(assetDir);
                string csc = ResolveCsc();
                string stubSrc = ResolveStubSource(m);

                foreach (GroupDef g in m.Groups)
                {
                    string safeName = string.Join("_", g.name.Split(Path.GetInvalidFileNameChars()));
                    string icoPath = Path.Combine(assetDir, safeName + ".ico");
                    string exePath = Path.Combine(dir, safeName + ".exe");
                    NativeHelper.WriteIconFile(g.name, g.color, icoPath);
                    bool needBuild = force || !File.Exists(exePath);
                    if (!needBuild && stubSrc != null && File.GetLastWriteTimeUtc(stubSrc) > File.GetLastWriteTimeUtc(exePath)) needBuild = true;
                    if (needBuild && (csc == null || stubSrc == null))
                    {
                        // 无编译器或无源码时：已有预编译入口 exe 则直接复用（便携模式），没有则跳过
                        if (File.Exists(exePath)) needBuild = false;
                        else continue;
                    }
                    if (needBuild)
                    {
                        foreach (Process pr in Process.GetProcesses())
                        {
                            try
                            {
                                string fp = pr.MainModule != null ? pr.MainModule.FileName : "";
                                if (!string.IsNullOrEmpty(fp) && string.Equals(Path.GetFullPath(fp), Path.GetFullPath(exePath), StringComparison.OrdinalIgnoreCase))
                                {
                                    try { pr.Kill(); pr.WaitForExit(1500); } catch { }
                                }
                            }
                            catch { }
                        }

                        ProcessStartInfo psi = new ProcessStartInfo(csc,
                            string.Format("/nologo /target:winexe /platform:anycpu /utf8output /out:\"{0}\" /win32icon:\"{1}\" /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll \"{2}\"", exePath, icoPath, stubSrc));
                        psi.WorkingDirectory = dir;
                        psi.CreateNoWindow = true; psi.UseShellExecute = false;
                        psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
                        Process p = Process.Start(psi);
                        string stdout = p.StandardOutput.ReadToEnd();
                        string stderr = p.StandardError.ReadToEnd();
                        p.WaitForExit(20000);
                    }
                    try
                    {
                        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
                        string lnkPath = Path.Combine(desktop, "分组-" + safeName + ".lnk");
                        if (File.Exists(exePath) && !File.Exists(lnkPath)) CreateShortcutFile(exePath, dir, icoPath, lnkPath, "分组文件夹入口：" + g.name + "（可拖到任务栏固定）");
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static void CreateShortcutFile(string target, string workDir, string iconPath, string lnkPath, string desc)
        {
            Type t = Type.GetTypeFromProgID("WScript.Shell");
            object shell = Activator.CreateInstance(t);
            object sc = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
            Type st = sc.GetType();
            st.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { target });
            st.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { workDir });
            if (File.Exists(iconPath)) st.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { iconPath });
            st.InvokeMember("Description", BindingFlags.SetProperty, null, sc, new object[] { desc });
            st.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
            Marshal.ReleaseComObject(sc); Marshal.ReleaseComObject(shell);
        }
    }
    public class ScrollFilter : IMessageFilter
    {
        public bool PreFilterMessage(ref Message m)
        {
            if (m.Msg == 0x020A && Program.popup != null && Program.popup.Visible && !Program.popup.IsSuspended)
            {
                try
                {
                    long lp = m.LParam.ToInt64();
                    Point pt = new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF));
                    int delta = (short)(((long)m.WParam & 0xFFFF0000L) >> 16);
                    return Program.popup.TryScrollWheel(pt, delta);
                }
                catch { }
            }
            return false;
        }
    }
}
