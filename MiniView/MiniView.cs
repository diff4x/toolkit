using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace MiniView
{
    static class Config
    {
        // 开启 ICC 色彩管理（读图内嵌 ICC -> 转换至当前显示器 P3/校准 ICC）
        // 注意：若已在 Windows 11 显示设置中开启“自动管理应用的颜色(ACM)”，请改为 false 避免双重转换发灰
        public const bool EnableIccColorManagement = true;

        // 打开大图时默认占当前屏幕工作区的最大比例
        public const double InitialFitRatio = 0.92;

        // 缩放倍率上下限与单步滚轮倍率
        public const double MaxScale = 16.0;
        public const double ZoomStepFactor = 1.15;

        // 透明图（PNG/WebP/GIF）底色
        public static readonly Color TransparentBackdrop = Color.FromRgb(26, 26, 26);

        public static readonly HashSet<string> SupportedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".jpe", ".jfif",
            ".png", ".bmp", ".dib", ".gif",
            ".tif", ".tiff", ".webp", ".avif",
            ".heic", ".heif", ".ico",
            ".jxr", ".wdp", ".hdp",
            ".dng", ".cr2", ".nef", ".arw"
        };
    }

    static class NativeMethods
    {
        public const uint SWP_NOZORDER = 0x0004;
        public const uint SWP_NOACTIVATE = 0x0010;
        public const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
        public const int SM_XVIRTUALSCREEN = 76;
        public const int SM_YVIRTUALSCREEN = 77;
        public const int SM_CXVIRTUALSCREEN = 78;
        public const int SM_CYVIRTUALSCREEN = 79;

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;

            public int Width { get { return Right - Left; } }
            public int Height { get { return Bottom - Top; } }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct MONITORINFOEX
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szDevice;
        }

        [DllImport("user32.dll")]
        public static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        public static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

        [DllImport("user32.dll")]
        public static extern int GetSystemMetrics(int nIndex);

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr CreateDC(string lpszDriver, string lpszDevice, string lpszOutput, IntPtr lpInitData);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        public static extern bool GetICMProfile(IntPtr hdc, ref int lpcbName, StringBuilder lpszFilename);

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
        public static extern int StrCmpLogicalW(string psz1, string psz2);

        public static RECT GetVirtualScreenRect()
        {
            RECT r = new RECT();
            r.Left = GetSystemMetrics(SM_XVIRTUALSCREEN);
            r.Top = GetSystemMetrics(SM_YVIRTUALSCREEN);
            r.Right = r.Left + GetSystemMetrics(SM_CXVIRTUALSCREEN);
            r.Bottom = r.Top + GetSystemMetrics(SM_CYVIRTUALSCREEN);
            return r;
        }

        public static MONITORINFOEX GetMonitorInfoForWindow(IntPtr hwnd)
        {
            IntPtr hMon;
            if (hwnd != IntPtr.Zero)
            {
                hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            }
            else
            {
                POINT pt;
                GetCursorPos(out pt);
                hMon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
            }

            MONITORINFOEX mi = new MONITORINFOEX();
            mi.cbSize = Marshal.SizeOf(typeof(MONITORINFOEX));
            GetMonitorInfo(hMon, ref mi);
            return mi;
        }

        public static MONITORINFOEX GetMonitorInfoForCursor()
        {
            POINT pt;
            GetCursorPos(out pt);
            IntPtr hMon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
            MONITORINFOEX mi = new MONITORINFOEX();
            mi.cbSize = Marshal.SizeOf(typeof(MONITORINFOEX));
            GetMonitorInfo(hMon, ref mi);
            return mi;
        }

        public static string GetMonitorIccProfile(IntPtr hwnd)
        {
            try
            {
                MONITORINFOEX mi = (hwnd != IntPtr.Zero) ? GetMonitorInfoForWindow(hwnd) : GetMonitorInfoForCursor();
                if (string.IsNullOrEmpty(mi.szDevice)) return null;

                IntPtr hdc = CreateDC(null, mi.szDevice, null, IntPtr.Zero);
                if (hdc == IntPtr.Zero) return null;

                try
                {
                    int len = 260;
                    StringBuilder sb = new StringBuilder(len);
                    if (GetICMProfile(hdc, ref len, sb))
                    {
                        return sb.ToString();
                    }
                    if (len > 260)
                    {
                        sb = new StringBuilder(len);
                        if (GetICMProfile(hdc, ref len, sb))
                        {
                            return sb.ToString();
                        }
                    }
                }
                finally
                {
                    DeleteDC(hdc);
                }
            }
            catch { }
            return null;
        }
    }

    class NaturalPathComparer : IComparer<string>
    {
        public int Compare(string x, string y)
        {
            return NativeMethods.StrCmpLogicalW(Path.GetFileName(x), Path.GetFileName(y));
        }
    }

    static class ImageLoader
    {
        private static ColorContext GetSrgbContext()
        {
            try
            {
                string srgbPath = Path.Combine(Environment.SystemDirectory, @"spool\drivers\color\sRGB Color Space Profile.icm");
                if (File.Exists(srgbPath))
                {
                    return new ColorContext(new Uri(srgbPath));
                }
            }
            catch { }
            return new ColorContext(PixelFormats.Bgra32);
        }

        public static BitmapSource ConvertColorProfile(BitmapSource source, ColorContext embeddedContext, string monitorIccPath)
        {
            BitmapSource prepared = source;
            bool isCmyk = (source.Format == PixelFormats.Cmyk32);

            if (!isCmyk &&
                source.Format != PixelFormats.Bgra32 &&
                source.Format != PixelFormats.Bgr32 &&
                source.Format != PixelFormats.Bgr24 &&
                source.Format != PixelFormats.Rgb24 &&
                source.Format != PixelFormats.Rgba64 &&
                source.Format != PixelFormats.Rgb48)
            {
                prepared = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            }

            if (Config.EnableIccColorManagement && !string.IsNullOrEmpty(monitorIccPath) && File.Exists(monitorIccPath))
            {
                bool dstIsDefaultSrgb = string.Equals(
                    Path.GetFileName(monitorIccPath),
                    "sRGB Color Space Profile.icm",
                    StringComparison.OrdinalIgnoreCase);

                if (embeddedContext != null || !dstIsDefaultSrgb)
                {
                    try
                    {
                        ColorContext srcCtx = (embeddedContext != null) ? embeddedContext : GetSrgbContext();
                        ColorContext dstCtx = new ColorContext(new Uri(monitorIccPath));
                        return new ColorConvertedBitmap(prepared, srcCtx, dstCtx, PixelFormats.Bgra32);
                    }
                    catch { }
                }
            }

            if (prepared.Format != PixelFormats.Bgra32)
            {
                return new FormatConvertedBitmap(prepared, PixelFormats.Bgra32, null, 0);
            }
            return prepared;
        }

        public static BitmapSource ApplyExifOrientation(BitmapSource source, BitmapFrame originalFrame)
        {
            int orientation = 1;
            try
            {
                BitmapMetadata meta = originalFrame.Metadata as BitmapMetadata;
                if (meta != null)
                {
                    object val = null;
                    if (meta.ContainsQuery("System.Photo.Orientation"))
                        val = meta.GetQuery("System.Photo.Orientation");
                    else if (meta.ContainsQuery("/app1/ifd/{ushort=274}"))
                        val = meta.GetQuery("/app1/ifd/{ushort=274}");

                    if (val != null) orientation = Convert.ToInt32(val);
                }
            }
            catch { }

            Transform t = null;
            switch (orientation)
            {
                case 2:
                    t = new ScaleTransform(-1, 1);
                    break;
                case 3:
                    t = new RotateTransform(180);
                    break;
                case 4:
                    t = new ScaleTransform(1, -1);
                    break;
                case 5:
                    TransformGroup g5 = new TransformGroup();
                    g5.Children.Add(new RotateTransform(90));
                    g5.Children.Add(new ScaleTransform(-1, 1));
                    t = g5;
                    break;
                case 6:
                    t = new RotateTransform(90);
                    break;
                case 7:
                    TransformGroup g7 = new TransformGroup();
                    g7.Children.Add(new RotateTransform(270));
                    g7.Children.Add(new ScaleTransform(-1, 1));
                    t = g7;
                    break;
                case 8:
                    t = new RotateTransform(270);
                    break;
            }

            if (t == null) return source;
            return new TransformedBitmap(source, t);
        }

        public static BitmapSource LoadStaticFrame(BitmapFrame frame, string monitorIccPath)
        {
            ColorContext embedded = null;
            try
            {
                if (frame.ColorContexts != null && frame.ColorContexts.Count > 0)
                {
                    embedded = frame.ColorContexts[0];
                }
            }
            catch { }

            BitmapSource colorManaged = ConvertColorProfile(frame, embedded, monitorIccPath);
            BitmapSource oriented = ApplyExifOrientation(colorManaged, frame);

            WriteableBitmap materialized = new WriteableBitmap(oriented);
            materialized.Freeze();
            return materialized;
        }
    }

    class GifAnimationSession : IDisposable
    {
        private class FrameMeta
        {
            public int Left;
            public int Top;
            public int Width;
            public int Height;
            public int DelayMs;
            public int Disposal;
        }

        private readonly MemoryStream stream;
        private readonly BitmapDecoder decoder;
        private readonly string monitorIccPath;
        private readonly List<FrameMeta> metas = new List<FrameMeta>();
        private readonly DispatcherTimer timer;
        private readonly int canvasW;
        private readonly int canvasH;
        private readonly byte[] canvasBuf;
        private byte[] backupBuf;
        private int currentIndex = -1;
        private bool disposed = false;

        public WriteableBitmap TargetBitmap { get; private set; }
        public int PixelWidth { get { return canvasW; } }
        public int PixelHeight { get { return canvasH; } }

        public GifAnimationSession(MemoryStream ms, BitmapDecoder dec, string iccPath)
        {
            stream = ms;
            decoder = dec;
            monitorIccPath = iccPath;

            int lw = decoder.Frames[0].PixelWidth;
            int lh = decoder.Frames[0].PixelHeight;
            try
            {
                BitmapMetadata gMeta = decoder.Metadata as BitmapMetadata;
                if (gMeta != null)
                {
                    if (gMeta.ContainsQuery("/logscrdesc/Width"))
                        lw = Convert.ToInt32(gMeta.GetQuery("/logscrdesc/Width"));
                    if (gMeta.ContainsQuery("/logscrdesc/Height"))
                        lh = Convert.ToInt32(gMeta.GetQuery("/logscrdesc/Height"));
                }
            }
            catch { }

            canvasW = Math.Max(1, lw);
            canvasH = Math.Max(1, lh);
            canvasBuf = new byte[canvasW * canvasH * 4];
            TargetBitmap = new WriteableBitmap(canvasW, canvasH, 96, 96, PixelFormats.Bgra32, null);

            for (int i = 0; i < decoder.Frames.Count; i++)
            {
                BitmapFrame f = decoder.Frames[i];
                FrameMeta fm = new FrameMeta();
                fm.Left = 0;
                fm.Top = 0;
                fm.Width = f.PixelWidth;
                fm.Height = f.PixelHeight;
                fm.DelayMs = 100;
                fm.Disposal = 0;

                try
                {
                    BitmapMetadata meta = f.Metadata as BitmapMetadata;
                    if (meta != null)
                    {
                        if (meta.ContainsQuery("/imgdesc/Left")) fm.Left = Convert.ToInt32(meta.GetQuery("/imgdesc/Left"));
                        if (meta.ContainsQuery("/imgdesc/Top")) fm.Top = Convert.ToInt32(meta.GetQuery("/imgdesc/Top"));
                        if (meta.ContainsQuery("/grctlext/Delay"))
                        {
                            int d = Convert.ToInt32(meta.GetQuery("/grctlext/Delay")) * 10;
                            fm.DelayMs = (d < 20) ? 100 : d;
                        }
                        if (meta.ContainsQuery("/grctlext/Disposal"))
                        {
                            fm.Disposal = Convert.ToInt32(meta.GetQuery("/grctlext/Disposal"));
                        }
                    }
                }
                catch { }
                metas.Add(fm);
            }

            timer = new DispatcherTimer(DispatcherPriority.Render);
            timer.Tick += OnTick;
            StepFrame();
            timer.Start();
        }

        private void OnTick(object sender, EventArgs e)
        {
            if (disposed) return;
            StepFrame();
        }

        private void StepFrame()
        {
            if (metas.Count == 0) return;

            if (currentIndex >= 0)
            {
                FrameMeta prev = metas[currentIndex];
                if (prev.Disposal == 2)
                {
                    ClearRect(prev.Left, prev.Top, prev.Width, prev.Height);
                }
                else if (prev.Disposal == 3 && backupBuf != null)
                {
                    Buffer.BlockCopy(backupBuf, 0, canvasBuf, 0, canvasBuf.Length);
                }
            }

            currentIndex++;
            if (currentIndex >= metas.Count)
            {
                currentIndex = 0;
                Array.Clear(canvasBuf, 0, canvasBuf.Length);
            }

            FrameMeta cur = metas[currentIndex];
            if (cur.Disposal == 3)
            {
                if (backupBuf == null) backupBuf = new byte[canvasBuf.Length];
                Buffer.BlockCopy(canvasBuf, 0, backupBuf, 0, canvasBuf.Length);
            }

            BitmapFrame frame = decoder.Frames[currentIndex];
            ColorContext embedded = null;
            try
            {
                if (frame.ColorContexts != null && frame.ColorContexts.Count > 0)
                    embedded = frame.ColorContexts[0];
            }
            catch { }

            BitmapSource bgra = ImageLoader.ConvertColorProfile(frame, embedded, monitorIccPath);
            int fw = bgra.PixelWidth;
            int fh = bgra.PixelHeight;
            int stride = fw * 4;
            byte[] fBuf = new byte[stride * fh];
            bgra.CopyPixels(fBuf, stride, 0);

            int maxY = Math.Min(fh, canvasH - cur.Top);
            int maxX = Math.Min(fw, canvasW - cur.Left);
            int startY = Math.Max(0, -cur.Top);
            int startX = Math.Max(0, -cur.Left);

            for (int y = startY; y < maxY; y++)
            {
                int dstRow = (cur.Top + y) * canvasW * 4;
                int srcRow = y * stride;
                for (int x = startX; x < maxX; x++)
                {
                    int si = srcRow + x * 4;
                    if (fBuf[si + 3] != 0)
                    {
                        int di = dstRow + (cur.Left + x) * 4;
                        canvasBuf[di] = fBuf[si];
                        canvasBuf[di + 1] = fBuf[si + 1];
                        canvasBuf[di + 2] = fBuf[si + 2];
                        canvasBuf[di + 3] = fBuf[si + 3];
                    }
                }
            }

            TargetBitmap.WritePixels(new Int32Rect(0, 0, canvasW, canvasH), canvasBuf, canvasW * 4, 0);
            timer.Interval = TimeSpan.FromMilliseconds(cur.DelayMs);
        }

        private void ClearRect(int left, int top, int width, int height)
        {
            int x0 = Math.Max(0, left);
            int y0 = Math.Max(0, top);
            int x1 = Math.Min(canvasW, left + width);
            int y1 = Math.Min(canvasH, top + height);
            int rowBytes = (x1 - x0) * 4;
            if (rowBytes <= 0) return;

            for (int y = y0; y < y1; y++)
            {
                Array.Clear(canvasBuf, (y * canvasW + x0) * 4, rowBytes);
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            timer.Stop();
            stream.Dispose();
        }
    }

    class ViewerWindow : Window
    {
        private readonly Canvas rootCanvas;
        private readonly Image imageControl;
        private readonly string initialFilePath;

        private IntPtr hwnd = IntPtr.Zero;
        private List<string> folderFiles = new List<string>();
        private int currentFileIndex = -1;
        private GifAnimationSession gifSession;

        private int imgW = 1;
        private int imgH = 1;
        private double scale = 1.0;

        // 以下窗口与图像偏移均采用物理屏幕像素，杜绝高分屏/多屏舍入偏移
        private int winX = 0;
        private int winY = 0;
        private int winW = 400;
        private int winH = 300;
        private double panX = 0.0;
        private double panY = 0.0;

        private bool isDragging = false;
        private NativeMethods.POINT dragStartCursor;
        private int dragStartWinX;
        private int dragStartWinY;
        private double dragStartPanX;
        private double dragStartPanY;

        public ViewerWindow(string filePath)
        {
            initialFilePath = filePath;

            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            AllowsTransparency = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
            ShowInTaskbar = true;
            Background = new SolidColorBrush(Config.TransparentBackdrop);
            MinWidth = 1;
            MinHeight = 1;
            Width = 1;
            Height = 1;
            AllowDrop = true;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;

            rootCanvas = new Canvas();
            rootCanvas.ClipToBounds = true;
            rootCanvas.Background = new SolidColorBrush(Config.TransparentBackdrop);

            imageControl = new Image();
            imageControl.Stretch = Stretch.Fill;
            RenderOptions.SetBitmapScalingMode(imageControl, BitmapScalingMode.HighQuality);

            rootCanvas.Children.Add(imageControl);
            Content = rootCanvas;

            SourceInitialized += OnSourceInitialized;
            Loaded += OnLoaded;
            Closed += OnWindowClosed;

            PreviewKeyDown += OnPreviewKeyDown;
            PreviewMouseWheel += OnPreviewMouseWheel;
            PreviewMouseLeftButtonDown += OnPreviewMouseLeftButtonDown;
            PreviewMouseMove += OnPreviewMouseMove;
            PreviewMouseLeftButtonUp += OnPreviewMouseLeftButtonUp;
            LostMouseCapture += OnLostMouseCapture;

            PreviewDragOver += OnPreviewDragOver;
            Drop += OnDrop;
        }

        private void OnSourceInitialized(object sender, EventArgs e)
        {
            hwnd = new WindowInteropHelper(this).Handle;
            HwndSource src = HwndSource.FromHwnd(hwnd);
            if (src != null)
            {
                src.AddHook(WndProc);
            }

            if (!string.IsNullOrEmpty(initialFilePath))
            {
                OpenImageAndScanFolder(initialFilePath, true);
            }
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            Activate();
            Focus();
        }

        private void OnWindowClosed(object sender, EventArgs e)
        {
            StopGif();
        }

        private IntPtr WndProc(IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_DPICHANGED = 0x02E0;
            if (msg == WM_DPICHANGED)
            {
                Dispatcher.BeginInvoke(new Action(UpdateVisualTransform));
            }
            return IntPtr.Zero;
        }

        private void StopGif()
        {
            if (gifSession != null)
            {
                gifSession.Dispose();
                gifSession = null;
            }
        }

        private void GetDpiScale(out double dpiX, out double dpiY)
        {
            dpiX = 1.0;
            dpiY = 1.0;
            PresentationSource ps = PresentationSource.FromVisual(this);
            if (ps != null && ps.CompositionTarget != null)
            {
                Matrix m = ps.CompositionTarget.TransformToDevice;
                if (m.M11 > 0.1) dpiX = m.M11;
                if (m.M22 > 0.1) dpiY = m.M22;
            }
        }

        private void OpenImageAndScanFolder(string filePath, bool useCursorMonitor)
        {
            if (!File.Exists(filePath)) return;

            string fullPath = Path.GetFullPath(filePath);
            string dir = Path.GetDirectoryName(fullPath);

            folderFiles.Clear();
            currentFileIndex = -1;

            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                try
                {
                    string[] all = Directory.GetFiles(dir);
                    for (int i = 0; i < all.Length; i++)
                    {
                        string ext = Path.GetExtension(all[i]);
                        if (Config.SupportedExtensions.Contains(ext))
                        {
                            folderFiles.Add(all[i]);
                        }
                    }
                    folderFiles.Sort(new NaturalPathComparer());
                }
                catch { }
            }

            for (int i = 0; i < folderFiles.Count; i++)
            {
                if (string.Equals(folderFiles[i], fullPath, StringComparison.OrdinalIgnoreCase))
                {
                    currentFileIndex = i;
                    break;
                }
            }

            if (currentFileIndex < 0)
            {
                folderFiles.Insert(0, fullPath);
                currentFileIndex = 0;
            }

            LoadImageAt(fullPath, useCursorMonitor);
        }

        private bool LoadImageAt(string filePath, bool useCursorMonitor)
        {
            StopGif();
            try
            {
                byte[] bytes = File.ReadAllBytes(filePath);
                MemoryStream ms = new MemoryStream(bytes);
                BitmapDecoder decoder = BitmapDecoder.Create(
                    ms,
                    BitmapCreateOptions.PreservePixelFormat,
                    BitmapCacheOption.OnLoad);

                if (decoder.Frames == null || decoder.Frames.Count == 0)
                {
                    ms.Dispose();
                    return false;
                }

                string iccPath = NativeMethods.GetMonitorIccProfile(useCursorMonitor ? IntPtr.Zero : hwnd);
                string ext = Path.GetExtension(filePath);

                if (string.Equals(ext, ".gif", StringComparison.OrdinalIgnoreCase) && decoder.Frames.Count > 1)
                {
                    gifSession = new GifAnimationSession(ms, decoder, iccPath);
                    imageControl.Source = gifSession.TargetBitmap;
                    imgW = gifSession.PixelWidth;
                    imgH = gifSession.PixelHeight;
                }
                else
                {
                    BitmapSource bmp = ImageLoader.LoadStaticFrame(decoder.Frames[0], iccPath);
                    ms.Dispose();
                    imageControl.Source = bmp;
                    imgW = Math.Max(1, bmp.PixelWidth);
                    imgH = Math.Max(1, bmp.PixelHeight);
                }

                Title = Path.GetFileName(filePath);
                ResetView(useCursorMonitor);
                return true;
            }
            catch (Exception ex)
            {
                MessageBox.Show("无法打开图片：" + Path.GetFileName(filePath) + "\r\n" + ex.Message,
                    "MiniView", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
        }

        private void Navigate(int step)
        {
            if (folderFiles.Count <= 1) return;

            int count = folderFiles.Count;
            for (int attempt = 0; attempt < count; attempt++)
            {
                currentFileIndex = (currentFileIndex + step + count) % count;
                string target = folderFiles[currentFileIndex];
                if (File.Exists(target) && LoadImageAt(target, false))
                {
                    return;
                }
            }
        }

        private void ResetView(bool useCursorMonitor)
        {
            NativeMethods.MONITORINFOEX mi = useCursorMonitor
                ? NativeMethods.GetMonitorInfoForCursor()
                : NativeMethods.GetMonitorInfoForWindow(hwnd);
            NativeMethods.RECT wa = mi.rcWork;

            double maxInitW = Math.Max(64.0, wa.Width * Config.InitialFitRatio);
            double maxInitH = Math.Max(64.0, wa.Height * Config.InitialFitRatio);
            double fitScale = Math.Min(1.0, Math.Min(maxInitW / imgW, maxInitH / imgH));

            scale = fitScale;
            winW = Math.Max(1, (int)Math.Round(imgW * scale));
            winH = Math.Max(1, (int)Math.Round(imgH * scale));
            winX = wa.Left + (wa.Width - winW) / 2;
            winY = wa.Top + (wa.Height - winH) / 2;
            panX = 0.0;
            panY = 0.0;

            ApplyWindowAndVisual();
        }

        private void ApplyWindowAndVisual()
        {
            if (hwnd != IntPtr.Zero)
            {
                NativeMethods.SetWindowPos(
                    hwnd,
                    IntPtr.Zero,
                    winX,
                    winY,
                    winW,
                    winH,
                    NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
            }
            UpdateVisualTransform();
        }

        private void UpdateVisualTransform()
        {
            double dpiX, dpiY;
            GetDpiScale(out dpiX, out dpiY);

            double scaledW = imgW * scale;
            double scaledH = imgH * scale;

            if (Math.Abs(scale - 1.0) < 0.001)
            {
                RenderOptions.SetBitmapScalingMode(imageControl, BitmapScalingMode.NearestNeighbor);
            }
            else
            {
                RenderOptions.SetBitmapScalingMode(imageControl, BitmapScalingMode.HighQuality);
            }

            imageControl.Width = scaledW / dpiX;
            imageControl.Height = scaledH / dpiY;
            Canvas.SetLeft(imageControl, panX / dpiX);
            Canvas.SetTop(imageControl, panY / dpiY);
        }

        private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            e.Handled = true;
            if (e.Delta == 0) return;

            double minScale = Math.Min(1.0, Math.Max(0.03, 48.0 / Math.Max(imgW, imgH)));
            if (e.Delta > 0 && scale >= Config.MaxScale - 0.0005) return;
            if (e.Delta < 0 && scale <= minScale + 0.0005) return;

            double factor = (e.Delta > 0) ? Config.ZoomStepFactor : (1.0 / Config.ZoomStepFactor);
            double nextScale = scale * factor;
            if (nextScale < minScale) nextScale = minScale;
            if (nextScale > Config.MaxScale) nextScale = Config.MaxScale;
            if (Math.Abs(nextScale - 1.0) < 0.04) nextScale = 1.0;
            if (Math.Abs(nextScale - scale) < 0.0001) return;

            NativeMethods.POINT cur;
            NativeMethods.GetCursorPos(out cur);

            double anchorX, anchorY;
            if (cur.X >= winX && cur.X <= winX + winW && cur.Y >= winY && cur.Y <= winY + winH)
            {
                anchorX = cur.X;
                anchorY = cur.Y;
            }
            else
            {
                anchorX = winX + winW / 2.0;
                anchorY = winY + winH / 2.0;
            }

            double imgScreenX = winX + panX;
            double imgScreenY = winY + panY;
            double imgPtX = (anchorX - imgScreenX) / scale;
            double imgPtY = (anchorY - imgScreenY) / scale;

            double newScaledW = imgW * nextScale;
            double newScaledH = imgH * nextScale;
            double targetImgScreenX = anchorX - imgPtX * nextScale;
            double targetImgScreenY = anchorY - imgPtY * nextScale;

            NativeMethods.RECT wa = NativeMethods.GetMonitorInfoForWindow(hwnd).rcWork;

            int newWinX, newWinW;
            double newPanX;
            if (newScaledW <= wa.Width)
            {
                newWinW = Math.Max(1, (int)Math.Round(newScaledW));
                newWinX = (int)Math.Round(targetImgScreenX);
                if (newWinX < wa.Left) newWinX = wa.Left;
                if (newWinX + newWinW > wa.Right) newWinX = wa.Right - newWinW;
                newPanX = 0.0;
            }
            else
            {
                newWinW = wa.Width;
                newWinX = wa.Left;
                newPanX = targetImgScreenX - newWinX;
                if (newPanX > 0.0) newPanX = 0.0;
                if (newPanX < newWinW - newScaledW) newPanX = newWinW - newScaledW;
            }

            int newWinY, newWinH;
            double newPanY;
            if (newScaledH <= wa.Height)
            {
                newWinH = Math.Max(1, (int)Math.Round(newScaledH));
                newWinY = (int)Math.Round(targetImgScreenY);
                if (newWinY < wa.Top) newWinY = wa.Top;
                if (newWinY + newWinH > wa.Bottom) newWinY = wa.Bottom - newWinH;
                newPanY = 0.0;
            }
            else
            {
                newWinH = wa.Height;
                newWinY = wa.Top;
                newPanY = targetImgScreenY - newWinY;
                if (newPanY > 0.0) newPanY = 0.0;
                if (newPanY < newWinH - newScaledH) newPanY = newWinH - newScaledH;
            }

            scale = nextScale;
            winX = newWinX;
            winY = newWinY;
            winW = newWinW;
            winH = newWinH;
            panX = newPanX;
            panY = newPanY;

            ApplyWindowAndVisual();
        }

        private void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount >= 2)
            {
                isDragging = false;
                if (IsMouseCaptured) ReleaseMouseCapture();
                e.Handled = true;
                Close();
                return;
            }

            isDragging = true;
            NativeMethods.GetCursorPos(out dragStartCursor);
            dragStartWinX = winX;
            dragStartWinY = winY;
            dragStartPanX = panX;
            dragStartPanY = panY;
            CaptureMouse();
        }

        private void OnPreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (!isDragging) return;

            NativeMethods.POINT cur;
            NativeMethods.GetCursorPos(out cur);
            int dx = cur.X - dragStartCursor.X;
            int dy = cur.Y - dragStartCursor.Y;

            double scaledW = imgW * scale;
            double scaledH = imgH * scale;
            NativeMethods.RECT vs = NativeMethods.GetVirtualScreenRect();

            bool movedWindow = false;

            if (scaledW > winW + 0.5)
            {
                double nextPanX = dragStartPanX + dx;
                if (nextPanX > 0.0) nextPanX = 0.0;
                if (nextPanX < winW - scaledW) nextPanX = winW - scaledW;
                panX = nextPanX;
            }
            else
            {
                int nx = dragStartWinX + dx;
                int keepX = Math.Min(60, winW);
                if (nx + winW < vs.Left + keepX) nx = vs.Left + keepX - winW;
                if (nx > vs.Right - keepX) nx = vs.Right - keepX;
                if (nx != winX) { winX = nx; movedWindow = true; }
            }

            if (scaledH > winH + 0.5)
            {
                double nextPanY = dragStartPanY + dy;
                if (nextPanY > 0.0) nextPanY = 0.0;
                if (nextPanY < winH - scaledH) nextPanY = winH - scaledH;
                panY = nextPanY;
            }
            else
            {
                int ny = dragStartWinY + dy;
                int keepY = Math.Min(60, winH);
                if (ny + winH < vs.Top + keepY) ny = vs.Top + keepY - winH;
                if (ny > vs.Bottom - keepY) ny = vs.Bottom - keepY;
                if (ny != winY) { winY = ny; movedWindow = true; }
            }

            if (movedWindow)
            {
                ApplyWindowAndVisual();
            }
            else
            {
                UpdateVisualTransform();
            }
        }

        private void OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (isDragging)
            {
                isDragging = false;
                if (IsMouseCaptured) ReleaseMouseCapture();
            }
        }

        private void OnLostMouseCapture(object sender, MouseEventArgs e)
        {
            isDragging = false;
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape || e.Key == Key.Down)
            {
                e.Handled = true;
                Close();
            }
            else if (e.Key == Key.Left)
            {
                e.Handled = true;
                Navigate(-1);
            }
            else if (e.Key == Key.Right)
            {
                e.Handled = true;
                Navigate(1);
            }
            else if (e.Key == Key.Up)
            {
                e.Handled = true;
                ResetView(false);
            }
        }

        private void OnPreviewDragOver(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.Copy;
                e.Handled = true;
            }
        }

        private void OnDrop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files != null && files.Length > 0 && File.Exists(files[0]))
            {
                OpenImageAndScanFolder(files[0], false);
            }
        }
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            try { NativeMethods.SetProcessDpiAwarenessContext(new IntPtr(-4)); }
            catch
            {
                try { NativeMethods.SetProcessDPIAware(); } catch { }
            }

            string targetFile = null;
            if (args != null && args.Length > 0 && File.Exists(args[0]))
            {
                targetFile = args[0];
            }
            else
            {
                OpenFileDialog dlg = new OpenFileDialog();
                dlg.Title = "选择图片";
                dlg.Filter = "所有支持的图片|*.jpg;*.jpeg;*.png;*.webp;*.gif;*.bmp;*.tif;*.tiff;*.avif;*.heic;*.heif;*.ico|所有文件|*.*";
                if (dlg.ShowDialog() == true)
                {
                    targetFile = dlg.FileName;
                }
                else
                {
                    return;
                }
            }

            Application app = new Application();
            app.ShutdownMode = ShutdownMode.OnMainWindowClose;
            ViewerWindow win = new ViewerWindow(targetFile);
            app.Run(win);
        }
    }
}