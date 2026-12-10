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
        public const bool DefaultTopMost = true;                  // 默认窗口置顶
        public const float SilencePeakThreshold = 0.0015f;        // 约 -56 dBFS，低于此值视为静音
        public const int SilenceWarnSeconds = 10;                 // 连续静音预警阈值（秒）
        public const int DiscardConfirmSeconds = 10;              // 录音满 10 秒后点击“放弃”弹确认框
        public const int MaxCountdownSeconds = 359999;            // 倒计时上限 99:59:59
        public const int FfmpegExitWaitMs = 15000;                // 停止录音时等待 FFmpeg 写完文件尾的上限（毫秒）
    }

    static class NativeMethods
    {
        public const uint FO_DELETE = 0x0003;
        public const ushort FOF_SILENT = 0x0004;
        public const ushort FOF_NOCONFIRMATION = 0x0010;
        public const ushort FOF_ALLOWUNDO = 0x0040;
        public const ushort FOF_NOERRORUI = 0x0400;

        public static readonly IntPtr HWND_BROADCAST = new IntPtr(0xFFFF);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct SHFILEOPSTRUCT
        {
            public IntPtr hwnd;
            public uint wFunc;
            public string pFrom;
            public string pTo;
            public ushort fFlags;
            public int fAnyOperationsAborted;
            public IntPtr hNameMappings;
            public string lpszProgressTitle;
        }

        [DllImport("user32.dll")]
        public static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        public static extern uint RegisterWindowMessage(string lpString);

        [DllImport("user32.dll")]
        public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        public static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        public static extern uint GetPrivateProfileString(
            string lpAppName, string lpKeyName, string lpDefault,
            StringBuilder lpReturnedString, uint nSize, string lpFileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        public static extern bool WritePrivateProfileString(
            string lpAppName, string lpKeyName, string lpString, string lpFileName);

        public static bool MoveToRecycleBin(IntPtr ownerHwnd, string filePath)
        {
            try
            {
                SHFILEOPSTRUCT op = new SHFILEOPSTRUCT();
                op.hwnd = ownerHwnd;
                op.wFunc = FO_DELETE;
                op.pFrom = filePath + "\0\0";
                op.fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI;
                return SHFileOperation(ref op) == 0 && !File.Exists(filePath);
            }
            catch
            {
                return false;
            }
        }
    }

    static class Program
    {
        private static Mutex singleInstanceMutex;

        public static uint WakeMessageId { get; private set; }

        [STAThread]
        static void Main()
        {
            WakeMessageId = NativeMethods.RegisterWindowMessage("MiniRec_WakeExistingInstance_Msg");

            bool createdNew;
            singleInstanceMutex = new Mutex(true, "Local\\MiniRec_SingleInstance_Mutex", out createdNew);
            if (!createdNew)
            {
                if (WakeMessageId != 0)
                {
                    NativeMethods.PostMessage(NativeMethods.HWND_BROADCAST, WakeMessageId, IntPtr.Zero, IntPtr.Zero);
                }
                return;
            }

            try { NativeMethods.SetProcessDpiAwarenessContext(new IntPtr(-4)); }
            catch
            {
                try { NativeMethods.SetProcessDPIAware(); } catch { }
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
            GC.KeepAlive(singleInstanceMutex);
        }
    }

    // 轻量零依赖 INI 配置（记忆上次格式、置顶状态、窗口位置与倒计时设置）
    class UserSettings
    {
        private const string Section = "Settings";
        private static readonly string IniPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "MiniRec.ini");

        public string FormatCodecId = "mp3_192";
        public bool TopMost = Config.DefaultTopMost;
        public bool HasWindowPos = false;
        public int WindowX = 0;
        public int WindowY = 0;
        public bool CountdownEnabled = false;
        public int CountdownSeconds = 0;

        public static UserSettings Load()
        {
            UserSettings s = new UserSettings();
            if (!File.Exists(IniPath)) return s;

            s.FormatCodecId = ReadValue("Format", s.FormatCodecId);
            s.TopMost = ReadValue("TopMost", s.TopMost ? "1" : "0") != "0";

            int x, y;
            if (int.TryParse(ReadValue("WindowX", ""), out x) &&
                int.TryParse(ReadValue("WindowY", ""), out y))
            {
                s.HasWindowPos = true;
                s.WindowX = x;
                s.WindowY = y;
            }

            int secs;
            if (int.TryParse(ReadValue("CountdownSeconds", "0"), out secs) &&
                secs >= 0 && secs <= Config.MaxCountdownSeconds)
            {
                s.CountdownSeconds = secs;
            }
            s.CountdownEnabled = (ReadValue("CountdownEnabled", "0") != "0") && s.CountdownSeconds > 0;

            return s;
        }

        public void Save()
        {
            try
            {
                NativeMethods.WritePrivateProfileString(Section, "Format", FormatCodecId ?? "mp3_192", IniPath);
                NativeMethods.WritePrivateProfileString(Section, "TopMost", TopMost ? "1" : "0", IniPath);
                if (HasWindowPos)
                {
                    NativeMethods.WritePrivateProfileString(Section, "WindowX", WindowX.ToString(), IniPath);
                    NativeMethods.WritePrivateProfileString(Section, "WindowY", WindowY.ToString(), IniPath);
                }
                NativeMethods.WritePrivateProfileString(Section, "CountdownEnabled", CountdownEnabled ? "1" : "0", IniPath);
                NativeMethods.WritePrivateProfileString(Section, "CountdownSeconds", CountdownSeconds.ToString(), IniPath);
            }
            catch { }
        }

        private static string ReadValue(string key, string defaultVal)
        {
            StringBuilder sb = new StringBuilder(256);
            NativeMethods.GetPrivateProfileString(Section, key, defaultVal, sb, (uint)sb.Capacity, IniPath);
            return sb.ToString();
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

    class RecordingResult
    {
        public string OutputPath;
        public string ErrorMessage;
        public string NoticeMessage;
        public bool Discarded;
        public bool DeviceDisconnected;
        public bool CompletedCountdown;
        public TimeSpan CountdownDuration;
    }

    class LoopbackRecorder
    {
        private const int CLSCTX_ALL = 23;
        private const int AUDCLNT_SHAREMODE_SHARED = 0;
        private const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
        private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;
        private const int AUDCLNT_S_BUFFER_EMPTY = 0x08890001;
        private const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);
        private const int AUDCLNT_E_SERVICE_NOT_RUNNING = unchecked((int)0x88890010);

        private readonly object stateLock = new object();
        private readonly Stopwatch recordWatch = new Stopwatch();
        private readonly Stopwatch silenceWatch = new Stopwatch();

        private Thread workerThread;
        private ManualResetEvent stopEvent;
        private volatile bool isRunning = false;
        private volatile bool isPaused = false;
        private volatile bool discardRequested = false;
        private volatile float currentPeak = 0.0f;

        public bool IsRunning { get { return isRunning; } }
        public bool IsPaused { get { return isPaused; } }
        public float CurrentPeak { get { return currentPeak; } }
        public string OutputPath { get; private set; }
        public TimeSpan? CountdownDuration { get; private set; }

        public TimeSpan RecordedElapsed
        {
            get
            {
                lock (stateLock) { return recordWatch.Elapsed; }
            }
        }

        public TimeSpan ContinuousSilence
        {
            get
            {
                lock (stateLock) { return silenceWatch.Elapsed; }
            }
        }

        public event Action<RecordingResult> RecordingStopped;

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

        public void Start(string ffmpegExe, FormatOption format, string outPath, TimeSpan? countdownDuration)
        {
            if (isRunning) return;

            OutputPath = outPath;
            CountdownDuration = countdownDuration;
            currentPeak = 0.0f;
            discardRequested = false;
            isPaused = false;

            lock (stateLock)
            {
                recordWatch.Reset();
                recordWatch.Start();
                silenceWatch.Reset();
                silenceWatch.Start();
            }

            stopEvent = new ManualResetEvent(false);
            isRunning = true;

            workerThread = new Thread(delegate() { RecordLoop(ffmpegExe, format, outPath, countdownDuration); });
            workerThread.IsBackground = true;
            workerThread.SetApartmentState(ApartmentState.MTA);
            workerThread.Start();
        }

        public void TogglePause()
        {
            lock (stateLock)
            {
                if (!isRunning) return;
                if (isPaused)
                {
                    isPaused = false;
                    recordWatch.Start();
                    silenceWatch.Reset();
                    silenceWatch.Start();
                }
                else
                {
                    isPaused = true;
                    recordWatch.Stop();
                    silenceWatch.Stop();
                    currentPeak = 0.0f;
                }
            }
        }

        public void Stop(bool discard)
        {
            if (discard) discardRequested = true;
            lock (stateLock)
            {
                recordWatch.Stop();
                silenceWatch.Stop();
            }
            if (stopEvent != null)
            {
                try { stopEvent.Set(); } catch { }
            }
        }

        private static bool IsDeviceGoneHr(int hr)
        {
            return hr == AUDCLNT_E_DEVICE_INVALIDATED || hr == AUDCLNT_E_SERVICE_NOT_RUNNING;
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
            else if (!isFloat && bitsPerSample == 24)
            {
                for (int i = 0; i + 2 < count; i += 3)
                {
                    int sample = data[i] | (data[i + 1] << 8) | (data[i + 2] << 16);
                    if ((sample & 0x800000) != 0) sample |= unchecked((int)0xFF000000);
                    float v = Math.Abs(sample / 8388608.0f);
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

        private void RecordLoop(string ffmpegExe, FormatOption format, string outPath, TimeSpan? countdownDuration)
        {
            string errorMsg = null;
            string noticeMsg = null;
            bool deviceDisconnected = false;
            bool completedCountdown = false;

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
                    // 在采集线程内精确判定倒计时到达，即使拖动窗口阻塞 UI 定时器也能准时停录
                    if (countdownDuration.HasValue && !isPaused && RecordedElapsed >= countdownDuration.Value)
                    {
                        completedCountdown = true;
                        break;
                    }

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
                    if (IsDeviceGoneHr(hr))
                    {
                        deviceDisconnected = true;
                        noticeMsg = "默认播放设备已切换或断开，已自动安全保存录音";
                        break;
                    }
                    if (hr < 0)
                    {
                        CheckHr(hr, "读取音频数据包");
                    }

                    float batchPeak = 0.0f;
                    bool gotData = false;
                    bool pausedNow = isPaused;

                    while (packetFrames > 0)
                    {
                        IntPtr pData;
                        uint framesRead;
                        uint flags;
                        ulong devPos;
                        ulong qpcPos;

                        hr = captureSvc.GetBuffer(out pData, out framesRead, out flags, out devPos, out qpcPos);
                        if (hr == AUDCLNT_S_BUFFER_EMPTY) break;
                        if (IsDeviceGoneHr(hr))
                        {
                            deviceDisconnected = true;
                            noticeMsg = "默认播放设备已切换或断开，已自动安全保存录音";
                            break;
                        }
                        CheckHr(hr, "读取捕获缓冲区");

                        int byteCount = (int)(framesRead * wf.nBlockAlign);
                        try
                        {
                            if (!pausedNow && byteCount > 0)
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
                        if (IsDeviceGoneHr(hr))
                        {
                            deviceDisconnected = true;
                            noticeMsg = "默认播放设备已切换或断开，已自动安全保存录音";
                            break;
                        }
                        if (hr < 0) CheckHr(hr, "读取下一音频包");
                    }

                    if (deviceDisconnected) break;

                    if (pausedNow)
                    {
                        currentPeak = 0.0f;
                    }
                    else if (gotData)
                    {
                        currentPeak = batchPeak;
                        if (batchPeak >= Config.SilencePeakThreshold)
                        {
                            lock (stateLock)
                            {
                                if (!isPaused) silenceWatch.Restart();
                            }
                        }
                    }
                    else
                    {
                        currentPeak = currentPeak * 0.7f;
                    }

                    if (countdownDuration.HasValue && !pausedNow && RecordedElapsed >= countdownDuration.Value)
                    {
                        completedCountdown = true;
                        break;
                    }
                }
            }
            catch (COMException comEx)
            {
                if (IsDeviceGoneHr(comEx.ErrorCode))
                {
                    deviceDisconnected = true;
                    noticeMsg = "默认播放设备已切换或断开，已自动安全保存录音";
                }
                else
                {
                    errorMsg = comEx.Message;
                }
            }
            catch (Exception ex)
            {
                errorMsg = ex.Message;
            }
            finally
            {
                currentPeak = 0.0f;
                lock (stateLock)
                {
                    recordWatch.Stop();
                    silenceWatch.Stop();
                }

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
                        if (!ffmpegProc.WaitForExit(Config.FfmpegExitWaitMs))
                        {
                            ffmpegProc.Kill();
                            if (!discardRequested && string.IsNullOrEmpty(errorMsg))
                            {
                                errorMsg = "FFmpeg 写入文件尾超时，录音可能不完整";
                            }
                        }
                        else if (ffmpegProc.ExitCode != 0 && !discardRequested && string.IsNullOrEmpty(errorMsg))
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

                bool discarded = discardRequested;
                if (discarded && !string.IsNullOrEmpty(outPath))
                {
                    for (int i = 0; i < 6; i++)
                    {
                        try
                        {
                            if (File.Exists(outPath)) File.Delete(outPath);
                            break;
                        }
                        catch
                        {
                            Thread.Sleep(80);
                        }
                    }
                    errorMsg = null;
                    noticeMsg = null;
                    completedCountdown = false;
                }

                isPaused = false;
                isRunning = false;

                RecordingResult res = new RecordingResult();
                res.OutputPath = outPath;
                res.ErrorMessage = errorMsg;
                res.NoticeMessage = noticeMsg;
                res.Discarded = discarded;
                res.DeviceDisconnected = deviceDisconnected;
                res.CompletedCountdown = completedCountdown;
                res.CountdownDuration = countdownDuration.HasValue ? countdownDuration.Value : TimeSpan.Zero;

                Action<RecordingResult> handler = RecordingStopped;
                if (handler != null)
                {
                    handler(res);
                }
            }
        }
    }

    // 复用固定色 GDI 画刷与画笔，消除高频重绘时的对象分配
    class LevelMeter : Control
    {
        private readonly SolidBrush bgBrush = new SolidBrush(Color.FromArgb(24, 24, 24));
        private readonly SolidBrush offBrush = new SolidBrush(Color.FromArgb(44, 44, 44));
        private readonly SolidBrush greenBrush = new SolidBrush(Color.FromArgb(46, 204, 113));
        private readonly SolidBrush yellowBrush = new SolidBrush(Color.FromArgb(241, 196, 15));
        private readonly SolidBrush redBrush = new SolidBrush(Color.FromArgb(231, 76, 60));
        private readonly Pen borderPen = new Pen(Color.FromArgb(68, 68, 68), 1);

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

            g.FillRectangle(bgBrush, 0, 0, w, h);

            float visual = (displayedLevel > 0.0f) ? (float)Math.Pow(displayedLevel, 0.55) : 0.0f;
            int innerW = Math.Max(0, w - 4);
            int innerH = Math.Max(0, h - 4);
            int segments = 32;
            int gap = Math.Max(1, innerW / 140);
            float segW = (innerW - (segments - 1) * gap) / (float)segments;
            int litCount = (int)Math.Round(visual * segments);
            int greenLimit = (int)(segments * 0.68);
            int yellowLimit = (int)(segments * 0.88);

            for (int i = 0; i < segments; i++)
            {
                int x = 2 + (int)Math.Round(i * (segW + gap));
                int sw = Math.Max(1, (int)Math.Floor(segW));

                SolidBrush b;
                if (i < litCount)
                {
                    if (i < greenLimit) b = greenBrush;
                    else if (i < yellowLimit) b = yellowBrush;
                    else b = redBrush;
                }
                else
                {
                    b = offBrush;
                }

                g.FillRectangle(b, x, 2, sw, innerH);
            }

            g.DrawRectangle(borderPen, 0, 0, w - 1, h - 1);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                bgBrush.Dispose();
                offBrush.Dispose();
                greenBrush.Dispose();
                yellowBrush.Dispose();
                redBrush.Dispose();
                borderPen.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // 极简暗色输入弹窗（用于状态栏右键快速重命名）
    static class InputDialog
    {
        public static string Show(IWin32Window owner, string title, string prompt, string defaultText, float dpiScale)
        {
            using (Form dlg = new Form())
            {
                dlg.Text = title;
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.MaximizeBox = false;
                dlg.MinimizeBox = false;
                dlg.ShowInTaskbar = false;
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.BackColor = Color.FromArgb(36, 36, 36);
                dlg.ForeColor = Color.FromArgb(235, 235, 235);
                dlg.Font = new Font("Microsoft YaHei UI", 9.0f);
                dlg.AutoScaleMode = AutoScaleMode.None;
                dlg.ClientSize = new Size((int)Math.Round(300 * dpiScale), (int)Math.Round(114 * dpiScale));

                Label lbl = new Label();
                lbl.Text = prompt;
                lbl.Location = new Point((int)Math.Round(12 * dpiScale), (int)Math.Round(12 * dpiScale));
                lbl.Size = new Size((int)Math.Round(276 * dpiScale), (int)Math.Round(20 * dpiScale));

                TextBox tb = new TextBox();
                tb.Text = defaultText ?? "";
                tb.BackColor = Color.FromArgb(50, 50, 50);
                tb.ForeColor = Color.White;
                tb.BorderStyle = BorderStyle.FixedSingle;
                tb.Location = new Point((int)Math.Round(12 * dpiScale), (int)Math.Round(38 * dpiScale));
                tb.Size = new Size((int)Math.Round(276 * dpiScale), (int)Math.Round(24 * dpiScale));

                Button btnOk = new Button();
                btnOk.Text = "确定";
                btnOk.DialogResult = DialogResult.OK;
                btnOk.FlatStyle = FlatStyle.Flat;
                btnOk.FlatAppearance.BorderColor = Color.FromArgb(90, 90, 90);
                btnOk.BackColor = Color.FromArgb(46, 125, 50);
                btnOk.ForeColor = Color.White;
                btnOk.Location = new Point((int)Math.Round(134 * dpiScale), (int)Math.Round(74 * dpiScale));
                btnOk.Size = new Size((int)Math.Round(74 * dpiScale), (int)Math.Round(28 * dpiScale));

                Button btnCancel = new Button();
                btnCancel.Text = "取消";
                btnCancel.DialogResult = DialogResult.Cancel;
                btnCancel.FlatStyle = FlatStyle.Flat;
                btnCancel.FlatAppearance.BorderColor = Color.FromArgb(80, 80, 80);
                btnCancel.BackColor = Color.FromArgb(56, 56, 56);
                btnCancel.ForeColor = Color.FromArgb(230, 230, 230);
                btnCancel.Location = new Point((int)Math.Round(214 * dpiScale), (int)Math.Round(74 * dpiScale));
                btnCancel.Size = new Size((int)Math.Round(74 * dpiScale), (int)Math.Round(28 * dpiScale));

                dlg.Controls.Add(lbl);
                dlg.Controls.Add(tb);
                dlg.Controls.Add(btnOk);
                dlg.Controls.Add(btnCancel);
                dlg.AcceptButton = btnOk;
                dlg.CancelButton = btnCancel;
                dlg.Shown += delegate
                {
                    tb.Focus();
                    tb.SelectAll();
                };

                return (dlg.ShowDialog(owner) == DialogResult.OK) ? tb.Text.Trim() : null;
            }
        }
    }

    class MainForm : Form
    {
        private readonly LoopbackRecorder recorder = new LoopbackRecorder();
        private readonly System.Windows.Forms.Timer uiTimer = new System.Windows.Forms.Timer();
        private readonly ToolTip toolTip = new ToolTip();
        private readonly UserSettings settings;
        private readonly float dpiScale;

        private readonly Icon iconIdle;
        private readonly Icon iconRecording;
        private readonly Icon iconPaused;

        private Button btnToggle;
        private Button btnPause;
        private Button btnDiscard;
        private Label lblTimer;
        private LevelMeter meter;
        private ComboBox cmbFormat;
        private CheckBox chkCountdown;
        private TextBox txtCountdown;
        private CheckBox chkTopMost;
        private Button btnFolder;
        private Label lblStatus;
        private ContextMenuStrip statusMenu;

        private int countdownSeconds = 0;
        private bool updatingCountdownUi = false;
        private bool countdownTextDirty = false;

        private string lastSavedPath = null;
        private string currentFileName = null;
        private long liveFileBytes = 0;
        private int lastSizePollTick = 0;
        private string lastTitleText = "MiniRec";
        private bool closingAfterStop = false;

        public MainForm()
        {
            settings = UserSettings.Load();
            countdownSeconds = settings.CountdownSeconds;

            using (Graphics g = CreateGraphics())
            {
                dpiScale = g.DpiX / 96.0f;
            }

            iconIdle = CreateAppIcon(0);
            iconRecording = CreateAppIcon(1);
            iconPaused = CreateAppIcon(2);

            Text = "MiniRec";
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            BackColor = Color.FromArgb(32, 32, 32);
            ForeColor = Color.FromArgb(235, 235, 235);
            Font = new Font("Microsoft YaHei UI", 9.0f);
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(S(396), S(148));
            TopMost = settings.TopMost;
            KeyPreview = true;
            Icon = iconIdle;

            RestoreWindowPosition();
            InitControls();
            InitStatusMenu();
            UpdateIdleTimerDisplay();

            MouseDown += ClearInputFocus;
            recorder.RecordingStopped += OnRecordingStopped;

            uiTimer.Interval = 50;
            uiTimer.Tick += OnUiTick;
            uiTimer.Start();
        }

        private int S(int px)
        {
            return (int)Math.Round(px * dpiScale);
        }

        private void ClearInputFocus(object sender, MouseEventArgs e)
        {
            if (txtCountdown != null && txtCountdown.Focused)
            {
                ActiveControl = null;
            }
        }

        private void RestoreWindowPosition()
        {
            if (settings.HasWindowPos)
            {
                Rectangle candidate = new Rectangle(settings.WindowX, settings.WindowY, Width, Height);
                bool visibleOnAnyScreen = false;
                foreach (Screen scr in Screen.AllScreens)
                {
                    Rectangle inter = Rectangle.Intersect(scr.WorkingArea, candidate);
                    if (inter.Width >= 60 && inter.Height >= 40)
                    {
                        visibleOnAnyScreen = true;
                        break;
                    }
                }

                if (visibleOnAnyScreen)
                {
                    StartPosition = FormStartPosition.Manual;
                    Location = new Point(settings.WindowX, settings.WindowY);
                    return;
                }
            }
            StartPosition = FormStartPosition.CenterScreen;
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
            btnToggle.Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
            btnToggle.Location = new Point(S(12), S(12));
            btnToggle.Size = new Size(S(118), S(38));
            btnToggle.Cursor = Cursors.Hand;
            btnToggle.TabStop = false;
            btnToggle.Click += delegate { ToggleRecording(); };
            toolTip.SetToolTip(btnToggle, "开始或停止录音 (Space)");

            btnPause = new Button();
            btnPause.Text = "暂停";
            btnPause.Enabled = false;
            btnPause.FlatStyle = FlatStyle.Flat;
            btnPause.FlatAppearance.BorderSize = 1;
            btnPause.FlatAppearance.BorderColor = Color.FromArgb(80, 80, 80);
            btnPause.BackColor = Color.FromArgb(52, 52, 52);
            btnPause.ForeColor = Color.FromArgb(220, 220, 220);
            btnPause.Font = new Font("Microsoft YaHei UI", 9.0f);
            btnPause.Location = new Point(S(136), S(12));
            btnPause.Size = new Size(S(58), S(38));
            btnPause.Cursor = Cursors.Hand;
            btnPause.TabStop = false;
            btnPause.Click += delegate { TogglePause(); };
            toolTip.SetToolTip(btnPause, "暂停或继续录制 (P)");

            btnDiscard = new Button();
            btnDiscard.Text = "放弃";
            btnDiscard.Enabled = false;
            btnDiscard.FlatStyle = FlatStyle.Flat;
            btnDiscard.FlatAppearance.BorderSize = 1;
            btnDiscard.FlatAppearance.BorderColor = Color.FromArgb(80, 80, 80);
            btnDiscard.BackColor = Color.FromArgb(52, 52, 52);
            btnDiscard.ForeColor = Color.FromArgb(220, 150, 150);
            btnDiscard.Font = new Font("Microsoft YaHei UI", 9.0f);
            btnDiscard.Location = new Point(S(200), S(12));
            btnDiscard.Size = new Size(S(50), S(38));
            btnDiscard.Cursor = Cursors.Hand;
            btnDiscard.TabStop = false;
            btnDiscard.Click += delegate { DiscardRecording(); };
            toolTip.SetToolTip(btnDiscard, "停止并删除本次录音");

            lblTimer = new Label();
            lblTimer.Text = "00:00:00";
            lblTimer.Font = new Font("Consolas", 16.0f, FontStyle.Bold);
            lblTimer.ForeColor = Color.FromArgb(220, 220, 220);
            lblTimer.TextAlign = ContentAlignment.MiddleRight;
            lblTimer.Location = new Point(S(256), S(12));
            lblTimer.Size = new Size(S(128), S(38));
            lblTimer.MouseDown += ClearInputFocus;

            meter = new LevelMeter();
            meter.Location = new Point(S(12), S(58));
            meter.Size = new Size(S(372), S(16));
            meter.MouseDown += ClearInputFocus;

            cmbFormat = new ComboBox();
            cmbFormat.DropDownStyle = ComboBoxStyle.DropDownList;
            cmbFormat.FlatStyle = FlatStyle.Flat;
            cmbFormat.BackColor = Color.FromArgb(46, 46, 46);
            cmbFormat.ForeColor = Color.FromArgb(235, 235, 235);
            cmbFormat.Location = new Point(S(12), S(84));
            cmbFormat.Size = new Size(S(94), S(24));
            cmbFormat.TabStop = false;
            cmbFormat.Items.Add(new FormatOption("MP3 192k", ".mp3", "mp3_192"));
            cmbFormat.Items.Add(new FormatOption("MP3 320k", ".mp3", "mp3_320"));
            cmbFormat.Items.Add(new FormatOption("FLAC 无损", ".flac", "flac"));
            cmbFormat.Items.Add(new FormatOption("WAV 无损", ".wav", "wav"));
            cmbFormat.SelectedIndex = 0;
            for (int i = 0; i < cmbFormat.Items.Count; i++)
            {
                FormatOption opt = (FormatOption)cmbFormat.Items[i];
                if (string.Equals(opt.CodecId, settings.FormatCodecId, StringComparison.OrdinalIgnoreCase))
                {
                    cmbFormat.SelectedIndex = i;
                    break;
                }
            }

            chkCountdown = new CheckBox();
            chkCountdown.Text = "倒计时";
            chkCountdown.AutoSize = true;
            chkCountdown.ForeColor = Color.FromArgb(215, 215, 215);
            chkCountdown.Location = new Point(S(112), S(87));
            chkCountdown.TabStop = false;
            chkCountdown.Checked = settings.CountdownEnabled;
            chkCountdown.CheckedChanged += OnCountdownCheckedChanged;
            toolTip.SetToolTip(chkCountdown, "开启后按右侧时长倒计时录音，归零自动保存");

            txtCountdown = new TextBox();
            txtCountdown.BackColor = Color.FromArgb(46, 46, 46);
            txtCountdown.ForeColor = chkCountdown.Checked ? Color.FromArgb(240, 240, 240) : Color.FromArgb(140, 140, 140);
            txtCountdown.BorderStyle = BorderStyle.FixedSingle;
            txtCountdown.Font = new Font("Consolas", 9.5f);
            txtCountdown.TextAlign = HorizontalAlignment.Center;
            txtCountdown.MaxLength = 8;
            txtCountdown.Location = new Point(S(174), S(84));
            txtCountdown.Size = new Size(S(72), S(24));
            txtCountdown.TabStop = false;
            txtCountdown.Text = FormatDuration(TimeSpan.FromSeconds(countdownSeconds));
            txtCountdown.TextChanged += OnCountdownTextChanged;
            txtCountdown.KeyPress += OnCountdownKeyPress;
            txtCountdown.KeyDown += OnCountdownKeyDown;
            txtCountdown.Leave += delegate { CommitCountdownText(false); };
            toolTip.SetToolTip(txtCountdown, "精确到秒，支持输入：秒数（如 90）、分:秒（如 5:30）或 时:分:秒（如 1:05:30）\r\n按 Enter 确认");

            chkTopMost = new CheckBox();
            chkTopMost.Text = "置顶";
            chkTopMost.Checked = settings.TopMost;
            chkTopMost.AutoSize = true;
            chkTopMost.ForeColor = Color.FromArgb(215, 215, 215);
            chkTopMost.Location = new Point(S(254), S(87));
            chkTopMost.TabStop = false;
            chkTopMost.CheckedChanged += delegate { TopMost = chkTopMost.Checked; };

            btnFolder = new Button();
            btnFolder.Text = "打开目录";
            btnFolder.FlatStyle = FlatStyle.Flat;
            btnFolder.FlatAppearance.BorderSize = 1;
            btnFolder.FlatAppearance.BorderColor = Color.FromArgb(80, 80, 80);
            btnFolder.BackColor = Color.FromArgb(50, 50, 50);
            btnFolder.ForeColor = Color.FromArgb(230, 230, 230);
            btnFolder.Location = new Point(S(308), S(83));
            btnFolder.Size = new Size(S(76), S(26));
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
                    MessageBox.Show(this, "无法打开目录：" + ex.Message, "MiniRec", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            };

            lblStatus = new Label();
            lblStatus.Text = "就绪 (Space 启停 / P 暂停) | " + Config.SaveDir;
            lblStatus.ForeColor = Color.FromArgb(150, 150, 150);
            lblStatus.Font = new Font("Microsoft YaHei UI", 8.2f);
            lblStatus.AutoEllipsis = true;
            lblStatus.Location = new Point(S(12), S(119));
            lblStatus.Size = new Size(S(372), S(20));
            lblStatus.MouseUp += OnStatusMouseUp;

            Controls.Add(btnToggle);
            Controls.Add(btnPause);
            Controls.Add(btnDiscard);
            Controls.Add(lblTimer);
            Controls.Add(meter);
            Controls.Add(cmbFormat);
            Controls.Add(chkCountdown);
            Controls.Add(txtCountdown);
            Controls.Add(chkTopMost);
            Controls.Add(btnFolder);
            Controls.Add(lblStatus);
        }

        private void InitStatusMenu()
        {
            statusMenu = new ContextMenuStrip();
            statusMenu.Items.Add("默认播放器试听", null, delegate { PlayLastSaved(); });
            statusMenu.Items.Add("在资源管理器中定位", null, delegate { RevealLastSaved(); });
            statusMenu.Items.Add("快速重命名...", null, delegate { RenameLastSaved(); });
            statusMenu.Items.Add(new ToolStripSeparator());
            statusMenu.Items.Add("删除此录音（移入回收站）...", null, delegate { DeleteLastSaved(); });
        }

        private void OnCountdownCheckedChanged(object sender, EventArgs e)
        {
            if (updatingCountdownUi) return;

            txtCountdown.ForeColor = chkCountdown.Checked ? Color.FromArgb(240, 240, 240) : Color.FromArgb(140, 140, 140);
            if (chkCountdown.Checked && countdownSeconds <= 0)
            {
                txtCountdown.Focus();
                txtCountdown.SelectAll();
            }
            UpdateIdleTimerDisplay();
        }

        private void OnCountdownTextChanged(object sender, EventArgs e)
        {
            if (!updatingCountdownUi)
            {
                countdownTextDirty = true;
            }
        }

        private void OnCountdownKeyPress(object sender, KeyPressEventArgs e)
        {
            if (char.IsControl(e.KeyChar)) return;
            if (e.KeyChar == '：')
            {
                e.KeyChar = ':';
                return;
            }
            if ((e.KeyChar >= '0' && e.KeyChar <= '9') || e.KeyChar == ':')
            {
                return;
            }
            e.Handled = true;
        }

        private void OnCountdownKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                if (CommitCountdownText(true))
                {
                    ActiveControl = null;
                }
            }
            else if (e.KeyCode == Keys.Escape)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                SetCountdownTextSilently(countdownSeconds);
                countdownTextDirty = false;
                ActiveControl = null;
            }
        }

        private void SetCountdownTextSilently(int seconds)
        {
            updatingCountdownUi = true;
            txtCountdown.Text = FormatDuration(TimeSpan.FromSeconds(seconds));
            updatingCountdownUi = false;
        }

        private bool CommitCountdownText(bool notifyOnError)
        {
            if (!countdownTextDirty) return true;

            int parsed;
            if (!TryParseCountdownSeconds(txtCountdown.Text, out parsed))
            {
                SetCountdownTextSilently(countdownSeconds);
                countdownTextDirty = false;
                if (notifyOnError)
                {
                    MessageBox.Show(
                        this,
                        "倒计时格式无效。\r\n支持：秒数（如 90）、分:秒（如 5:30）或 时:分:秒（如 01:05:30），上限 99:59:59。",
                        "MiniRec",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
                return false;
            }

            countdownSeconds = parsed;
            SetCountdownTextSilently(countdownSeconds);
            countdownTextDirty = false;

            updatingCountdownUi = true;
            chkCountdown.Checked = (countdownSeconds > 0);
            txtCountdown.ForeColor = chkCountdown.Checked ? Color.FromArgb(240, 240, 240) : Color.FromArgb(140, 140, 140);
            updatingCountdownUi = false;

            UpdateIdleTimerDisplay();
            return true;
        }

        private static bool TryParseCountdownSeconds(string raw, out int totalSeconds)
        {
            totalSeconds = 0;
            if (string.IsNullOrEmpty(raw)) return true;

            string text = raw.Trim().Replace('：', ':');
            if (text.Length == 0) return true;

            string[] parts = text.Split(':');
            long total;

            if (parts.Length == 1)
            {
                long s;
                if (!long.TryParse(parts[0], out s) || s < 0) return false;
                total = s;
            }
            else if (parts.Length == 2)
            {
                long m, s;
                if (!long.TryParse(parts[0], out m) || !long.TryParse(parts[1], out s) || m < 0 || s < 0)
                    return false;
                total = m * 60L + s;
            }
            else if (parts.Length == 3)
            {
                long h, m, s;
                if (!long.TryParse(parts[0], out h) || !long.TryParse(parts[1], out m) || !long.TryParse(parts[2], out s) ||
                    h < 0 || m < 0 || s < 0)
                    return false;
                total = h * 3600L + m * 60L + s;
            }
            else
            {
                return false;
            }

            if (total > Config.MaxCountdownSeconds) return false;
            totalSeconds = (int)total;
            return true;
        }

        private void UpdateIdleTimerDisplay()
        {
            if (recorder.IsRunning) return;

            if (chkCountdown.Checked && countdownSeconds > 0)
            {
                lblTimer.Text = FormatDuration(TimeSpan.FromSeconds(countdownSeconds));
                lblTimer.ForeColor = Color.FromArgb(145, 200, 245);
            }
            else
            {
                lblTimer.Text = "00:00:00";
                lblTimer.ForeColor = Color.FromArgb(220, 220, 220);
            }
        }

        private void SetStatusPlain(string text, Color color)
        {
            lblStatus.Text = text;
            lblStatus.ForeColor = color;
            lblStatus.Cursor = Cursors.Default;
            toolTip.SetToolTip(lblStatus, null);
        }

        private void SetStatusClickableFile(string prefix, string path)
        {
            lastSavedPath = path;
            FileInfo fi = new FileInfo(path);
            lblStatus.Text = string.Format("{0}{1} ({2})", prefix, fi.Name, FormatSize(fi.Length));
            lblStatus.ForeColor = Color.FromArgb(130, 195, 245);
            lblStatus.Cursor = Cursors.Hand;
            toolTip.SetToolTip(lblStatus, "左键点击：在资源管理器中定位\r\n右键点击：试听 / 重命名 / 删除");
        }

        private void OnStatusMouseUp(object sender, MouseEventArgs e)
        {
            if (recorder.IsRunning || string.IsNullOrEmpty(lastSavedPath)) return;

            if (!File.Exists(lastSavedPath))
            {
                lastSavedPath = null;
                SetStatusPlain("文件已不存在或已被移动", Color.FromArgb(150, 150, 150));
                return;
            }

            if (e.Button == MouseButtons.Left)
            {
                RevealLastSaved();
            }
            else if (e.Button == MouseButtons.Right)
            {
                statusMenu.Show(lblStatus, e.Location);
            }
        }

        private void RevealLastSaved()
        {
            if (string.IsNullOrEmpty(lastSavedPath) || !File.Exists(lastSavedPath)) return;
            try
            {
                Process.Start("explorer.exe", "/select,\"" + lastSavedPath + "\"");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "无法定位文件：" + ex.Message, "MiniRec", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void PlayLastSaved()
        {
            if (string.IsNullOrEmpty(lastSavedPath) || !File.Exists(lastSavedPath)) return;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(lastSavedPath);
                psi.UseShellExecute = true;
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "无法调用默认播放器：" + ex.Message, "MiniRec", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void RenameLastSaved()
        {
            if (string.IsNullOrEmpty(lastSavedPath) || !File.Exists(lastSavedPath)) return;

            string dir = Path.GetDirectoryName(lastSavedPath);
            string ext = Path.GetExtension(lastSavedPath);
            string oldBase = Path.GetFileNameWithoutExtension(lastSavedPath);

            string newBase = InputDialog.Show(this, "重命名录音", "请输入新的文件名（不含扩展名）：", oldBase, dpiScale);
            if (string.IsNullOrEmpty(newBase) || string.Equals(newBase, oldBase, StringComparison.Ordinal)) return;

            if (newBase.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                MessageBox.Show(this, "文件名包含非法字符，请重新输入。", "MiniRec", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string newPath = Path.Combine(dir, newBase + ext);
            if (File.Exists(newPath))
            {
                MessageBox.Show(this, "目标文件名已存在，请换一个名称。", "MiniRec", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            try
            {
                File.Move(lastSavedPath, newPath);
                SetStatusClickableFile("已重命名：", newPath);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "重命名失败：" + ex.Message, "MiniRec", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void DeleteLastSaved()
        {
            if (string.IsNullOrEmpty(lastSavedPath) || !File.Exists(lastSavedPath)) return;

            string name = Path.GetFileName(lastSavedPath);
            DialogResult res = MessageBox.Show(
                this,
                "确定将录音 \"" + name + "\" 移入回收站吗？",
                "MiniRec - 删除录音",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2);

            if (res != DialogResult.Yes) return;

            if (NativeMethods.MoveToRecycleBin(Handle, lastSavedPath))
            {
                lastSavedPath = null;
                SetStatusPlain("已移入回收站：" + name, Color.FromArgb(150, 150, 150));
            }
            else
            {
                try
                {
                    File.Delete(lastSavedPath);
                    lastSavedPath = null;
                    SetStatusPlain("已删除：" + name, Color.FromArgb(150, 150, 150));
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "删除失败：" + ex.Message, "MiniRec", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        private void ToggleRecording()
        {
            if (recorder.IsRunning)
            {
                BeginStop(false);
                return;
            }

            if (!CommitCountdownText(true)) return;
            ActiveControl = null;

            TimeSpan? activeCountdown = null;
            if (chkCountdown.Checked)
            {
                if (countdownSeconds <= 0)
                {
                    MessageBox.Show(
                        this,
                        "已勾选倒计时，请先输入大于 0 秒的时长（如 90、5:30 或 01:05:30）。",
                        "MiniRec",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                    txtCountdown.Focus();
                    txtCountdown.SelectAll();
                    return;
                }
                activeCountdown = TimeSpan.FromSeconds(countdownSeconds);
            }

            string ffmpeg = LoopbackRecorder.ResolveFfmpegPath();
            if (string.IsNullOrEmpty(ffmpeg))
            {
                MessageBox.Show(
                    this,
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
                MessageBox.Show(this, "无法创建保存目录：" + ex.Message, "MiniRec", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            // 同秒防覆盖：存在同名文件时自动追加 _01, _02...
            string baseName = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string outPath = Path.Combine(Config.SaveDir, baseName + fmt.Extension);
            int seq = 1;
            while (File.Exists(outPath))
            {
                outPath = Path.Combine(Config.SaveDir, string.Format("{0}_{1:D2}{2}", baseName, seq, fmt.Extension));
                seq++;
            }

            currentFileName = Path.GetFileName(outPath);
            lastSavedPath = null;
            liveFileBytes = 0;
            lastSizePollTick = Environment.TickCount;

            cmbFormat.Enabled = false;
            chkCountdown.Enabled = false;
            txtCountdown.Enabled = false;
            btnToggle.Text = "■ 停止录音";
            btnToggle.BackColor = Color.FromArgb(192, 57, 43);
            btnPause.Enabled = true;
            btnPause.Text = "暂停";
            btnPause.BackColor = Color.FromArgb(52, 52, 52);
            btnDiscard.Enabled = true;
            lblTimer.ForeColor = Color.FromArgb(255, 110, 110);

            string initDisplay = activeCountdown.HasValue ? FormatDuration(activeCountdown.Value) : "00:00:00";
            lblTimer.Text = initDisplay;
            Icon = iconRecording;
            UpdateWindowTitle("● " + initDisplay + " - MiniRec");
            SetStatusPlain(
                activeCountdown.HasValue ? ("倒计时内录 · " + currentFileName) : ("内录中 · " + currentFileName),
                Color.FromArgb(170, 170, 170));

            recorder.Start(ffmpeg, fmt, outPath, activeCountdown);
        }

        private void TogglePause()
        {
            if (!recorder.IsRunning || !btnPause.Enabled) return;
            recorder.TogglePause();

            if (recorder.IsPaused)
            {
                btnPause.Text = "继续";
                btnPause.BackColor = Color.FromArgb(168, 118, 22);
                lblTimer.ForeColor = Color.FromArgb(241, 196, 15);
                Icon = iconPaused;
            }
            else
            {
                btnPause.Text = "暂停";
                btnPause.BackColor = Color.FromArgb(52, 52, 52);
                lblTimer.ForeColor = Color.FromArgb(255, 110, 110);
                Icon = iconRecording;
            }
            UpdateLiveUi();
        }

        private void DiscardRecording()
        {
            if (!recorder.IsRunning || !btnDiscard.Enabled) return;

            if (recorder.RecordedElapsed.TotalSeconds >= Config.DiscardConfirmSeconds)
            {
                DialogResult res = MessageBox.Show(
                    this,
                    "当前已录制 " + FormatDuration(recorder.RecordedElapsed) + "，确定放弃并删除本次录音吗？",
                    "MiniRec - 放弃录音",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);

                if (res != DialogResult.Yes) return;
            }

            BeginStop(true);
        }

        private void BeginStop(bool discard)
        {
            btnToggle.Enabled = false;
            btnPause.Enabled = false;
            btnDiscard.Enabled = false;
            SetStatusPlain(discard ? "正在放弃并清理临时录音..." : "正在写入文件尾...", Color.FromArgb(180, 180, 180));
            recorder.Stop(discard);
        }

        private void OnUiTick(object sender, EventArgs e)
        {
            if (recorder.IsRunning)
            {
                meter.UpdateLevel(recorder.IsPaused ? 0.0f : recorder.CurrentPeak);
                UpdateLiveUi();
            }
            else
            {
                meter.UpdateLevel(0.0f);
            }
        }

        private void UpdateLiveUi()
        {
            TimeSpan elapsed = recorder.RecordedElapsed;
            TimeSpan? targetCountdown = recorder.CountdownDuration;

            string displayTime;
            if (targetCountdown.HasValue)
            {
                TimeSpan remain = targetCountdown.Value - elapsed;
                int remainSecs = (remain <= TimeSpan.Zero) ? 0 : (int)Math.Ceiling(remain.TotalSeconds);
                displayTime = FormatDuration(TimeSpan.FromSeconds(remainSecs));
            }
            else
            {
                displayTime = FormatDuration(elapsed);
            }

            lblTimer.Text = displayTime;

            if (recorder.IsPaused)
            {
                UpdateWindowTitle("❚❚ " + displayTime + " - MiniRec");
            }
            else
            {
                UpdateWindowTitle("● " + displayTime + " - MiniRec");
            }

            // 每秒刷新一次实时文件体积
            int nowTick = Environment.TickCount;
            if (unchecked(nowTick - lastSizePollTick) >= 1000)
            {
                lastSizePollTick = nowTick;
                try
                {
                    if (!string.IsNullOrEmpty(recorder.OutputPath) && File.Exists(recorder.OutputPath))
                    {
                        liveFileBytes = new FileInfo(recorder.OutputPath).Length;
                    }
                }
                catch { }
            }

            if (!btnToggle.Enabled) return;

            string sizeStr = FormatSize(liveFileBytes);

            if (recorder.IsPaused)
            {
                if (targetCountdown.HasValue)
                {
                    SetStatusPlain(
                        string.Format("已暂停 · 已录 {0} · {1}", FormatDuration(elapsed), sizeStr),
                        Color.FromArgb(241, 196, 15));
                }
                else
                {
                    SetStatusPlain(
                        string.Format("已暂停 · {0} · {1}", currentFileName, sizeStr),
                        Color.FromArgb(241, 196, 15));
                }
                return;
            }

            int silentSec = (int)recorder.ContinuousSilence.TotalSeconds;
            if (silentSec >= Config.SilenceWarnSeconds)
            {
                SetStatusPlain(
                    string.Format("⚠ 已连续静音 {0}s（无音频输出） · {1}", silentSec, sizeStr),
                    Color.FromArgb(241, 196, 15));
            }
            else if (targetCountdown.HasValue)
            {
                SetStatusPlain(
                    string.Format("倒计时内录 · 已录 {0} · {1}", FormatDuration(elapsed), sizeStr),
                    Color.FromArgb(170, 170, 170));
            }
            else
            {
                SetStatusPlain(
                    string.Format("内录中 · {0} · {1}", currentFileName, sizeStr),
                    Color.FromArgb(170, 170, 170));
            }
        }

        private void UpdateWindowTitle(string title)
        {
            if (!string.Equals(lastTitleText, title, StringComparison.Ordinal))
            {
                lastTitleText = title;
                Text = title;
            }
        }

        private void OnRecordingStopped(RecordingResult res)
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
                    btnPause.Enabled = false;
                    btnPause.Text = "暂停";
                    btnPause.BackColor = Color.FromArgb(52, 52, 52);
                    btnDiscard.Enabled = false;
                    cmbFormat.Enabled = true;
                    chkCountdown.Enabled = true;
                    txtCountdown.Enabled = true;
                    meter.UpdateLevel(0.0f);
                    Icon = iconIdle;
                    UpdateWindowTitle("MiniRec");
                    UpdateIdleTimerDisplay();

                    if (res.Discarded)
                    {
                        lastSavedPath = null;
                        SetStatusPlain("已放弃本次录音", Color.FromArgb(150, 150, 150));
                    }
                    else if (!string.IsNullOrEmpty(res.ErrorMessage))
                    {
                        lastSavedPath = null;
                        SetStatusPlain("录音异常：" + res.ErrorMessage, Color.FromArgb(231, 110, 100));
                        if (!closingAfterStop)
                        {
                            MessageBox.Show(this, res.ErrorMessage, "MiniRec", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        }
                    }
                    else if (File.Exists(res.OutputPath))
                    {
                        string prefix;
                        if (res.DeviceDisconnected)
                        {
                            prefix = "设备断开，已保存：";
                        }
                        else if (res.CompletedCountdown)
                        {
                            prefix = string.Format("倒计时 {0} 结束，已保存：", FormatDuration(res.CountdownDuration));
                        }
                        else
                        {
                            prefix = "已保存：";
                        }

                        SetStatusClickableFile(prefix, res.OutputPath);

                        if (res.DeviceDisconnected && !closingAfterStop)
                        {
                            FileInfo fi = new FileInfo(res.OutputPath);
                            MessageBox.Show(
                                this,
                                string.Format("{0}\r\n\r\n文件：{1} ({2})", res.NoticeMessage, fi.Name, FormatSize(fi.Length)),
                                "MiniRec - 播放设备变化",
                                MessageBoxButtons.OK,
                                MessageBoxIcon.Information);
                        }
                    }
                    else
                    {
                        lastSavedPath = null;
                        SetStatusPlain("已停止", Color.FromArgb(150, 150, 150));
                    }

                    if (closingAfterStop)
                    {
                        Close();
                    }
                });
            }
            catch { }
        }

        private static string FormatDuration(TimeSpan ts)
        {
            if (ts < TimeSpan.Zero) ts = TimeSpan.Zero;
            return string.Format("{0:00}:{1:00}:{2:00}", (int)ts.TotalHours, ts.Minutes, ts.Seconds);
        }

        private static string FormatSize(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("F1") + " KB";
            return (bytes / (1024.0 * 1024.0)).ToString("F2") + " MB";
        }

        private void WakeAndActivate()
        {
            if (WindowState == FormWindowState.Minimized)
            {
                WindowState = FormWindowState.Normal;
            }
            Show();
            if (!TopMost)
            {
                TopMost = true;
                TopMost = false;
            }
            Activate();
            NativeMethods.SetForegroundWindow(Handle);
        }

        protected override void WndProc(ref Message m)
        {
            if (Program.WakeMessageId != 0 && (uint)m.Msg == Program.WakeMessageId)
            {
                WakeAndActivate();
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (txtCountdown.Focused)
            {
                base.OnKeyDown(e);
                return;
            }

            if (e.KeyCode == Keys.Space && btnToggle.Enabled)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                ToggleRecording();
            }
            else if (e.KeyCode == Keys.P && recorder.IsRunning && btnPause.Enabled)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                TogglePause();
            }
            base.OnKeyDown(e);
        }

        private void SaveUserSettings()
        {
            CommitCountdownText(false);
            FormatOption fmt = cmbFormat.SelectedItem as FormatOption;
            if (fmt != null) settings.FormatCodecId = fmt.CodecId;
            settings.TopMost = chkTopMost.Checked;
            settings.CountdownEnabled = chkCountdown.Checked && countdownSeconds > 0;
            settings.CountdownSeconds = countdownSeconds;

            Rectangle bounds = (WindowState == FormWindowState.Normal) ? Bounds : RestoreBounds;
            settings.HasWindowPos = true;
            settings.WindowX = bounds.X;
            settings.WindowY = bounds.Y;
            settings.Save();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (recorder.IsRunning)
            {
                e.Cancel = true;
                closingAfterStop = true;
                BeginStop(false);
                return;
            }

            SaveUserSettings();
            uiTimer.Stop();
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            toolTip.Dispose();
            statusMenu.Dispose();
            iconIdle.Dispose();
            iconRecording.Dispose();
            iconPaused.Dispose();
            base.OnFormClosed(e);
        }

        private static Icon CreateAppIcon(int state)
        {
            using (Bitmap bmp = new Bitmap(16, 16))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                using (SolidBrush outer = new SolidBrush(Color.FromArgb(46, 46, 46)))
                using (Pen border = new Pen(Color.FromArgb(180, 180, 180), 1))
                {
                    g.FillEllipse(outer, 1, 1, 13, 13);
                    g.DrawEllipse(border, 1, 1, 13, 13);
                }

                if (state == 2) // 暂停态：琥珀双竖条
                {
                    using (SolidBrush pauseBrush = new SolidBrush(Color.FromArgb(241, 196, 15)))
                    {
                        g.FillRectangle(pauseBrush, 5, 5, 2, 6);
                        g.FillRectangle(pauseBrush, 9, 5, 2, 6);
                    }
                }
                else
                {
                    Color dotColor = (state == 1) ? Color.FromArgb(235, 58, 58) : Color.FromArgb(160, 160, 160);
                    using (SolidBrush dot = new SolidBrush(dotColor))
                    {
                        g.FillEllipse(dot, 5, 5, 6, 6);
                    }
                }

                IntPtr hIcon = bmp.GetHicon();
                Icon clone = (Icon)Icon.FromHandle(hIcon).Clone();
                NativeMethods.DestroyIcon(hIcon);
                return clone;
            }
        }
    }
}