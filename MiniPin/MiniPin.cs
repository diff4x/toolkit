using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace MiniPin
{
    static class Config
    {
        public static readonly string SaveDir = @"D:\tmp\screenshot";        // 默认保存目录
        public static readonly string DefaultFormat = "jpg";                 // 另存为默认格式: jpg 或 png
        public static readonly long JpegQuality = 90L;                       // JPEG 质量 (1-100)
        public static readonly Color BorderColor = Color.FromArgb(0, 162, 232); // 截屏拉框与托盘图标色
        public static readonly Color PinBorderLight = Color.FromArgb(230, 230, 230); // SETUNA2 上/左 1px 高光
        public static readonly Color PinBorderDark = Color.FromArgb(60, 60, 60);     // SETUNA2 右/下 1px 阴影
        public const int MaxHistory = 20;                                    // 历史截图上限
        public const int ThumbWidth = 88;                                    // 历史缩略图宽
        public const int ThumbHeight = 50;                                   // 历史缩略图高

        // 全局截图热键: Ctrl + ` (VK_OEM_3 = 0xC0)
        public const uint HotkeyModifiers = 0x0002; // MOD_CONTROL
        public const uint HotkeyKey = 0xC0;         // ` 键
    }

    static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        private static Mutex singleInstanceMutex;

        [STAThread]
        static void Main()
        {
            bool createdNew;
            singleInstanceMutex = new Mutex(true, "Local\\MiniPin_SingleInstance_Mutex", out createdNew);
            if (!createdNew) return;

            try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } // Per-Monitor V2 DPI
            catch
            {
                try { SetProcessDPIAware(); } catch { }
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new TrayAppContext());
            GC.KeepAlive(singleInstanceMutex);
        }
    }

    class HistoryEntry : IDisposable
    {
        public Bitmap FullImage { get; private set; }
        public Bitmap Thumbnail { get; private set; }
        public Point OriginalLocation { get; private set; }
        public DateTime CapturedAt { get; private set; }
        public int ImageWidth { get; private set; }
        public int ImageHeight { get; private set; }

        public HistoryEntry(Bitmap source, Point location)
        {
            FullImage = (Bitmap)source.Clone();
            Thumbnail = CreateThumbnail(source, Config.ThumbWidth, Config.ThumbHeight);
            OriginalLocation = location;
            CapturedAt = DateTime.Now;
            ImageWidth = source.Width;
            ImageHeight = source.Height;
        }

        private static Bitmap CreateThumbnail(Bitmap src, int boxW, int boxH)
        {
            Bitmap thumb = new Bitmap(boxW, boxH, PixelFormat.Format32bppRgb);
            using (Graphics g = Graphics.FromImage(thumb))
            {
                g.Clear(Color.FromArgb(36, 36, 36));
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;

                double ratio = Math.Min((double)(boxW - 2) / src.Width, (double)(boxH - 2) / src.Height);
                if (ratio > 1.0) ratio = 1.0;
                int dw = Math.Max(1, (int)Math.Round(src.Width * ratio));
                int dh = Math.Max(1, (int)Math.Round(src.Height * ratio));
                int dx = (boxW - dw) / 2;
                int dy = (boxH - dh) / 2;

                g.DrawImage(src, new Rectangle(dx, dy, dw, dh));
                using (Pen border = new Pen(Color.FromArgb(110, 110, 110), 1))
                {
                    g.DrawRectangle(border, 0, 0, boxW - 1, boxH - 1);
                }
            }
            return thumb;
        }

        public void Dispose()
        {
            if (FullImage != null) { FullImage.Dispose(); FullImage = null; }
            if (Thumbnail != null) { Thumbnail.Dispose(); Thumbnail = null; }
        }
    }

    static class PinManager
    {
        private static readonly List<HistoryEntry> history = new List<HistoryEntry>();
        private static readonly List<PinForm> activePins = new List<PinForm>();

        public static void CaptureAndPin(Bitmap cropped, Point location)
        {
            HistoryEntry entry = new HistoryEntry(cropped, location);
            history.Insert(0, entry);
            while (history.Count > Config.MaxHistory)
            {
                HistoryEntry oldest = history[history.Count - 1];
                history.RemoveAt(history.Count - 1);
                oldest.Dispose();
            }
            ShowPin(cropped, location);
        }

        public static void RestoreFromHistory(HistoryEntry entry)
        {
            if (entry == null || entry.FullImage == null) return;
            Point loc = entry.OriginalLocation;

            int guard = 0;
            while (HasPinAt(loc) && guard < 15)
            {
                loc = new Point(loc.X + 20, loc.Y + 20);
                guard++;
            }

            Bitmap clone = (Bitmap)entry.FullImage.Clone();
            ShowPin(clone, loc);
        }

        private static bool HasPinAt(Point loc)
        {
            foreach (PinForm p in activePins)
            {
                if (!p.IsDisposed && p.Location.X == loc.X && p.Location.Y == loc.Y)
                    return true;
            }
            return false;
        }

        private static void ShowPin(Bitmap ownedBitmap, Point loc)
        {
            PinForm pin = new PinForm(ownedBitmap, loc);
            activePins.Add(pin);
            pin.FormClosed += delegate { activePins.Remove(pin); };
            pin.Show();
            pin.Activate();
        }

        public static void ClearHistory()
        {
            foreach (HistoryEntry entry in history)
            {
                entry.Dispose();
            }
            history.Clear();
        }

        public static void DisposeAll()
        {
            List<PinForm> copy = new List<PinForm>(activePins);
            foreach (PinForm p in copy)
            {
                if (!p.IsDisposed) p.Close();
            }
            activePins.Clear();
            ClearHistory();
        }

        public static void PopulateHistoryMenu(ToolStripMenuItem parentItem, string titlePrefix)
        {
            for (int i = parentItem.DropDownItems.Count - 1; i >= 0; i--)
            {
                ToolStripItem old = parentItem.DropDownItems[i];
                old.Image = null;
                parentItem.DropDownItems.RemoveAt(i);
                old.Dispose();
            }

            parentItem.Text = string.Format("{0} ({1}/{2})", titlePrefix, history.Count, Config.MaxHistory);

            ToolStripDropDownMenu dd = parentItem.DropDown as ToolStripDropDownMenu;
            if (dd != null)
            {
                dd.ShowCheckMargin = false;
                dd.ShowImageMargin = true;
                dd.ImageScalingSize = new Size(Config.ThumbWidth, Config.ThumbHeight);
                dd.MaximumSize = new Size(360, 620);
            }

            if (history.Count == 0)
            {
                ToolStripMenuItem empty = new ToolStripMenuItem("(暂无历史截图)");
                empty.Enabled = false;
                parentItem.DropDownItems.Add(empty);
                return;
            }

            for (int i = 0; i < history.Count; i++)
            {
                HistoryEntry captured = history[i];
                string label = string.Format("#{0}  {1}  ({2}x{3})",
                    i + 1,
                    captured.CapturedAt.ToString("HH:mm:ss"),
                    captured.ImageWidth,
                    captured.ImageHeight);

                ToolStripMenuItem item = new ToolStripMenuItem(label);
                item.Image = captured.Thumbnail;
                item.ImageScaling = ToolStripItemImageScaling.None;
                item.ImageAlign = ContentAlignment.MiddleLeft;
                item.TextAlign = ContentAlignment.MiddleLeft;
                item.Padding = new Padding(2, 3, 6, 3);
                item.Click += delegate { RestoreFromHistory(captured); };
                parentItem.DropDownItems.Add(item);
            }
        }
    }

    class TrayAppContext : ApplicationContext
    {
        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr hIcon);

        private NotifyIcon trayIcon;
        private HotkeyWindow hotkeyWin;
        private ToolStripMenuItem trayHistoryItem;
        private bool isCapturing = false;

        public TrayAppContext()
        {
            ContextMenuStrip menu = new ContextMenuStrip();
            trayHistoryItem = new ToolStripMenuItem("历史截图预览 (0/20)");

            menu.Items.Add("截图悬浮 (Ctrl+`)", null, delegate { StartCapture(); });
            menu.Items.Add(trayHistoryItem);
            menu.Items.Add("清空历史截图", null, delegate { PinManager.ClearHistory(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("打开默认保存目录", null, delegate {
                Directory.CreateDirectory(Config.SaveDir);
                Process.Start("explorer.exe", Config.SaveDir);
            });
            menu.Items.Add("退出", null, delegate { ExitApp(); });

            menu.Opening += delegate { PinManager.PopulateHistoryMenu(trayHistoryItem, "历史截图预览"); };

            trayIcon = new NotifyIcon();
            trayIcon.Icon = CreateTrayIcon();
            trayIcon.Text = "MiniPin (Ctrl+`)";
            trayIcon.ContextMenuStrip = menu;
            trayIcon.DoubleClick += delegate { StartCapture(); };
            trayIcon.Visible = true;

            hotkeyWin = new HotkeyWindow(Config.HotkeyModifiers, Config.HotkeyKey, StartCapture);
            if (!hotkeyWin.Registered)
            {
                MessageBox.Show("全局热键 Ctrl+` 已被其他程序占用，请释放该热键后重启 MiniPin。",
                    "MiniPin", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void StartCapture()
        {
            if (isCapturing) return;
            isCapturing = true;

            try
            {
                Rectangle vs = SystemInformation.VirtualScreen;
                Bitmap full = new Bitmap(vs.Width, vs.Height, PixelFormat.Format32bppRgb);
                using (Graphics g = Graphics.FromImage(full))
                {
                    g.CopyFromScreen(vs.Left, vs.Top, 0, 0, vs.Size, CopyPixelOperation.SourceCopy);
                }

                CaptureForm overlay = new CaptureForm(full, vs);
                overlay.FormClosed += delegate { isCapturing = false; };
                overlay.Show();
                overlay.Activate();
            }
            catch (Exception ex)
            {
                isCapturing = false;
                MessageBox.Show("截屏失败：" + ex.Message, "MiniPin", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void ExitApp()
        {
            PinManager.DisposeAll();
            trayIcon.Visible = false;
            trayIcon.Dispose();
            hotkeyWin.Dispose();
            Application.Exit();
        }

        private static Icon CreateTrayIcon()
        {
            using (Bitmap bmp = new Bitmap(16, 16))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                using (Pen p = new Pen(Config.BorderColor, 2))
                {
                    g.DrawRectangle(p, 2, 2, 11, 11);
                }
                g.FillRectangle(Brushes.White, 6, 6, 4, 4);
                IntPtr hIcon = bmp.GetHicon();
                Icon clone = (Icon)Icon.FromHandle(hIcon).Clone();
                DestroyIcon(hIcon);
                return clone;
            }
        }
    }

    class HotkeyWindow : NativeWindow, IDisposable
    {
        private const int WM_HOTKEY = 0x0312;
        private const int HOTKEY_ID = 1;
        private readonly Action callback;

        [DllImport("user32.dll")]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        public bool Registered { get; private set; }

        public HotkeyWindow(uint modifiers, uint vk, Action onHotkey)
        {
            callback = onHotkey;
            CreateHandle(new CreateParams());
            Registered = RegisterHotKey(Handle, HOTKEY_ID, modifiers, vk);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == HOTKEY_ID)
            {
                if (callback != null) callback();
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero)
            {
                UnregisterHotKey(Handle, HOTKEY_ID);
                DestroyHandle();
            }
        }
    }

    class CaptureForm : Form
    {
        private readonly Bitmap screenBmp;
        private readonly Rectangle virtualBounds;
        private bool selecting = false;
        private Point startPt;
        private Point currentPt;

        public CaptureForm(Bitmap screenshot, Rectangle vBounds)
        {
            screenBmp = screenshot;
            virtualBounds = vBounds;

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = virtualBounds;
            BackColor = Color.Black;
            TopMost = true;
            ShowInTaskbar = false;
            DoubleBuffered = true;
            KeyPreview = true;
            Cursor = Cursors.Cross;
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            Bounds = virtualBounds;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) Close();
            base.OnKeyDown(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right)
            {
                Close();
                return;
            }
            if (e.Button == MouseButtons.Left)
            {
                selecting = true;
                startPt = e.Location;
                currentPt = e.Location;
                Invalidate();
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (selecting)
            {
                currentPt = e.Location;
                Invalidate();
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && selecting)
            {
                selecting = false;
                currentPt = e.Location;
                Rectangle sel = GetSelectionRect();
                sel = Rectangle.Intersect(sel, new Rectangle(0, 0, screenBmp.Width, screenBmp.Height));

                if (sel.Width >= 5 && sel.Height >= 5)
                {
                    Bitmap cropped = screenBmp.Clone(sel, PixelFormat.Format32bppRgb);
                    Point pinLoc = new Point(virtualBounds.X + sel.X - 1, virtualBounds.Y + sel.Y - 1);
                    Close();
                    PinManager.CaptureAndPin(cropped, pinLoc);
                }
                else
                {
                    Close();
                }
            }
            base.OnMouseUp(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.DrawImageUnscaled(screenBmp, 0, 0);
            Rectangle sel = GetSelectionRect();

            using (SolidBrush dim = new SolidBrush(Color.FromArgb(95, 0, 0, 0)))
            {
                if (selecting && sel.Width > 0 && sel.Height > 0)
                {
                    e.Graphics.FillRectangle(dim, 0, 0, ClientSize.Width, sel.Top);
                    e.Graphics.FillRectangle(dim, 0, sel.Bottom, ClientSize.Width, ClientSize.Height - sel.Bottom);
                    e.Graphics.FillRectangle(dim, 0, sel.Top, sel.Left, sel.Height);
                    e.Graphics.FillRectangle(dim, sel.Right, sel.Top, ClientSize.Width - sel.Right, sel.Height);

                    using (Pen pen = new Pen(Config.BorderColor, 1))
                    {
                        e.Graphics.DrawRectangle(pen, sel.X, sel.Y, sel.Width - 1, sel.Height - 1);
                    }

                    string dimText = string.Format("{0} x {1}", sel.Width, sel.Height);
                    SizeF sz = e.Graphics.MeasureString(dimText, Font);
                    int tx = sel.X;
                    int ty = sel.Y - (int)sz.Height - 6;
                    if (ty < 4) ty = sel.Y + 4;
                    using (SolidBrush tagBg = new SolidBrush(Color.FromArgb(190, 20, 20, 20)))
                    {
                        e.Graphics.FillRectangle(tagBg, tx, ty, sz.Width + 6, sz.Height + 2);
                    }
                    e.Graphics.DrawString(dimText, Font, Brushes.White, tx + 3, ty + 1);
                }
                else
                {
                    e.Graphics.FillRectangle(dim, 0, 0, ClientSize.Width, ClientSize.Height);
                }
            }
        }

        private Rectangle GetSelectionRect()
        {
            int x = Math.Min(startPt.X, currentPt.X);
            int y = Math.Min(startPt.Y, currentPt.Y);
            int w = Math.Abs(currentPt.X - startPt.X);
            int h = Math.Abs(currentPt.Y - startPt.Y);
            return new Rectangle(x, y, w, h);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            screenBmp.Dispose();
            base.OnFormClosed(e);
        }
    }

    class PinForm : Form
    {
        private const int WM_GETMINMAXINFO = 0x0024;

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAXINFO
        {
            public POINT ptReserved;
            public POINT ptMaxSize;
            public POINT ptMaxPosition;
            public POINT ptMinTrackSize;
            public POINT ptMaxTrackSize;
        }

        private readonly Bitmap originalImage;
        private readonly ContextMenuStrip pinMenu;
        private readonly ToolStripMenuItem historyMenuItem;
        private double scale = 1.0;
        private bool isDragging = false;
        private Point dragCursorStart;
        private Point dragFormStart;

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ClassStyle |= 0x00020000; // CS_DROPSHADOW 原生阴影
                return cp;
            }
        }

        public PinForm(Bitmap img, Point screenLocation)
        {
            originalImage = img;

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Location = screenLocation;
            BackColor = Color.Black;
            MinimumSize = new Size(12, 12);
            ClientSize = new Size(img.Width + 2, img.Height + 2);
            TopMost = true;
            ShowInTaskbar = false;
            DoubleBuffered = true;
            KeyPreview = true;

            pinMenu = new ContextMenuStrip();
            historyMenuItem = new ToolStripMenuItem("3. 历史截图预览");

            pinMenu.Items.Add("1. 保存截图到指定目录...", null, delegate { SaveWithDialog(); });
            pinMenu.Items.Add("2. 重置原来大小", null, delegate { ResetSize(); });
            pinMenu.Items.Add(historyMenuItem);
            pinMenu.Items.Add("4. 清空历史截图", null, delegate { PinManager.ClearHistory(); });

            pinMenu.Opening += delegate { PinManager.PopulateHistoryMenu(historyMenuItem, "3. 历史截图预览"); };
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == WM_GETMINMAXINFO)
            {
                MINMAXINFO mmi = (MINMAXINFO)Marshal.PtrToStructure(m.LParam, typeof(MINMAXINFO));
                int allowW = Math.Max(8192, originalImage.Width + 100);
                int allowH = Math.Max(8192, originalImage.Height + 100);
                mmi.ptMaxTrackSize.X = Math.Max(mmi.ptMaxTrackSize.X, allowW);
                mmi.ptMaxTrackSize.Y = Math.Max(mmi.ptMaxTrackSize.Y, allowH);
                Marshal.StructureToPtr(mmi, m.LParam, false);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Math.Abs(scale - 1.0) < 0.001)
            {
                e.Graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            }
            else if (scale > 1.0)
            {
                e.Graphics.InterpolationMode = InterpolationMode.Bilinear;
            }
            else
            {
                e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                e.Graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            }

            e.Graphics.DrawImage(originalImage, new Rectangle(1, 1, ClientSize.Width - 2, ClientSize.Height - 2));

            int w = ClientSize.Width - 1;
            int h = ClientSize.Height - 1;
            e.Graphics.PixelOffsetMode = PixelOffsetMode.Default;
            e.Graphics.SmoothingMode = SmoothingMode.None;

            using (Pen lightPen = new Pen(Config.PinBorderLight, 1))
            using (Pen darkPen = new Pen(Config.PinBorderDark, 1))
            {
                e.Graphics.DrawLine(lightPen, 0, 0, w, 0); // 上边高光
                e.Graphics.DrawLine(lightPen, 0, 0, 0, h); // 左边高光
                e.Graphics.DrawLine(darkPen, w, 1, w, h);  // 右边阴影
                e.Graphics.DrawLine(darkPen, 1, h, w, h);  // 下边阴影
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            Activate();
            if (e.Button == MouseButtons.Left)
            {
                isDragging = true;
                dragCursorStart = Cursor.Position;
                dragFormStart = Location;
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (isDragging)
            {
                Point cur = Cursor.Position;
                int nx = dragFormStart.X + (cur.X - dragCursorStart.X);
                int ny = dragFormStart.Y + (cur.Y - dragCursorStart.Y);

                // 拖动兜底：至少保留 60px 在可视桌面内，防止拖出屏幕找不回来
                Rectangle vs = SystemInformation.VirtualScreen;
                int keepX = Math.Min(60, Width);
                int keepY = Math.Min(60, Height);
                if (nx + Width < vs.Left + keepX) nx = vs.Left + keepX - Width;
                if (nx > vs.Right - keepX) nx = vs.Right - keepX;
                if (ny + Height < vs.Top + keepY) ny = vs.Top + keepY - Height;
                if (ny > vs.Bottom - keepY) ny = vs.Bottom - keepY;

                Location = new Point(nx, ny);
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                isDragging = false;
            }
            else if (e.Button == MouseButtons.Right)
            {
                pinMenu.Show(this, e.Location);
            }
            base.OnMouseUp(e);
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                isDragging = false;
                Close();
            }
            base.OnMouseDoubleClick(e);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (e.Delta == 0) return;

            Rectangle wa = Screen.FromControl(this).WorkingArea;
            int maxImgW = Math.Max(originalImage.Width, wa.Width - 2);
            int maxImgH = Math.Max(originalImage.Height, wa.Height - 2);
            double maxByScreen = Math.Min((double)maxImgW / originalImage.Width, (double)maxImgH / originalImage.Height);
            double maxScale = Math.Min(8.0, maxByScreen);
            if (maxScale < 1.0) maxScale = 1.0;

            const double minScale = 0.15;
            if (e.Delta > 0 && scale >= maxScale - 0.0005) return;
            if (e.Delta < 0 && scale <= minScale + 0.0005) return;

            double factor = (e.Delta > 0) ? 1.12 : (1.0 / 1.12);
            double nextScale = scale * factor;
            if (nextScale < minScale) nextScale = minScale;
            if (nextScale > maxScale) nextScale = maxScale;
            if (Math.Abs(nextScale - 1.0) < 0.04) nextScale = 1.0;

            int oldImgW = Math.Max(1, ClientSize.Width - 2);
            int oldImgH = Math.Max(1, ClientSize.Height - 2);
            int newImgW = Math.Max(10, Math.Min(maxImgW, (int)Math.Round(originalImage.Width * nextScale)));
            int newImgH = Math.Max(10, Math.Min(maxImgH, (int)Math.Round(originalImage.Height * nextScale)));

            if (newImgW == oldImgW && newImgH == oldImgH)
                return;

            Point screenPt = Cursor.Position;
            double anchorX, anchorY, relX, relY;
            if (Bounds.Contains(screenPt))
            {
                anchorX = screenPt.X;
                anchorY = screenPt.Y;
                relX = (screenPt.X - (Left + 1)) / (double)oldImgW;
                relY = (screenPt.Y - (Top + 1)) / (double)oldImgH;
                if (relX < 0.0) relX = 0.0; else if (relX > 1.0) relX = 1.0;
                if (relY < 0.0) relY = 0.0; else if (relY > 1.0) relY = 1.0;
            }
            else
            {
                anchorX = Left + Width / 2.0;
                anchorY = Top + Height / 2.0;
                relX = 0.5;
                relY = 0.5;
            }

            int newW = newImgW + 2;
            int newH = newImgH + 2;
            int newLeft = (int)Math.Round(anchorX - 1 - relX * newImgW);
            int newTop = (int)Math.Round(anchorY - 1 - relY * newImgH);

            // 视口限位：不大于屏幕工作区时整张图锁在屏内；原图超屏时至少留 120px 可控区域
            if (newW <= wa.Width)
            {
                if (newLeft < wa.Left) newLeft = wa.Left;
                if (newLeft + newW > wa.Right) newLeft = wa.Right - newW;
            }
            else
            {
                int keepX = Math.Min(120, newW);
                if (newLeft + newW < wa.Left + keepX) newLeft = wa.Left + keepX - newW;
                if (newLeft > wa.Right - keepX) newLeft = wa.Right - keepX;
            }

            if (newH <= wa.Height)
            {
                if (newTop < wa.Top) newTop = wa.Top;
                if (newTop + newH > wa.Bottom) newTop = wa.Bottom - newH;
            }
            else
            {
                int keepY = Math.Min(120, newH);
                if (newTop + newH < wa.Top + keepY) newTop = wa.Top + keepY - newH;
                if (newTop > wa.Bottom - keepY) newTop = wa.Bottom - keepY;
            }

            int prevW = ClientSize.Width;
            int prevH = ClientSize.Height;
            Point prevLoc = Location;

            SetBounds(newLeft, newTop, newW, newH);

            // 若系统未实际改变窗口尺寸，立刻回退坐标，彻底杜绝空转平移
            if (ClientSize.Width == prevW && ClientSize.Height == prevH)
            {
                Location = prevLoc;
                return;
            }

            if (ClientSize.Width == newW && ClientSize.Height == newH)
            {
                scale = nextScale;
            }
            else
            {
                scale = Math.Min(
                    (ClientSize.Width - 2) / (double)originalImage.Width,
                    (ClientSize.Height - 2) / (double)originalImage.Height);
            }

            Invalidate();
            base.OnMouseWheel(e);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                Close();
            }
            else if (e.Control && e.KeyCode == Keys.X)
            {
                if (CopyToClipboard()) Close();
            }
            else if (e.Control && e.KeyCode == Keys.C)
            {
                CopyToClipboard();
            }
            base.OnKeyDown(e);
        }

        private void ResetSize()
        {
            scale = 1.0;
            int newW = originalImage.Width + 2;
            int newH = originalImage.Height + 2;

            Rectangle wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            int centerX = Left + Width / 2;
            int centerY = Top + Height / 2;
            if (!wa.Contains(centerX, centerY))
            {
                centerX = Cursor.Position.X;
                centerY = Cursor.Position.Y;
            }

            int newLeft = centerX - newW / 2;
            int newTop = centerY - newH / 2;

            if (newLeft + newW > wa.Right) newLeft = wa.Right - newW;
            if (newTop + newH > wa.Bottom) newTop = wa.Bottom - newH;
            if (newLeft < wa.Left) newLeft = wa.Left;
            if (newTop < wa.Top) newTop = wa.Top;

            SetBounds(newLeft, newTop, newW, newH);
            Invalidate();
        }

        private bool CopyToClipboard()
        {
            for (int i = 0; i < 5; i++)
            {
                try
                {
                    Clipboard.SetImage(originalImage);
                    return true;
                }
                catch
                {
                    Thread.Sleep(40);
                }
            }
            return false;
        }

        private void SaveWithDialog()
        {
            Directory.CreateDirectory(Config.SaveDir);
            using (SaveFileDialog dlg = new SaveFileDialog())
            {
                dlg.InitialDirectory = Config.SaveDir;
                dlg.Filter = "JPEG 图片 (*.jpg)|*.jpg|PNG 图片 (*.png)|*.png";
                string ext = Config.DefaultFormat.TrimStart('.').ToLowerInvariant();
                dlg.FilterIndex = (ext == "png") ? 2 : 1;
                dlg.FileName = DateTime.Now.ToString("yyyyMMdd_HHmmss") + "." + ext;

                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    try
                    {
                        ImageHelper.Save(originalImage, dlg.FileName, Config.JpegQuality);
                        Close();
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show("保存失败：" + ex.Message, "MiniPin", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                }
            }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            for (int i = historyMenuItem.DropDownItems.Count - 1; i >= 0; i--)
            {
                historyMenuItem.DropDownItems[i].Image = null;
            }
            pinMenu.Dispose();
            originalImage.Dispose();
            base.OnFormClosed(e);
        }
    }

    static class ImageHelper
    {
        public static void Save(Image img, string path, long jpegQuality)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext == ".png")
            {
                img.Save(path, ImageFormat.Png);
                return;
            }

            ImageCodecInfo jpgEncoder = null;
            foreach (ImageCodecInfo codec in ImageCodecInfo.GetImageEncoders())
            {
                if (codec.MimeType == "image/jpeg")
                {
                    jpgEncoder = codec;
                    break;
                }
            }

            if (jpgEncoder == null)
            {
                img.Save(path, ImageFormat.Jpeg);
                return;
            }

            using (EncoderParameters ep = new EncoderParameters(1))
            using (EncoderParameter p = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, jpegQuality))
            {
                ep.Param[0] = p;
                img.Save(path, jpgEncoder, ep);
            }
        }
    }
}