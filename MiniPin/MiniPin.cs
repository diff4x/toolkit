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
        public static readonly string SaveDir = @"D:\tmp\screenshot";                 // 默认/快存保存目录
        public static readonly string DefaultFormat = "jpg";                          // 默认格式: jpg 或 png
        public static readonly long JpegQuality = 90L;                                // JPEG 质量 (1-100)
        public static readonly Color BorderColor = Color.FromArgb(0, 162, 232);       // 截屏拉框与托盘图标色

        // 非焦点状态：克制的 SETUNA2 柔灰斜角边
        public static readonly Color PinBorderLight = Color.FromArgb(170, 170, 170);
        public static readonly Color PinBorderDark = Color.FromArgb(55, 55, 55);

        // 焦点状态：低调沉稳的柔雾蓝（不刺眼）
        public static readonly Color PinBorderActiveLight = Color.FromArgb(92, 148, 184);
        public static readonly Color PinBorderActiveDark = Color.FromArgb(48, 88, 118);

        public const int MaxHistory = 20;                                             // 历史截图上限
        public const int ThumbWidth = 88;                                             // 历史缩略图宽
        public const int ThumbHeight = 50;                                            // 历史缩略图高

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
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern uint RegisterWindowMessage(string lpString);
        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        private static readonly IntPtr HWND_BROADCAST = new IntPtr(0xFFFF);
        private static Mutex singleInstanceMutex;

        public static uint WakeMessageId { get; private set; }

        [STAThread]
        static void Main()
        {
            WakeMessageId = RegisterWindowMessage("MiniPin_WakeExistingInstance_Msg");

            bool createdNew;
            singleInstanceMutex = new Mutex(true, "Local\\MiniPin_SingleInstance_Mutex", out createdNew);
            if (!createdNew)
            {
                if (WakeMessageId != 0)
                {
                    PostMessage(HWND_BROADCAST, WakeMessageId, IntPtr.Zero, IntPtr.Zero);
                }
                return;
            }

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

    // 轻量级无焦点瞬态 Toast（鼠标穿透、不抢焦点，用于图层关闭后或屏幕提示）
    class ToastForm : Form
    {
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;

        private static ToastForm currentToast;

        private readonly string message;
        private readonly Font textFont;
        private readonly System.Windows.Forms.Timer closeTimer;

        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        private ToastForm(string text, int durationMs)
        {
            message = text;
            textFont = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular);

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            ShowInTaskbar = false;
            DoubleBuffered = true;
            BackColor = Color.FromArgb(30, 30, 30);
            Opacity = 0.90;

            Size textSize = TextRenderer.MeasureText(message, textFont);
            ClientSize = new Size(textSize.Width + 20, textSize.Height + 12);

            closeTimer = new System.Windows.Forms.Timer();
            closeTimer.Interval = Math.Max(300, durationMs);
            closeTimer.Tick += delegate
            {
                closeTimer.Stop();
                Close();
            };
        }

        public static void ShowAt(string text, Point screenCenter, int durationMs)
        {
            DismissCurrent();
            ToastForm toast = new ToastForm(text, durationMs);
            Rectangle wa = Screen.FromPoint(screenCenter).WorkingArea;

            int x = screenCenter.X - toast.Width / 2;
            int y = screenCenter.Y - toast.Height / 2;
            if (x < wa.Left + 8) x = wa.Left + 8;
            if (x + toast.Width > wa.Right - 8) x = wa.Right - toast.Width - 8;
            if (y < wa.Top + 8) y = wa.Top + 8;
            if (y + toast.Height > wa.Bottom - 8) y = wa.Bottom - toast.Height - 8;

            toast.Location = new Point(x, y);
            currentToast = toast;
            toast.Show();
            toast.closeTimer.Start();
        }

        public static void ShowBottomRight(string text, int durationMs)
        {
            DismissCurrent();
            ToastForm toast = new ToastForm(text, durationMs);
            Rectangle wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            toast.Location = new Point(wa.Right - toast.Width - 16, wa.Bottom - toast.Height - 16);
            currentToast = toast;
            toast.Show();
            toast.closeTimer.Start();
        }

        public static void DismissCurrent()
        {
            if (currentToast != null && !currentToast.IsDisposed)
            {
                currentToast.closeTimer.Stop();
                currentToast.Close();
            }
            currentToast = null;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            using (SolidBrush bg = new SolidBrush(Color.FromArgb(30, 30, 30)))
            using (Pen border = new Pen(Color.FromArgb(88, 88, 88), 1))
            {
                e.Graphics.FillRectangle(bg, 0, 0, ClientSize.Width, ClientSize.Height);
                e.Graphics.DrawRectangle(border, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
            }
            TextRenderer.DrawText(
                e.Graphics,
                message,
                textFont,
                new Rectangle(0, 0, ClientSize.Width, ClientSize.Height),
                Color.FromArgb(242, 242, 242),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (currentToast == this) currentToast = null;
            closeTimer.Dispose();
            textFont.Dispose();
            base.OnFormClosed(e);
        }
    }

    // 历史记录：仅常驻缩略图与压缩后的 PNG 字节流，原图按需解码
    class HistoryEntry : IDisposable
    {
        private byte[] pngBytes;

        public Bitmap Thumbnail { get; private set; }
        public Point OriginalLocation { get; private set; }
        public DateTime CapturedAt { get; private set; }
        public int ImageWidth { get; private set; }
        public int ImageHeight { get; private set; }

        public HistoryEntry(Bitmap source, Point location)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                source.Save(ms, ImageFormat.Png);
                pngBytes = ms.ToArray();
            }
            Thumbnail = CreateThumbnail(source, Config.ThumbWidth, Config.ThumbHeight);
            OriginalLocation = location;
            CapturedAt = DateTime.Now;
            ImageWidth = source.Width;
            ImageHeight = source.Height;
        }

        public Bitmap LoadFullImage()
        {
            if (pngBytes == null || pngBytes.Length == 0) return null;
            using (MemoryStream ms = new MemoryStream(pngBytes))
            using (Image decoded = Image.FromStream(ms))
            {
                Bitmap bmp = new Bitmap(decoded.Width, decoded.Height, PixelFormat.Format32bppRgb);
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.DrawImageUnscaled(decoded, 0, 0);
                }
                return bmp;
            }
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
            pngBytes = null;
            if (Thumbnail != null) { Thumbnail.Dispose(); Thumbnail = null; }
        }
    }

    static class PinManager
    {
        private static readonly List<HistoryEntry> history = new List<HistoryEntry>();
        private static readonly List<PinForm> activePins = new List<PinForm>();

        public static bool HasHistory
        {
            get { return history.Count > 0; }
        }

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
            if (entry == null) return;
            Bitmap restored = entry.LoadFullImage();
            if (restored == null) return;

            Point loc = entry.OriginalLocation;
            int guard = 0;
            while (HasPinAt(loc) && guard < 15)
            {
                loc = new Point(loc.X + 20, loc.Y + 20);
                guard++;
            }

            ShowPin(restored, loc);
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

        public static void ConfirmAndClearHistory(IWin32Window owner)
        {
            if (history.Count == 0) return;
            DialogResult res = MessageBox.Show(
                owner,
                string.Format("确定清空全部 {0} 条历史截图记录吗？此操作不可撤销。", history.Count),
                "MiniPin - 清空历史",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2);

            if (res == DialogResult.Yes)
            {
                ClearHistory();
                ToastForm.ShowBottomRight("已清空历史截图", 1200);
            }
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
            ToastForm.DismissCurrent();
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
        private ToolStripMenuItem trayClearHistoryItem;
        private bool isCapturing = false;

        public TrayAppContext()
        {
            ContextMenuStrip menu = new ContextMenuStrip();
            trayHistoryItem = new ToolStripMenuItem("历史截图预览 (0/20)");
            trayClearHistoryItem = new ToolStripMenuItem("清空历史截图...", null, delegate
            {
                PinManager.ConfirmAndClearHistory(null);
            });

            menu.Items.Add("截图悬浮 (Ctrl+`)", null, delegate { StartCapture(); });
            menu.Items.Add(trayHistoryItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("打开默认保存目录", null, delegate
            {
                Directory.CreateDirectory(Config.SaveDir);
                Process.Start("explorer.exe", Config.SaveDir);
            });
            menu.Items.Add(trayClearHistoryItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出", null, delegate { ExitApp(); });

            menu.Opening += delegate
            {
                PinManager.PopulateHistoryMenu(trayHistoryItem, "历史截图预览");
                trayClearHistoryItem.Enabled = PinManager.HasHistory;
            };

            trayIcon = new NotifyIcon();
            trayIcon.Icon = CreateTrayIcon();
            trayIcon.Text = "MiniPin (Ctrl+`)";
            trayIcon.ContextMenuStrip = menu;
            trayIcon.DoubleClick += delegate { StartCapture(); };
            trayIcon.Visible = true;

            hotkeyWin = new HotkeyWindow(Config.HotkeyModifiers, Config.HotkeyKey, StartCapture, OnWakeExisting);
            if (!hotkeyWin.Registered)
            {
                MessageBox.Show("全局热键 Ctrl+` 已被其他程序占用，请释放该热键后重启 MiniPin。",
                    "MiniPin", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void OnWakeExisting()
        {
            ToastForm.ShowBottomRight("MiniPin 已在后台运行，按 Ctrl+` 或双击托盘图标截图", 2200);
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
        private readonly Action hotkeyCallback;
        private readonly Action wakeCallback;

        [DllImport("user32.dll")]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        public bool Registered { get; private set; }

        public HotkeyWindow(uint modifiers, uint vk, Action onHotkey, Action onWake)
        {
            hotkeyCallback = onHotkey;
            wakeCallback = onWake;
            CreateHandle(new CreateParams());
            Registered = RegisterHotKey(Handle, HOTKEY_ID, modifiers, vk);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == HOTKEY_ID)
            {
                if (hotkeyCallback != null) hotkeyCallback();
            }
            else if (Program.WakeMessageId != 0 && (uint)m.Msg == Program.WakeMessageId)
            {
                if (wakeCallback != null) wakeCallback();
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
        private readonly Font magFont;
        private bool selecting = false;
        private Point startPt;
        private Point currentPt;
        private Point cursorPt;

        public CaptureForm(Bitmap screenshot, Rectangle vBounds)
        {
            screenBmp = screenshot;
            virtualBounds = vBounds;
            magFont = new Font("Consolas", 8.5f, FontStyle.Regular);

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = virtualBounds;
            BackColor = Color.Black;
            TopMost = true;
            ShowInTaskbar = false;
            DoubleBuffered = true;
            KeyPreview = true;
            Cursor = Cursors.Cross;

            Point cur = Cursor.Position;
            cursorPt = new Point(cur.X - virtualBounds.X, cur.Y - virtualBounds.Y);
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
                cursorPt = e.Location;
                Invalidate();
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            cursorPt = e.Location;
            if (selecting)
            {
                currentPt = e.Location;
            }
            Invalidate();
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

            DrawMagnifier(e.Graphics);
        }

        private void DrawMagnifier(Graphics g)
        {
            const int half = 10;                // 采样半径 -> 21x21 像素
            const int sampleSize = half * 2 + 1;
            const int zoom = 5;                 // 5 倍放大 -> 105x105 预览区
            const int viewSize = sampleSize * zoom;
            const int infoH = 34;
            const int boxW = viewSize + 2;
            const int boxH = viewSize + infoH + 2;
            const int offset = 18;

            Point screenCursor = new Point(virtualBounds.X + cursorPt.X, virtualBounds.Y + cursorPt.Y);
            Rectangle curScreen = Screen.FromPoint(screenCursor).Bounds;
            Rectangle scrLocal = new Rectangle(
                curScreen.X - virtualBounds.X,
                curScreen.Y - virtualBounds.Y,
                curScreen.Width,
                curScreen.Height);

            int bx = cursorPt.X + offset;
            int by = cursorPt.Y + offset;
            if (bx + boxW > scrLocal.Right - 4) bx = cursorPt.X - boxW - offset;
            if (by + boxH > scrLocal.Bottom - 4) by = cursorPt.Y - boxH - offset;
            if (bx < scrLocal.Left + 4) bx = scrLocal.Left + 4;
            if (by < scrLocal.Top + 4) by = scrLocal.Top + 4;

            Rectangle viewRect = new Rectangle(bx + 1, by + 1, viewSize, viewSize);
            Rectangle infoRect = new Rectangle(bx + 1, by + 1 + viewSize, viewSize, infoH);

            using (SolidBrush viewBg = new SolidBrush(Color.FromArgb(30, 30, 30)))
            {
                g.FillRectangle(viewBg, viewRect);
            }

            // 仅将有效屏幕区域按像素级最近邻放大绘制
            Rectangle srcReq = new Rectangle(cursorPt.X - half, cursorPt.Y - half, sampleSize, sampleSize);
            Rectangle bmpBounds = new Rectangle(0, 0, screenBmp.Width, screenBmp.Height);
            Rectangle validSrc = Rectangle.Intersect(srcReq, bmpBounds);

            if (validSrc.Width > 0 && validSrc.Height > 0)
            {
                Rectangle validDest = new Rectangle(
                    viewRect.X + (validSrc.X - srcReq.X) * zoom,
                    viewRect.Y + (validSrc.Y - srcReq.Y) * zoom,
                    validSrc.Width * zoom,
                    validSrc.Height * zoom);

                InterpolationMode oldInterp = g.InterpolationMode;
                PixelOffsetMode oldOffset = g.PixelOffsetMode;
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(screenBmp, validDest, validSrc, GraphicsUnit.Pixel);
                g.InterpolationMode = oldInterp;
                g.PixelOffsetMode = oldOffset;
            }

            // 十字准星与中心像素高亮框
            int cx = viewRect.X + half * zoom;
            int cy = viewRect.Y + half * zoom;
            int midX = cx + zoom / 2;
            int midY = cy + zoom / 2;

            using (Pen crossPen = new Pen(Color.FromArgb(160, 0, 162, 232), 1))
            {
                g.DrawLine(crossPen, viewRect.Left, midY, cx - 1, midY);
                g.DrawLine(crossPen, cx + zoom, midY, viewRect.Right - 1, midY);
                g.DrawLine(crossPen, midX, viewRect.Top, midX, cy - 1);
                g.DrawLine(crossPen, midX, cy + zoom, midX, viewRect.Bottom - 1);
            }
            using (Pen centerPen = new Pen(Color.FromArgb(230, 255, 255, 255), 1))
            {
                g.DrawRectangle(centerPen, cx, cy, zoom - 1, zoom - 1);
            }

            // 底部坐标与中心点 HEX 色值
            int pxX = Math.Max(0, Math.Min(screenBmp.Width - 1, cursorPt.X));
            int pxY = Math.Max(0, Math.Min(screenBmp.Height - 1, cursorPt.Y));
            Color centerColor = screenBmp.GetPixel(pxX, pxY);

            using (SolidBrush infoBg = new SolidBrush(Color.FromArgb(225, 22, 22, 22)))
            {
                g.FillRectangle(infoBg, infoRect);
            }

            string coordText = string.Format("{0}, {1}", screenCursor.X, screenCursor.Y);
            string hexText = string.Format("#{0:X2}{1:X2}{2:X2}", centerColor.R, centerColor.G, centerColor.B);

            g.DrawString(coordText, magFont, Brushes.Gainsboro, infoRect.X + 4, infoRect.Y + 2);

            Rectangle swatch = new Rectangle(infoRect.X + 5, infoRect.Y + 19, 10, 10);
            using (SolidBrush swBrush = new SolidBrush(centerColor))
            using (Pen swBorder = new Pen(Color.FromArgb(180, 180, 180), 1))
            {
                g.FillRectangle(swBrush, swatch);
                g.DrawRectangle(swBorder, swatch);
            }
            g.DrawString(hexText, magFont, Brushes.White, infoRect.X + 19, infoRect.Y + 17);

            // 外边框与分隔线
            using (Pen framePen = new Pen(Color.FromArgb(120, 120, 120), 1))
            {
                g.DrawLine(framePen, bx + 1, infoRect.Top, bx + boxW - 2, infoRect.Top);
                g.DrawRectangle(framePen, bx, by, boxW - 1, boxH - 1);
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
            magFont.Dispose();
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
        private readonly ToolStripMenuItem clearHistoryMenuItem;
        private readonly Font osdFont;
        private readonly System.Windows.Forms.Timer osdTimer;

        private string osdText = null;
        private double scale = 1.0;
        private bool isFocused = false;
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
            osdFont = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular);

            osdTimer = new System.Windows.Forms.Timer();
            osdTimer.Interval = 700;
            osdTimer.Tick += delegate
            {
                osdTimer.Stop();
                osdText = null;
                Invalidate();
            };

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
            historyMenuItem = new ToolStripMenuItem("历史截图预览");
            clearHistoryMenuItem = new ToolStripMenuItem("清空历史截图...", null, delegate
            {
                PinManager.ConfirmAndClearHistory(this);
            });

            pinMenu.Items.Add("复制图像 (Ctrl+C)", null, delegate { CopyWithFeedback(); });
            pinMenu.Items.Add("剪切图像 (Ctrl+X)", null, delegate { CutWithFeedback(); });
            pinMenu.Items.Add(new ToolStripSeparator());
            pinMenu.Items.Add("快速保存 (Ctrl+S)", null, delegate { QuickSave(); });
            pinMenu.Items.Add("另存为... (Ctrl+Shift+S)", null, delegate { SaveWithDialog(); });
            pinMenu.Items.Add(new ToolStripSeparator());
            pinMenu.Items.Add("重置大小与透明度", null, delegate { ResetSizeAndOpacity(); });
            pinMenu.Items.Add(historyMenuItem);
            pinMenu.Items.Add(new ToolStripSeparator());
            pinMenu.Items.Add(clearHistoryMenuItem);
            pinMenu.Items.Add(new ToolStripSeparator());
            pinMenu.Items.Add("关闭贴图 (Esc)", null, delegate { Close(); });

            pinMenu.Opening += delegate
            {
                PinManager.PopulateHistoryMenu(historyMenuItem, "历史截图预览");
                clearHistoryMenuItem.Enabled = PinManager.HasHistory;
            };
        }

        protected override void OnActivated(EventArgs e)
        {
            isFocused = true;
            Invalidate();
            base.OnActivated(e);
        }

        protected override void OnDeactivate(EventArgs e)
        {
            isFocused = false;
            Invalidate();
            base.OnDeactivate(e);
        }

        private void ShowOsd(string text)
        {
            Size sz = TextRenderer.MeasureText(text, osdFont);
            int boxW = sz.Width + 16;
            int boxH = sz.Height + 8;

            // 贴图太小放不下内部 OSD 时，回退到独立无焦点 Toast
            if (ClientSize.Width < boxW + 8 || ClientSize.Height < boxH + 8)
            {
                osdTimer.Stop();
                osdText = null;
                Invalidate();
                ToastForm.ShowAt(text, GetCenterScreenPoint(), 750);
                return;
            }

            osdText = text;
            osdTimer.Stop();
            osdTimer.Start();
            Invalidate();
        }

        private Point GetCenterScreenPoint()
        {
            return new Point(Left + Width / 2, Top + Height / 2);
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

            Color lightColor = isFocused ? Config.PinBorderActiveLight : Config.PinBorderLight;
            Color darkColor = isFocused ? Config.PinBorderActiveDark : Config.PinBorderDark;

            using (Pen lightPen = new Pen(lightColor, 1))
            using (Pen darkPen = new Pen(darkColor, 1))
            {
                e.Graphics.DrawLine(lightPen, 0, 0, w, 0); // 上边
                e.Graphics.DrawLine(lightPen, 0, 0, 0, h); // 左边
                e.Graphics.DrawLine(darkPen, w, 1, w, h);  // 右边
                e.Graphics.DrawLine(darkPen, 1, h, w, h);  // 下边
            }

            if (!string.IsNullOrEmpty(osdText))
            {
                Size sz = TextRenderer.MeasureText(osdText, osdFont);
                int boxW = sz.Width + 16;
                int boxH = sz.Height + 8;
                int rx = (ClientSize.Width - boxW) / 2;
                int ry = (ClientSize.Height - boxH) / 2;
                Rectangle rect = new Rectangle(rx, ry, boxW, boxH);

                using (SolidBrush bg = new SolidBrush(Color.FromArgb(195, 24, 24, 24)))
                using (Pen border = new Pen(Color.FromArgb(120, 120, 120), 1))
                {
                    e.Graphics.FillRectangle(bg, rect);
                    e.Graphics.DrawRectangle(border, rect.X, rect.Y, rect.Width - 1, rect.Height - 1);
                }

                TextRenderer.DrawText(
                    e.Graphics,
                    osdText,
                    osdFont,
                    rect,
                    Color.FromArgb(245, 245, 245),
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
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

            // Ctrl + 滚轮调节透明度 (20% - 100%)
            if ((Control.ModifierKeys & Keys.Control) == Keys.Control)
            {
                double step = (e.Delta > 0) ? 0.10 : -0.10;
                double nextOpacity = Math.Round((Opacity + step) * 100.0) / 100.0;
                if (nextOpacity < 0.20) nextOpacity = 0.20;
                if (nextOpacity > 1.00) nextOpacity = 1.00;
                Opacity = nextOpacity;
                ShowOsd(string.Format("透明度 {0}%", (int)Math.Round(Opacity * 100)));
                base.OnMouseWheel(e);
                return;
            }

            Rectangle wa = Screen.FromControl(this).WorkingArea;
            int maxImgW = Math.Max(originalImage.Width, wa.Width - 2);
            int maxImgH = Math.Max(originalImage.Height, wa.Height - 2);
            double maxByScreen = Math.Min((double)maxImgW / originalImage.Width, (double)maxImgH / originalImage.Height);
            double maxScale = Math.Min(8.0, maxByScreen);
            if (maxScale < 1.0) maxScale = 1.0;

            const double minScale = 0.15;
            if (e.Delta > 0 && scale >= maxScale - 0.0005)
            {
                ShowOsd(string.Format("{0}% (最大)", (int)Math.Round(scale * 100)));
                return;
            }
            if (e.Delta < 0 && scale <= minScale + 0.0005)
            {
                ShowOsd(string.Format("{0}% (最小)", (int)Math.Round(scale * 100)));
                return;
            }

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

            // 视口限位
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

            ShowOsd(string.Format("{0}%", (int)Math.Round(scale * 100)));
            base.OnMouseWheel(e);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                Close();
            }
            else if (e.Control && e.Shift && e.KeyCode == Keys.S)
            {
                SaveWithDialog();
            }
            else if (e.Control && e.KeyCode == Keys.S)
            {
                QuickSave();
            }
            else if (e.Control && e.KeyCode == Keys.X)
            {
                CutWithFeedback();
            }
            else if (e.Control && e.KeyCode == Keys.C)
            {
                CopyWithFeedback();
            }
            base.OnKeyDown(e);
        }

        private void CopyWithFeedback()
        {
            ShowOsd(CopyToClipboard() ? "已复制到剪贴板" : "复制失败");
        }

        private void CutWithFeedback()
        {
            if (CopyToClipboard())
            {
                Point center = GetCenterScreenPoint();
                Close();
                ToastForm.ShowAt("已剪切到剪贴板", center, 750);
            }
            else
            {
                ShowOsd("剪切失败");
            }
        }

        private void ResetSizeAndOpacity()
        {
            scale = 1.0;
            Opacity = 1.0;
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
            ShowOsd("已重置 100%");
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

        private void QuickSave()
        {
            try
            {
                Directory.CreateDirectory(Config.SaveDir);
                string ext = Config.DefaultFormat.TrimStart('.').ToLowerInvariant();
                if (ext != "png" && ext != "jpg") ext = "jpg";

                string baseName = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                string path = Path.Combine(Config.SaveDir, baseName + "." + ext);
                int idx = 1;
                while (File.Exists(path))
                {
                    path = Path.Combine(Config.SaveDir, string.Format("{0}_{1:D2}.{2}", baseName, idx, ext));
                    idx++;
                }

                ImageHelper.Save(originalImage, path, Config.JpegQuality);
                Point center = GetCenterScreenPoint();
                Close();
                ToastForm.ShowAt("已快存: " + Path.GetFileName(path), center, 950);
            }
            catch (Exception ex)
            {
                MessageBox.Show("快速保存失败：" + ex.Message, "MiniPin", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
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
                        Point center = GetCenterScreenPoint();
                        Close();
                        ToastForm.ShowAt("已保存: " + Path.GetFileName(dlg.FileName), center, 950);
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
            osdTimer.Stop();
            osdTimer.Dispose();
            osdFont.Dispose();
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