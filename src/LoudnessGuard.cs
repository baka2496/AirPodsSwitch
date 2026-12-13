using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;

namespace AirPodsSwitch
{
    // 2026-12-13 分貝換算：用 iPhone「耳機音量」量到的對照表，把「電腦音量 + 正在播的聲音大小」換算成耳朵聽到的分貝。
    // 校正方式：iPhone 播 −20 dBFS 粉紅雜音，音量 4/8/12/16 格（= 25/50/75/100%）時分別量到 60/71/79/89 dB。
    // 假設：電腦和 iPhone 都用藍牙「絕對音量」告訴 AirPods 開幾格，同一格的放大程度相同（以歌曲比對驗證）。
    internal sealed class LoudnessCalibration
    {
        public double[] Fractions { get; set; }
        public double[] Db { get; set; }
        public double ReferenceDbfs { get; set; }
        public string Source { get; set; }
    }

    internal static class LoudnessModel
    {
        internal static string FilePath { get { return Path.Combine(SwitchOperations.Root, "loudness-calibration.json"); } }

        internal static LoudnessCalibration Default()
        {
            return new LoudnessCalibration
            {
                Fractions = new[] { 0.25, 0.5, 0.75, 1.0 },
                Db = new[] { 60.0, 71.0, 79.0, 89.0 },
                ReferenceDbfs = -20,
                Source = "iPhone 耳機音量，2026-12-13 校正"
            };
        }

        private static LoudnessCalibration cached;
        internal static LoudnessCalibration Current
        {
            get
            {
                if (cached != null) return cached;
                LoudnessCalibration c = null;
                try { if (File.Exists(FilePath)) c = new JavaScriptSerializer().Deserialize<LoudnessCalibration>(File.ReadAllText(FilePath)); } catch { }
                if (!IsValid(c))
                {
                    c = Default();
                    try { File.WriteAllText(FilePath, new JavaScriptSerializer().Serialize(c)); } catch { }
                }
                return cached = c;
            }
        }

        internal static bool IsValid(LoudnessCalibration c)
        {
            if (c == null || c.Fractions == null || c.Db == null || c.Fractions.Length < 2 || c.Fractions.Length != c.Db.Length) return false;
            for (int i = 1; i < c.Fractions.Length; i++)
                if (c.Fractions[i] <= c.Fractions[i - 1] || c.Db[i] <= c.Db[i - 1]) return false;
            return true;
        }

        // 參考訊號（−20 dBFS 粉紅雜音）在音量 f 時耳朵聽到的分貝；表外用最近一段的斜率延伸。
        internal static double ReferenceDbAt(LoudnessCalibration c, double f)
        {
            double[] x = c.Fractions, y = c.Db;
            int n = x.Length, i = 1;
            while (i < n - 1 && f > x[i]) i++;
            double slope = (y[i] - y[i - 1]) / (x[i] - x[i - 1]);
            return y[i - 1] + (f - x[i - 1]) * slope;
        }

        internal static double EstimateDb(LoudnessCalibration c, double fraction, double contentDbfs)
        {
            return ReferenceDbAt(c, fraction) + (contentDbfs - c.ReferenceDbfs);
        }

        // 要讓耳朵聽到 targetDb，電腦音量要開到多少（0～1）。
        internal static double FractionForTarget(LoudnessCalibration c, double targetDb, double contentDbfs)
        {
            double needRef = targetDb - (contentDbfs - c.ReferenceDbfs);
            double[] x = c.Fractions, y = c.Db;
            int n = x.Length, i = 1;
            while (i < n - 1 && needRef > y[i]) i++;
            double slope = (y[i] - y[i - 1]) / (x[i] - x[i - 1]);
            double f = x[i - 1] + (needRef - y[i - 1]) / slope;
            return Math.Max(0.02, Math.Min(1.0, f));
        }

        // 固定分貝：每一步往目標靠近，調小快、調大慢，避免忽大忽小。
        internal static double NextFraction(double current, double desired, bool capOnly)
        {
            if (capOnly && desired > current) return current;
            double diff = desired - current;
            // 藍牙音量只有 127 格（每格約 0.8%），差太少就不動，否則會在兩格之間來回一直改（實測 36%↔37%）。
            if (Math.Abs(diff) < 0.02) return current;
            double step = diff < 0 ? Math.Max(diff, -0.04) : Math.Min(diff, 0.015);
            return Math.Max(0.02, Math.Min(1.0, current + step));
        }
    }

    // 量電腦正在播放的聲音（WASAPI loopback），算出最近 3 秒的平均大小（dBFS）。
    // AirPods 用藍牙絕對音量時，Windows 不在電腦端縮小聲音，所以量到的就是「內容本身」的大小。
    internal sealed class LoopbackMeter : IDisposable
    {
        private const int WindowMs = 3000;
        private readonly object gate = new object();
        private readonly Queue<KeyValuePair<DateTime, double>> chunks = new Queue<KeyValuePair<DateTime, double>>(); // (時間, 能量總和/取樣數)
        private Thread worker;
        private volatile bool stop;
        internal volatile string DeviceId;
        internal volatile string LastError;
        // 2026-12-13：音量直接從量測中的這個裝置讀（不再每 0.5 秒掃描全部音訊裝置，那樣藍牙耳機會斷音）。
        internal volatile float Volume = -1f;
        internal volatile bool Muted;
        // 暫停：不抓聲音、放開裝置（使用者關掉分貝功能時）。
        internal volatile bool Paused;

        internal void Start()
        {
            if (worker != null) return;
            worker = new Thread(Run) { IsBackground = true, Name = "LoopbackMeter" };
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
        }

        // 最近 3 秒的平均大小；沒在播放（或太小聲）時回傳 null。
        internal double? CurrentDbfs()
        {
            lock (gate)
            {
                DateTime cut = DateTime.UtcNow.AddMilliseconds(-WindowMs);
                while (chunks.Count > 0 && chunks.Peek().Key < cut) chunks.Dequeue();
                if (chunks.Count < 10) return null;
                double sum = 0; foreach (var c in chunks) sum += c.Value;
                double mean = sum / chunks.Count;
                if (mean <= 1e-9) return null;
                double db = 10 * Math.Log10(mean);
                return db < -60 ? (double?)null : db;
            }
        }

        private void Push(double meanSquare)
        {
            lock (gate) { chunks.Enqueue(new KeyValuePair<DateTime, double>(DateTime.UtcNow, meanSquare)); while (chunks.Count > 400) chunks.Dequeue(); }
        }

        private void Run()
        {
            while (!stop)
            {
                if (Paused) { Thread.Sleep(300); continue; }
                try { CaptureUntilDeviceChanges(); }
                catch (Exception e) { LastError = e.GetType().Name + ": " + e.Message; }
                for (int i = 0; i < 20 && !stop; i++) Thread.Sleep(100);
            }
        }

        private void CaptureUntilDeviceChanges()
        {
            IMMDeviceEnumerator en = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            IMMDevice dev = null; object clientObj = null, captureObj = null, volumeObj = null; IntPtr fmt = IntPtr.Zero;
            try
            {
                Marshal.ThrowExceptionForHR(en.GetDefaultAudioEndpoint(0, 1, out dev));
                string id; Marshal.ThrowExceptionForHR(dev.GetId(out id));
                Guid iid = typeof(IAudioClientLb).GUID;
                Marshal.ThrowExceptionForHR(dev.Activate(ref iid, 23, IntPtr.Zero, out clientObj));
                IAudioClientLb client = (IAudioClientLb)clientObj;
                Marshal.ThrowExceptionForHR(client.GetMixFormat(out fmt));
                short tag = Marshal.ReadInt16(fmt, 0);
                int channels = Marshal.ReadInt16(fmt, 2);
                int bits = Marshal.ReadInt16(fmt, 14);
                bool isFloat = tag == 3 || (tag == unchecked((short)0xFFFE) && Marshal.ReadInt32(fmt, 24) == 3);
                Marshal.ThrowExceptionForHR(client.Initialize(0, 0x00020000, 10000000, 0, fmt, IntPtr.Zero));
                Guid cid = typeof(IAudioCaptureClientLb).GUID;
                Marshal.ThrowExceptionForHR(client.GetService(ref cid, out captureObj));
                IAudioCaptureClientLb cap = (IAudioCaptureClientLb)captureObj;
                Marshal.ThrowExceptionForHR(client.Start());
                Guid viid = typeof(IAudioEndpointVolume).GUID;
                IAudioEndpointVolume endpointVolume = dev.Activate(ref viid, 23, IntPtr.Zero, out volumeObj) >= 0 ? (IAudioEndpointVolume)volumeObj : null;
                DateTime nextVolume = DateTime.MinValue;
                DeviceId = id; LastError = null;
                DateTime nextCheck = DateTime.UtcNow.AddSeconds(2);
                while (!stop && !Paused)
                {
                    Thread.Sleep(50);
                    if (endpointVolume != null && DateTime.UtcNow >= nextVolume)
                    {
                        nextVolume = DateTime.UtcNow.AddMilliseconds(500);
                        float scalar; bool mute;
                        if (endpointVolume.GetMasterVolumeLevelScalar(out scalar) >= 0) Volume = scalar;
                        if (endpointVolume.GetMute(out mute) >= 0) Muted = mute;
                    }
                    int packet;
                    while (cap.GetNextPacketSize(out packet) >= 0 && packet > 0)
                    {
                        IntPtr data; int frames, flags; long pos, qpc;
                        Marshal.ThrowExceptionForHR(cap.GetBuffer(out data, out frames, out flags, out pos, out qpc));
                        if (frames > 0) Push((flags & 2) != 0 ? 0 : MeanSquare(data, frames * channels, isFloat, bits));
                        cap.ReleaseBuffer(frames);
                    }
                    if (DateTime.UtcNow >= nextCheck)
                    {
                        nextCheck = DateTime.UtcNow.AddSeconds(2);
                        IMMDevice now = null;
                        try
                        {
                            string nowId = null;
                            if (en.GetDefaultAudioEndpoint(0, 1, out now) >= 0) now.GetId(out nowId);
                            if (!string.Equals(nowId, id, StringComparison.OrdinalIgnoreCase)) break; // 換了預設裝置：重開
                        }
                        finally { if (now != null) Marshal.ReleaseComObject(now); }
                    }
                }
                client.Stop();
            }
            finally
            {
                DeviceId = null; Volume = -1f;
                lock (gate) chunks.Clear();
                if (volumeObj != null) Marshal.ReleaseComObject(volumeObj);
                if (fmt != IntPtr.Zero) Marshal.FreeCoTaskMem(fmt);
                if (captureObj != null) Marshal.ReleaseComObject(captureObj);
                if (clientObj != null) Marshal.ReleaseComObject(clientObj);
                if (dev != null) Marshal.ReleaseComObject(dev);
                Marshal.ReleaseComObject(en);
            }
        }

        internal static double MeanSquare(IntPtr data, int samples, bool isFloat, int bits)
        {
            if (samples <= 0) return 0;
            double sum = 0;
            if (isFloat && bits == 32)
            {
                float[] buf = new float[samples];
                Marshal.Copy(data, buf, 0, samples);
                for (int i = 0; i < samples; i++) sum += buf[i] * buf[i];
            }
            else if (bits == 16)
            {
                short[] buf = new short[samples];
                Marshal.Copy(data, buf, 0, samples);
                for (int i = 0; i < samples; i++) { double v = buf[i] / 32768.0; sum += v * v; }
            }
            else if (bits == 32)
            {
                int[] buf = new int[samples];
                Marshal.Copy(data, buf, 0, samples);
                for (int i = 0; i < samples; i++) { double v = buf[i] / 2147483648.0; sum += v * v; }
            }
            // 粉紅雜音校正用的是單一聲道的 RMS；兩聲道相同時平均值一樣，所以直接取全部取樣的平均。
            return sum / samples;
        }

        public void Dispose() { stop = true; }
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioClientLb
    {
        [PreserveSig] int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint padding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioCaptureClientLb
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out int frames, out int flags, out long devicePosition, out long qpcPosition);
        [PreserveSig] int ReleaseBuffer(int frames);
        [PreserveSig] int GetNextPacketSize(out int frames);
    }
}
