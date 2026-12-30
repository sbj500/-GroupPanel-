using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace GroupPanelApp
{
    // 液态玻璃（Liquid Glass）分组弹窗：DWM 亚克力实时模糊背景 + 圆润玻璃胶囊 + 凝脂卡片，单画布自绘保证零不透明灰块
    public class PopupForm : Form
    {
        private GroupManager mgr;
        private GroupDef group;
        private int holdCount = 0;

        public bool ShownByHover = false;
        public Rectangle CurrentButtonRect = Rectangle.Empty;
        public bool suppressActivation = false;

        public string CurrentGroupName { get { return group != null ? group.name : null; } }
        public bool IsSuspended { get { return holdCount > 0; } }
        public bool DarkGlass { get; private set; }

        [DllImport("user32.dll")] private static extern bool ReleaseCapture();
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct ACCENT_POLICY { public int AccentState; public int AccentFlags; public uint GradientColor; public int AnimationId; }
        [StructLayout(LayoutKind.Sequential)]
        private struct WINDOWCOMPOSITIONATTRIBDATA { public int Attribute; public IntPtr Data; public int SizeOfData; }
        [DllImport("user32.dll")] private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WINDOWCOMPOSITIONATTRIBDATA data);
        [DllImport("user32.dll")] private static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int w, int h);
        [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        // 列表行模型（纯数据，非 HWND 控件，滚轮平滑滚动与点击命中直接基于它）
        private class RowModel
        {
            public int kind; // 0=分区标题, 1=快捷方式卡片, 2=分隔线, 3=运行窗口卡片, 4=空列表提示, 5=二级分类标题行
            public string text = "";
            public ItemDef item;
            public IntPtr hwnd = IntPtr.Zero;
            public string winTitle = "";
            public bool isIconic = false;
            public bool running = false;
            public int height;
            public int top;
            public string catName = "";
            public int itemCount = 0;
            public bool isCollapsed = false;
            public string animKey = "";
            public float visualTop = 0;
            public float visualAlpha = 1f;
        }

        // ---------- 流畅交互动画引擎状态 ----------
        private class GhostRow { public ItemDef item; public float fromY, curY, toY; public int height, clipTop; public float curAlpha = 1f; }
        private class RippleFx { public Rectangle bounds; public PointF center; public DateTime start; public int duration = 360; }

        private GpAnimClock animFrameClock; // 高精度动画节拍器（~99fps，见 GpAnimClock）
        private DateTime lastAnimTick = DateTime.Now;
        // 高精度动画时钟：用 Stopwatch 取帧间隔（DateTime.Now 只有 ~15.6ms 粒度，10ms 帧会忽快忽慢造成抖动）
        private readonly Stopwatch animClock = Stopwatch.StartNew();
        private double lastAnimTickMs = 0;
        private bool animHiResOn = false;
        private bool showAnimActive = false;
        private DateTime showAnimStart;
        private int showAnimDuration = 220;
        private Rectangle showFromRect, showToRect;
        private bool showOvershoot = true;
        private float contentAlpha = 1f;
        private float curDrawAlpha = 1f;

        private bool hideAnimActive = false;
        private bool closingApp = false;
        private DateTime hideAnimStart;
        private Rectangle hideFromRect, hideToRect;
        public bool IsClosingAnim { get { return hideAnimActive; } }

        private Dictionary<string, float> hoverVals = new Dictionary<string, float>();
        private string hoverVisualKey = "";
        private string hoverMoreVisualKey = "";
        private string pressedVisualKey = "";

        private bool mouseInForm = false;
        private PointF glowPos = new PointF(-999, -999);
        private PointF glowTarget = new PointF(-999, -999);
        private float glowStrength = 0f;
        private bool glowInited = false;

        private List<GhostRow> ghosts = new List<GhostRow>();
        private List<RippleFx> ripples = new List<RippleFx>();
        private float scrollPosF = 0f;

        private List<RowModel> rows = new List<RowModel>();
        private int contentHeight = 0;
        private int scrollOffset = 0;
        private int targetScroll = 0;
        private Timer scrollAnimTimer;

        // 命中/悬停状态
        private string hoverKey = "";
        private string pressedKey = "";

        // 固定按钮矩形（每次 OnResize / OnPaint 同步）
        private Rectangle rBtnAdd, rBtnUrl, rBtnCat, rBtnMore, rBtnClose, topDockRect;
        private Rectangle rBtnManage, rBtnRestore, rBtnPin;

        // 2.1：二级分类底栏。activeCategory=null 表示全部，空字符串表示未分类，其余为分类名
        private class CategoryTabModel { public string Key; public string Text; public Rectangle Rect; }
        private string activeCategory = null;
        private List<CategoryTabModel> categoryTabs = new List<CategoryTabModel>();
        private Rectangle categoryViewport = Rectangle.Empty, rCatPrev, rCatNext, categoryDockRect;
        private int categoryScroll = 0;
        private bool categoryOverflow = false;

        // 无边框面板边缘拉伸与尺寸记忆
        private Size customPanelSize = Size.Empty;
        private bool panelResizing = false;
        private int resizeEdges = 0; // 1=左 2=右 4=上 8=下
        private Point resizeStartMouse;
        private Rectangle resizeStartBounds;

        public void BeginHold() { holdCount++; }
        public void EndHold() { if (holdCount > 0) holdCount--; }

        protected override bool ShowWithoutActivation { get { return suppressActivation; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ClassStyle |= 0x00020000; // CS_DROPSHADOW 柔和原生投影
                cp.Style &= ~(int)(0x00040000 | 0x00800000 | 0x00C00000); // 去 WS_THICKFRAME/WS_BORDER/WS_DLGFRAME，消除非客户区灰边
                return cp;
            }
        }

        public PopupForm(GroupManager mgr)
        {
            this.mgr = mgr;
            this.DarkGlass = LoadGlassTheme();

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.Black;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            DoubleBuffered = true;
            Font = F(9.5f);
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(Program.S(400), Program.S(460));
            customPanelSize = ReadPanelSize();
            if (!customPanelSize.IsEmpty) ClientSize = customPanelSize;
            KeyPreview = true;

            try
            {
                string mainIco = Path.Combine(mgr.BaseDir, @"assets\main.ico");
                if (File.Exists(mainIco)) Icon = new Icon(mainIco);
            }
            catch { }

            scrollAnimTimer = new Timer { Interval = 50 }; // 保留字段兼容，滚动由统一动画时钟平滑驱动

            // 动画时钟在 EnsureAnimTimer 中按需创建（GpAnimClock，10ms 节拍 ≈ 100fps，实测约 99fps）

            KeyDown += delegate(object s, KeyEventArgs e) { if (e.KeyCode == Keys.Escape) Hide(); };
        }

        private int S(int v) { return Program.S(v); }

        private string GlassCfgPath { get { return Path.Combine(mgr.BaseDir, "glass.cfg"); } }
        private string PanelSizeCfgPath { get { return Path.Combine(mgr.BaseDir, "panel_size.cfg"); } }

        private Size ReadPanelSize()
        {
            try
            {
                string s = File.ReadAllText(PanelSizeCfgPath, EncodingUTF8()).Trim();
                string[] a = s.Split('x', 'X', ',');
                int w, h;
                if (a.Length == 2 && int.TryParse(a[0], out w) && int.TryParse(a[1], out h) && w >= S(320) && h >= S(300)) return new Size(w, h);
            }
            catch { }
            return Size.Empty;
        }

        private void SavePanelSize()
        {
            try { File.WriteAllText(PanelSizeCfgPath, Width.ToString() + "x" + Height.ToString(), EncodingUTF8()); } catch { }
            customPanelSize = new Size(Width, Height);
            UpdateWindowRegion();
            Invalidate(true);
        }

        private bool LoadGlassTheme()
        {
            try { return File.Exists(GlassCfgPath) && File.ReadAllText(GlassCfgPath, EncodingUTF8()).Trim().ToLowerInvariant() == "dark"; }
            catch { return false; }
        }

        private static System.Text.Encoding EncodingUTF8() { return new System.Text.UTF8Encoding(false); }

        private void ToggleGlassTheme() { SetGlassTheme(!DarkGlass); }

        public void SetGlassTheme(bool dark)
        {
            DarkGlass = dark;
            try { File.WriteAllText(GlassCfgPath, DarkGlass ? "dark" : "light", EncodingUTF8()); } catch { }
            if (IsHandleCreated)
            {
                ApplyGlassToWindow(Handle);
                RedrawWindow(Handle, IntPtr.Zero, IntPtr.Zero, 0x0001 | 0x0004 | 0x0100);
            }
            Invalidate(true);
        }

        [DllImport("user32.dll")] private static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);

        // ---------- 液态玻璃窗口背景与圆角 ----------

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyGlassToWindow(Handle);
            UpdateWindowRegion();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            UpdateWindowRegion();
            ComputeFixedButtons();
            int maxS = MaxScroll();
            if (targetScroll > maxS) targetScroll = maxS;
            if (scrollOffset > maxS) scrollOffset = maxS;
            Invalidate(true);
        }

        private int GetResizeEdges(Point pt)
        {
            int m = Math.Max(6, S(7));
            int edges = 0;
            if (pt.X <= m) edges |= 1;
            else if (pt.X >= ClientSize.Width - m) edges |= 2;
            if (pt.Y <= m) edges |= 4;
            else if (pt.Y >= ClientSize.Height - m) edges |= 8;
            return edges;
        }

        private Cursor CursorForResizeEdges(int edges)
        {
            bool l = (edges & 1) != 0, r = (edges & 2) != 0, t = (edges & 4) != 0, b = (edges & 8) != 0;
            if ((l && t) || (r && b)) return Cursors.SizeNWSE;
            if ((r && t) || (l && b)) return Cursors.SizeNESW;
            if (l || r) return Cursors.SizeWE;
            return Cursors.SizeNS;
        }

        private void UpdatePanelResize()
        {
            if (!panelResizing) return;
            Point now = Cursor.Position;
            int dx = now.X - resizeStartMouse.X, dy = now.Y - resizeStartMouse.Y;
            Rectangle b = resizeStartBounds;
            int left = b.Left, top = b.Top, right = b.Right, bottom = b.Bottom;
            if ((resizeEdges & 1) != 0) left += dx;
            if ((resizeEdges & 2) != 0) right += dx;
            if ((resizeEdges & 4) != 0) top += dy;
            if ((resizeEdges & 8) != 0) bottom += dy;

            int minW = S(320), minH = S(300);
            if (right - left < minW) { if ((resizeEdges & 1) != 0) left = right - minW; else right = left + minW; }
            if (bottom - top < minH) { if ((resizeEdges & 4) != 0) top = bottom - minH; else bottom = top + minH; }

            Rectangle wa = Screen.FromRectangle(b).WorkingArea;
            if (left < wa.Left) left = wa.Left;
            if (top < wa.Top) top = wa.Top;
            if (right > wa.Right) right = wa.Right;
            if (bottom > wa.Bottom) bottom = wa.Bottom;
            if (right - left >= minW && bottom - top >= minH) SetBounds(left, top, right - left, bottom - top);
        }

        private void UpdateWindowRegion()
        {
            if (!IsHandleCreated || Width <= 0 || Height <= 0) return;
            try
            {
                int d = S(44);
                IntPtr rgn = CreateRoundRectRgn(0, 0, Width, Height, d, d);
                SetWindowRgn(Handle, rgn, true);
                RedrawWindow(Handle, IntPtr.Zero, IntPtr.Zero, 0x0001 | 0x0400 | 0x0100);
            }
            catch { }
        }

        private void ApplyGlassToWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            try { int corner = 2; DwmSetWindowAttribute(hwnd, 33, ref corner, 4); } catch { } // DWMWCP_ROUND
            try
            {
                ACCENT_POLICY p = new ACCENT_POLICY();
                p.AccentState = 4; // ACCENT_ENABLE_ACRYLICBLURBEHIND
                p.AccentFlags = 0;
                p.GradientColor = DarkGlass ? 0x82201A14u : 0x72FFF8F0u; // 深色深蓝黑玻璃 / 浅色冰川冷白玻璃
                p.AnimationId = 0;

                WINDOWCOMPOSITIONATTRIBDATA data = new WINDOWCOMPOSITIONATTRIBDATA();
                data.Attribute = 19; // WCA_ACCENT_POLICY
                int sz = Marshal.SizeOf(typeof(ACCENT_POLICY));
                IntPtr ptr = Marshal.AllocHGlobal(sz);
                data.Data = ptr;
                data.SizeOfData = sz;

                Marshal.StructureToPtr(p, ptr, false);
                int r = SetWindowCompositionAttribute(hwnd, ref data);
                if (r == 0)
                {
                    p.AccentState = 3; // 回退普通模糊
                    Marshal.StructureToPtr(p, ptr, false);
                    SetWindowCompositionAttribute(hwnd, ref data);
                }
                Marshal.FreeHGlobal(ptr);
            }
            catch { }
        }

        // ---------- 颜色调色板（浅/深两套液态玻璃） ----------

        private Color ClrMainText { get { return DarkGlass ? Color.FromArgb(255, 241, 245, 249) : Color.FromArgb(255, 15, 23, 42); } }
        private Color ClrSubText { get { return DarkGlass ? Color.FromArgb(255, 165, 180, 205) : Color.FromArgb(255, 71, 85, 105); } }
        private Color ClrMutedText { get { return DarkGlass ? Color.FromArgb(255, 130, 146, 175) : Color.FromArgb(255, 100, 116, 139); } }
        private Color ClrCapFill { get { return DarkGlass ? Color.FromArgb(60, 255, 255, 255) : Color.FromArgb(142, 255, 255, 255); } }
        private Color ClrCapHover { get { return DarkGlass ? Color.FromArgb(105, 255, 255, 255) : Color.FromArgb(218, 255, 255, 255); } }
        private Color ClrCapPress { get { return DarkGlass ? Color.FromArgb(135, 255, 255, 255) : Color.FromArgb(245, 240, 248, 255); } }
        private Color ClrCapBorder { get { return DarkGlass ? Color.FromArgb(78, 255, 255, 255) : Color.FromArgb(190, 255, 255, 255); } }
        private Color ClrLine { get { return DarkGlass ? Color.FromArgb(52, 255, 255, 255) : Color.FromArgb(105, 255, 255, 255); } }

        private static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            GraphicsPath gp = new GraphicsPath();
            int d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            if (r.Width <= 0 || r.Height <= 0) return gp;
            if (d < 2) { gp.AddRectangle(r); gp.CloseFigure(); return gp; }
            gp.AddArc(r.X, r.Y, d, d, 180, 90);
            gp.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            gp.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            gp.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            gp.CloseFigure();
            return gp;
        }

        private void DrawTextG(Graphics g, string text, Font font, Rectangle rect, Color color, StringAlignment align)
        {
            if (string.IsNullOrEmpty(text) || rect.Width <= 0 || rect.Height <= 0) return;
            // 稳定画面使用原生 GDI 文本：整数像素布局与系统 ClearType，避免 GDI+ 小字号发虚
            if (curDrawAlpha >= 0.995f)
            {
                TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
                if (align == StringAlignment.Center) flags |= TextFormatFlags.HorizontalCenter;
                else if (align == StringAlignment.Far) flags |= TextFormatFlags.Right;
                else flags |= TextFormatFlags.Left;
                TextRenderer.DrawText(g, text, font, rect, color, flags);
                return;
            }
            // 淡入淡出期间保留 GDI+ alpha 合成，避免动画文字突然不透明
            using (StringFormat sf = new StringFormat(StringFormatFlags.NoWrap))
            {
                sf.Alignment = align;
                sf.LineAlignment = StringAlignment.Center;
                sf.Trimming = StringTrimming.EllipsisCharacter;
                System.Drawing.Text.TextRenderingHint prevHint = g.TextRenderingHint;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                using (SolidBrush b = new SolidBrush(MulA(color, curDrawAlpha))) g.DrawString(text, font, b, (RectangleF)rect, sf);
                g.TextRenderingHint = prevHint;
            }
        }

        // 整数像素字号字体：像素高度四舍五入为整数，避免小数像素高度导致字形发虚
        private Font F(float pt)
        {
            int px = (int)Math.Round(pt * 4f / 3f * Program.DpiScale);
            if (px < 12) px = 12;
            return new Font("Microsoft YaHei UI", px, FontStyle.Regular, GraphicsUnit.Pixel);
        }

        private Font F(float pt, FontStyle st)
        {
            int px = (int)Math.Round(pt * 4f / 3f * Program.DpiScale);
            if (px < 12) px = 12;
            return new Font("Microsoft YaHei UI", px, st, GraphicsUnit.Pixel);
        }

        // 绘制热路径字体缓存（每帧复用同一 Font，避免 99fps 动画时每帧大量 Font/GDI 句柄分配引发 GC 卡顿）
        private readonly Dictionary<string, Font> paintFontCache = new Dictionary<string, Font>();
        private Font FCache(float pt, FontStyle st)
        {
            int px = (int)Math.Round(pt * 4f / 3f * Program.DpiScale);
            if (px < 12) px = 12;
            string key = px.ToString() + "|" + (int)st;
            Font f;
            if (!paintFontCache.TryGetValue(key, out f))
            {
                f = new Font("Microsoft YaHei UI", px, st, GraphicsUnit.Pixel);
                paintFontCache[key] = f;
            }
            return f;
        }

        public void RefreshDpiScale()
        {
            Font oldF = Font;
            Font = F(9.5f);
            try { if (oldF != null) oldF.Dispose(); } catch { }
            // 缩放过期后清空绘制字体缓存，按新 DPI 重新创建
            try { foreach (Font cf2 in paintFontCache.Values) { try { cf2.Dispose(); } catch { } } paintFontCache.Clear(); } catch { }
            Rebuild();
            ComputeFixedButtons();
            UpdateWindowRegion();
            if (Visible && !hideAnimActive && group != null)
            {
                // 利用平滑过渡动画切换到新 DPI 尺寸，不闪屏
                ShowForGroup(group, Left + Width / 2);
            }
        }

        private Color MulA(Color c, float a)
        {
            int alpha = (int)Math.Round(c.A * Math.Max(0f, Math.Min(1f, a)));
            if (alpha < 0) alpha = 0; if (alpha > 255) alpha = 255;
            return Color.FromArgb(alpha, c.R, c.G, c.B);
        }

        private static Color LerpColor(Color a, Color b, float t)
        {
            t = Math.Max(0f, Math.Min(1f, t));
            return Color.FromArgb(
                (int)Math.Round(a.A + (b.A - a.A) * t),
                (int)Math.Round(a.R + (b.R - a.R) * t),
                (int)Math.Round(a.G + (b.G - a.G) * t),
                (int)Math.Round(a.B + (b.B - a.B) * t));
        }

        private float GetHover(string visKey)
        {
            if (string.IsNullOrEmpty(visKey)) return 0f;
            float v; return hoverVals.TryGetValue(visKey, out v) ? v : 0f;
        }

        private void DrawCapsule(Graphics g, Rectangle r, string text, bool primary)
        {
            if (r.Width <= 0 || r.Height <= 0) return;
            string bKey = KeyOfRect(r);
            float hv = GetHover(bKey);
            bool prs = pressedVisualKey == bKey;
            using (GraphicsPath gp = RoundRect(r, r.Height / 2))
            {
                Color baseC = LerpColor(ClrCapFill, ClrCapHover, hv);
                Color fill = prs ? ClrCapPress : baseC;
                if (primary && !prs) fill = LerpColor(DarkGlass ? Color.FromArgb(115, 147, 197, 255) : Color.FromArgb(185, 224, 238, 255), ClrCapHover, hv);
                using (SolidBrush b = new SolidBrush(MulA(fill, curDrawAlpha))) g.FillPath(b, gp);
                using (Pen p = new Pen(MulA(LerpColor(ClrCapBorder, Color.FromArgb(235, 255, 255, 255), hv), curDrawAlpha), 1.1f)) g.DrawPath(p, gp);

                DrawRipplesFor(g, r, gp);

                Font f = FCache(9f, primary ? FontStyle.Bold : FontStyle.Regular);
                DrawTextG(g, text, f, r, primary && !DarkGlass ? Color.FromArgb(255, 30, 64, 175) : ClrMainText, StringAlignment.Center);
            }
        }

        private string KeyOfRect(Rectangle r)
        {
            if (r == rBtnAdd) return "btn:add";
            if (r == rBtnUrl) return "btn:url";
            if (r == rBtnCat) return "btn:cat";
            if (r == rBtnMore) return "btn:more";
            if (r == rBtnClose) return "btn:close";
            if (r == rBtnManage) return "btn:manage";
            if (r == rBtnRestore) return "btn:restore";
            if (r == rBtnPin) return "btn:pin";
            return "";
        }

        // ---------- 布局计算 ----------

        private int TopBarHeight() { return S(50); }
        private int BottomBarHeight() { return S(46); }
        private int CategoryBarHeight() { return group != null && GetAllCategoryNames(group).Count > 0 ? S(54) : 0; }
        private Rectangle ListViewportRect()
        {
            int top = TopBarHeight();
            int bottom = ClientSize.Height - BottomBarHeight() - CategoryBarHeight();
            return new Rectangle(0, top, ClientSize.Width, Math.Max(0, bottom - top));
        }

        private void ComputeFixedButtons()
        {
            int by = S(11), bh = S(28);
            int x = ClientSize.Width - S(12);
            rBtnClose = new Rectangle(x - S(26), by, S(26), bh); x -= S(26) + S(5);
            rBtnMore = new Rectangle(x - S(40), by, S(40), bh); x -= S(40) + S(5);
            rBtnCat = new Rectangle(x - S(48), by, S(48), bh); x -= S(48) + S(5);
            rBtnUrl = new Rectangle(x - S(46), by, S(46), bh); x -= S(46) + S(5);
            rBtnAdd = new Rectangle(x - S(50), by, S(50), bh);
            topDockRect = new Rectangle(rBtnAdd.Left - S(6), by - S(6), rBtnClose.Right - rBtnAdd.Left + S(12), bh + S(12));

            int fy = ClientSize.Height - BottomBarHeight() + S(9);
            int manageW = S(86), restoreW = S(78), pinW = S(136), actionGap = S(10);
            int actionTotal = manageW + restoreW + pinW + actionGap * 2;
            int actionAvailable = Math.Max(S(220), ClientSize.Width - S(24));
            if (actionTotal > actionAvailable)
            {
                pinW = Math.Max(S(96), pinW - (actionTotal - actionAvailable));
                actionTotal = manageW + restoreW + pinW + actionGap * 2;
            }
            int fx = Math.Max(S(12), (ClientSize.Width - actionTotal) / 2);
            rBtnManage = new Rectangle(fx, fy, manageW, S(28)); fx += manageW + actionGap;
            rBtnRestore = new Rectangle(fx, fy, restoreW, S(28)); fx += restoreW + actionGap;
            rBtnPin = new Rectangle(fx, fy, pinW, S(28));
            LayoutCategoryTabs();
        }

        private string CategoryText(string key)
        {
            return key == null ? "全部" : (key.Length == 0 ? "未分类" : key);
        }

        private void LayoutCategoryTabs()
        {
            categoryTabs.Clear();
            categoryViewport = Rectangle.Empty;
            categoryDockRect = Rectangle.Empty;
            rCatPrev = rCatNext = Rectangle.Empty;
            categoryOverflow = false;
            int ch = CategoryBarHeight();
            if (ch <= 0) { categoryScroll = 0; return; }

            List<string> keys = new List<string>();
            keys.Add(null);
            bool hasUncat = false;
            foreach (ItemDef it in group.items) if (it != null && (it.cat ?? "").Trim().Length == 0) { hasUncat = true; break; }
            if (hasUncat || activeCategory != null && activeCategory.Length == 0) keys.Add("");
            foreach (string cn in GetAllCategoryNames(group)) keys.Add(cn);

            int gap = S(6);
            List<int> widths = new List<int>();
            int total = 0;
            using (Font mf = F(8.5f, FontStyle.Bold))
            {
                foreach (string key in keys)
                {
                    string text = CategoryText(key);
                    int tw = TextRenderer.MeasureText(text, mf).Width;
                    int twd = Math.Max(S(58), Math.Min(S(132), tw + S(26)));
                    widths.Add(twd);
                    total += twd + (widths.Count > 1 ? gap : 0);
                }
            }
            int tabY = ClientSize.Height - BottomBarHeight() - ch + S(7);
            int tabH = S(28);
            int fullAvailable = Math.Max(S(80), ClientSize.Width - S(48));
            categoryOverflow = total > fullAvailable - S(20);
            int available = Math.Max(S(30), fullAvailable - S(20) - (categoryOverflow ? S(52) : 0));
            int maxScroll = Math.Max(0, total - available);
            if (categoryScroll > maxScroll) categoryScroll = maxScroll;
            if (categoryScroll < 0) categoryScroll = 0;

            int dockWidth = categoryOverflow ? fullAvailable : Math.Min(fullAvailable, total + S(20));
            int dockX = (ClientSize.Width - dockWidth) / 2;
            int x = dockX + S(10) - categoryScroll;
            for (int i = 0; i < keys.Count; i++)
            {
                categoryTabs.Add(new CategoryTabModel { Key = keys[i], Text = CategoryText(keys[i]), Rect = new Rectangle(x, tabY, widths[i], tabH) });
                x += widths[i] + gap;
            }
            categoryDockRect = new Rectangle(dockX, tabY - S(6), dockWidth, tabH + S(12));
            categoryViewport = new Rectangle(dockX + S(4), tabY - S(3), Math.Max(0, dockWidth - S(8) - (categoryOverflow ? S(52) : 0)), tabH + S(6));
            if (categoryOverflow)
            {
                int ax = categoryDockRect.Right - S(10) - S(24);
                rCatNext = new Rectangle(ax, tabY, S(24), tabH);
                rCatPrev = new Rectangle(ax - S(26), tabY, S(24), tabH);
            }
        }

        private void LayoutRowPositions()
        {
            int y = S(2);
            for (int i = 0; i < rows.Count; i++)
            {
                rows[i].top = y;
                if (string.IsNullOrEmpty(rows[i].animKey))
                {
                    RowModel r = rows[i];
                    if (r.kind == 1) r.animKey = "it:" + (r.item != null ? r.item.name : r.text);
                    else if (r.kind == 3) r.animKey = "win:" + r.hwnd.ToInt64().ToString();
                    else if (r.kind == 5) r.animKey = "cat:" + (r.catName ?? "");
                    else if (r.kind == 4) r.animKey = "empty:" + (r.catName ?? r.text);
                    else r.animKey = "sec:" + r.kind + ":" + r.text;
                }
                int gap = (rows[i].kind == 1 || rows[i].kind == 3) ? S(5) : 0;
                y += rows[i].height + gap;
            }
            contentHeight = y + S(6);
        }

        private int MaxScroll()
        {
            int viewH = ListViewportRect().Height - S(8);
            return Math.Max(0, contentHeight - viewH);
        }

        private List<string> GetAllCategoryNames(GroupDef g)
        {
            List<string> list = new List<string>();
            if (g == null) return list;
            if (g.cats == null) g.cats = new List<string>();
            foreach (string c in g.cats)
            {
                string cc = (c ?? "").Trim();
                if (cc.Length > 0 && !list.Contains(cc)) list.Add(cc);
            }
            foreach (ItemDef it in g.items)
            {
                if (it == null) continue;
                string cc = (it.cat ?? "").Trim();
                if (cc.Length > 0 && !list.Contains(cc)) list.Add(cc);
            }
            return list;
        }

        private bool AddCategoryRowItems(List<ItemDef> source, string catName, int cardH)
        {
            List<ItemDef> sub = new List<ItemDef>();
            foreach (ItemDef it in source)
            {
                string ic = (it.cat ?? "").Trim();
                if (string.IsNullOrEmpty(catName) ? ic.Length == 0 : string.Equals(ic, catName, StringComparison.OrdinalIgnoreCase))
                    sub.Add(it);
            }
            if (string.IsNullOrEmpty(catName) && sub.Count == 0) return false; // 未分类为空时不显示空未分类条

            bool collapsed = IsCatCollapsed(catName);

            rows.Add(new RowModel
            {
                kind = 5,
                catName = string.IsNullOrEmpty(catName) ? "" : catName,
                text = string.IsNullOrEmpty(catName) ? "未分类" : catName,
                itemCount = sub.Count,
                isCollapsed = collapsed,
                height = S(36)
            });

            if (!collapsed)
            {
                if (sub.Count == 0)
                {
                    rows.Add(new RowModel { kind = 4, text = "空分类：点本行右侧「···」添加软件或网址到此分类", height = S(34) });
                }
                foreach (ItemDef it in sub)
                {
                    bool running = false;
                    try { running = it.type != "url" && mgr.IsItemRunning(it); } catch { }
                    rows.Add(new RowModel { kind = 1, item = it, running = running, text = it.name, height = cardH });
                }
            }
            return true;
        }

        private bool ItemInActiveCategory(ItemDef it)
        {
            if (it == null) return false;
            if (activeCategory == null) return true; // 全部
            string ic = (it.cat ?? "").Trim();
            if (activeCategory.Length == 0) return ic.Length == 0; // 未分类
            return string.Equals(ic, activeCategory, StringComparison.OrdinalIgnoreCase);
        }

        private List<ItemDef> GetVisibleGroupItems()
        {
            List<ItemDef> list = new List<ItemDef>();
            if (group == null) return list;
            foreach (ItemDef it in group.items) if (ItemInActiveCategory(it)) list.Add(it);
            return list;
        }

        public void Rebuild()
        {
            List<RowModel> oldRowsSnapshot = new List<RowModel>(rows);
            rows.Clear();
            if (group == null) return;
            if (group.cats == null) group.cats = new List<string>();
            if (group.collapsedCats == null) group.collapsedCats = new List<string>();
            foreach (ItemDef it in group.items) if (it != null && it.cat == null) it.cat = "";

            List<string> catNames = GetAllCategoryNames(group);
            if (catNames.Count == 0) activeCategory = null;
            if (activeCategory != null && activeCategory.Length > 0)
            {
                bool valid = false;
                foreach (string cn in catNames) if (string.Equals(cn, activeCategory, StringComparison.OrdinalIgnoreCase)) { valid = true; break; }
                if (!valid) activeCategory = null;
            }
            List<ItemDef> visibleItems = GetVisibleGroupItems();
            int cardH = S(45);
            int secH = S(24);

            // 正在运行的程序优先放在内容区顶部，方便一眼看到并切回原窗口
            List<KeyValuePair<ItemDef, IntPtr>> runningWins = new List<KeyValuePair<ItemDef, IntPtr>>();
            HashSet<IntPtr> seenHwnd = new HashSet<IntPtr>();
            try
            {
                foreach (ItemDef it in visibleItems)
                {
                    if (it.type != "app") continue;
                    foreach (IntPtr h in mgr.FindItemWindows(it))
                    {
                        if (seenHwnd.Contains(h)) continue;
                        seenHwnd.Add(h);
                        runningWins.Add(new KeyValuePair<ItemDef, IntPtr>(it, h));
                        if (runningWins.Count >= 24) break;
                    }
                    if (runningWins.Count >= 24) break;
                }
            }
            catch { }

            if (runningWins.Count > 0)
            {
                rows.Add(new RowModel { kind = 0, text = "正在运行（点击切回原窗口）", height = secH });
                foreach (KeyValuePair<ItemDef, IntPtr> kv in runningWins)
                {
                    string wt = NativeHelper.GetTitle(kv.Value);
                    if (string.IsNullOrWhiteSpace(wt)) wt = kv.Key.name;
                    rows.Add(new RowModel { kind = 3, item = kv.Key, hwnd = kv.Value, winTitle = wt, isIconic = Win32.IsIconic(kv.Value), height = S(44) });
                }
                rows.Add(new RowModel { kind = 2, height = S(14) });
            }

            string sectionTitle = activeCategory == null ? "全部软件" : (activeCategory.Length == 0 ? "未分类" : activeCategory);
            rows.Add(new RowModel { kind = 0, text = sectionTitle, height = secH });
            if (visibleItems.Count == 0)
            {
                rows.Add(new RowModel { kind = 4, text = "此分类暂无软件，可右键底栏分类添加软件或网址", height = S(46) });
            }
            foreach (ItemDef it in visibleItems)
            {
                bool running = false;
                try { running = it.type != "url" && mgr.IsItemRunning(it); } catch { }
                rows.Add(new RowModel { kind = 1, item = it, running = running, text = it.name, height = cardH });
            }

            LayoutRowPositions();
            int maxS = MaxScroll();
            if (targetScroll > maxS) targetScroll = maxS;
            if (scrollOffset > maxS) scrollOffset = maxS;
            ApplyReflowAfterLayout(oldRowsSnapshot, Visible && !hideAnimActive);
            if (!AnimRunning) scrollPosF = scrollOffset;
            if (IsHandleCreated) Invalidate(true);
        }

        private int MeasureContentHeight()
        {
            return TopBarHeight() + contentHeight + BottomBarHeight() + CategoryBarHeight() + S(8);
        }

        // ---------- 展示入口（保持原公开接口签名） ----------

        public void ShowForGroup(GroupDef g, int anchorX)
        {
            if (group == null || !string.Equals(group.name, g.name, StringComparison.OrdinalIgnoreCase)) { activeCategory = null; categoryScroll = 0; }
            group = g;
            ShownByHover = false;
            suppressActivation = false;
            CurrentButtonRect = Rectangle.Empty;
            scrollOffset = 0; targetScroll = 0;
            Rebuild();
            ComputeFixedButtons();

            Rectangle tb = TaskbarWatcher.GetTaskbarRect();
            int taskbarTop = tb.Height > 0 ? tb.Y : Screen.PrimaryScreen.WorkingArea.Bottom;
            int maxH = Math.Max(S(200), taskbarTop - S(24) - Screen.PrimaryScreen.WorkingArea.Top);
            int wantH = MeasureContentHeight();
            int minH = Math.Min(S(250), maxH);
            int h = customPanelSize.IsEmpty ? Math.Min(Math.Max(minH, wantH), maxH) : Math.Min(Math.Max(minH, customPanelSize.Height), maxH);

            Screen scr = Screen.FromPoint(new Point(anchorX > 0 ? anchorX : Screen.PrimaryScreen.Bounds.Width / 2, taskbarTop - 10));
            Rectangle b = scr.Bounds;
            int dw = customPanelSize.IsEmpty ? S(400) : customPanelSize.Width; // 使用用户上次拉伸的外宽；未自定义时用默认宽度
            dw = Math.Min(dw, b.Width - 16);
            int x = anchorX > 0 ? (anchorX - dw / 2) : (b.Left + (b.Width - dw) / 2);
            x = Math.Max(b.Left + 8, Math.Min(x, b.Right - dw - 8));
            int y = taskbarTop - h - S(8);
            if (y < b.Top + 8) y = b.Top + 8;
            StartShowAnimation(new Rectangle(x, y, dw, h), false, true);
        }

        public void ShowAboveRect(GroupDef g, Rectangle btnRect, bool fromHover)
        {
            bool wasVisible = Visible && !hideAnimActive && string.Equals(CurrentGroupName, g.name, StringComparison.OrdinalIgnoreCase);
            if (wasVisible && fromHover) { CurrentButtonRect = btnRect; ShownByHover = true; return; }
            if (group == null || !string.Equals(group.name, g.name, StringComparison.OrdinalIgnoreCase)) { activeCategory = null; categoryScroll = 0; }
            group = g;
            ShownByHover = fromHover;
            suppressActivation = fromHover;
            CurrentButtonRect = btnRect;
            if (!wasVisible) { scrollOffset = 0; targetScroll = 0; }
            Rebuild();
            ComputeFixedButtons();

            Rectangle tb = TaskbarWatcher.GetTaskbarRect();
            int taskbarTop = tb.Height > 0 ? tb.Y : btnRect.Y;
            if (taskbarTop <= 0) taskbarTop = Screen.PrimaryScreen.WorkingArea.Bottom;

            int maxH = Math.Max(S(200), taskbarTop - S(24) - Screen.PrimaryScreen.WorkingArea.Top);
            int minH = Math.Min(S(250), maxH);
            int h = customPanelSize.IsEmpty ? Math.Min(Math.Max(minH, MeasureContentHeight()), maxH) : Math.Min(Math.Max(minH, customPanelSize.Height), maxH);

            Screen scr = Screen.FromRectangle(btnRect);
            Rectangle b = scr.Bounds;
            int centerX = btnRect.Width > 0 ? (btnRect.Left + btnRect.Width / 2) : (b.Left + b.Width / 2);
            int dw = customPanelSize.IsEmpty ? S(400) : customPanelSize.Width; // 使用用户上次拉伸的外宽
            dw = Math.Min(dw, b.Width - 16);
            int x = wasVisible ? (Left + (Width - dw) / 2) : (centerX - dw / 2);
            x = Math.Max(b.Left + 8, Math.Min(x, b.Right - dw - 8));
            int y = taskbarTop - h - S(10);
            if (y < b.Top + 8) y = b.Top + 8;
            StartShowAnimation(new Rectangle(x, y, dw, h), fromHover, !wasVisible);
        }

        // ---------- 滚动支持（支持鼠标在弹窗任意位置滚轮） ----------

        public bool TryScrollWheel(Point screenPt, int delta)
        {
            if (!Visible) return false;
            Rectangle clientScr = new Rectangle(PointToScreen(Point.Empty), ClientSize);
            if (!clientScr.Contains(screenPt)) return false;
            Point clientPt = PointToClient(screenPt);
            if (CategoryBarHeight() > 0 && new Rectangle(0, ClientSize.Height - BottomBarHeight() - CategoryBarHeight(), ClientSize.Width, CategoryBarHeight()).Contains(clientPt)) DoCategoryWheel(delta);
            else DoWheel(delta);
            return true;
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (CategoryBarHeight() > 0 && new Rectangle(0, ClientSize.Height - BottomBarHeight() - CategoryBarHeight(), ClientSize.Width, CategoryBarHeight()).Contains(e.Location)) DoCategoryWheel(e.Delta);
            else DoWheel(e.Delta);
        }

        private void DoCategoryWheel(int delta)
        {
            categoryScroll += delta < 0 ? S(72) : -S(72);
            ComputeFixedButtons();
            Invalidate();
        }

        private void DoWheel(int delta)
        {
            if (showAnimActive) FinishShowImmediately();
            int maxS = MaxScroll();
            if (maxS <= 0) return;
            int notches = Math.Abs(delta) / 120;
            if (notches == 0) notches = 1;
            int step = S(48) * notches;
            targetScroll = delta < 0 ? Math.Min(maxS, targetScroll + step) : Math.Max(0, targetScroll - step);
            EnsureAnimTimer();
        }

        // ---------- 鼠标命中与交互 ----------

        private Rectangle RowRectAt(RowModel rm, int scroll)
        {
            return new Rectangle(S(12), TopBarHeight() + S(4) + (int)Math.Round(rm.visualTop) - scroll, ClientSize.Width - S(24), rm.height);
        }

        private string HitTest(Point pt)
        {
            ComputeFixedButtons();
            if (rBtnAdd.Contains(pt)) return "btn:add";
            if (rBtnUrl.Contains(pt)) return "btn:url";
            if (rBtnCat.Contains(pt)) return "btn:cat";
            if (rBtnMore.Contains(pt)) return "btn:more";
            if (rBtnClose.Contains(pt)) return "btn:close";
            if (rBtnManage.Contains(pt)) return "btn:manage";
            if (rBtnRestore.Contains(pt)) return "btn:restore";
            if (rBtnPin.Contains(pt)) return "btn:pin";
            if (rCatPrev.Contains(pt)) return "catnav:prev";
            if (rCatNext.Contains(pt)) return "catnav:next";
            if (categoryViewport.Contains(pt))
            {
                for (int i = 0; i < categoryTabs.Count; i++) if (categoryTabs[i].Rect.Contains(pt)) return "catbar:" + i.ToString();
            }

            Rectangle vp = ListViewportRect();
            if (vp.Contains(pt))
            {
                for (int i = 0; i < rows.Count; i++)
                {
                    RowModel rm = rows[i];
                    Rectangle cardR = RowRectAt(rm, scrollOffset);
                    if (pt.Y >= cardR.Top && pt.Y < cardR.Top + rm.height)
                    {
                        if (rm.kind == 1 || rm.kind == 3)
                        {
                            if (rm.kind == 1 && pt.X >= cardR.Right - S(38)) return "edit:" + i.ToString();
                            return "row:" + i.ToString();
                        }
                        if (rm.kind == 5)
                        {
                            if (pt.X >= cardR.Right - S(38)) return "catedit:" + i.ToString();
                            return "cat:" + i.ToString();
                        }
                        return "";
                    }
                }
            }

            if (pt.Y < TopBarHeight()) return "header";
            return "";
        }

        private string VisualKeyForHit(string k, out string moreKey)
        {
            moreKey = "";
            if (string.IsNullOrEmpty(k)) return "";
            if (k.StartsWith("row:") || k.StartsWith("edit:") || k.StartsWith("cat:") || k.StartsWith("catedit:"))
            {
                int idx; if (!int.TryParse(k.Split(':')[1], out idx)) return "";
                if (idx < 0 || idx >= rows.Count) return "";
                string ak = rows[idx].animKey;
                if (k.StartsWith("edit:") || k.StartsWith("catedit:")) { moreKey = ak; return ""; }
                return ak;
            }
            if (k.StartsWith("btn:") || k.StartsWith("catbar:") || k.StartsWith("catnav:")) return k;
            return "";
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (panelResizing)
            {
                Cursor = CursorForResizeEdges(resizeEdges);
                UpdatePanelResize();
                return;
            }
            int edge = GetResizeEdges(e.Location);
            if (edge != 0)
            {
                Cursor = CursorForResizeEdges(edge);
                hoverKey = ""; hoverVisualKey = ""; hoverMoreVisualKey = "";
                return;
            }
            string k = HitTest(e.Location);
            string mk;
            string vk = VisualKeyForHit(k, out mk);
            bool changed = (hoverKey != k) || (hoverVisualKey != vk) || (hoverMoreVisualKey != mk);
            hoverKey = k; hoverVisualKey = vk; hoverMoreVisualKey = mk;

            mouseInForm = ClientRectangle.Contains(e.Location);
            glowTarget = new PointF(e.X, e.Y);
            if (!glowInited) { glowPos = glowTarget; glowInited = true; }

            if (changed) Invalidate();
            EnsureAnimTimer();
            if (k == "header") Cursor = Cursors.SizeAll;
            else if (k.StartsWith("btn:") || k.StartsWith("edit:") || k.StartsWith("row:") || k.StartsWith("cat:") || k.StartsWith("catedit:") || k.StartsWith("catbar:") || k.StartsWith("catnav:")) Cursor = Cursors.Hand;
            else Cursor = Cursors.Default;
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (panelResizing) return;
            hoverKey = ""; hoverVisualKey = ""; hoverMoreVisualKey = "";
            pressedKey = ""; mouseInForm = false;
            EnsureAnimTimer();
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (showAnimActive) FinishShowImmediately();
            if (hideAnimActive) return;
            int edge = GetResizeEdges(e.Location);
            if (e.Button == MouseButtons.Left && edge != 0)
            {
                panelResizing = true;
                resizeEdges = edge;
                resizeStartMouse = Cursor.Position;
                resizeStartBounds = Bounds;
                Capture = true;
                Cursor = CursorForResizeEdges(edge);
                return;
            }
            string k = HitTest(e.Location);

            if (e.Button == MouseButtons.Left)
            {
                pressedKey = k;
                string mk;
                pressedVisualKey = VisualKeyForHit(k, out mk);
                if (string.IsNullOrEmpty(pressedVisualKey)) pressedVisualKey = mk;
                // 点击涟漪（按钮与分类标题立即播放）
                Rectangle rippleBounds = Rectangle.Empty;
                if (k.StartsWith("btn:")) { ComputeFixedButtons(); rippleBounds = RectForButtonKey(k); }
                else if (k.StartsWith("cat:") || k.StartsWith("catedit:") || k.StartsWith("edit:"))
                {
                    int ridx; if (int.TryParse(k.Split(':')[1], out ridx) && ridx >= 0 && ridx < rows.Count) rippleBounds = RowRectAt(rows[ridx], scrollOffset);
                }
                if (!rippleBounds.IsEmpty) AddRipple(rippleBounds, new PointF(e.X, e.Y));
                EnsureAnimTimer();
                Invalidate();
                if (k == "header")
                {
                    pressedKey = ""; pressedVisualKey = "";
                    ReleaseCapture();
                    SendMessage(Handle, 0x00A1, (IntPtr)2, IntPtr.Zero);
                    return;
                }
                ExecuteHit(k, false);
            }
            else if (e.Button == MouseButtons.Right)
            {
                if (k.StartsWith("row:") || k.StartsWith("edit:"))
                {
                    int idx; if (!int.TryParse(k.Split(':')[1], out idx)) return;
                    if (idx >= 0 && idx < rows.Count && rows[idx].item != null)
                    {
                        ShowItemMenu(rows[idx].item, PointToScreen(e.Location));
                    }
                }
                else if (k.StartsWith("catbar:"))
                {
                    int idx; if (!int.TryParse(k.Substring(7), out idx) || idx < 0 || idx >= categoryTabs.Count) return;
                    string catKey = categoryTabs[idx].Key;
                    if (catKey != null) ShowCategoryMenu(catKey, PointToScreen(e.Location));
                }
                else if (k.StartsWith("cat:") || k.StartsWith("catedit:"))
                {
                    int idx; if (!int.TryParse(k.Split(':')[1], out idx)) return;
                    if (idx >= 0 && idx < rows.Count)
                        ShowCategoryMenu(rows[idx].catName, PointToScreen(e.Location));
                }
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (panelResizing)
            {
                panelResizing = false;
                resizeEdges = 0;
                SavePanelSize();
                ComputeFixedButtons();
                Invalidate(true);
                return;
            }
            pressedKey = "";
            pressedVisualKey = "";
            hoverKey = HitTest(e.Location);
            EnsureAnimTimer();
            Invalidate();
        }

        private void ExecuteHit(string k, bool fromKeyboard)
        {
            if (string.IsNullOrEmpty(k)) return;
            try
            {
                if (k == "btn:add") { AddShortcutFiles(); return; }
                if (k == "btn:url") { AddUrl(); return; }
                if (k == "btn:cat") { AddCategory(); return; }
                if (k == "btn:more")
                {
                    Point p = new Point(this.Left + rBtnMore.Left, this.Top + TopBarHeight() + S(6));
                    ShowMainMenu(p);
                    return;
                }
                if (k == "btn:close") { Hide(); return; }
                if (k == "btn:manage")
                {
                    Point p = new Point(this.Left + rBtnManage.Left, this.Top + TopBarHeight() + S(14));
                    ShowMainMenu(p);
                    return;
                }
                if (k == "btn:restore") { mgr.RestoreAllHidden(); Rebuild(); return; }
                if (k == "btn:pin") { ShowPinGuide(); return; }
                if (k == "catnav:prev" || k == "catnav:next")
                {
                    categoryScroll += k == "catnav:next" ? S(160) : -S(160);
                    ComputeFixedButtons();
                    Invalidate();
                    return;
                }
                if (k.StartsWith("catbar:"))
                {
                    int idx; if (!int.TryParse(k.Substring(7), out idx) || idx < 0 || idx >= categoryTabs.Count) return;
                    activeCategory = categoryTabs[idx].Key;
                    scrollOffset = 0; targetScroll = 0; scrollPosF = 0;
                    Rebuild();
                    return;
                }

                if (k.StartsWith("edit:"))
                {
                    int idx; if (!int.TryParse(k.Substring(5), out idx)) return;
                    if (idx < 0 || idx >= rows.Count || rows[idx].item == null) return;
                    RowModel rm = rows[idx];
                    Rectangle cr = RowRectAt(rm, scrollOffset);
                    ShowItemMenu(rm.item, PointToScreen(new Point(cr.Right - S(60), cr.Top + rm.height - S(4))));
                    return;
                }
                if (k.StartsWith("catedit:"))
                {
                    int idx; if (!int.TryParse(k.Substring(8), out idx)) return;
                    if (idx < 0 || idx >= rows.Count) return;
                    RowModel rm = rows[idx];
                    Rectangle cr = RowRectAt(rm, scrollOffset);
                    ShowCategoryMenu(rm.catName, PointToScreen(new Point(cr.Right - S(60), cr.Top + rm.height - S(4))));
                    return;
                }
                if (k.StartsWith("cat:"))
                {
                    int idx; if (!int.TryParse(k.Substring(4), out idx)) return;
                    if (idx < 0 || idx >= rows.Count) return;
                    ToggleCategoryCollapsed(rows[idx].catName);
                    return;
                }
                if (k.StartsWith("row:"))
                {
                    int idx; if (!int.TryParse(k.Substring(4), out idx)) return;
                    if (idx < 0 || idx >= rows.Count) return;
                    RowModel rm = rows[idx];
                    if (rm.item == null) return;
                    IntPtr targetH = rm.kind == 3 ? rm.hwnd : IntPtr.Zero;
                    ItemDef captured = rm.item;
                    HideNow();
                    if (Program.TabMode && captured.type != "url" && group != null)
                        TabShellManager.OpenOrActivateItem(mgr, group, captured, targetH);
                    else
                        mgr.OpenItem(captured, targetH);
                    return;
                }
            }
            catch { }
        }

        // ---------- 绘制液态玻璃画面 ----------

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            // 不擦除不透明底色，交由 OnPaint 的 SourceCopy 清透明像素让亚克力模糊透出
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0014) { m.Result = new IntPtr(1); return; } // WM_ERASEBKGND
            if (m.Msg == GpAnimClock.WM_TICK)
            {
                try { if (animFrameClock != null) animFrameClock.Dispatch(); } catch { }
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit; // ClearType 子像素渲染 + 网格拟合，提升玻璃界面小字号清晰度

            g.CompositingMode = CompositingMode.SourceCopy;
            g.Clear(Color.FromArgb(0, 0, 0, 0));
            g.CompositingMode = CompositingMode.SourceOver;

            ComputeFixedButtons();
            int w = ClientSize.Width, h = ClientSize.Height;
            curDrawAlpha = contentAlpha;

            // 玻璃表面顶部折射高光渐变
            using (LinearGradientBrush gb = new LinearGradientBrush(
                new Point(0, 0), new Point(0, h),
                MulA(DarkGlass ? Color.FromArgb(36, 255, 255, 255) : Color.FromArgb(50, 255, 255, 255), contentAlpha),
                MulA(DarkGlass ? Color.FromArgb(8, 255, 255, 255) : Color.FromArgb(10, 220, 240, 255), contentAlpha)))
                g.FillRectangle(gb, 0, 0, w, h);

            // 液态玻璃边缘高光折射描边（圆角对齐 Region）
            Rectangle outer = new Rectangle(1, 1, w - 3, h - 3);
            using (GraphicsPath ogp = RoundRect(outer, S(21)))
            using (Pen op = new Pen(MulA(DarkGlass ? Color.FromArgb(95, 255, 255, 255) : Color.FromArgb(215, 255, 255, 255), contentAlpha), 1.5f))
                g.DrawPath(op, ogp);
            // 内侧细柔光边，增强玻璃厚度感
            Rectangle inner = new Rectangle(S(3), S(3), w - S(6), h - S(6));
            using (GraphicsPath igp = RoundRect(inner, S(19)))
            using (Pen ip = new Pen(MulA(Color.FromArgb(45, 255, 255, 255), contentAlpha), 1f))
                g.DrawPath(ip, igp);

            // ===== 顶栏 =====
            Rectangle grpBadge = new Rectangle(S(16), S(18), S(14), S(14));
            Color badgeColor = Color.FromArgb(59, 130, 246);
            try { if (group != null && !string.IsNullOrEmpty(group.color)) badgeColor = ColorTranslator.FromHtml(group.color); } catch { }
            using (GraphicsPath bgp = RoundRect(grpBadge, S(5)))
            using (SolidBrush bb = new SolidBrush(MulA(badgeColor, contentAlpha))) g.FillPath(bb, bgp);

            string gname = group != null ? group.name : "分组";
            int lblRight = topDockRect.Left - S(8);
            DrawTextG(g, gname, FCache(11f, FontStyle.Bold), new Rectangle(grpBadge.Right + S(8), 0, Math.Max(40, lblRight - grpBadge.Right - S(8)), TopBarHeight()), ClrMainText, StringAlignment.Near);

            DrawFloatingDock(g, topDockRect);
            DrawDockItem(g, rBtnAdd, "+ 添加", "btn:add", false);
            DrawDockItem(g, rBtnUrl, "+ 网址", "btn:url", false);
            DrawDockItem(g, rBtnCat, "+ 分类", "btn:cat", false);
            DrawDockItem(g, rBtnMore, "设置", "btn:more", false);
            DrawDockItem(g, rBtnClose, "×", "btn:close", false);

            // ===== 列表卡片（裁剪到列表视口内，带平滑滚动） =====
            Rectangle vp = ListViewportRect();
            System.Drawing.Drawing2D.GraphicsState savedState = g.Save();
            g.SetClip(new Rectangle(0, vp.Y, w, vp.Height - 1));

            // 液态光标环境光晕：卡片下方跟随指针移动的柔和径向光斑
            if (glowStrength > 0.01f)
            {
                using (GraphicsPath glowPath = new GraphicsPath())
                {
                    float rad = S(210);
                    glowPath.AddEllipse(glowPos.X - rad, glowPos.Y - rad, rad * 2f, rad * 2f);
                    using (PathGradientBrush pgb = new PathGradientBrush(glowPath))
                    {
                        int ca = (int)Math.Round((DarkGlass ? 36 : 80) * glowStrength * contentAlpha);
                        pgb.CenterColor = Color.FromArgb(ca, 255, 255, 255);
                        pgb.SurroundColors = new Color[] { Color.FromArgb(0, 255, 255, 255) };
                        g.FillEllipse(pgb, glowPos.X - rad, glowPos.Y - rad, rad * 2f, rad * 2f);
                    }
                }
            }

            Font secFont = FCache(8f, FontStyle.Regular);
            Font nameFont = FCache(10f, FontStyle.Bold);
            Font winFont = FCache(9.5f, FontStyle.Regular);
            Font tagFont = FCache(8f, FontStyle.Regular);

            foreach (RowModel rm in rows)
            {
                Rectangle r = RowRectAt(rm, scrollOffset);
                curDrawAlpha = contentAlpha * Math.Max(0f, Math.Min(1f, rm.visualAlpha));
                if (r.Bottom < vp.Y - S(6) || r.Top > vp.Bottom + S(6)) continue;

                if (rm.kind == 0)
                {
                    DrawTextG(g, rm.text, secFont, new Rectangle(r.Left + S(6), r.Top, r.Width - S(12), r.Height), ClrSubText, StringAlignment.Near);
                }
                else if (rm.kind == 4)
                {
                    DrawTextG(g, rm.text, FCache(8.5f, FontStyle.Regular), new Rectangle(r.Left + S(8), r.Top, r.Width - S(16), r.Height), ClrMutedText, StringAlignment.Near);
                }
                else if (rm.kind == 2)
                {
                    using (Pen lp = new Pen(MulA(ClrLine, curDrawAlpha), 1f)) g.DrawLine(lp, r.Left + S(8), r.Top + r.Height / 2, r.Right - S(8), r.Top + r.Height / 2);
                }
                else if (rm.kind == 1)
                {
                    DrawItemCard(g, r, rm, nameFont, tagFont);
                }
                else if (rm.kind == 3)
                {
                    DrawWindowCard(g, r, rm, winFont, tagFont);
                }
                else if (rm.kind == 5)
                {
                    DrawCategoryHeader(g, r, rm);
                }
            }

            // 折叠收拢中的卡片残影（裁剪到父分类条下缘以下，向上滑进分类条）
            if (ghosts.Count > 0)
            {
                for (int gi = 0; gi < ghosts.Count; gi++)
                {
                    GhostRow gh = ghosts[gi];
                    if (gh.item == null || gh.curAlpha <= 0.01f) continue;
                    int clipScreenY = Math.Max(vp.Y, TopBarHeight() + S(4) + gh.clipTop - scrollOffset);
                    if (clipScreenY >= vp.Bottom - 2) continue;
                    System.Drawing.Drawing2D.GraphicsState ghSt = g.Save();
                    g.SetClip(new Rectangle(0, clipScreenY, w, vp.Bottom - clipScreenY));
                    curDrawAlpha = contentAlpha * Math.Max(0f, Math.Min(1f, gh.curAlpha));
                    int gy = TopBarHeight() + S(4) + (int)Math.Round(gh.curY) - scrollOffset;
                    Rectangle gr = new Rectangle(S(12), gy, ClientSize.Width - S(24), gh.height);
                    RowModel tmpRm = new RowModel { kind = 1, item = gh.item, text = gh.item.name, height = gh.height, running = false, animKey = "__ghost__" };
                    DrawItemCard(g, gr, tmpRm, nameFont, tagFont);
                    g.Restore(ghSt);
                }
            }
            curDrawAlpha = contentAlpha;

                        g.Restore(savedState);

            // 自绘细玻璃滚动条
            int maxS = MaxScroll();
            if (maxS > 0)
            {
                int trackH = vp.Height - S(14);
                int thumbH = Math.Max(S(28), (int)((double)trackH * trackH / Math.Max(1, contentHeight)));
                int thumbY = vp.Y + S(7) + (int)((double)(trackH - thumbH) * scrollOffset / Math.Max(1, maxS));
                Rectangle thumbR = new Rectangle(w - S(10), thumbY, S(4), thumbH);
                using (GraphicsPath tgp = RoundRect(thumbR, S(4)))
                using (SolidBrush tb = new SolidBrush(MulA(DarkGlass ? Color.FromArgb(110, 255, 255, 255) : Color.FromArgb(105, 71, 85, 105), contentAlpha)))
                    g.FillPath(tb, tgp);
            }

            // ===== 二级分类底栏 =====
            DrawBottomCategoryBar(g);

            // ===== 底部固定操作栏（居中，与悬浮 Dock 保持同一视觉轴线） =====
            DrawCapsule(g, rBtnManage, "管理分组", false);
            DrawCapsule(g, rBtnRestore, "恢复图标", false);
            DrawCapsule(g, rBtnPin, "如何固定到任务栏", false);
            curDrawAlpha = 1f;
        }

        private void DrawBottomCategoryBar(Graphics g)
        {
            int ch = CategoryBarHeight();
            if (ch <= 0 || categoryDockRect.IsEmpty) return;
            curDrawAlpha = contentAlpha;

            DrawFloatingDock(g, categoryDockRect);

            GraphicsState saved = g.Save();
            if (!categoryViewport.IsEmpty) g.SetClip(categoryViewport);
            for (int i = 0; i < categoryTabs.Count; i++)
            {
                CategoryTabModel tab = categoryTabs[i];
                bool active = tab.Key == null ? activeCategory == null : string.Equals(tab.Key, activeCategory ?? "", StringComparison.OrdinalIgnoreCase);
                DrawDockItem(g, tab.Rect, tab.Text, "catbar:" + i.ToString(), active);
            }
            g.Restore(saved);
            if (categoryOverflow)
            {
                DrawDockItem(g, rCatPrev, "‹", "catnav:prev", false);
                DrawDockItem(g, rCatNext, "›", "catnav:next", false);
            }
            curDrawAlpha = contentAlpha;
        }

        private void DrawFloatingDock(Graphics g, Rectangle dockRect)
        {
            if (dockRect.IsEmpty) return;
            // 上下工具条共用：缩宽圆角玻璃底板与柔和投影
            for (int i = 3; i >= 1; i--)
            {
                Rectangle sr = new Rectangle(dockRect.X, dockRect.Y + S(i), dockRect.Width, dockRect.Height);
                using (GraphicsPath sp = RoundRect(sr, sr.Height / 2))
                using (SolidBrush sb = new SolidBrush(MulA(Color.FromArgb(DarkGlass ? 18 : 9, 0, 0, 0), contentAlpha))) g.FillPath(sb, sp);
            }
            using (GraphicsPath dp = RoundRect(dockRect, dockRect.Height / 2))
            {
                Color dockFill = DarkGlass ? Color.FromArgb(142, 24, 31, 43) : Color.FromArgb(158, 255, 255, 255);
                using (SolidBrush db = new SolidBrush(MulA(dockFill, contentAlpha))) g.FillPath(db, dp);
                Color dockBorder = DarkGlass ? Color.FromArgb(78, 255, 255, 255) : Color.FromArgb(175, 255, 255, 255);
                using (Pen pen = new Pen(MulA(dockBorder, contentAlpha), 1f)) g.DrawPath(pen, dp);
            }
        }

        private void DrawDockItem(Graphics g, Rectangle r, string text, string visualKey, bool active)
        {
            if (r.Width <= 0 || r.Height <= 0) return;
            float hv = GetHover(visualKey);
            bool pressed = pressedVisualKey == visualKey;
            using (GraphicsPath gp = RoundRect(r, r.Height / 2))
            {
                Color fill;
                if (active)
                    fill = DarkGlass ? Color.FromArgb(180, 83, 122, 176) : Color.FromArgb(235, 255, 255, 255);
                else if (pressed)
                    fill = DarkGlass ? Color.FromArgb(100, 255, 255, 255) : Color.FromArgb(165, 210, 222, 235);
                else
                    fill = DarkGlass ? Color.FromArgb((int)(42 + 55 * hv), 255, 255, 255) : Color.FromArgb((int)(90 + 85 * hv), 255, 255, 255);
                using (SolidBrush b = new SolidBrush(MulA(fill, curDrawAlpha))) g.FillPath(b, gp);
                Color border = active
                    ? (DarkGlass ? Color.FromArgb(125, 255, 255, 255) : Color.FromArgb(225, 255, 255, 255))
                    : (DarkGlass ? Color.FromArgb(65, 255, 255, 255) : Color.FromArgb(120, 255, 255, 255));
                using (Pen p = new Pen(MulA(border, curDrawAlpha), 1f)) g.DrawPath(p, gp);
                DrawRipplesFor(g, r, gp);
            }
            // 原生 GDI 文本 + 整数像素字号；仅选中项加粗，避免小字号笔画糊在一起
            DrawTextG(g, text, FCache(9f, active ? FontStyle.Bold : FontStyle.Regular), r, active && !DarkGlass ? Color.FromArgb(255, 30, 64, 175) : ClrMainText, StringAlignment.Center);
        }

        private static readonly Color[] CatPalette = new Color[]
        {
            Color.FromArgb(59, 130, 246),
            Color.FromArgb(139, 92, 246),
            Color.FromArgb(6, 182, 212),
            Color.FromArgb(245, 158, 11),
            Color.FromArgb(236, 72, 153),
            Color.FromArgb(16, 185, 129)
        };

        // ==================== 流畅交互动画引擎 ====================

        private bool AnimRunning { get { return animFrameClock != null && animFrameClock.Running; } }

        private void EnsureAnimTimer()
        {
            if (!AnimRunning)
            {
                lastAnimTick = DateTime.Now;
                lastAnimTickMs = animClock.Elapsed.TotalMilliseconds;
                if (!animHiResOn) { try { Win32.timeBeginPeriod(1); animHiResOn = true; } catch { } }
                if (animFrameClock == null)
                {
                    animFrameClock = new GpAnimClock();
                    animFrameClock.Tick += AnimTick;
                }
                animFrameClock.Start(this, 10);
            }
        }

        private void StopAnimTimer()
        {
            if (animFrameClock != null) animFrameClock.Stop();
            if (animHiResOn) { try { Win32.timeEndPeriod(1); } catch { } animHiResOn = false; }
        }

        private static float EaseOutCubic(float t)
        {
            t = Math.Max(0f, Math.Min(1f, t));
            float u = 1f - t;
            return 1f - u * u * u;
        }

        private static float EaseOutBackSoft(float t)
        {
            t = Math.Max(0f, Math.Min(1f, t));
            float s = 0.62f; // 柔和回弹，不夸张
            float u = t - 1f;
            return 1f + (s + 1f) * u * u * u + s * u * u;
        }

        private static float DampFactor(double dtMs, double tauMs)
        {
            return (float)(1.0 - Math.Exp(-dtMs / tauMs));
        }

        private void SetVisualBounds(int x, int y, int w, int h)
        {
            if (w < 40 || h < 40) return;
            if (Width != w || Height != h) SetBounds(x, y, w, h);
            else if (Left != x || Top != y) Location = new Point(x, y);
        }

        private void InterpVisualBounds(Rectangle from, Rectangle to, float ease)
        {
            int x = (int)Math.Round(from.X + (to.X - from.X) * ease);
            int y = (int)Math.Round(from.Y + (to.Y - from.Y) * ease);
            int w = (int)Math.Round(from.Width + (to.Width - from.Width) * ease);
            int h = (int)Math.Round(from.Height + (to.Height - from.Height) * ease);
            SetVisualBounds(x, y, w, h);
        }

        private void StartShowAnimation(Rectangle target, bool fromHover, bool overshoot)
        {
            bool reverseFromHide = Visible && hideAnimActive;
            bool wasReallyVisible = Visible && !hideAnimActive;
            hideAnimActive = false;
            curDrawAlpha = 1f;

            if (reverseFromHide)
            {
                // 收起途中鼠标又指回来：从当前位置立刻无缝弹回，绝不闪断
                showFromRect = Bounds;
                showToRect = target;
                showAnimDuration = 150;
                showOvershoot = false;
                showAnimStart = DateTime.Now;
                showAnimActive = true;
            }
            else if (!wasReallyVisible)
            {
                scrollOffset = 0; targetScroll = 0; scrollPosF = 0f;
                int sw = Math.Max(S(200), (int)Math.Round(target.Width * 0.85));
                int sh = Math.Max(S(160), (int)Math.Round(target.Height * 0.80));
                int sx = target.Left + (target.Width - sw) / 2;
                int sy = target.Bottom - sh + S(22); // 从任务栏方向托出
                Screen scr0 = Screen.FromRectangle(target);
                if (sy + sh > scr0.WorkingArea.Bottom - S(4)) sy = scr0.WorkingArea.Bottom - sh - S(4);
                if (sy < scr0.WorkingArea.Top + S(4)) sy = scr0.WorkingArea.Top + S(4);
                showFromRect = new Rectangle(sx, sy, sw, sh);
                showToRect = target;
                showAnimDuration = fromHover ? 120 : 160;
                showOvershoot = overshoot;
                showAnimStart = DateTime.Now;
                contentAlpha = 0f;
                showAnimActive = true;
            }
            else
            {
                // 切换分组或内容高度改变：平滑过渡新高度
                showFromRect = Bounds;
                showToRect = target;
                showAnimDuration = 170;
                showOvershoot = false;
                showAnimStart = DateTime.Now;
                contentAlpha = Math.Max(0.85f, contentAlpha);
                showAnimActive = true;
            }

            InterpVisualBounds(showFromRect, showToRect, 0f);
            UpdateWindowRegion();

            if (!Visible)
            {
                bool oldSup = suppressActivation;
                suppressActivation = true;
                try { Show(); }
                finally { suppressActivation = fromHover ? true : oldSup; }
            }
            BringToFront();
            if (fromHover)
            {
                // HWND_TOPMOST 置顶但不抢焦点，位置大小保持当前插值帧（0x0003 = NOMOVE|NOSIZE）
                Win32.SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0040 | 0x0010 | 0x0003);
            }
            else
            {
                NativeHelper.ForceForeground(Handle);
            }
            Invalidate(true);
            EnsureAnimTimer();
        }

        private void FinishShowImmediately()
        {
            if (!showAnimActive) return;
            showAnimActive = false;
            SetVisualBounds(showToRect.X, showToRect.Y, showToRect.Width, showToRect.Height);
            contentAlpha = 1f;
            UpdateWindowRegion();
            Invalidate(true);
        }

        public new void Hide()
        {
            if (closingApp || !Visible) { HideNow(); return; }
            if (hideAnimActive) return;
            showAnimActive = false;
            hideFromRect = Bounds;
            int dw = Math.Max(S(180), (int)Math.Round(hideFromRect.Width * 0.90));
            int dh = Math.Max(S(140), (int)Math.Round(hideFromRect.Height * 0.85));
            int dx = hideFromRect.Left + (hideFromRect.Width - dw) / 2;
            int dy = hideFromRect.Bottom - dh - S(2); // 纯内收缩回，不侵入下方任务栏
            hideToRect = new Rectangle(dx, dy, dw, dh);
            hideAnimStart = DateTime.Now;
            hideAnimActive = true;
            ShownByHover = false;
            EnsureAnimTimer();
            Invalidate(false);
        }

        public void HideNow()
        {
            showAnimActive = false;
            hideAnimActive = false;
            contentAlpha = 1f;
            curDrawAlpha = 1f;
            if (Visible) base.Hide();
            hoverKey = ""; hoverVisualKey = ""; hoverMoreVisualKey = "";
            pressedKey = ""; pressedVisualKey = "";
            ghosts.Clear(); ripples.Clear();
            try { StopAnimTimer(); } catch { }
        }

        private void ApplyReflowAfterLayout(List<RowModel> oldRows, bool animate)
        {
            if (!animate)
            {
                for (int i = 0; i < rows.Count; i++) { rows[i].visualTop = rows[i].top; rows[i].visualAlpha = 1f; }
                ghosts.Clear();
                scrollPosF = scrollOffset;
                return;
            }

            Dictionary<string, RowModel> oldMap = new Dictionary<string, RowModel>();
            for (int i = 0; i < oldRows.Count; i++)
                if (!oldMap.ContainsKey(oldRows[i].animKey)) oldMap[oldRows[i].animKey] = oldRows[i];

            Dictionary<string, bool> newKeys = new Dictionary<string, bool>();
            for (int i = 0; i < rows.Count; i++) newKeys[rows[i].animKey] = true;

            RowModel curCatOld = null;
            for (int i = 0; i < rows.Count; i++)
            {
                RowModel rm = rows[i];
                RowModel oldRm;
                if (oldMap.TryGetValue(rm.animKey, out oldRm))
                {
                    rm.visualTop = oldRm.visualTop;
                    rm.visualAlpha = oldRm.visualAlpha;
                    if (rm.kind == 5) curCatOld = oldRm;
                }
                else
                {
                    // 新出现的行：子项从所属分类条底部滑出，分类条/区块自身淡入
                    if (rm.kind == 1 || rm.kind == 3)
                    {
                        float startY = rm.top;
                        RowModel nearCat = null;
                        for (int j = i - 1; j >= 0; j--)
                        {
                            if (rows[j].kind == 5) { nearCat = rows[j]; break; }
                            if (rows[j].kind == 0 && j > 0) break;
                        }
                        if (nearCat != null)
                        {
                            RowModel ncOld;
                            if (oldMap.TryGetValue(nearCat.animKey, out ncOld)) startY = ncOld.visualTop + nearCat.height - S(8);
                            else startY = nearCat.top + S(2);
                        }
                        else if (i > 0) startY = rows[i - 1].visualTop + rows[i - 1].height;
                        rm.visualTop = startY;
                        rm.visualAlpha = 0f;
                    }
                    else
                    {
                        rm.visualTop = rm.top;
                        rm.visualAlpha = 0f;
                    }
                }
            }

            // 被折叠隐藏的旧软件卡片：生成向上滑入父分类条的过渡残影
            ghosts.Clear();
            for (int i = 0; i < oldRows.Count; i++)
            {
                RowModel oldRm = oldRows[i];
                if (newKeys.ContainsKey(oldRm.animKey)) continue;
                if (oldRm.kind != 1 || oldRm.item == null) continue;

                // 向上找它原先所属的分类条，确认该分类条在新列表里仍存在
                RowModel parentNew = null;
                for (int j = i - 1; j >= 0; j--)
                {
                    if (oldRows[j].kind == 5)
                    {
                        for (int k = 0; k < rows.Count; k++)
                            if (rows[k].kind == 5 && rows[k].animKey == oldRows[j].animKey) { parentNew = rows[k]; break; }
                        break;
                    }
                    if (oldRows[j].kind == 0) break;
                }
                if (parentNew == null) continue;

                // 父分类条的目标视觉顶（用 old 中分类条的 visualTop 或直接算新位置）
                RowModel parentOld = null;
                oldMap.TryGetValue(oldRows[FindOldIndexOfCatAbove(oldRows, i)].animKey, out parentOld);
                float catBaseY = parentOld != null ? parentOld.visualTop : parentNew.top;
                // 残影目标落点：父分类条内部下缘
                float targetY = parentNew.top + S(10);
                float clipY = catBaseY + parentNew.height - S(4);
                if (targetY < catBaseY) targetY = catBaseY;

                ghosts.Add(new GhostRow
                {
                    item = oldRm.item,
                    fromY = oldRm.visualTop,
                    curY = oldRm.visualTop,
                    toY = targetY,
                    height = oldRm.height,
                    clipTop = (int)Math.Round(clipY),
                    curAlpha = oldRm.visualAlpha
                });
            }
            EnsureAnimTimer();
        }

        private static int FindOldIndexOfCatAbove(List<RowModel> list, int idx)
        {
            for (int j = idx - 1; j >= 0; j--)
            {
                if (list[j].kind == 5) return j;
                if (list[j].kind == 0) break;
            }
            return idx;
        }

        private void AddRipple(Rectangle bounds, PointF center)
        {
            ripples.Add(new RippleFx { bounds = bounds, center = center, start = DateTime.Now, duration = 360 });
            EnsureAnimTimer();
        }

        private void DrawRipplesFor(Graphics g, Rectangle bounds, GraphicsPath clipPath)
        {
            if (ripples.Count == 0) return;
            DateTime now = DateTime.Now;
            System.Drawing.Drawing2D.GraphicsState st = g.Save();
            if (clipPath != null) g.SetClip(clipPath);
            for (int i = 0; i < ripples.Count; i++)
            {
                RippleFx rp = ripples[i];
                if (!rp.bounds.IntersectsWith(bounds)) continue;
                double t = (now - rp.start).TotalMilliseconds / rp.duration;
                if (t < 0 || t >= 1) continue;
                float ease = EaseOutCubic((float)t);
                float maxR = (float)Math.Max(rp.bounds.Width, rp.bounds.Height) * 1.12f;
                float r = S(12) + maxR * ease;
                int alpha = (int)Math.Round((DarkGlass ? 65 : 95) * (1f - (float)t) * contentAlpha * curDrawAlpha);
                if (alpha > 0)
                    using (SolidBrush rb = new SolidBrush(Color.FromArgb(alpha, 255, 255, 255)))
                        g.FillEllipse(rb, rp.center.X - r, rp.center.Y - r, r * 2f, r * 2f);
            }
            g.Restore(st);
        }

        private Rectangle RectForButtonKey(string k)
        {
            if (k == "btn:add") return rBtnAdd;
            if (k == "btn:url") return rBtnUrl;
            if (k == "btn:cat") return rBtnCat;
            if (k == "btn:more") return rBtnMore;
            if (k == "btn:close") return rBtnClose;
            if (k == "btn:manage") return rBtnManage;
            if (k == "btn:restore") return rBtnRestore;
            if (k == "btn:pin") return rBtnPin;
            return Rectangle.Empty;
        }

        private void AnimTick(object sender, EventArgs e)
        {
            DateTime now = DateTime.Now;
            double nowMs = animClock.Elapsed.TotalMilliseconds;
            double dt = nowMs - lastAnimTickMs;
            lastAnimTickMs = nowMs;
            if (dt < 2) dt = 2; if (dt > 50) dt = 50;

            bool needRepaint = false;
            bool keepRunning = false;

            // 1. 入场弹出 / 切换高度过渡
            if (showAnimActive)
            {
                double ms = (now - showAnimStart).TotalMilliseconds;
                float t = (float)Math.Max(0.0, Math.Min(1.0, ms / showAnimDuration));
                float ease = showOvershoot ? EaseOutBackSoft(t) : EaseOutCubic(t);
                InterpVisualBounds(showFromRect, showToRect, ease);
                contentAlpha = (float)Math.Max(0.0, Math.Min(1.0, ms / 135.0));
                needRepaint = true;
                if (t >= 1f)
                {
                    showAnimActive = false;
                    SetVisualBounds(showToRect.X, showToRect.Y, showToRect.Width, showToRect.Height);
                    contentAlpha = 1f;
                }
                else keepRunning = true;
            }

            // 2. 收起缩回动画
            if (hideAnimActive)
            {
                double ms = (now - hideAnimStart).TotalMilliseconds;
                float t = (float)Math.Max(0.0, Math.Min(1.0, ms / 130.0));
                float ease = t * t;
                InterpVisualBounds(hideFromRect, hideToRect, ease);
                contentAlpha = 1f - ease;
                needRepaint = true;
                if (t >= 1f) { HideNow(); return; }
                else keepRunning = true;
            }

            // 3. FLIP 行平滑位移与透明度（折叠/展开/增删重排）
            float rowEase = DampFactor(dt, 44.0);
            float alphaEase = DampFactor(dt, 55.0);
            for (int i = 0; i < rows.Count; i++)
            {
                RowModel rm = rows[i];
                float dy = rm.top - rm.visualTop;
                if (Math.Abs(dy) > 0.6f)
                {
                    rm.visualTop += dy * rowEase;
                    needRepaint = true; keepRunning = true;
                }
                else if (rm.visualTop != rm.top)
                {
                    rm.visualTop = rm.top;
                    needRepaint = true;
                }
                float da = 1f - rm.visualAlpha;
                if (Math.Abs(da) > 0.015f)
                {
                    rm.visualAlpha += da * alphaEase;
                    needRepaint = true; keepRunning = true;
                }
                else if (rm.visualAlpha != 1f)
                {
                    rm.visualAlpha = 1f;
                    needRepaint = true;
                }
            }

            // 4. 收起残影滑入父分类条
            if (ghosts.Count > 0)
            {
                keepRunning = true; needRepaint = true;
                for (int i = ghosts.Count - 1; i >= 0; i--)
                {
                    float alpha, curY;
                    float gt = ComputeGhostProgress(i, dt, out alpha, ghosts[i].fromY, ghosts[i].toY, out curY);
                    ghosts[i].curAlpha = alpha;
                    ghosts[i].curY = curY;
                    if (gt >= 1f)
                    {
                        GhostRow dead = ghosts[i];
                        ghostProgressMap.Remove(dead);
                        ghosts.RemoveAt(i);
                    }
                }
            }

            // 5. 悬停过渡（按视觉键，重排/滑动中悬停高亮不跳变）
            List<string> hKeys = new List<string>(hoverVals.Keys);
            for (int i = 0; i < hKeys.Count; i++)
            {
                string hk = hKeys[i];
                float target = (hk == hoverVisualKey || hk == hoverMoreVisualKey) ? 1f : 0f;
                float cur = hoverVals[hk];
                float nv = cur + (target - cur) * DampFactor(dt, target > 0.5f ? 32.0 : 70.0);
                if (target == 0f && nv < 0.012f) { hoverVals.Remove(hk); needRepaint = true; }
                else if (target == 1f && nv > 0.99f) { if (hoverVals[hk] != 1f) { hoverVals[hk] = 1f; needRepaint = true; } }
                else if (Math.Abs(nv - cur) > 0.0005f) { hoverVals[hk] = nv; needRepaint = true; keepRunning = true; }
            }
            string[] activeH = new string[] { hoverVisualKey, hoverMoreVisualKey };
            for (int i = 0; i < activeH.Length; i++)
            {
                string hk = activeH[i];
                if (!string.IsNullOrEmpty(hk) && !hoverVals.ContainsKey(hk)) { hoverVals[hk] = 0f; keepRunning = true; needRepaint = true; }
            }

            // 6. 光标位置光照（液态玻璃表面柔光跟随）
            float targetGlow = mouseInForm ? 1f : 0f;
            float gs = glowStrength + (targetGlow - glowStrength) * DampFactor(dt, 75.0);
            if (Math.Abs(gs - glowStrength) > 0.002f) { glowStrength = gs; needRepaint = true; keepRunning = true; }
            else if (targetGlow == 0f && glowStrength > 0f) { glowStrength = 0f; needRepaint = true; }
            if (glowInited)
            {
                float dx = glowTarget.X - glowPos.X, dy = glowTarget.Y - glowPos.Y;
                float dist = (float)Math.Sqrt(dx * dx + dy * dy);
                if (dist >= 0.8f && glowStrength > 0.01f)
                {
                    float f = DampFactor(dt, 46.0);
                    glowPos.X += dx * f; glowPos.Y += dy * f;
                    needRepaint = true; keepRunning = true;
                }
                else if (dist >= 0.8f) { glowPos = glowTarget; }
            }

            // 7. 滚轮惯性平滑
            float sd = targetScroll - scrollPosF;
            if (Math.Abs(sd) > 0.5f)
            {
                scrollPosF += sd * DampFactor(dt, 32.0);
                int maxS = MaxScroll();
                int ns = (int)Math.Round(scrollPosF);
                if (ns < 0) ns = 0; if (ns > maxS) ns = maxS;
                scrollOffset = ns;
                needRepaint = true; keepRunning = true;
            }
            else if (scrollOffset != targetScroll || scrollPosF != targetScroll)
            {
                scrollPosF = targetScroll; scrollOffset = targetScroll;
                needRepaint = true;
            }

            if (ghosts.Count == 0 && ghostProgressMap.Count > 0) ghostProgressMap.Clear();

            // 7.5 分类箭头展开/收起旋转插值
            List<string> tKeys = new List<string>();
            for (int i = 0; i < rows.Count; i++)
                if (rows[i].kind == 5) tKeys.Add(rows[i].animKey + "__tri");
            for (int i = 0; i < tKeys.Count; i++)
            {
                string tk = tKeys[i];
                float target = 0f;
                string cn = tk.Substring(0, tk.Length - 5);
                for (int r = 0; r < rows.Count; r++)
                    if (rows[r].animKey == cn) { target = rows[r].isCollapsed ? 1f : 0f; break; }
                float cur = triVals.ContainsKey(tk) ? triVals[tk] : target;
                float nv = cur + (target - cur) * DampFactor(dt, 45.0);
                if (Math.Abs(target - nv) < 0.01f) nv = target;
                triVals[tk] = nv;
                if (nv != cur || nv != target) { needRepaint = true; keepRunning = true; }
            }

            // 8. 点击涟漪生命周期
            if (ripples.Count > 0)
            {
                needRepaint = true; keepRunning = true;
                for (int i = ripples.Count - 1; i >= 0; i--)
                    if ((now - ripples[i].start).TotalMilliseconds >= ripples[i].duration) ripples.RemoveAt(i);
            }

            if (needRepaint && IsHandleCreated) Invalidate(false);
            if (!keepRunning) StopAnimTimer();
        }

        // 为 GhostRow 附加自增计时
        private Dictionary<GhostRow, float> ghostProgressMap = new Dictionary<GhostRow, float>();
        private float ComputeGhostProgress(int index, double dt, out float alpha, float fromY, float toY, out float curY)
        {
            GhostRow g = ghosts[index];
            float p = 0f;
            if (ghostProgressMap.ContainsKey(g)) p = ghostProgressMap[g];
            p += (float)(dt / 175.0);
            float clamped = Math.Max(0f, Math.Min(1f, p));
            float ease = EaseOutCubic(clamped);
            curY = fromY + (toY - fromY) * ease;
            alpha = Math.Max(0f, 1f - clamped);
            ghostProgressMap[g] = p;
            if (p >= 1f) ghostProgressMap.Remove(g);
            return p;
        }

        private void DrawCategoryHeader(Graphics g, Rectangle r, RowModel rm)
        {
            float hv = GetHover(rm.animKey);
            float am = curDrawAlpha;

            Rectangle barR = new Rectangle(r.Left, r.Top + S(4), r.Width, r.Height - S(8));
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (GraphicsPath gp = RoundRect(barR, S(9)))
            {
                int fillA = (int)Math.Round((DarkGlass ? 58 + (95 - 58) * hv : 150 + (215 - 150) * hv) * am);
                using (SolidBrush bb = new SolidBrush(Color.FromArgb(fillA, 255, 255, 255))) g.FillPath(bb, gp);
                int borderA = (int)Math.Round((DarkGlass ? 60 + (110 - 60) * hv : 140 + (220 - 140) * hv) * am);
                using (Pen bp = new Pen(DarkGlass ? Color.FromArgb(borderA, 255, 255, 255) : Color.FromArgb(borderA, 170, 190, 220), 1f))
                    g.DrawPath(bp, gp);
                DrawRipplesFor(g, barR, gp);
            }

            // 左侧分类色点
            Color dotC = Color.FromArgb(148, 163, 184);
            if (!string.IsNullOrEmpty(rm.catName) && group != null)
            {
                List<string> names = GetAllCategoryNames(group);
                int idx = names.IndexOf(rm.catName);
                if (idx >= 0) dotC = CatPalette[idx % CatPalette.Length];
            }
            int dotD = S(9);
            using (SolidBrush db = new SolidBrush(MulA(dotC, am)))
                g.FillEllipse(db, barR.Left + S(11), barR.Top + (barR.Height - dotD) / 2, dotD, dotD);

            // 分类名称 + 数量（GDI+ 绘制保证亚克力下清晰）
            Font cf = FCache(8.5f, FontStyle.Bold);
            int textLeft = barR.Left + S(27);
            SizeF tsz = g.MeasureString(rm.text, cf);
            Rectangle tr = new Rectangle(textLeft, barR.Top, Math.Max(S(40), (int)tsz.Width + S(10)), barR.Height);
            DrawTextG(g, rm.text, cf, tr, ClrMainText, StringAlignment.Near);

            Font nf = FCache(8f, FontStyle.Regular);
            Rectangle nr = new Rectangle(tr.Right - S(2), barR.Top, S(90), barR.Height);
            DrawTextG(g, rm.itemCount.ToString() + " 项", nf, nr, ClrMutedText, StringAlignment.Near);

            // 右侧「···」分类菜单小按钮
            int menuCx = barR.Right - S(20);
            int menuCy = barR.Top + barR.Height / 2;
            float hovMoreV = GetHover(rm.animKey + "__more");
            if (hovMoreV < 0.01f) hovMoreV = hv * 0.25f; // 悬停整条时给轻微提示
            for (int i = 0; i < rows.Count; i++)
                if (ReferenceEquals(rows[i], rm) && hoverKey == "catedit:" + i.ToString()) hovMoreV = 1f;
            if (hovMoreV > 0.01f)
            {
                int ha = (int)Math.Round((DarkGlass ? 40 : 120) * hovMoreV * am);
                using (SolidBrush hb = new SolidBrush(Color.FromArgb(ha, 255, 255, 255)))
                    g.FillEllipse(hb, menuCx - S(11), menuCy - S(11), S(22), S(22));
            }
            DrawTextG(g, "···", FCache(10f, FontStyle.Bold), new Rectangle(menuCx - S(16), barR.Top - S(3), S(32), barR.Height), ClrSubText, StringAlignment.Center);

            // 箭头：展开向下 ▾，收起向右 ▸（带 90° 旋转动画）
            float colP = GetAnimCollapseProgress(rm);
            int acx = barR.Right - S(46), acy = barR.Top + barR.Height / 2;
            // colP = 0 展开(向下)，colP = 1 收起(向右)，旋转角度 = -45 + colP * 90 (相对正下方向量)
            float deg = colP * 90f; // 0° 指向下，90° 指向右（顺时针旋转坐标）
            double radDeg = deg * Math.PI / 180.0;
            float ux = (float)Math.Sin(radDeg), uy = (float)Math.Cos(radDeg);
            float vx = uy, vy = -ux; // 右垂直向量
            PointF tip = new PointF(acx + ux * S(4), acy + uy * S(4));
            PointF l1 = new PointF(acx - ux * S(3) - vx * S(4), acy - uy * S(3) - vy * S(4));
            PointF l2 = new PointF(acx - ux * S(3) + vx * S(4), acy - uy * S(3) + vy * S(4));
            using (SolidBrush ab = new SolidBrush(MulA(ClrSubText, am))) g.FillPolygon(ab, new PointF[] { l1, tip, l2 });

                    }

        private void DrawItemCard(Graphics g, Rectangle r, RowModel rm, Font nameFont, Font tagFont)
        {
            string cardKey = rm.animKey;
            float hv = GetHover(cardKey);
            string editVk = cardKey + "__more";
            float hvMore = GetHover(editVk);
            // 兼容外部直接用 hoverKey 判断 edit 的场景
            if (rm != null && rm.item != null)
            {
                for (int i = 0; i < rows.Count; i++)
                    if (ReferenceEquals(rows[i], rm) && (hoverKey == "edit:" + i.ToString())) { hvMore = 1f; break; }
            }
            string pKey = (pressedKey.StartsWith("row:") || pressedKey.StartsWith("edit:")) && rm != null && rows.Contains(rm) && pressedKey == "row:" + rows.IndexOf(rm).ToString() ? rm.animKey : "";
            bool prs = pressedVisualKey == cardKey || pressedKey == ("row:" + (rm != null ? rows.IndexOf(rm).ToString() : "-1"));
            if (pKey != "") prs = true;
            float am = curDrawAlpha;

            // 卡片中心到光标距离越近，玻璃表面受光折射越强（液态通透感）
            float prox = 0f;
            if (glowStrength > 0.01f)
            {
                float cx = r.Left + r.Width / 2f, cy = r.Top + r.Height / 2f;
                float dx = cx - glowPos.X, dy = cy - glowPos.Y;
                float dist = (float)Math.Sqrt(dx * dx + dy * dy);
                prox = Math.Max(0f, 1f - dist / S(260)) * glowStrength;
            }

            using (GraphicsPath gp = RoundRect(r, S(12)))
            {
                float lit = Math.Min(1f, hv * 0.8f + prox * 0.45f);
                int aTop = (int)Math.Round((prs ? 145 : 170 + (205 - 170) * hv + 22 * prox) * am);
                int aBot = (int)Math.Round((prs ? 118 : 134 + (175 - 134) * hv + 20 * prox) * am);
                if (aTop > 255) aTop = 255; if (aBot > 255) aBot = 255;
                int darkTop = (int)Math.Round((44 + 34 * lit) * am);
                int darkBot = (int)Math.Round((30 + 28 * lit) * am);
                using (LinearGradientBrush b = new LinearGradientBrush(r,
                    DarkGlass ? Color.FromArgb(darkTop, 255, 255, 255) : Color.FromArgb(aTop, 255, 255, 255),
                    DarkGlass ? Color.FromArgb(darkBot, 255, 255, 255) : Color.FromArgb(aBot, 246, 251, 255), 90f))
                    g.FillPath(b, gp);
                int borderA = (int)Math.Round((195 + (245 - 195) * lit) * am);
                using (Pen p = new Pen(Color.FromArgb(Math.Min(255, borderA), 255, 255, 255), 1.1f + 0.3f * hv)) g.DrawPath(p, gp);
                DrawRipplesFor(g, r, gp);
            }

            // 图标（带圆角柔光托底，悬停时轻微提亮）
            Rectangle ir = new Rectangle(r.Left + S(11), r.Top + (r.Height - S(28)) / 2, S(28), S(28));
            using (GraphicsPath igp = RoundRect(ir, S(7)))
            using (SolidBrush ib = new SolidBrush(MulA(DarkGlass ? Color.FromArgb(50, 255, 255, 255) : Color.FromArgb(90 + (int)(35 * hv), 255, 255, 255), am)))
                g.FillPath(ib, igp);
            try
            {
                Bitmap bm = mgr.GetItemBitmap(rm.item);
                if (bm != null)
                {
                    Rectangle iconDest = new Rectangle(ir.X + S(2), ir.Y + S(2), ir.Width - S(4), ir.Height - S(4));
                    System.Drawing.Drawing2D.GraphicsState ist = g.Save();
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                    g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                    g.DrawImage(bm, iconDest);
                    g.Restore(ist);
                }
            }
            catch { }

            bool showTag = rm.running || (rm.item != null && rm.item.type == "url");
            int rightReserved = S(42);
            if (rm.running) rightReserved += S(66);
            else if (showTag) rightReserved += S(40);

            DrawTextG(g, rm.text, nameFont, new Rectangle(ir.Right + S(10), r.Top, Math.Max(20, r.Width - (ir.Left - r.Left) - rightReserved - S(4)), r.Height), ClrMainText, StringAlignment.Near);

            if (rm.running)
            {
                Rectangle tr = new Rectangle(r.Right - S(108), r.Top + (r.Height - S(20)) / 2, S(60), S(20));
                using (GraphicsPath tgp = RoundRect(tr, S(10)))
                {
                    using (SolidBrush tb = new SolidBrush(MulA(Color.FromArgb(120, 52, 211, 125), am))) g.FillPath(tb, tgp);
                    using (Pen tp = new Pen(MulA(Color.FromArgb(150, 52, 211, 125), am), 0.9f)) g.DrawPath(tp, tgp);
                }
                DrawTextG(g, "运行中", tagFont, tr, Color.FromArgb(255, 21, 120, 60), StringAlignment.Center);
            }
            else if (rm.item != null && rm.item.type == "url")
            {
                DrawTextG(g, "网页", tagFont, new Rectangle(r.Right - S(80), r.Top, S(42), r.Height), ClrMutedText, StringAlignment.Center);
            }

            // 右侧 ··· 菜单圆钮（悬停渐显）
            Rectangle editRect = new Rectangle(r.Right - S(34), r.Top + (r.Height - S(26)) / 2, S(28), S(26));
            float showMore = Math.Max(hvMore, hv * 0.55f);
            if (showMore > 0.01f)
            {
                int ea = (int)Math.Round((DarkGlass ? 80 : 190) * showMore * am);
                using (GraphicsPath egp = RoundRect(editRect, S(13)))
                using (SolidBrush eb = new SolidBrush(Color.FromArgb(Math.Min(255, ea), 255, 255, 255)))
                    g.FillPath(eb, egp);
            }
            DrawTextG(g, "···", FCache(10f, FontStyle.Bold), new Rectangle(editRect.X, editRect.Y - S(4), editRect.Width, editRect.Height), ClrSubText, StringAlignment.Center);
        }

        private float GetAnimCollapseProgress(RowModel rm)
        {
            string k = rm.animKey + "__tri";
            float target = rm.isCollapsed ? 1f : 0f;
            float v = triVals.ContainsKey(k) ? triVals[k] : target;
            if (!AnimRunning)
            {
                // 若时钟未运行但状态刚翻转，保证时钟启动完成旋转
                if (Math.Abs(target - v) > 0.01f) EnsureAnimTimer();
                else v = target;
            }
            return v;
        }

        private Dictionary<string, float> triVals = new Dictionary<string, float>();

        private void DrawWindowCard(Graphics g, Rectangle r, RowModel rm, Font winFont, Font tagFont)
        {
            float hv = GetHover(rm.animKey);
            float am = curDrawAlpha;
            using (GraphicsPath gp = RoundRect(r, S(12)))
            {
                using (LinearGradientBrush b = new LinearGradientBrush(r,
                    DarkGlass ? Color.FromArgb((int)((36 + 26 * hv) * am), 255, 255, 255) : Color.FromArgb((int)((125 + 50 * hv) * am), 255, 255, 255),
                    DarkGlass ? Color.FromArgb((int)((26 + 18 * hv) * am), 255, 255, 255) : Color.FromArgb((int)((100 + 50 * hv) * am), 246, 251, 255), 90f))
                    g.FillPath(b, gp);
                using (Pen p = new Pen(Color.FromArgb((int)((165 + 60 * hv) * am), 255, 255, 255), 1.1f)) g.DrawPath(p, gp);
                DrawRipplesFor(g, r, gp);
            }

            Rectangle ir = new Rectangle(r.Left + S(12), r.Top + (r.Height - S(22)) / 2, S(22), S(22));
            try
            {
                Bitmap bm = mgr.GetItemBitmap(rm.item);
                if (bm != null)
                {
                    System.Drawing.Drawing2D.GraphicsState wst = g.Save();
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                    g.DrawImage(bm, ir);
                    g.Restore(wst);
                }
            }
            catch { }

            string tag = rm.isIconic ? "已最小化" : (rm.item != null ? rm.item.name : "");
            int tagW = rm.isIconic ? S(66) : Math.Min(S(90), Math.Max(S(52), tag.Length * S(11) + S(14)));
            Rectangle tr = new Rectangle(r.Right - tagW - S(12), r.Top + (r.Height - S(20)) / 2, tagW, S(20));
            using (GraphicsPath tgp = RoundRect(tr, S(10)))
            {
                Color fill = rm.isIconic ? Color.FromArgb(135, 251, 191, 36) : (DarkGlass ? Color.FromArgb(70, 147, 197, 255) : Color.FromArgb(135, 191, 219, 255));
                using (SolidBrush tb = new SolidBrush(MulA(fill, am))) g.FillPath(tb, tgp);
            }
            DrawTextG(g, tag, tagFont, tr, rm.isIconic ? Color.FromArgb(255, 146, 64, 14) : Color.FromArgb(255, 37, 99, 235), StringAlignment.Center);

            DrawTextG(g, rm.winTitle, winFont, new Rectangle(ir.Right + S(10), r.Top, Math.Max(20, r.Width - (ir.Left - r.Left) - tagW - S(26)), r.Height), ClrMainText, StringAlignment.Near);
        }

        // ---------- 原生命周期行为保持不变 ----------

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (!Visible)
            {
                ShownByHover = false;
                Program.CloseAllMenus();
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason != CloseReason.ApplicationExitCall && e.CloseReason != CloseReason.WindowsShutDown)
            {
                e.Cancel = true;
                Hide();
            }
            else closingApp = true;
            base.OnFormClosing(e);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape) { Hide(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        // ---------- 原有业务功能原封不动保留 ----------

        public void AddShortcutFiles()
        {
            if (group == null) return;
            List<string> files = NativeHelper.PickShortcuts(this, "为「" + group.name + "」选择快捷方式或程序（可框选多个 / 拖入 .lnk）", true);
            if (files == null || files.Count == 0) return;
            foreach (string f in files) AddOneFileToGroup(group, f);
            mgr.Save();
            Rebuild();
        }

        public static void AddOneFileToGroup(GroupDef g, string file)
        {
            if (string.IsNullOrEmpty(file) || !File.Exists(file)) return;
            ItemDef it = NativeHelper.BuildItemFromFile(file);
            it.track = (it.type == "app");
            foreach (ItemDef exist in g.items)
            {
                if (it.type == "url" && !string.IsNullOrEmpty(exist.url) && string.Equals(exist.url, it.url, StringComparison.OrdinalIgnoreCase)) return;
                if (it.type == "app" && !string.IsNullOrEmpty(exist.path) && string.Equals(exist.path, it.path, StringComparison.OrdinalIgnoreCase)) return;
            }
            g.items.Add(it);
        }

        public void AddUrl()
        {
            AddUrlToCategory("");
        }

        private void AddUrlToCategory(string catName)
        {
            if (group == null) return;
            string cTitle = string.IsNullOrEmpty(catName) ? group.name : (group.name + " › " + catName);
            Form d = new Form { Text = "添加网址到「" + cTitle + "」", Width = 440, Height = 200, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false };
            Label l1 = new Label { Text = "名称：", Left = 20, Top = 22, Width = 50 };
            TextBox tName = new TextBox { Left = 76, Top = 18, Width = 320, Text = "我的网页" };
            Label l2 = new Label { Text = "网址：", Left = 20, Top = 62, Width = 50 };
            TextBox tUrl = new TextBox { Left = 76, Top = 58, Width = 320, Text = "https://" };
            Button ok = new Button { Text = "添加", Left = 236, Top = 110, Width = 78, Height = 30, DialogResult = DialogResult.OK };
            Button cancel = new Button { Text = "取消", Left = 322, Top = 110, Width = 78, Height = 30, DialogResult = DialogResult.Cancel };
            d.Controls.AddRange(new Control[] { l1, tName, l2, tUrl, ok, cancel });
            d.AcceptButton = ok; d.CancelButton = cancel;
            if (NativeHelper.ShowFormDialog(this, d) == DialogResult.OK && tUrl.Text.Trim().Length > 4)
            {
                ItemDef it = new ItemDef { type = "url", name = tName.Text.Trim(), url = tUrl.Text.Trim(), track = false, cat = catName ?? "" };
                group.items.Add(it);
                mgr.Save();
                Rebuild();
            }
        }

        // ---------- 二级分类管理 ----------

        private string PromptCategoryName(string title, string labelText, string defaultValue)
        {
            Form f = new Form { Text = title, Width = 400, Height = 178, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, StartPosition = FormStartPosition.CenterScreen };
            Label lbl = new Label { Left = 22, Top = 22, Width = 340, Height = 24, Text = labelText };
            TextBox tb = new TextBox { Left = 22, Top = 52, Width = 338, Text = defaultValue ?? "" };
            Button ok = new Button { Text = "确定", DialogResult = DialogResult.OK, Left = 198, Width = 78, Top = 96, Height = 30 };
            Button cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, Left = 286, Width = 74, Top = 96, Height = 30 };
            f.Controls.AddRange(new Control[] { lbl, tb, ok, cancel });
            f.AcceptButton = ok; f.CancelButton = cancel;
            string result = null;
            if (NativeHelper.ShowFormDialog(this, f) == DialogResult.OK)
            {
                string s = tb.Text.Trim();
                if (s.Length > 0 && s != "未分类") result = s;
            }
            return result;
        }

        private void EnsureCategoryExists(string catName)
        {
            if (group == null || string.IsNullOrWhiteSpace(catName)) return;
            group.cats = group.cats ?? new List<string>();
            foreach (string c in group.cats) if (string.Equals(c, catName, StringComparison.OrdinalIgnoreCase)) return;
            group.cats.Add(catName.Trim());
        }

        public void AddCategory()
        {
            if (group == null) return;
            string name = PromptCategoryName("新建二级分类", "为「" + group.name + "」新建二级分类（例如：聊天软件、技术论坛）：", "");
            if (string.IsNullOrEmpty(name)) return;
            EnsureCategoryExists(name);
            // 新分类默认展开
            group.collapsedCats = group.collapsedCats ?? new List<string>();
            group.collapsedCats.RemoveAll(delegate(string x) { return string.Equals(x, name, StringComparison.OrdinalIgnoreCase); });
            mgr.Save();
            Rebuild();
        }

        public void ToggleCategoryByName(string catName)
        {
            if (string.IsNullOrEmpty(catName)) return;
            ToggleCategoryCollapsed(catName);
            if (IsHandleCreated) Invalidate(true);
        }

        private void ToggleCategoryCollapsed(string catName)
        {
            if (group == null) return;
            string key = catName ?? "";
            group.collapsedCats = group.collapsedCats ?? new List<string>();
            bool found = IsCatCollapsed(key);
            if (found) group.collapsedCats.RemoveAll(delegate(string x) { return string.Equals(x ?? "", key, StringComparison.OrdinalIgnoreCase); });
            else group.collapsedCats.Add(key);
            mgr.Save();
            Rebuild();
        }

        private void AddFilesToCategory(string catName)
        {
            if (group == null) return;
            List<string> files = NativeHelper.PickShortcuts(this, "选择软件快捷方式添加到「" + catName + "」（可多选）", true);
            if (files == null || files.Count == 0) return;
            foreach (string f in files)
            {
                int before = group.items.Count;
                AddOneFileToGroup(group, f);
                for (int i = before; i < group.items.Count; i++)
                    if (group.items[i] != null) group.items[i].cat = catName ?? "";
            }
            EnsureCategoryExists(catName);
            mgr.Save();
            Rebuild();
        }

        private void ShowCategoryMenu(string catName, Point screenPos)
        {
            if (group == null) return;
            string title = string.IsNullOrEmpty(catName) ? "未分类" : catName;
            ContextMenuStrip m = MakeStyledMenu();
            m.Items.Add("【" + title + "】分类菜单", null, null).Enabled = false;
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("添加软件到此分类…", null, delegate { AddFilesToCategory(catName); });
            m.Items.Add("添加网址到此分类…", null, delegate { AddUrlToCategory(catName); });

            m.Items.Add("在底栏选中此分类", null, delegate { activeCategory = catName ?? ""; scrollOffset = 0; targetScroll = 0; Rebuild(); });

            if (!string.IsNullOrEmpty(catName))
            {
                m.Items.Add("重命名此分类…", null, delegate { RenameCategory(catName); });
                m.Items.Add("删除此分类（软件保留，移到未分类）", null, delegate { DeleteCategory(catName); });
            }
            WrapMenu(m);
            ShowMenuSafe(m, screenPos);
        }

        private bool IsCatCollapsed(string catName)
        {
            if (group == null || group.collapsedCats == null) return false;
            string key = catName ?? "";
            foreach (string cc in group.collapsedCats) if (string.Equals(cc ?? "", key, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private void RenameCategory(string oldName)
        {
            if (group == null || string.IsNullOrEmpty(oldName)) return;
            string newName = PromptCategoryName("重命名二级分类", "把分类「" + oldName + "」重命名为：", oldName);
            if (string.IsNullOrEmpty(newName) || string.Equals(newName, oldName, StringComparison.Ordinal)) return;
            group.cats = group.cats ?? new List<string>();
            for (int i = 0; i < group.cats.Count; i++)
                if (string.Equals(group.cats[i], oldName, StringComparison.OrdinalIgnoreCase)) group.cats[i] = newName;
            foreach (ItemDef it in group.items)
                if (it != null && string.Equals((it.cat ?? "").Trim(), oldName, StringComparison.OrdinalIgnoreCase)) it.cat = newName;
            group.collapsedCats = group.collapsedCats ?? new List<string>();
            for (int i = 0; i < group.collapsedCats.Count; i++)
                if (string.Equals(group.collapsedCats[i], oldName, StringComparison.OrdinalIgnoreCase)) group.collapsedCats[i] = newName;
            mgr.Save();
            Rebuild();
        }

        private void DeleteCategory(string catName)
        {
            if (group == null || string.IsNullOrEmpty(catName)) return;
            DialogResult r = MessageBox.Show(this, "确定删除二级分类「" + catName + "」吗？\n里面的软件/网址不会被删除，会移到「未分类」。", "删除二级分类", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes) return;
            group.cats.RemoveAll(delegate(string x) { return string.Equals(x, catName, StringComparison.OrdinalIgnoreCase); });
            foreach (ItemDef it in group.items)
                if (it != null && string.Equals((it.cat ?? "").Trim(), catName, StringComparison.OrdinalIgnoreCase)) it.cat = "";
            group.collapsedCats.RemoveAll(delegate(string x) { return string.Equals(x, catName, StringComparison.OrdinalIgnoreCase); });
            mgr.Save();
            Rebuild();
        }

        private void ShowItemMenu(ItemDef it, Point screenPos)
        {
            ContextMenuStrip m = MakeStyledMenu();
            bool mergeMode = Program.TabMode && it.type != "url" && TabShellManager.ShouldMergeItem(it);
            m.Items.Add(mergeMode ? "打开 / 切到标签页（合并进分组标签栏）" : "立即打开 / 切换已有窗口（当前为独立模式）", null, delegate
            {
                HideNow();
                if (mergeMode && group != null) TabShellManager.OpenOrActivateItem(mgr, group, it, IntPtr.Zero);
                else TabShellManager.OpenStandalone(mgr, group, it);
            });
            if (it.type != "url")
            {
                m.Items.Add(mergeMode ? "设为独立窗口打开（以后不再合并进标签栏）" : "设为合并进标签栏（以后自动合并并统一尺寸）", null, delegate
                {
                    HideNow();
                    TabShellManager.SetItemStandaloneMode(mgr, it, mergeMode);
                    Rebuild();
                });
                m.Items.Add("仅本次以普通独立窗口打开", null, delegate { HideNow(); TabShellManager.OpenStandalone(mgr, group, it); });
            }
            if (it.type == "app")
            {
                string hideText = it.track ? "✓ 已开启：隐藏该软件的任务栏图标" : "✗ 已关闭：隐藏该软件的任务栏图标";
                m.Items.Add(hideText, null, delegate
                {
                    it.track = !it.track;
                    if (!it.track) mgr.RestoreAllHidden();
                    else mgr.TickHideWindows();
                    mgr.Save(); Rebuild();
                });
            }
            ToolStripMenuItem moveMenu = new ToolStripMenuItem("移动到分类");
            string curCat = (it.cat ?? "").Trim();
            moveMenu.DropDownItems.Add(curCat.Length == 0 ? "未分类  ✓" : "未分类", null, delegate { it.cat = ""; mgr.Save(); Rebuild(); });
            foreach (string cn in GetAllCategoryNames(group))
            {
                string cc = cn;
                string label = string.Equals(curCat, cc, StringComparison.OrdinalIgnoreCase) ? cc + "  ✓" : cc;
                moveMenu.DropDownItems.Add(label, null, delegate { it.cat = cc; mgr.Save(); Rebuild(); });
            }
            moveMenu.DropDownItems.Add(new ToolStripSeparator());
            moveMenu.DropDownItems.Add("新建分类并移入…", null, delegate
            {
                string nc = PromptCategoryName("新建二级分类", "新建一个二级分类并把「" + it.name + "」移进去：", "");
                if (!string.IsNullOrEmpty(nc)) { EnsureCategoryExists(nc); it.cat = nc; mgr.Save(); Rebuild(); }
            });
            m.Items.Add(moveMenu);
            m.Items.Add("编辑名称 / 路径…", null, delegate { EditItem(it); });
            m.Items.Add("更换快捷方式来源…", null, delegate { ReplaceShortcut(it); });
            m.Items.Add("从分组移除", null, delegate
            {
                if (group != null)
                {
                    TabShellManager.ReleaseItem(mgr, group, it);
                    group.items.Remove(it);
                }
                mgr.Save();
                Rebuild();
            });
            WrapMenu(m);
            ShowMenuSafe(m, screenPos);
        }

        public void ShowMainMenu(Point screenPos)
        {
            ContextMenuStrip m = MakeStyledMenu();
            m.Items.Add("打开分组标签栏（显示标签快速切换，合并运行中的软件）", null, delegate { HideNow(); if (group != null) TabShellManager.ShowGroupBar(mgr, group, true); });
            m.Items.Add(Program.TabMode ? "✓ 标签页合并模式：开启（点击图标自动合并成标签）" : "✗ 标签页合并模式：关闭（点击图标普通独立打开）", null, delegate
            {
                Program.SetTabMode(!Program.TabMode, mgr.BaseDir);
            });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("添加自定义软件 / 快捷方式…", null, delegate { AddShortcutFiles(); });
            m.Items.Add("添加网址…", null, delegate { AddUrl(); });
            m.Items.Add("新建二级分类…（在当前分组内部分类）", null, delegate { AddCategory(); });
            m.Items.Add(DarkGlass ? "切换玻璃主题：当前深色 → 改浅色液态玻璃" : "切换玻璃主题：当前浅色 → 改深色液态玻璃", null, delegate { ToggleGlassTheme(); });
            ToolStripMenuItem dpiSub = new ToolStripMenuItem("界面缩放（DPI）设置：当前 " + Math.Round(Program.DpiScale * 100).ToString("0") + "%");
            Program.BuildDpiMenuItems(dpiSub.DropDown, mgr);
            m.Items.Add(dpiSub);
            m.Items.Add("新建分组…", null, delegate { Program.CreateNewGroup(mgr, this); });
            m.Items.Add("重命名当前分组…", null, delegate { RenameGroup(); });
            m.Items.Add("删除当前分组「" + (group != null ? group.name : "") + "」", null, delegate { DeleteCurrentGroup(); });
            m.Items.Add(new ToolStripSeparator());
            string hideToggle = mgr.HideEnabled ? "暂停：隐藏分组内软件的任务栏图标" : "恢复：自动隐藏分组内软件的任务栏图标";
            m.Items.Add(hideToggle, null, delegate
            {
                mgr.HideEnabled = !mgr.HideEnabled;
                if (!mgr.HideEnabled) mgr.RestoreAllHidden(); else mgr.TickHideWindows();
            });
            m.Items.Add("立即恢复所有已隐藏的任务栏图标（本次）", null, delegate { mgr.RestoreAllHidden(); });
            m.Items.Add(new ToolStripSeparator());
            string autoTxt = Program.IsAutoStartEnabled() ? "✓ 开机自动启动分组（任务栏常驻分组图标）" : "✗ 开机自动启动已关闭";
            m.Items.Add(autoTxt, null, delegate { Program.SetAutoStart(!Program.IsAutoStartEnabled()); });
            m.Items.Add("重新读取 groups.json 并刷新入口图标", null, delegate { HostWindow.SendCommand("REFRESH"); });
            m.Items.Add("在桌面生成当前分组快捷方式", null, delegate { if (group != null) { Program.CreateDesktopShortcut(group.name); ShowPinGuide(); } });
            m.Items.Add("打开分组入口文件夹", null, delegate
            {
                string dir = Path.Combine(mgr.BaseDir, "分组入口");
                Directory.CreateDirectory(dir);
                System.Diagnostics.Process.Start("explorer.exe", dir);
            });
            m.Items.Add("退出分组文件夹工具（恢复所有图标）", null, delegate { HostWindow.SendCommand("QUIT"); });
            WrapMenu(m);
            ShowMenuSafe(m, screenPos);
        }

        private class GlassMenuColors : ProfessionalColorTable
        {
            private Color bg, sel, line;
            public GlassMenuColors(bool dark)
            {
                bg = dark ? Color.FromArgb(32, 38, 52) : Color.FromArgb(245, 248, 253);
                sel = dark ? Color.FromArgb(58, 78, 115) : Color.FromArgb(223, 235, 255);
                line = dark ? Color.FromArgb(64, 75, 96) : Color.FromArgb(214, 224, 240);
            }
            public override Color ToolStripDropDownBackground { get { return bg; } }
            public override Color MenuItemSelected { get { return sel; } }
            public override Color MenuItemSelectedGradientBegin { get { return sel; } }
            public override Color MenuItemSelectedGradientEnd { get { return sel; } }
            public override Color MenuItemBorder { get { return line; } }
            public override Color MenuBorder { get { return line; } }
            public override Color SeparatorLight { get { return line; } }
            public override Color SeparatorDark { get { return line; } }
        }

        private ContextMenuStrip MakeStyledMenu()
        {
            ContextMenuStrip m = new ContextMenuStrip
            {
                Font = F(9f),
                ForeColor = DarkGlass ? Color.FromArgb(241, 245, 249) : Color.FromArgb(30, 41, 59),
                BackColor = DarkGlass ? Color.FromArgb(30, 36, 48) : Color.FromArgb(246, 249, 255),
                Renderer = new ToolStripProfessionalRenderer(new GlassMenuColors(DarkGlass)),
                ShowImageMargin = false
            };
            return m;
        }

        private void ShowMenuSafe(ContextMenuStrip m, Point screenPos)
        {
            Point clientPt = this.PointToClient(screenPos);
            if (clientPt.X < 0) clientPt.X = 0;
            if (clientPt.Y < TopBarHeight() + 4) clientPt.Y = TopBarHeight() + 4;
            WrapMenu(m);
            m.Show(this, clientPt);
        }

        private void WrapMenu(ContextMenuStrip m)
        {
            m.Opened += delegate { Program.RegisterMenu(m); BeginHold(); };
            m.Closed += delegate { Program.UnregisterMenu(m); EndHold(); };
            m.Disposed += delegate { Program.UnregisterMenu(m); };
        }

        public void ShowPinGuide()
        {
            string msg = "把「" + (group != null ? group.name : "") + "」分组图标固定到任务栏：\r\n\r\n" +
                "方法一（最简单）：任务栏上已经有一个彩色「" + (group != null ? group.name : "") + "」入口图标，" +
                "用鼠标【右键点击任务栏上的这个彩色图标】，在弹出菜单里点「固定到任务栏」（或「Pin to taskbar」）。\r\n\r\n" +
                "方法二（拖拽固定）：桌面上有快捷方式「分组-" + (group != null ? group.name : "") + ".lnk」，用鼠标按住它直接拖到屏幕底部任务栏上松手即可。\r\n\r\n" +
                "固定成功后，以后即使没开主程序，点击它也会自动唤出分组；鼠标指向图标会自动弹出快捷方式列表。";
            Form d = new Form { Text = "固定到任务栏", Width = 520, Height = 340, StartPosition = FormStartPosition.CenterScreen, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, Font = F(9.5f) };
            TextBox tb = new TextBox { Multiline = true, ReadOnly = true, Text = msg, Left = 18, Top = 16, Width = 470, Height = 215, ScrollBars = ScrollBars.Vertical, BackColor = Color.White, BorderStyle = BorderStyle.FixedSingle };
            Button btnOpenDir = new Button { Text = "打开入口文件夹", Left = 18, Top = 246, Width = 130, Height = 34 };
            btnOpenDir.Click += delegate { string dir = Path.Combine(mgr.BaseDir, "分组入口"); Process.Start("explorer.exe", dir); };
            Button btnDesktop = new Button { Text = "在桌面生成快捷方式", Left = 160, Top = 246, Width = 150, Height = 34 };
            btnDesktop.Click += delegate { if (group != null) Program.CreateDesktopShortcut(group.name); MessageBox.Show("已在桌面生成快捷方式，请从桌面拖入任务栏。", "分组容器"); };
            Button ok = new Button { Text = "知道了", Left = 385, Top = 246, Width = 100, Height = 34, DialogResult = DialogResult.OK };
            d.Controls.AddRange(new Control[] { tb, btnOpenDir, btnDesktop, ok });
            d.AcceptButton = ok;
            NativeHelper.ShowFormDialog(this, d);
        }

        private void RenameGroup()
        {
            if (group == null) return;
            Form d = new Form { Text = "重命名分组", Width = 380, Height = 170, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false };
            TextBox t = new TextBox { Left = 22, Top = 24, Width = 315, Text = group.name };
            Button ok = new Button { Text = "确定", Left = 172, Top = 78, Width = 80, Height = 30, DialogResult = DialogResult.OK };
            Button cancel = new Button { Text = "取消", Left = 258, Top = 78, Width = 80, Height = 30, DialogResult = DialogResult.Cancel };
            d.Controls.AddRange(new Control[] { t, ok, cancel });
            d.AcceptButton = ok; d.CancelButton = cancel;
            if (NativeHelper.ShowFormDialog(this, d) != DialogResult.OK) return;
            string nn = t.Text.Trim();
            if (nn.Length == 0 || string.Equals(nn, group.name, StringComparison.Ordinal)) return;
            if (mgr.FindGroup(nn) != null) { MessageBox.Show("已存在同名分组"); return; }
            group.name = nn;
            mgr.Save();
            Program.GenerateEntries(mgr, false);
            Rebuild();
        }

        private void DeleteCurrentGroup()
        {
            if (group == null) return;
            if (MessageBox.Show("确定删除分组「" + group.name + "」吗？（只删分组配置，不删除软件本身）", "删除分组", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            GroupDef cur = group;
            foreach (ItemDef it in new List<ItemDef>(cur.items)) TabShellManager.ReleaseItem(mgr, cur, it);
            mgr.Groups.Remove(cur);
            if (mgr.Groups.Count == 0) mgr.Groups.Add(new GroupDef { name = "默认分组", color = "#3B82F6" });
            mgr.Save();
            Hide();
        }

        private void EditItem(ItemDef it)
        {
            Form d = new Form { Text = "编辑项目", Width = 480, Height = 240, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false };
            Label l1 = new Label { Text = "名称：", Left = 20, Top = 24, Width = 60 };
            TextBox tName = new TextBox { Left = 86, Top = 20, Width = 350, Text = it.name };
            Label l2 = new Label { Text = "路径/网址：", Left = 14, Top = 64, Width = 68 };
            TextBox tPath = new TextBox { Left = 86, Top = 60, Width = 270, Text = it.type == "url" ? it.url : it.path };
            Button browse = new Button { Text = "浏览…", Left = 360, Top = 59, Width = 76, Height = 26 };
            browse.Click += delegate
            {
                List<string> p = NativeHelper.PickShortcuts(d, "选择程序或快捷方式", false);
                if (p.Count > 0) tPath.Text = p[0];
            };
            Button ok = new Button { Text = "保存", Left = 258, Top = 130, Width = 85, Height = 32, DialogResult = DialogResult.OK };
            Button cancel = new Button { Text = "取消", Left = 352, Top = 130, Width = 85, Height = 32, DialogResult = DialogResult.Cancel };
            d.Controls.AddRange(new Control[] { l1, tName, l2, tPath, browse, ok, cancel });
            d.AcceptButton = ok; d.CancelButton = cancel;
            if (NativeHelper.ShowFormDialog(this, d) == DialogResult.OK)
            {
                it.name = tName.Text.Trim();
                string val = tPath.Text.Trim();
                if (it.type == "url") it.url = val; else it.path = val;
                mgr.Save(); Rebuild();
            }
        }

        private void ReplaceShortcut(ItemDef it)
        {
            List<string> p = NativeHelper.PickShortcuts(this, "选择新的快捷方式或程序", false);
            if (p == null || p.Count == 0) return;
            ItemDef res = NativeHelper.BuildItemFromFile(p[0]);
            it.path = res.path; it.trackExe = res.trackExe; it.args = res.args;
            it.appId = res.appId;
            it.icon = res.icon;
            if (res.type == "url") { it.type = "url"; it.url = res.url; }
            it.track = true;
            mgr.Save(); Rebuild();
        }
    }
}
