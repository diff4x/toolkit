using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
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

        // GIF 全帧内存缓存上限（超过则自动回退为流式逐帧解码，避免超大动图暴涨内存）
        public const long MaxGifCacheBytes = 64L * 1024 * 1024;

        // 后台预读原始字节流上限（仅针对 GIF 预读原始文件字节）
        public const long MaxPrefetchGifBytes = 24L * 1024 * 1024;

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

        private const uint FO_DELETE = 0x0003;
        private const ushort FOF_SILENT = 0x0004;
        private const ushort FOF_NOCONFIRMATION = 0x0010;
        private const ushort FOF_ALLOWUNDO = 0x0040;
        private const ushort FOF_WANTNUKEWARNING = 0x4000;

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

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 1)]
        private struct SHFILEOPSTRUCT32
        {
            public IntPtr hwnd;
            public uint wFunc;
            public string pFrom;
            public string pTo;
            public ushort fFlags;
            [MarshalAs(UnmanagedType.Bool)]
            public bool fAnyOperationsAborted;
            public IntPtr hNameMappings;
            public string lpszProgressTitle;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEOPSTRUCT64
        {
            public IntPtr hwnd;
            public uint wFunc;
            public string pFrom;
            public string pTo;
            public ushort fFlags;
            [MarshalAs(UnmanagedType.Bool)]
            public bool fAnyOperationsAborted;
            public IntPtr hNameMappings;
            public string lpszProgressTitle;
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

        [DllImport("shell32.dll", EntryPoint = "SHFileOperationW", CharSet = CharSet.Unicode)]
        private static extern int SHFileOperation32(ref SHFILEOPSTRUCT32 lpFileOp);

        [DllImport("shell32.dll", EntryPoint = "SHFileOperationW", CharSet = CharSet.Unicode)]
        private static extern int SHFileOperation64(ref SHFILEOPSTRUCT64 lpFileOp);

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

        public static bool MoveToRecycleBin(IntPtr ownerHwnd, string filePath, out bool aborted)
        {
            aborted = false;
            if (string.IsNullOrEmpty(filePath)) return false;

            string fullPath = Path.GetFullPath(filePath);
            string doubleNullPath = fullPath + "\0\0";
            ushort flags = (ushort)(FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_WANTNUKEWARNING);

            int result;
            if (IntPtr.Size == 8)
            {
                SHFILEOPSTRUCT64 op = new SHFILEOPSTRUCT64();
                op.hwnd = ownerHwnd;
                op.wFunc = FO_DELETE;
                op.pFrom = doubleNullPath;
                op.fFlags = flags;
                result = SHFileOperation64(ref op);
                aborted = op.fAnyOperationsAborted;
            }
            else
            {
                SHFILEOPSTRUCT32 op = new SHFILEOPSTRUCT32();
                op.hwnd = ownerHwnd;
                op.wFunc = FO_DELETE;
                op.pFrom = doubleNullPath;
                op.fFlags = flags;
                result = SHFileOperation32(ref op);
                aborted = op.fAnyOperationsAborted;
            }

            return (result == 0 && !aborted && !File.Exists(fullPath));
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

    // 邻近图片后台预读缓存（静态图冻结为跨线程只读 BitmapSource；动图缓存原始字节流）
    class PrefetchedImage
    {
        public string FilePath;
        public string IccPath;
        public long FileLength;
        public long LastWriteUtcTicks;
        public bool IsAnimatedGif;
        public BitmapSource StaticBitmap;
        public byte[] RawGifBytes;
        public bool Failed;
        public string ErrorMessage;
    }

    class ImagePrefetchCache : IDisposable
    {
        private readonly object sync = new object();
        private readonly Dictionary<string, PrefetchedImage> cache = new Dictionary<string, PrefetchedImage>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> pendingPaths = new List<string>();
        private HashSet<string> keepPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private string activeIccPath = string.Empty;
        private int generation = 0;
        private bool workerRunning = false;
        private bool disposed = false;

        private static string NormalizeIcc(string icc)
        {
            return icc ?? string.Empty;
        }

        public void Clear()
        {
            lock (sync)
            {
                generation++;
                cache.Clear();
                pendingPaths.Clear();
                keepPaths.Clear();
            }
        }

        public void Remove(string filePath)
        {
            if (string.IsNullOrEmpty(filePath)) return;
            lock (sync)
            {
                cache.Remove(filePath);
                pendingPaths.RemoveAll(delegate(string p)
                {
                    return string.Equals(p, filePath, StringComparison.OrdinalIgnoreCase);
                });
                keepPaths.Remove(filePath);
            }
        }

        public bool TryGet(string filePath, string iccPath, out PrefetchedImage item)
        {
            item = null;
            if (string.IsNullOrEmpty(filePath)) return false;

            FileInfo fi;
            try
            {
                fi = new FileInfo(filePath);
                if (!fi.Exists) return false;
            }
            catch
            {
                return false;
            }

            string normIcc = NormalizeIcc(iccPath);
            lock (sync)
            {
                PrefetchedImage found;
                if (!cache.TryGetValue(filePath, out found)) return false;

                if (string.Equals(found.IccPath, normIcc, StringComparison.OrdinalIgnoreCase) &&
                    found.FileLength == fi.Length &&
                    found.LastWriteUtcTicks == fi.LastWriteTimeUtc.Ticks)
                {
                    item = found;
                    return true;
                }

                cache.Remove(filePath);
                return false;
            }
        }

        public void PutStatic(string filePath, string iccPath, BitmapSource frozenBmp)
        {
            if (string.IsNullOrEmpty(filePath) || frozenBmp == null) return;
            try
            {
                FileInfo fi = new FileInfo(filePath);
                if (!fi.Exists) return;

                PrefetchedImage entry = new PrefetchedImage();
                entry.FilePath = filePath;
                entry.IccPath = NormalizeIcc(iccPath);
                entry.FileLength = fi.Length;
                entry.LastWriteUtcTicks = fi.LastWriteTimeUtc.Ticks;
                entry.IsAnimatedGif = false;
                entry.StaticBitmap = frozenBmp;

                lock (sync)
                {
                    if (disposed) return;
                    if (!string.Equals(activeIccPath, entry.IccPath, StringComparison.OrdinalIgnoreCase)) return;
                    cache[filePath] = entry;
                }
            }
            catch { }
        }

        public void UpdateTargets(string currentPath, string nextPath, string prevPath, string iccPath)
        {
            string normIcc = NormalizeIcc(iccPath);

            lock (sync)
            {
                if (disposed) return;

                bool iccChanged = !string.Equals(activeIccPath, normIcc, StringComparison.OrdinalIgnoreCase);
                activeIccPath = normIcc;
                generation++;

                HashSet<string> nextKeep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(currentPath)) nextKeep.Add(currentPath);
                if (!string.IsNullOrEmpty(nextPath)) nextKeep.Add(nextPath);
                if (!string.IsNullOrEmpty(prevPath)) nextKeep.Add(prevPath);
                keepPaths = nextKeep;

                if (iccChanged)
                {
                    cache.Clear();
                }
                else
                {
                    List<string> toRemove = new List<string>();
                    foreach (string key in cache.Keys)
                    {
                        if (!keepPaths.Contains(key)) toRemove.Add(key);
                    }
                    for (int i = 0; i < toRemove.Count; i++)
                    {
                        cache.Remove(toRemove[i]);
                    }
                }

                pendingPaths.Clear();
                if (!string.IsNullOrEmpty(nextPath) &&
                    !string.Equals(nextPath, currentPath, StringComparison.OrdinalIgnoreCase) &&
                    !cache.ContainsKey(nextPath))
                {
                    pendingPaths.Add(nextPath);
                }
                if (!string.IsNullOrEmpty(prevPath) &&
                    !string.Equals(prevPath, currentPath, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(prevPath, nextPath, StringComparison.OrdinalIgnoreCase) &&
                    !cache.ContainsKey(prevPath))
                {
                    pendingPaths.Add(prevPath);
                }

                if (pendingPaths.Count > 0 && !workerRunning)
                {
                    workerRunning = true;
                    ThreadPool.QueueUserWorkItem(WorkerLoop);
                }
            }
        }

        private void WorkerLoop(object state)
        {
            while (true)
            {
                string path;
                string icc;
                int gen;

                lock (sync)
                {
                    if (disposed || pendingPaths.Count == 0)
                    {
                        workerRunning = false;
                        return;
                    }
                    path = pendingPaths[0];
                    pendingPaths.RemoveAt(0);
                    icc = activeIccPath;
                    gen = generation;

                    if (cache.ContainsKey(path))
                        continue;
                }

                PrefetchedImage result = DecodeForCache(path, icc);
                if (result == null) continue;

                lock (sync)
                {
                    if (disposed)
                    {
                        workerRunning = false;
                        return;
                    }
                    if (gen == generation && keepPaths.Contains(path))
                    {
                        cache[path] = result;
                    }
                }
            }
        }

        private static PrefetchedImage DecodeForCache(string filePath, string iccPath)
        {
            PrefetchedImage item = new PrefetchedImage();
            item.FilePath = filePath;
            item.IccPath = iccPath;

            try
            {
                FileInfo fi = new FileInfo(filePath);
                if (!fi.Exists) return null;
                item.FileLength = fi.Length;
                item.LastWriteUtcTicks = fi.LastWriteTimeUtc.Ticks;

                byte[] bytes = File.ReadAllBytes(filePath);
                using (MemoryStream ms = new MemoryStream(bytes))
                {
                    BitmapDecoder decoder = BitmapDecoder.Create(
                        ms,
                        BitmapCreateOptions.PreservePixelFormat,
                        BitmapCacheOption.OnLoad);

                    if (decoder.Frames == null || decoder.Frames.Count == 0)
                    {
                        item.Failed = true;
                        item.ErrorMessage = "图片不含有效帧";
                        return item;
                    }

                    string ext = Path.GetExtension(filePath);
                    if (string.Equals(ext, ".gif", StringComparison.OrdinalIgnoreCase) && decoder.Frames.Count > 1)
                    {
                        item.IsAnimatedGif = true;
                        if (bytes.LongLength <= Config.MaxPrefetchGifBytes)
                        {
                            item.RawGifBytes = bytes;
                        }
                        return item;
                    }

                    item.IsAnimatedGif = false;
                    item.StaticBitmap = ImageLoader.LoadStaticFrame(decoder.Frames[0], iccPath);
                    return item;
                }
            }
            catch (Exception ex)
            {
                item.Failed = true;
                item.ErrorMessage = ex.Message;
                return item;
            }
        }

        public void Dispose()
        {
            lock (sync)
            {
                disposed = true;
                generation++;
                cache.Clear();
                pendingPaths.Clear();
                keepPaths.Clear();
            }
        }
    }

    // 带首轮帧缓存（内存上限保护）的 GIF 播放会话，循环播放零重复色彩转换与解码开销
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

        private MemoryStream stream;
        private BitmapDecoder decoder;
        private readonly string monitorIccPath;
        private readonly List<FrameMeta> metas = new List<FrameMeta>();
        private readonly DispatcherTimer timer;
        private readonly int canvasW;
        private readonly int canvasH;
        private readonly bool useFrameCache;
        private byte[][] cachedFrames;
        private int cachedCount = 0;

        private byte[] canvasBuf;
        private byte[] backupBuf;
        private byte[] frameScratchBuf;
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

            long estimatedBytes = (long)canvasW * canvasH * 4L * metas.Count;
            useFrameCache = (metas.Count > 1 && estimatedBytes > 0 && estimatedBytes <= Config.MaxGifCacheBytes);
            if (useFrameCache)
            {
                cachedFrames = new byte[metas.Count][];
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

            // 全部帧已完成首轮合成缓存时，直接回放缓存字节，零解码/色彩转换开销
            if (useFrameCache && cachedCount >= metas.Count)
            {
                currentIndex++;
                if (currentIndex >= metas.Count) currentIndex = 0;

                byte[] cached = cachedFrames[currentIndex];
                if (cached != null)
                {
                    TargetBitmap.WritePixels(new Int32Rect(0, 0, canvasW, canvasH), cached, canvasW * 4, 0);
                    timer.Interval = TimeSpan.FromMilliseconds(metas[currentIndex].DelayMs);
                    return;
                }
            }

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
            int needed = stride * fh;
            if (frameScratchBuf == null || frameScratchBuf.Length < needed)
            {
                frameScratchBuf = new byte[needed];
            }
            bgra.CopyPixels(frameScratchBuf, stride, 0);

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
                    if (frameScratchBuf[si + 3] != 0)
                    {
                        int di = dstRow + (cur.Left + x) * 4;
                        canvasBuf[di] = frameScratchBuf[si];
                        canvasBuf[di + 1] = frameScratchBuf[si + 1];
                        canvasBuf[di + 2] = frameScratchBuf[si + 2];
                        canvasBuf[di + 3] = frameScratchBuf[si + 3];
                    }
                }
            }

            TargetBitmap.WritePixels(new Int32Rect(0, 0, canvasW, canvasH), canvasBuf, canvasW * 4, 0);
            timer.Interval = TimeSpan.FromMilliseconds(cur.DelayMs);

            if (useFrameCache && cachedFrames[currentIndex] == null)
            {
                byte[] snapshot = new byte[canvasBuf.Length];
                Buffer.BlockCopy(canvasBuf, 0, snapshot, 0, canvasBuf.Length);
                cachedFrames[currentIndex] = snapshot;
                cachedCount++;

                // 所有帧均已缓存后释放原始解码器与中间工作缓冲
                if (cachedCount >= metas.Count)
                {
                    decoder = null;
                    if (stream != null)
                    {
                        stream.Dispose();
                        stream = null;
                    }
                    canvasBuf = null;
                    backupBuf = null;
                    frameScratchBuf = null;
                }
            }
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
            if (stream != null)
            {
                stream.Dispose();
                stream = null;
            }
            decoder = null;
            cachedFrames = null;
            canvasBuf = null;
            backupBuf = null;
            frameScratchBuf = null;
        }
    }

    class ViewerWindow : Window
    {
        private readonly Grid rootGrid;
        private readonly Canvas rootCanvas;
        private readonly Image imageControl;
        private readonly Border noticeBorder;
        private readonly TextBlock noticeText;
        private readonly DispatcherTimer noticeTimer;
        private readonly ImagePrefetchCache prefetchCache;
        private readonly string initialFilePath;

        private IntPtr hwnd = IntPtr.Zero;
        private List<string> folderFiles = new List<string>();
        private int currentFileIndex = -1;
        private string currentFilePath = null;
        private string currentIccPath = null;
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
            prefetchCache = new ImagePrefetchCache();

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

            rootGrid = new Grid();
            rootGrid.Background = new SolidColorBrush(Config.TransparentBackdrop);

            rootCanvas = new Canvas();
            rootCanvas.ClipToBounds = true;
            rootCanvas.Background = Brushes.Transparent;

            imageControl = new Image();
            imageControl.Stretch = Stretch.Fill;
            RenderOptions.SetBitmapScalingMode(imageControl, BitmapScalingMode.HighQuality);
            rootCanvas.Children.Add(imageControl);

            noticeText = new TextBlock();
            noticeText.Foreground = new SolidColorBrush(Color.FromRgb(238, 238, 238));
            noticeText.FontFamily = new FontFamily("Microsoft YaHei UI");
            noticeText.FontSize = 12;
            noticeText.TextTrimming = TextTrimming.CharacterEllipsis;

            noticeBorder = new Border();
            noticeBorder.Background = new SolidColorBrush(Color.FromArgb(205, 24, 24, 24));
            noticeBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(140, 110, 110, 110));
            noticeBorder.BorderThickness = new Thickness(1);
            noticeBorder.CornerRadius = new CornerRadius(3);
            noticeBorder.Padding = new Thickness(10, 5, 10, 5);
            noticeBorder.Margin = new Thickness(10, 0, 10, 12);
            noticeBorder.HorizontalAlignment = HorizontalAlignment.Center;
            noticeBorder.VerticalAlignment = VerticalAlignment.Bottom;
            noticeBorder.IsHitTestVisible = false;
            noticeBorder.Visibility = Visibility.Collapsed;
            noticeBorder.Child = noticeText;

            rootGrid.Children.Add(rootCanvas);
            rootGrid.Children.Add(noticeBorder);
            Content = rootGrid;

            noticeTimer = new DispatcherTimer();
            noticeTimer.Interval = TimeSpan.FromMilliseconds(1800);
            noticeTimer.Tick += delegate
            {
                noticeTimer.Stop();
                noticeBorder.Visibility = Visibility.Collapsed;
            };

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

        private void ShowNotice(string text)
        {
            noticeText.Text = text;
            noticeBorder.Visibility = Visibility.Visible;
            noticeTimer.Stop();
            noticeTimer.Start();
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
            noticeTimer.Stop();
            prefetchCache.Dispose();
            StopGif();
        }

        private IntPtr WndProc(IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_DPICHANGED = 0x02E0;
            const int WM_EXITSIZEMOVE = 0x0232;
            const int WM_DISPLAYCHANGE = 0x007E;

            if (msg == WM_DPICHANGED)
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    UpdateVisualTransform();
                    if (!isDragging) CheckAndUpdateMonitorIcc();
                }));
            }
            else if (msg == WM_EXITSIZEMOVE || msg == WM_DISPLAYCHANGE)
            {
                Dispatcher.BeginInvoke(new Action(CheckAndUpdateMonitorIcc));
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

            List<string> newFiles = new List<string>();
            int newIndex = -1;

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
                            newFiles.Add(all[i]);
                        }
                    }
                    newFiles.Sort(new NaturalPathComparer());
                }
                catch { }
            }

            for (int i = 0; i < newFiles.Count; i++)
            {
                if (string.Equals(newFiles[i], fullPath, StringComparison.OrdinalIgnoreCase))
                {
                    newIndex = i;
                    break;
                }
            }

            if (newIndex < 0)
            {
                newFiles.Insert(0, fullPath);
                newIndex = 0;
            }

            bool hasActiveImage = (imageControl.Source != null);
            string err;
            if (LoadImageAt(fullPath, useCursorMonitor, true, hasActiveImage, out err))
            {
                folderFiles = newFiles;
                currentFileIndex = newIndex;
                SchedulePrefetch();
            }
            else if (hasActiveImage)
            {
                ShowNotice("无法打开图片: " + Path.GetFileName(fullPath));
            }
            else
            {
                MessageBox.Show("无法打开图片：" + Path.GetFileName(fullPath) + "\r\n" + err,
                    "MiniView", MessageBoxButton.OK, MessageBoxImage.Warning);
                Close();
            }
        }

        private bool LoadImageAt(string filePath, bool useCursorMonitor, bool resetViewport, bool silentFail, out string errorMsg)
        {
            errorMsg = null;
            string iccPath = NativeMethods.GetMonitorIccProfile(useCursorMonitor ? IntPtr.Zero : hwnd);

            PrefetchedImage cached;
            if (prefetchCache.TryGet(filePath, iccPath, out cached))
            {
                if (cached.Failed)
                {
                    errorMsg = cached.ErrorMessage;
                    return false;
                }

                if (!cached.IsAnimatedGif && cached.StaticBitmap != null)
                {
                    StopGif();
                    imageControl.Source = cached.StaticBitmap;
                    imgW = Math.Max(1, cached.StaticBitmap.PixelWidth);
                    imgH = Math.Max(1, cached.StaticBitmap.PixelHeight);
                    currentFilePath = filePath;
                    currentIccPath = iccPath;
                    Title = Path.GetFileName(filePath);
                    if (resetViewport) ResetView(useCursorMonitor);
                    else UpdateVisualTransform();
                    return true;
                }

                if (cached.IsAnimatedGif && cached.RawGifBytes != null)
                {
                    if (TryDecodeAndApplyFromBytes(filePath, cached.RawGifBytes, iccPath, useCursorMonitor, resetViewport, out errorMsg))
                    {
                        return true;
                    }
                    return false;
                }
            }

            try
            {
                byte[] bytes = File.ReadAllBytes(filePath);
                return TryDecodeAndApplyFromBytes(filePath, bytes, iccPath, useCursorMonitor, resetViewport, out errorMsg);
            }
            catch (Exception ex)
            {
                errorMsg = ex.Message;
                if (!silentFail)
                {
                    ShowNotice("无法打开图片: " + Path.GetFileName(filePath));
                }
                return false;
            }
        }

        private bool TryDecodeAndApplyFromBytes(
            string filePath,
            byte[] bytes,
            string iccPath,
            bool useCursorMonitor,
            bool resetViewport,
            out string errorMsg)
        {
            errorMsg = null;
            MemoryStream ms = null;
            try
            {
                ms = new MemoryStream(bytes);
                BitmapDecoder decoder = BitmapDecoder.Create(
                    ms,
                    BitmapCreateOptions.PreservePixelFormat,
                    BitmapCacheOption.OnLoad);

                if (decoder.Frames == null || decoder.Frames.Count == 0)
                {
                    ms.Dispose();
                    errorMsg = "图片不含有效帧";
                    return false;
                }

                string ext = Path.GetExtension(filePath);
                if (string.Equals(ext, ".gif", StringComparison.OrdinalIgnoreCase) && decoder.Frames.Count > 1)
                {
                    GifAnimationSession newSession = new GifAnimationSession(ms, decoder, iccPath);
                    ms = null; // 交由 GifAnimationSession 接管生命周期
                    StopGif();
                    gifSession = newSession;
                    imageControl.Source = gifSession.TargetBitmap;
                    imgW = gifSession.PixelWidth;
                    imgH = gifSession.PixelHeight;
                }
                else
                {
                    BitmapSource bmp = ImageLoader.LoadStaticFrame(decoder.Frames[0], iccPath);
                    ms.Dispose();
                    ms = null;
                    StopGif();
                    imageControl.Source = bmp;
                    imgW = Math.Max(1, bmp.PixelWidth);
                    imgH = Math.Max(1, bmp.PixelHeight);
                    prefetchCache.PutStatic(filePath, iccPath, bmp);
                }

                currentFilePath = filePath;
                currentIccPath = iccPath;
                Title = Path.GetFileName(filePath);
                if (resetViewport) ResetView(useCursorMonitor);
                else UpdateVisualTransform();
                return true;
            }
            catch (Exception ex)
            {
                if (ms != null) ms.Dispose();
                errorMsg = ex.Message;
                return false;
            }
        }

        private void SchedulePrefetch()
        {
            if (folderFiles.Count <= 1 || currentFileIndex < 0)
            {
                prefetchCache.UpdateTargets(currentFilePath, null, null, currentIccPath);
                return;
            }

            int count = folderFiles.Count;
            string nextPath = folderFiles[(currentFileIndex + 1) % count];
            string prevPath = folderFiles[(currentFileIndex - 1 + count) % count];
            prefetchCache.UpdateTargets(currentFilePath, nextPath, prevPath, currentIccPath);
        }

        private void CheckAndUpdateMonitorIcc()
        {
            if (!Config.EnableIccColorManagement || string.IsNullOrEmpty(currentFilePath) || hwnd == IntPtr.Zero)
                return;

            string newIcc = NativeMethods.GetMonitorIccProfile(hwnd);
            if (string.Equals(newIcc ?? string.Empty, currentIccPath ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                return;

            string err;
            if (File.Exists(currentFilePath) && LoadImageAt(currentFilePath, false, false, true, out err))
            {
                SchedulePrefetch();
            }
            else
            {
                currentIccPath = newIcc;
                SchedulePrefetch();
            }
        }

        private void Navigate(int step)
        {
            if (folderFiles.Count <= 1) return;

            int count = folderFiles.Count;
            int candidateIndex = currentFileIndex;
            int skippedCount = 0;
            string lastSkippedName = null;

            for (int attempt = 0; attempt < count - 1; attempt++)
            {
                candidateIndex = (candidateIndex + step + count) % count;
                string target = folderFiles[candidateIndex];
                string err;

                if (File.Exists(target) && LoadImageAt(target, false, true, true, out err))
                {
                    currentFileIndex = candidateIndex;
                    SchedulePrefetch();

                    if (skippedCount == 1)
                    {
                        ShowNotice("已跳过损坏文件: " + lastSkippedName);
                    }
                    else if (skippedCount > 1)
                    {
                        ShowNotice(string.Format("已跳过 {0} 个损坏文件", skippedCount));
                    }
                    return;
                }

                skippedCount++;
                lastSkippedName = Path.GetFileName(target);
            }

            if (skippedCount > 0)
            {
                ShowNotice("未找到其他可打开的图片（其余文件已损坏或不支持）");
            }
        }

        private void DeleteCurrentImage()
        {
            if (isDragging || string.IsNullOrEmpty(currentFilePath)) return;

            string targetPath = currentFilePath;
            string deletedName = Path.GetFileName(targetPath);
            bool alreadyMissing = !File.Exists(targetPath);

            if (!alreadyMissing)
            {
                bool aborted;
                bool deleted = NativeMethods.MoveToRecycleBin(hwnd, targetPath, out aborted);
                if (aborted) return;
                if (!deleted)
                {
                    ShowNotice("移至回收站失败: " + deletedName);
                    return;
                }
            }

            prefetchCache.Remove(targetPath);

            int removedIndex = currentFileIndex;
            if (removedIndex >= 0 && removedIndex < folderFiles.Count &&
                string.Equals(folderFiles[removedIndex], targetPath, StringComparison.OrdinalIgnoreCase))
            {
                folderFiles.RemoveAt(removedIndex);
            }
            else
            {
                removedIndex = folderFiles.FindIndex(delegate(string p)
                {
                    return string.Equals(p, targetPath, StringComparison.OrdinalIgnoreCase);
                });
                if (removedIndex >= 0) folderFiles.RemoveAt(removedIndex);
            }

            if (folderFiles.Count == 0)
            {
                currentFileIndex = -1;
                currentFilePath = null;
                StopGif();
                Close();
                return;
            }

            if (removedIndex < 0) removedIndex = 0;
            if (removedIndex >= folderFiles.Count) removedIndex = folderFiles.Count - 1;

            int count = folderFiles.Count;
            for (int offset = 0; offset < count; offset++)
            {
                int candidateIndex = (removedIndex + offset) % count;
                string candidatePath = folderFiles[candidateIndex];
                string err;

                if (File.Exists(candidatePath) && LoadImageAt(candidatePath, false, true, true, out err))
                {
                    currentFileIndex = candidateIndex;
                    SchedulePrefetch();
                    ShowNotice((alreadyMissing ? "文件已不存在，已跳过: " : "已移至回收站: ") + deletedName);
                    return;
                }
            }

            currentFileIndex = -1;
            currentFilePath = null;
            StopGif();
            Close();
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
                CheckAndUpdateMonitorIcc();
            }
        }

        private void OnLostMouseCapture(object sender, MouseEventArgs e)
        {
            if (isDragging)
            {
                isDragging = false;
                CheckAndUpdateMonitorIcc();
            }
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
            else if (e.Key == Key.Delete)
            {
                e.Handled = true;
                if (!e.IsRepeat)
                {
                    DeleteCurrentImage();
                }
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