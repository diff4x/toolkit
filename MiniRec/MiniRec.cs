using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace MiniRec
{
    static class Config
    {
        public static readonly string SaveDir = @"D:\tmp\record"; // 默认录音保存目录
        public static readonly string FfmpegPath = @"D:\Protable\ffmpeg-master-latest-win64-gpl\bin\ffmpeg.exe";
        public const bool DefaultTopMost = true;                  // 启动默认窗口置顶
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
            singleInstanceMutex = new Mutex(true, "Local\\MiniRec_SingleInstance_Mutex", out createdNew);
            if (!createdNew) return;

            try { SetProcessDpiAwarenessContext(new IntPtr(-4)); }
            catch
            {
                try { SetProcessDPIAware(); } catch { }
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
            GC.KeepAlive(singleInstanceMutex);
        }
    }

    #region WASAPI COM Interop

    static class WasapiGuids
    {
        public static readonly Guid IID_IAudioClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
        public static readonly Guid IID_IAudioCaptureClient = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
        public static readonly Guid IID_IAudioRenderClient = new Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
        public static readonly Guid SUBTYPE_PCM = new Guid("00000001-0000-0010-8000-00aa00389b71");
        public static readonly Guid SUBTYPE_IEEE_FLOAT = new Guid("00000003-0000-0010-8000-00aa00389b71");
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumeratorComObject { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);
        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig]
        int Activate([In, MarshalAs(UnmanagedType.LPStruct)] Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient
    {
        [PreserveSig]
        int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
        [PreserveSig]
        int GetBufferSize(out uint pNumBufferFrames);
        [PreserveSig]
        int GetStreamLatency(out long phnsLatency);
        [PreserveSig]
        int GetCurrentPadding(out uint pNumPaddingFrames);
        [PreserveSig]
        int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
        [PreserveSig]
        int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig]
        int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        [PreserveSig]
        int Start();
        [PreserveSig]
        int Stop();
        [PreserveSig]
        int Reset();
        [PreserveSig]
        int SetEventHandle(IntPtr eventHandle);
        [PreserveSig]
        int GetService([In, MarshalAs(UnmanagedType.LPStruct)] Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioCaptureClient
    {
        [PreserveSig]
        int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
        [PreserveSig]
        int ReleaseBuffer(uint numFramesRead);
        [PreserveSig]
        int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioRenderClient
    {
        [PreserveSig]
        int GetBuffer(uint numFramesRequested, out IntPtr ppData);
        [PreserveSig]
        int ReleaseBuffer(uint numFramesWritten, uint dwFlags);
    }

    #endregion

    class FormatOption
    {
        public string DisplayName { get; private set; }
        public string Extension { get; private set; }
        public string CodecId { get; private set; }

        public FormatOption(string name, string ext, string codecId)
        {
            DisplayName = name;
            Extension = ext;
            CodecId = codecId;
        }

        public override string ToString()
        {
            return DisplayName;
        }
    }

    class LoopbackRecorder
    {
        private const int CLSCTX_ALL = 23;
        private const int AUDCLNT_SHAREMODE_SHARED = 0;
        private const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
        private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;
        private const int AUDCLNT_S_BUFFER_EMPTY = 0x08890001;

        private Thread workerThread;
        private ManualResetEvent stopEvent;
        private volatile bool isRunning = false;
        private volatile float currentPeak = 0.0f;

        public bool IsRunning { get { return isRunning; } }
        public float CurrentPeak { get { return currentPeak; } }
        public string OutputPath { get; private set; }
        public DateTime StartedAt { get; private set; }

        public event Action<string, string> RecordingStopped;

        public static string ResolveFfmpegPath()
        {
            if (!string.IsNullOrEmpty(Config.FfmpegPath) && File.Exists(Config.FfmpegPath))
                return Config.FfmpegPath;

            string local = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg.exe");
            if (File.Exists(local)) return local;

            string pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrEmpty(pathEnv))
            {
                string[] dirs = pathEnv.Split(';');
                for (int i = 0; i < dirs.Length; i++)
                {
                    string d = dirs[i].Trim().Trim('"');
                    if (string.IsNullOrEmpty(d)) continue;
                    try
                    {
                        string candidate = Path.Combine(d, "ffmpeg.exe");
                        if (File.Exists(candidate)) return candidate;
                    }
                    catch { }
                }
            }
            return null;
        }

        public void Start(string ffmpegExe, FormatOption format, string outPath)
        {
            if (isRunning) return;

            OutputPath = outPath;
            StartedAt = DateTime.Now;
            currentPeak = 0.0f;
            stopEvent = new ManualResetEvent(false);
            isRunning = true;

            workerThread = new Thread(delegate() { RecordLoop(ffmpegExe, format, outPath); });
            workerThread.IsBackground = true;
            workerThread.SetApartmentState(ApartmentState.MTA);
            workerThread.Start();
        }

        public void Stop(bool wait)
        {
            if (stopEvent != null)
            {
                try { stopEvent.Set(); } catch { }
            }
            if (wait && workerThread != null && workerThread.IsAlive)
            {
                workerThread.Join(6000);
            }
        }

        private static void CheckHr(int hr, string stage)
        {
            if (hr < 0)
            {
                throw new COMException(stage + " 失败 (HRESULT: 0x" + hr.ToString("X8") + ")", hr);
            }
        }

        private static void ParseWaveFormat(IntPtr pFmt, out WAVEFORMATEX wf, out bool isFloat, out string ffmpegFmt)
        {
            wf = (WAVEFORMATEX)Marshal.PtrToStructure(pFmt, typeof(WAVEFORMATEX));
            isFloat = false;

            if (wf.wFormatTag == 3) // WAVE_FORMAT_IEEE_FLOAT
            {
                isFloat = true;
            }
            else if (wf.wFormatTag == 0xFFFE && wf.cbSize >= 22) // WAVE_FORMAT_EXTENSIBLE
            {
                byte[] guidBytes = new byte[16];
                Marshal.Copy(new IntPtr(pFmt.ToInt64() + 24), guidBytes, 0, 16);
                Guid subFormat = new Guid(guidBytes);
                if (subFormat == WasapiGuids.SUBTYPE_IEEE_FLOAT)
                {
                    isFloat = true;
                }
                else if (subFormat != WasapiGuids.SUBTYPE_PCM)
                {
                    throw new NotSupportedException("不支持的系统音频混音子格式：" + subFormat.ToString());
                }
            }
            else if (wf.wFormatTag != 1)
            {
                throw new NotSupportedException("不支持的系统音频格式标签：" + wf.wFormatTag);
            }

            if (isFloat && wf.wBitsPerSample == 32) ffmpegFmt = "f32le";
            else if (!isFloat && wf.wBitsPerSample == 16) ffmpegFmt = "s16le";
            else if (!isFloat && wf.wBitsPerSample == 24) ffmpegFmt = "s24le";
            else if (!isFloat && wf.wBitsPerSample == 32) ffmpegFmt = "s32le";
            else throw new NotSupportedException(string.Format("不支持的采样位深：{0}-bit ({1})", wf.wBitsPerSample, isFloat ? "float" : "pcm"));
        }

        private static string BuildFfmpegArgs(string inFmt, uint sampleRate, ushort channels, FormatOption option, string outPath)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendFormat("-hide_banner -loglevel error -y -f {0} -ar {1} -ac {2} -i pipe:0 -vn ", inFmt, sampleRate, channels);

            if (option.CodecId == "mp3_192")
            {
                sb.Append("-c:a libmp3lame -b:a 192k ");
                if (channels > 2) sb.Append("-ac 2 ");
                if (sampleRate > 48000) sb.Append("-ar 48000 ");
            }
            else if (option.CodecId == "mp3_320")
            {
                sb.Append("-c:a libmp3lame -b:a 320k ");
                if (channels > 2) sb.Append("-ac 2 ");
                if (sampleRate > 48000) sb.Append("-ar 48000 ");
            }
            else if (option.CodecId == "flac")
            {
                sb.Append("-c:a flac -compression_level 5 ");
            }
            else
            {
                sb.Append("-c:a pcm_s16le ");
            }

            sb.Append('"').Append(outPath).Append('"');
            return sb.ToString();
        }

        private static float MeasurePeak(byte[] data, int count, bool isFloat, ushort bitsPerSample)
        {
            float max = 0.0f;
            if (isFloat && bitsPerSample == 32)
            {
                for (int i = 0; i + 3 < count; i += 4)
                {
                    float v = Math.Abs(BitConverter.ToSingle(data, i));
                    if (v > max) max = v;
                }
            }
            else if (!isFloat && bitsPerSample == 16)
            {
                for (int i = 0; i + 1 < count; i += 2)
                {
                    short s = BitConverter.ToInt16(data, i);
                    float v = Math.Abs(s / 32768.0f);
                    if (v > max) max = v;
                }
            }
            else if (!isFloat && bitsPerSample == 32)
            {
                for (int i = 0; i + 3 < count; i += 4)
                {
                    int s = BitConverter.ToInt32(data, i);
                    float v = Math.Abs(s / 2147483648.0f);
                    if (v > max) max = v;
                }
            }
            if (max > 1.0f) max = 1.0f;
            return max;
        }

        private void RecordLoop(string ffmpegExe, FormatOption format, string outPath)
        {
            string errorMsg = null;

            IMMDeviceEnumerator enumerator = null;
            IMMDevice device = null;
            IAudioClient captureClient = null;
            IAudioCaptureClient captureSvc = null;
            IntPtr pCaptureFmt = IntPtr.Zero;

            IAudioClient silenceClient = null;
            IAudioRenderClient silenceSvc = null;
            IntPtr pSilenceFmt = IntPtr.Zero;
            uint silenceBufFrames = 0;

            Process ffmpegProc = null;
            Stream ffmpegIn = null;
            StringBuilder stderrLog = new StringBuilder();

            try
            {
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
                // eRender = 0, eConsole = 0
                CheckHr(enumerator.GetDefaultAudioEndpoint(0, 0, out device), "获取默认播放设备");

                object capObj;
                CheckHr(device.Activate(WasapiGuids.IID_IAudioClient, CLSCTX_ALL, IntPtr.Zero, out capObj), "激活捕获音频客户端");
                captureClient = (IAudioClient)capObj;

                CheckHr(captureClient.GetMixFormat(out pCaptureFmt), "读取系统混音格式");
                WAVEFORMATEX wf;
                bool isFloat;
                string ffmpegInFmt;
                ParseWaveFormat(pCaptureFmt, out wf, out isFloat, out ffmpegInFmt);

                CheckHr(captureClient.Initialize(AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_LOOPBACK, 10000000, 0, pCaptureFmt, IntPtr.Zero), "初始化 WASAPI Loopback");

                object capSvcObj;
                CheckHr(captureClient.GetService(WasapiGuids.IID_IAudioCaptureClient, out capSvcObj), "获取捕获服务");
                captureSvc = (IAudioCaptureClient)capSvcObj;

                // 启动静音渲染流保活，防止无声音播放时 WASAPI 停包造成时间轴压缩
                try
                {
                    object renObj;
                    if (device.Activate(WasapiGuids.IID_IAudioClient, CLSCTX_ALL, IntPtr.Zero, out renObj) >= 0)
                    {
                        silenceClient = (IAudioClient)renObj;
                        if (silenceClient.GetMixFormat(out pSilenceFmt) >= 0 &&
                            silenceClient.Initialize(AUDCLNT_SHAREMODE_SHARED, 0, 10000000, 0, pSilenceFmt, IntPtr.Zero) >= 0 &&
                            silenceClient.GetBufferSize(out silenceBufFrames) >= 0)
                        {
                            object renSvcObj;
                            if (silenceClient.GetService(WasapiGuids.IID_IAudioRenderClient, out renSvcObj) >= 0)
                            {
                                silenceSvc = (IAudioRenderClient)renSvcObj;
                                IntPtr pOut;
                                if (silenceSvc.GetBuffer(silenceBufFrames, out pOut) >= 0)
                                {
                                    silenceSvc.ReleaseBuffer(silenceBufFrames, AUDCLNT_BUFFERFLAGS_SILENT);
                                }
                                silenceClient.Start();
                            }
                        }
                    }
                }
                catch { }

                Directory.CreateDirectory(Path.GetDirectoryName(outPath));

                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = ffmpegExe;
                psi.Arguments = BuildFfmpegArgs(ffmpegInFmt, wf.nSamplesPerSec, wf.nChannels, format, outPath);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardInput = true;
                psi.RedirectStandardError = true;

                ffmpegProc = new Process();
                ffmpegProc.StartInfo = psi;
                ffmpegProc.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (!string.IsNullOrEmpty(e.Data))
                    {
                        lock (stderrLog)
                        {
                            if (stderrLog.Length < 2000) stderrLog.AppendLine(e.Data);
                        }
                    }
                };
                ffmpegProc.Start();
                ffmpegProc.BeginErrorReadLine();
                ffmpegIn = ffmpegProc.StandardInput.BaseStream;

                CheckHr(captureClient.Start(), "启动音频捕获");

                byte[] copyBuf = new byte[wf.nAvgBytesPerSec / 4 + 4096];
                byte[] zeroBuf = new byte[wf.nAvgBytesPerSec / 4 + 4096];

                while (!stopEvent.WaitOne(10))
                {
                    // 保活静音流续写
                    if (silenceClient != null && silenceSvc != null && silenceBufFrames > 0)
                    {
                        uint pad;
                        if (silenceClient.GetCurrentPadding(out pad) >= 0 && silenceBufFrames > pad)
                        {
                            uint avail = silenceBufFrames - pad;
                            if (avail > silenceBufFrames / 4)
                            {
                                IntPtr pOut;
                                if (silenceSvc.GetBuffer(avail, out pOut) >= 0)
                                {
                                    silenceSvc.ReleaseBuffer(avail, AUDCLNT_BUFFERFLAGS_SILENT);
                                }
                            }
                        }
                    }

                    uint packetFrames = 0;
                    int hr = captureSvc.GetNextPacketSize(out packetFrames);
                    if (hr < 0)
                    {
                        CheckHr(hr, "读取音频数据包（播放设备可能已切换或断开）");
                    }

                    float batchPeak = 0.0f;
                    bool gotData = false;

                    while (packetFrames > 0)
                    {
                        IntPtr pData;
                        uint framesRead;
                        uint flags;
                        ulong devPos;
                        ulong qpcPos;

                        hr = captureSvc.GetBuffer(out pData, out framesRead, out flags, out devPos, out qpcPos);
                        if (hr == AUDCLNT_S_BUFFER_EMPTY) break;
                        CheckHr(hr, "读取捕获缓冲区");

                        int byteCount = (int)(framesRead * wf.nBlockAlign);
                        try
                        {
                            if (byteCount > 0)
                            {
                                gotData = true;
                                if ((flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0)
                                {
                                    if (zeroBuf.Length < byteCount) zeroBuf = new byte[byteCount];
                                    ffmpegIn.Write(zeroBuf, 0, byteCount);
                                }
                                else
                                {
                                    if (copyBuf.Length < byteCount) copyBuf = new byte[byteCount];
                                    Marshal.Copy(pData, copyBuf, 0, byteCount);
                                    ffmpegIn.Write(copyBuf, 0, byteCount);

                                    float pk = MeasurePeak(copyBuf, byteCount, isFloat, wf.wBitsPerSample);
                                    if (pk > batchPeak) batchPeak = pk;
                                }
                            }
                        }
                        finally
                        {
                            captureSvc.ReleaseBuffer(framesRead);
                        }

                        hr = captureSvc.GetNextPacketSize(out packetFrames);
                        if (hr < 0) CheckHr(hr, "读取下一音频包");
                    }

                    if (gotData)
                    {
                        currentPeak = batchPeak;
                    }
                    else
                    {
                        currentPeak = currentPeak * 0.7f;
                    }
                }
            }
            catch (Exception ex)
            {
                errorMsg = ex.Message;
            }
            finally
            {
                currentPeak = 0.0f;

                if (captureClient != null)
                {
                    try { captureClient.Stop(); } catch { }
                }
                if (silenceClient != null)
                {
                    try { silenceClient.Stop(); } catch { }
                }

                if (ffmpegIn != null)
                {
                    try { ffmpegIn.Flush(); } catch { }
                    try { ffmpegIn.Close(); } catch { }
                }
                if (ffmpegProc != null)
                {
                    try
                    {
                        if (!ffmpegProc.WaitForExit(5000))
                        {
                            ffmpegProc.Kill();
                        }
                        else if (ffmpegProc.ExitCode != 0 && string.IsNullOrEmpty(errorMsg))
                        {
                            string errText;
                            lock (stderrLog) { errText = stderrLog.ToString().Trim(); }
                            errorMsg = string.IsNullOrEmpty(errText)
                                ? ("FFmpeg 异常退出，代码：" + ffmpegProc.ExitCode)
                                : ("FFmpeg 错误：" + errText);
                        }
                    }
                    catch { }
                    try { ffmpegProc.Dispose(); } catch { }
                }

                if (pCaptureFmt != IntPtr.Zero) Marshal.FreeCoTaskMem(pCaptureFmt);
                if (pSilenceFmt != IntPtr.Zero) Marshal.FreeCoTaskMem(pSilenceFmt);
                if (captureSvc != null) Marshal.ReleaseComObject(captureSvc);
                if (captureClient != null) Marshal.ReleaseComObject(captureClient);
                if (silenceSvc != null) Marshal.ReleaseComObject(silenceSvc);
                if (silenceClient != null) Marshal.ReleaseComObject(silenceClient);
                if (device != null) Marshal.ReleaseComObject(device);
                if (enumerator != null) Marshal.ReleaseComObject(enumerator);

                if (stopEvent != null)
                {
                    try { stopEvent.Close(); } catch { }
                    stopEvent = null;
                }

                isRunning = false;

                Action<string, string> handler = RecordingStopped;
                if (handler != null)
                {
                    handler(outPath, errorMsg);
                }
            }
        }
    }

    class LevelMeter : Control
    {
        private float displayedLevel = 0.0f;

        public LevelMeter()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }

        public void UpdateLevel(float target)
        {
            float next = (target >= displayedLevel) ? target : (displayedLevel * 0.78f);
            if (next < 0.004f) next = 0.0f;
            if (Math.Abs(next - displayedLevel) > 0.002f || (next == 0.0f && displayedLevel != 0.0f))
            {
                displayedLevel = next;
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            int w = ClientSize.Width;
            int h = ClientSize.Height;

            using (SolidBrush bg = new SolidBrush(Color.FromArgb(24, 24, 24)))
            {
                g.FillRectangle(bg, 0, 0, w, h);
            }

            // 视觉上采用轻微对数曲线，人耳对低音量更敏感
            float visual = (displayedLevel > 0.0f) ? (float)Math.Pow(displayedLevel, 0.55) : 0.0f;
            int innerW = Math.Max(0, w - 4);
            int innerH = Math.Max(0, h - 4);
            int segments = 32;
            int gap = Math.Max(1, innerW / 140);
            float segW = (innerW - (segments - 1) * gap) / (float)segments;
            int litCount = (int)Math.Round(visual * segments);

            for (int i = 0; i < segments; i++)
            {
                int x = 2 + (int)Math.Round(i * (segW + gap));
                int sw = Math.Max(1, (int)Math.Floor(segW));

                Color c;
                if (i < litCount)
                {
                    if (i < (int)(segments * 0.68)) c = Color.FromArgb(46, 204, 113);
                    else if (i < (int)(segments * 0.88)) c = Color.FromArgb(241, 196, 15);
                    else c = Color.FromArgb(231, 76, 60);
                }
                else
                {
                    c = Color.FromArgb(44, 44, 44);
                }

                using (SolidBrush b = new SolidBrush(c))
                {
                    g.FillRectangle(b, x, 2, sw, innerH);
                }
            }

            using (Pen border = new Pen(Color.FromArgb(68, 68, 68), 1))
            {
                g.DrawRectangle(border, 0, 0, w - 1, h - 1);
            }
        }
    }

    class MainForm : Form
    {
        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr hIcon);

        private readonly LoopbackRecorder recorder = new LoopbackRecorder();
        private readonly System.Windows.Forms.Timer uiTimer = new System.Windows.Forms.Timer();
        private readonly float dpiScale;

        private Button btnToggle;
        private Label lblTimer;
        private LevelMeter meter;
        private ComboBox cmbFormat;
        private CheckBox chkTopMost;
        private Button btnFolder;
        private Label lblStatus;
        private bool closingAfterStop = false;

        public MainForm()
        {
            using (Graphics g = CreateGraphics())
            {
                dpiScale = g.DpiX / 96.0f;
            }

            Text = "MiniRec";
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(32, 32, 32);
            ForeColor = Color.FromArgb(235, 235, 235);
            Font = new Font("Microsoft YaHei UI", 9.0f);
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(S(316), S(148));
            TopMost = Config.DefaultTopMost;
            KeyPreview = true;
            Icon = CreateAppIcon();

            InitControls();

            recorder.RecordingStopped += OnRecordingStopped;

            uiTimer.Interval = 50;
            uiTimer.Tick += OnUiTick;
            uiTimer.Start();
        }

        private int S(int px)
        {
            return (int)Math.Round(px * dpiScale);
        }

        private void InitControls()
        {
            btnToggle = new Button();
            btnToggle.Text = "● 开始录音";
            btnToggle.FlatStyle = FlatStyle.Flat;
            btnToggle.FlatAppearance.BorderSize = 1;
            btnToggle.FlatAppearance.BorderColor = Color.FromArgb(90, 90, 90);
            btnToggle.BackColor = Color.FromArgb(46, 125, 50);
            btnToggle.ForeColor = Color.White;
            btnToggle.Font = new Font("Microsoft YaHei UI", 10.0f, FontStyle.Bold);
            btnToggle.Location = new Point(S(12), S(12));
            btnToggle.Size = new Size(S(146), S(40));
            btnToggle.Cursor = Cursors.Hand;
            btnToggle.TabStop = false;
            btnToggle.Click += delegate { ToggleRecording(); };

            lblTimer = new Label();
            lblTimer.Text = "00:00:00";
            lblTimer.Font = new Font("Consolas", 18.0f, FontStyle.Bold);
            lblTimer.ForeColor = Color.FromArgb(220, 220, 220);
            lblTimer.TextAlign = ContentAlignment.MiddleRight;
            lblTimer.Location = new Point(S(164), S(12));
            lblTimer.Size = new Size(S(140), S(40));

            meter = new LevelMeter();
            meter.Location = new Point(S(12), S(62));
            meter.Size = new Size(S(292), S(16));

            cmbFormat = new ComboBox();
            cmbFormat.DropDownStyle = ComboBoxStyle.DropDownList;
            cmbFormat.FlatStyle = FlatStyle.Flat;
            cmbFormat.BackColor = Color.FromArgb(46, 46, 46);
            cmbFormat.ForeColor = Color.FromArgb(235, 235, 235);
            cmbFormat.Location = new Point(S(12), S(88));
            cmbFormat.Size = new Size(S(112), S(24));
            cmbFormat.TabStop = false;
            cmbFormat.Items.Add(new FormatOption("MP3 192k", ".mp3", "mp3_192"));
            cmbFormat.Items.Add(new FormatOption("MP3 320k", ".mp3", "mp3_320"));
            cmbFormat.Items.Add(new FormatOption("FLAC 无损", ".flac", "flac"));
            cmbFormat.Items.Add(new FormatOption("WAV 无损", ".wav", "wav"));
            cmbFormat.SelectedIndex = 0;

            chkTopMost = new CheckBox();
            chkTopMost.Text = "置顶";
            chkTopMost.Checked = Config.DefaultTopMost;
            chkTopMost.AutoSize = true;
            chkTopMost.ForeColor = Color.FromArgb(215, 215, 215);
            chkTopMost.Location = new Point(S(136), S(91));
            chkTopMost.TabStop = false;
            chkTopMost.CheckedChanged += delegate { TopMost = chkTopMost.Checked; };

            btnFolder = new Button();
            btnFolder.Text = "打开目录";
            btnFolder.FlatStyle = FlatStyle.Flat;
            btnFolder.FlatAppearance.BorderSize = 1;
            btnFolder.FlatAppearance.BorderColor = Color.FromArgb(80, 80, 80);
            btnFolder.BackColor = Color.FromArgb(50, 50, 50);
            btnFolder.ForeColor = Color.FromArgb(230, 230, 230);
            btnFolder.Location = new Point(S(216), S(87));
            btnFolder.Size = new Size(S(88), S(26));
            btnFolder.Cursor = Cursors.Hand;
            btnFolder.TabStop = false;
            btnFolder.Click += delegate
            {
                try
                {
                    Directory.CreateDirectory(Config.SaveDir);
                    Process.Start("explorer.exe", Config.SaveDir);
                }
                catch (Exception ex)
                {
                    MessageBox.Show("无法打开目录：" + ex.Message, "MiniRec", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            };

            lblStatus = new Label();
            lblStatus.Text = "就绪 (Space 启停) | " + Config.SaveDir;
            lblStatus.ForeColor = Color.FromArgb(150, 150, 150);
            lblStatus.Font = new Font("Microsoft YaHei UI", 8.2f);
            lblStatus.AutoEllipsis = true;
            lblStatus.Location = new Point(S(12), S(122));
            lblStatus.Size = new Size(S(292), S(18));

            Controls.Add(btnToggle);
            Controls.Add(lblTimer);
            Controls.Add(meter);
            Controls.Add(cmbFormat);
            Controls.Add(chkTopMost);
            Controls.Add(btnFolder);
            Controls.Add(lblStatus);
        }

        private void ToggleRecording()
        {
            if (recorder.IsRunning)
            {
                btnToggle.Enabled = false;
                lblStatus.Text = "正在写入文件尾...";
                recorder.Stop(false);
                return;
            }

            string ffmpeg = LoopbackRecorder.ResolveFfmpegPath();
            if (string.IsNullOrEmpty(ffmpeg))
            {
                MessageBox.Show(
                    "未找到 ffmpeg.exe。\r\n请将 ffmpeg.exe 放到本程序目录 (" + AppDomain.CurrentDomain.BaseDirectory + ")，或使用 winget install --id Gyan.FFmpeg 安装后重启。",
                    "MiniRec", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            FormatOption fmt = cmbFormat.SelectedItem as FormatOption;
            if (fmt == null) fmt = (FormatOption)cmbFormat.Items[0];

            try
            {
                Directory.CreateDirectory(Config.SaveDir);
            }
            catch (Exception ex)
            {
                MessageBox.Show("无法创建保存目录：" + ex.Message, "MiniRec", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            string fileName = DateTime.Now.ToString("yyyyMMdd_HHmmss") + fmt.Extension;
            string outPath = Path.Combine(Config.SaveDir, fileName);

            cmbFormat.Enabled = false;
            btnToggle.Text = "■ 停止录音";
            btnToggle.BackColor = Color.FromArgb(192, 57, 43);
            lblTimer.ForeColor = Color.FromArgb(255, 110, 110);
            lblTimer.Text = "00:00:00";
            lblStatus.Text = "内录中 -> " + fileName;

            recorder.Start(ffmpeg, fmt, outPath);
        }

        private void OnUiTick(object sender, EventArgs e)
        {
            if (recorder.IsRunning)
            {
                TimeSpan elapsed = DateTime.Now - recorder.StartedAt;
                lblTimer.Text = string.Format("{0:00}:{1:00}:{2:00}",
                    (int)elapsed.TotalHours, elapsed.Minutes, elapsed.Seconds);
                meter.UpdateLevel(recorder.CurrentPeak);
            }
            else
            {
                meter.UpdateLevel(0.0f);
            }
        }

        private void OnRecordingStopped(string outPath, string errorMsg)
        {
            if (IsDisposed) return;
            try
            {
                BeginInvoke((Action)delegate
                {
                    if (IsDisposed) return;

                    btnToggle.Enabled = true;
                    btnToggle.Text = "● 开始录音";
                    btnToggle.BackColor = Color.FromArgb(46, 125, 50);
                    lblTimer.ForeColor = Color.FromArgb(220, 220, 220);
                    cmbFormat.Enabled = true;
                    meter.UpdateLevel(0.0f);

                    if (!string.IsNullOrEmpty(errorMsg))
                    {
                        lblStatus.Text = "录音异常：" + errorMsg;
                        if (!closingAfterStop)
                        {
                            MessageBox.Show(errorMsg, "MiniRec", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        }
                    }
                    else if (File.Exists(outPath))
                    {
                        FileInfo fi = new FileInfo(outPath);
                        lblStatus.Text = string.Format("已保存：{0} ({1})", fi.Name, FormatSize(fi.Length));
                    }
                    else
                    {
                        lblStatus.Text = "已停止";
                    }

                    if (closingAfterStop)
                    {
                        Close();
                    }
                });
            }
            catch { }
        }

        private static string FormatSize(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("F1") + " KB";
            return (bytes / (1024.0 * 1024.0)).ToString("F2") + " MB";
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Space && btnToggle.Enabled)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                ToggleRecording();
            }
            base.OnKeyDown(e);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (recorder.IsRunning)
            {
                e.Cancel = true;
                closingAfterStop = true;
                btnToggle.Enabled = false;
                lblStatus.Text = "正在安全保存并退出...";
                recorder.Stop(false);
                return;
            }
            uiTimer.Stop();
            base.OnFormClosing(e);
        }

        private static Icon CreateAppIcon()
        {
            using (Bitmap bmp = new Bitmap(16, 16))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                using (SolidBrush outer = new SolidBrush(Color.FromArgb(46, 46, 46)))
                using (SolidBrush dot = new SolidBrush(Color.FromArgb(220, 60, 60)))
                using (Pen border = new Pen(Color.FromArgb(180, 180, 180), 1))
                {
                    g.FillEllipse(outer, 1, 1, 13, 13);
                    g.DrawEllipse(border, 1, 1, 13, 13);
                    g.FillEllipse(dot, 5, 5, 6, 6);
                }
                IntPtr hIcon = bmp.GetHicon();
                Icon clone = (Icon)Icon.FromHandle(hIcon).Clone();
                DestroyIcon(hIcon);
                return clone;
            }
        }
    }
}