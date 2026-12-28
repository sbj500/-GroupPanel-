using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

internal class ProgramStub
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr hWnd, int Msg, IntPtr wParam, ref COPYDATASTRUCT lParam);
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SetCurrentProcessExplicitAppUserModelID(string AppID);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")] static extern IntPtr GetWindowLongPtr64(IntPtr h, int idx);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")] static extern IntPtr SetWindowLongPtr64(IntPtr h, int idx, IntPtr v);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr a, int x, int y, int cx, int cy, uint f);

    [StructLayout(LayoutKind.Sequential)]
    struct COPYDATASTRUCT { public IntPtr dwData; public int cbData; public IntPtr lpData; }

    static string groupName = "";
    static string exePath = "";

    [STAThread]
    static void Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { }

        exePath = Assembly.GetExecutingAssembly().Location;
        groupName = Path.GetFileNameWithoutExtension(exePath);
        if (groupName.EndsWith("_new", StringComparison.OrdinalIgnoreCase)) groupName = groupName.Substring(0, groupName.Length - 4);

        try { SetCurrentProcessExplicitAppUserModelID("Doubao.GroupPanel." + groupName); } catch { }

        bool anchorMode = false;
        foreach (string a in args) if (string.Equals(a, "-anchor", StringComparison.OrdinalIgnoreCase)) anchorMode = true;

        if (anchorMode) RunAnchor();
        else RunLauncher();
    }

    static void RunAnchor()
    {
        bool createdNew = false;
        Mutex mtx = null;
        try { mtx = new Mutex(true, "Local\\GroupPanelAnchorV2_" + groupName, out createdNew); }
        catch { createdNew = true; }
        if (!createdNew) return;

        string mainExe = FindMainExe();
        if (string.IsNullOrEmpty(mainExe)) return;

        AnchorForm f = new AnchorForm(groupName, exePath);
        Application.Run(f);
        try { mtx.ReleaseMutex(); } catch { }
        try { mtx.Dispose(); } catch { }
    }

    static void RunLauncher()
    {
        // 仅唤醒主程序并切换分组弹窗，不再拉起锚点进程（防止 Pin 图标被合并出系统缩略图预览或桌面横条）
        IntPtr h = EnsureHost();
        if (h != IntPtr.Zero) Send(h, "TOGGLE:" + groupName);
    }

    static IntPtr EnsureHost()
    {
        IntPtr h = FindWindow(null, "GroupPanelHostWindow");
        if (h != IntPtr.Zero) return h;

        string mainExe = FindMainExe();
        if (string.IsNullOrEmpty(mainExe)) return IntPtr.Zero;
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo(mainExe);
            psi.WorkingDirectory = Path.GetDirectoryName(mainExe);
            psi.UseShellExecute = true;
            Process.Start(psi);
        }
        catch { return IntPtr.Zero; }

        for (int i = 0; i < 50; i++)
        {
            Thread.Sleep(200);
            h = FindWindow(null, "GroupPanelHostWindow");
            if (h != IntPtr.Zero) { Thread.Sleep(300); return h; }
        }
        return IntPtr.Zero;
    }

    static string FindMainExe()
    {
        string dir = Path.GetDirectoryName(exePath);
        string p1 = Path.Combine(dir, "GroupPanel.exe");
        if (File.Exists(p1)) return p1;
        string parent = Path.GetDirectoryName(dir);
        if (!string.IsNullOrEmpty(parent))
        {
            string p2 = Path.Combine(parent, "GroupPanel.exe");
            if (File.Exists(p2)) return p2;
        }
        return "";
    }

    static void Send(IntPtr h, string msg)
    {
        try
        {
            byte[] bytes = Encoding.Unicode.GetBytes(msg + "\0");
            IntPtr ptr = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
            COPYDATASTRUCT cds = new COPYDATASTRUCT();
            cds.lpData = ptr;
            cds.cbData = bytes.Length;
            SendMessage(h, 0x004A, IntPtr.Zero, ref cds);
            Marshal.FreeHGlobal(ptr);
        }
        catch { }
    }

    class AnchorForm : Form
    {
        private string gName;
        private string selfExe;
        private DateTime lastActive = DateTime.MinValue;
        private DateTime hostMissingSince = DateTime.MinValue;
        private System.Windows.Forms.Timer watchTimer;
        private bool allowClose = false;

        public AnchorForm(string name, string path)
        {
            gName = name; selfExe = path;
            Text = name;
            Width = 160; Height = 60;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-2000, 100);
            ShowInTaskbar = true;
            TopMost = false;
            ShowIcon = true;
            try { Icon = Icon.ExtractAssociatedIcon(selfExe); } catch { }

            LocationChanged += delegate
            {
                try
                {
                    if (Left > -1500 && IsHandleCreated)
                        SetWindowPos(Handle, IntPtr.Zero, -2000, 100, 0, 0, 0x0001 | 0x0010 | 0x0040);
                }
                catch { }
            };

            Activated += delegate
            {
                if ((DateTime.Now - lastActive).TotalMilliseconds < 800) return;
                lastActive = DateTime.Now;
                IntPtr h = FindWindow(null, "GroupPanelHostWindow");
                if (h != IntPtr.Zero) Send(h, "TOGGLE:" + gName);
            };

            watchTimer = new System.Windows.Forms.Timer { Interval = 2000 };
            watchTimer.Tick += delegate
            {
                IntPtr h = FindWindow(null, "GroupPanelHostWindow");
                if (h == IntPtr.Zero)
                {
                    if (hostMissingSince == DateTime.MinValue) hostMissingSince = DateTime.Now;
                    else if ((DateTime.Now - hostMissingSince).TotalSeconds > 6)
                    {
                        allowClose = true;
                        watchTimer.Stop();
                        Close();
                    }
                }
                else hostMissingSince = DateTime.MinValue;
            };
            watchTimer.Start();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle = (cp.ExStyle | 0x00040000) & ~0x00000080;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                long ex = GetWindowLongPtr64(Handle, -20).ToInt64();
                SetWindowLongPtr64(Handle, -20, new IntPtr((ex | 0x40000L) & ~0x80L));
                SetWindowPos(Handle, IntPtr.Zero, -2000, 100, 160, 60, 0x0040 | 0x0010 | 0x0020);
            }
            catch { }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0112 && ((m.WParam.ToInt64() & 0xFFF0L) == 0xF060L))
            {
                allowClose = true;
                if (watchTimer != null) watchTimer.Stop();
                base.Close();
                return;
            }
            if (m.Msg == 0x0010 && watchTimer != null && watchTimer.Enabled)
            {
                // 外部 WM_CLOSE：若宿主主程序已退出则允许关闭；主程序还在时，先给自定义关闭命令标记放行
                if (allowClose)
                {
                    watchTimer.Stop();
                    base.Close();
                    return;
                }
            }
            base.WndProc(ref m);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!allowClose && e.CloseReason == CloseReason.UserClosing && watchTimer.Enabled)
            {
                e.Cancel = true;
                return;
            }
            base.OnFormClosing(e);
        }
    }
}
