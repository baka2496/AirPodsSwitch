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

    // 2026-12-13 改用 Windows 原生音量峰值表（IAudioMeterInformation）取代 WASAPI Loopback：
    // 在 Windows 藍牙 A2DP 耳機上掛 WASAPI Loopback 錄音串流會干擾藍牙音訊排程、造成音樂斷斷續續。
    // IAudioMeterInformation 是 Windows 音量混音程式內建的唯讀介面，不開啟 IAudioClient、不碰藍牙音訊串流，零干擾。
    internal sealed class LoopbackMeter : IDisposable
    {
        internal const bool UsesLoopbackCapture = false;
        // 峰值換算成「照人耳加權的平均大小」（iPhone 耳機音量用的就是這種分貝）要減多少。
        // 2026-12-24 用 32 首流行歌離線量出來是 7.8；原本的 6.5 是估的，平均高估 1.3 dB、最多 3.7 dB。
        internal const double PeakToRmsOffsetDb = 7.8;
        private static readonly double PeakToRmsLinear = Math.Pow(10.0, -PeakToRmsOffsetDb / 20.0);
        private const int WindowMs = 3000;
        private readonly object gate = new object();
        private readonly Queue<KeyValuePair<DateTime, double>> chunks = new Queue<KeyValuePair<DateTime, double>>(); // (時間, 推估 RMS 能量)
        private Thread worker;
        private volatile bool stop;
        internal volatile string DeviceId;
        internal volatile string LastError;
        // 音量直接從量測中的這個裝置讀（不掃描全部音訊裝置）。
        internal volatile float Volume = -1f;
        internal volatile bool Muted;
        // 暫停：放開裝置（使用者關掉分貝功能時）。
        internal volatile bool Paused;

        internal void Start()
        {
            if (worker != null) return;
            worker = new Thread(Run) { IsBackground = true, Name = "PeakMeter" };
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
        }

        // 最近 3 秒的平均大小（推估 RMS dBFS）；沒在播放（或太小聲）時回傳 null。
        internal double? CurrentDbfs()
        {
            lock (gate)
            {
                DateTime cut = DateTime.UtcNow.AddMilliseconds(-WindowMs);
                while (chunks.Count > 0 && chunks.Peek().Key < cut) chunks.Dequeue();
                if (chunks.Count < 5) return null;
                double sum = 0; foreach (var c in chunks) sum += c.Value;
                double mean = sum / chunks.Count;
                if (mean <= 1e-9) return null;
                double db = 10 * Math.Log10(mean);
                return db < -60 ? (double?)null : db;
            }
        }

        internal static double PeakToRmsMeanSquare(float peak)
        {
            if (peak <= 1e-6f) return 0;
            double rms = Math.Min(1.0, peak) * PeakToRmsLinear;
            return rms * rms;
        }

        private void Push(double meanSquare)
        {
            lock (gate) { chunks.Enqueue(new KeyValuePair<DateTime, double>(DateTime.UtcNow, meanSquare)); while (chunks.Count > 120) chunks.Dequeue(); }
        }

        private void Run()
        {
            while (!stop)
            {
                if (Paused) { Thread.Sleep(300); continue; }
                try { PollUntilDeviceChanges(); }
                catch (Exception e) { LastError = e.GetType().Name + ": " + e.Message; }
                for (int i = 0; i < 20 && !stop; i++) Thread.Sleep(100);
            }
        }

        private void PollUntilDeviceChanges()
        {
            IMMDeviceEnumerator en = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            IMMDevice dev = null; object meterObj = null, volumeObj = null;
            try
            {
                Marshal.ThrowExceptionForHR(en.GetDefaultAudioEndpoint(0, 1, out dev));
                string id; Marshal.ThrowExceptionForHR(dev.GetId(out id));
                Guid miid = typeof(IAudioMeterInformationLb).GUID;
                Marshal.ThrowExceptionForHR(dev.Activate(ref miid, 23, IntPtr.Zero, out meterObj));
                IAudioMeterInformationLb meter = (IAudioMeterInformationLb)meterObj;
                Guid viid = typeof(IAudioEndpointVolume).GUID;
                IAudioEndpointVolume endpointVolume = dev.Activate(ref viid, 23, IntPtr.Zero, out volumeObj) >= 0 ? (IAudioEndpointVolume)volumeObj : null;
                DateTime nextVolume = DateTime.MinValue;
                DeviceId = id; LastError = null;
                DateTime nextCheck = DateTime.UtcNow.AddSeconds(3);
                while (!stop && !Paused)
                {
                    if (endpointVolume != null && DateTime.UtcNow >= nextVolume)
                    {
                        nextVolume = DateTime.UtcNow.AddMilliseconds(500);
                        float scalar; bool mute;
                        if (endpointVolume.GetMasterVolumeLevelScalar(out scalar) >= 0) Volume = scalar;
                        if (endpointVolume.GetMute(out mute) >= 0) Muted = mute;
                    }
                    float peak;
                    if (meter.GetPeakValue(out peak) >= 0)
                        Push(PeakToRmsMeanSquare(peak));
                    if (DateTime.UtcNow >= nextCheck)
                    {
                        nextCheck = DateTime.UtcNow.AddSeconds(3);
                        IMMDevice now = null;
                        try
                        {
                            string nowId = null;
                            if (en.GetDefaultAudioEndpoint(0, 1, out now) >= 0) now.GetId(out nowId);
                            if (!string.Equals(nowId, id, StringComparison.OrdinalIgnoreCase)) break; // 換了預設裝置：重開
                        }
                        finally { if (now != null) Marshal.ReleaseComObject(now); }
                    }
                    Thread.Sleep(100);
                }
            }
            finally
            {
                DeviceId = null; Volume = -1f;
                lock (gate) chunks.Clear();
                if (volumeObj != null) Marshal.ReleaseComObject(volumeObj);
                if (meterObj != null) Marshal.ReleaseComObject(meterObj);
                if (dev != null) Marshal.ReleaseComObject(dev);
                Marshal.ReleaseComObject(en);
            }
        }

        public void Dispose() { stop = true; }
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioMeterInformationLb
    {
        [PreserveSig] int GetPeakValue(out float peak);
        [PreserveSig] int GetMeteringChannelCount(out uint count);
        [PreserveSig] int GetChannelsPeakValues(uint count, [Out, MarshalAs(UnmanagedType.LPArray)] float[] peaks);
        [PreserveSig] int QueryHardwareSupport(out uint mask);
    }
}
