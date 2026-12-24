using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace AirPodsSwitch
{
    internal sealed class SwitchResult
    {
        public string Action { get; set; }
        public bool Success { get; set; }
        public bool Connected { get; set; }
        public bool? Muted { get; set; }
        public float? VolumePercent { get; set; }
        public bool DefaultOutput { get; set; }
        public bool DefaultOutputForced { get; set; }
        public bool ConnectedBefore { get; set; }
        public bool ReconnectRequested { get; set; }
        public string DriverResult { get; set; }
        public int Attempts { get; set; }
        public long Milliseconds { get; set; }
        public string Message { get; set; }
        public string Timeline { get; set; }
        public float? VolumeRestoredFrom { get; set; }
    }

    // 偵測「從未連線變成已連線」的純狀態機：啟動時若原本就連著不誤觸發。
    internal sealed class PassiveConnectDetector
    {
        private bool? previous;
        internal bool Observe(bool connected)
        {
            bool justConnected = previous.HasValue && !previous.Value && connected;
            previous = connected;
            return justConnected;
        }
        internal void Sync(bool connected)
        {
            previous = connected;
        }
    }

    internal static class SwitchOperations
    {
        internal static readonly string Root = AppPaths.DataDirectory;
        private static readonly string VolumeFile = Path.Combine(Root, "last-volume.txt");
        private static readonly string DevicesFile = Path.Combine(Root, "devices.txt");
        private const string ActionMutexName = "Local\\AirPodsSwitch.Action";

        // 送一次、安靜等 8 秒：實測耳機在最後一次連線要求後要安靜約 6 秒才連得上，
        // 2.5～4.5 秒就重送會一直把連線打斷重來。重送間隔不可小於 MinQuietMs（自我檢查會擋）。
        internal const int MinQuietMs = 7000;
        internal static readonly int[] AttemptWindowsMs = new int[] { 8000, 8000, 8000 };
        private const int PollMs = 100;
        private const int AudioGuardMs = 600;
        internal const float VolumeDriftLimit = 10f;

        internal static List<string> ExtractBaseKeywords(IEnumerable<string> configuredNames)
        {
            HashSet<string> keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (configuredNames != null)
            {
                foreach (string raw in configuredNames)
                {
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    string s = raw.Trim();
                    int open = s.IndexOf('(');
                    int close = s.LastIndexOf(')');
                    if (open >= 0 && close > open + 1) s = s.Substring(open + 1, close - open - 1).Trim();
                    string[] suffixes = new string[] { " - Find My", " Hands-Free AG Audio", " Hands-Free", " Stereo" };
                    foreach (string suffix in suffixes)
                    {
                        if (s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                            s = s.Substring(0, s.Length - suffix.Length).Trim();
                    }
                    if (s.Length >= 2) keys.Add(s);
                }
            }
            keys.Add("AirPods");
            return keys.ToList();
        }

        internal static bool MatchFallbackName(string endpointName, IEnumerable<string> keywords)
        {
            if (string.IsNullOrWhiteSpace(endpointName) || keywords == null) return false;
            foreach (string key in keywords)
            {
                if (!string.IsNullOrEmpty(key) && endpointName.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        internal static List<Endpoint> Targets(Audio audio)
        {
            HashSet<string> devices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(DevicesFile))
                foreach (string line in File.ReadAllLines(DevicesFile))
                    if (line.Trim().Length > 0 && !line.TrimStart().StartsWith("#")) devices.Add(line.Trim());
            List<Endpoint> all = audio.Snapshot(devices);
            List<Endpoint> matches = all.Where(e => e.Target && e.State != 4).ToList();

            if (matches.Count == 0)
            {
                List<string> keywords = ExtractBaseKeywords(audio.ConfiguredNames);
                matches = all.Where(e => e.State != 4 && MatchFallbackName(e.Name, keywords)).ToList();
                if (matches.Count > 0)
                    Program.Log("AUTO-REBIND matched " + matches.Count + " endpoint(s)");
            }

            bool changed = false;
            foreach (Endpoint endpoint in matches) changed |= devices.Add(endpoint.Id);
            if (changed) File.WriteAllLines(DevicesFile, devices.OrderBy(id => id).ToArray());
            return matches;
        }

        internal static Endpoint Current(Audio audio)
        {
            return Targets(audio)
                .OrderByDescending(e => e.State == 1)
                .ThenBy(e => e.Name.IndexOf("Hands-Free", StringComparison.OrdinalIgnoreCase) >= 0)
                .FirstOrDefault();
        }

        internal static void RememberVolume(Endpoint endpoint)
        {
            if (endpoint != null && endpoint.VolumePercent.HasValue && endpoint.VolumePercent.Value > 0.01f)
                RememberVolumeScalar(endpoint.VolumePercent.Value / 100f);
        }

        internal static void RememberVolumeScalar(float scalar)
        {
            if (scalar <= 0.0001f || scalar > 1.0001f) return;
            float clamped = Math.Max(0.001f, Math.Min(1f, scalar));
            string value = clamped.ToString("R", CultureInfo.InvariantCulture);
            try
            {
                if (!File.Exists(VolumeFile) || File.ReadAllText(VolumeFile) != value)
                    File.WriteAllText(VolumeFile, value);
            }
            catch { }
        }

        internal static float? RememberedVolume()
        {
            if (!File.Exists(VolumeFile)) return null;
            float scalar;
            if (!float.TryParse(File.ReadAllText(VolumeFile), NumberStyles.Float, CultureInfo.InvariantCulture, out scalar) || scalar <= 0 || scalar > 1) return null;
            return scalar;
        }

        internal static bool IsVolumeDrifted(float? currentPercent, float? rememberedScalar)
        {
            return rememberedScalar.HasValue && currentPercent.HasValue
                && Math.Abs(currentPercent.Value - rememberedScalar.Value * 100f) > VolumeDriftLimit;
        }

        private static bool VolumeDrifted(Endpoint endpoint)
        {
            return IsVolumeDrifted(endpoint.VolumePercent, RememberedVolume());
        }

        private static void RestoreRememberedVolume(Audio audio, Endpoint endpoint)
        {
            float? remembered = RememberedVolume();
            if (remembered.HasValue) SetVolume(audio, endpoint, remembered.Value);
        }

        private static void RestoreVolumeIfZero(Audio audio, Endpoint endpoint)
        {
            if (!endpoint.VolumePercent.HasValue || endpoint.VolumePercent.Value > 0.01f) return;
            RestoreRememberedVolume(audio, endpoint);
        }

        private static void SetVolume(Audio audio, Endpoint endpoint, float scalar)
        {
            IMMDevice device;
            Marshal.ThrowExceptionForHR(audio.Enumerator.GetDevice(endpoint.Id, out device));
            object raw = null;
            try
            {
                Guid iid = new Guid("5CDF2C82-841E-4546-9722-0CF74078229A");
                Marshal.ThrowExceptionForHR(device.Activate(ref iid, 23, IntPtr.Zero, out raw));
                Guid context = Program.EventContext;
                Marshal.ThrowExceptionForHR(((IAudioEndpointVolume)raw).SetMasterVolumeLevelScalar(scalar, ref context));
            }
            finally
            {
                if (raw != null) Marshal.ReleaseComObject(raw);
                Marshal.ReleaseComObject(device);
            }
        }

        internal static float? AdjustVolume(float deltaScalar, out bool unmutedNow)
        {
            unmutedNow = false;
            try
            {
                using (Audio audio = new Audio())
                {
                    Endpoint endpoint = Current(audio);
                    if (endpoint == null || endpoint.State != 1 || !endpoint.VolumePercent.HasValue) return null;
                    float current = endpoint.VolumePercent.Value / 100f;
                    float step = Math.Abs(deltaScalar);
                    float rawNext = Math.Max(0f, Math.Min(1f, current + deltaScalar));
                    float snapped = step > 0.005f ? (float)(Math.Round(rawNext / step) * step) : rawNext;
                    snapped = Math.Max(0f, Math.Min(1f, snapped));
                    SetVolume(audio, endpoint, snapped);
                    if (deltaScalar > 0 && endpoint.Muted == true)
                    {
                        audio.Unmute(endpoint.Id);
                        unmutedNow = true;
                    }
                    if (snapped > 0.005f) RememberVolumeScalar(snapped);
                    return snapped * 100f;
                }
            }
            catch (Exception error)
            {
                Program.Log("VOLUME WHEEL " + error.Message);
                return null;
            }
        }

        // 分貝鎖定用：讀目前耳機音量（0～1）與耳機是不是預設播放裝置。沒連上回傳 null。
        internal static float? ReadVolumeFraction(out bool isDefault, out string endpointId)
        {
            isDefault = false; endpointId = null;
            try
            {
                using (Audio audio = new Audio())
                {
                    Endpoint endpoint = Current(audio);
                    if (endpoint == null || endpoint.State != 1 || !endpoint.VolumePercent.HasValue) return null;
                    isDefault = IsDefault(audio, endpoint);
                    endpointId = endpoint.Id;
                    return endpoint.VolumePercent.Value / 100f;
                }
            }
            catch { return null; }
        }

        // 分貝鎖定用：直接把耳機音量設成 scalar（0～1），並記成「上次音量」。
        internal static bool SetVolumeFraction(float scalar)
        {
            try
            {
                using (Audio audio = new Audio())
                {
                    Endpoint endpoint = Current(audio);
                    if (endpoint == null || endpoint.State != 1) return false;
                    SetVolume(audio, endpoint, scalar);
                    RememberVolumeScalar(scalar);
                    return true;
                }
            }
            catch (Exception error) { Program.Log("LOUDNESS set volume " + error.Message); return false; }
        }

        private static bool IsDefault(Audio audio, Endpoint endpoint)
        {
            IMMDevice device = null;
            try
            {
                if (audio.Enumerator.GetDefaultAudioEndpoint(0, 1, out device) < 0) return false;
                string id;
                Marshal.ThrowExceptionForHR(device.GetId(out id));
                return string.Equals(id, endpoint.Id, StringComparison.OrdinalIgnoreCase);
            }
            finally { if (device != null) Marshal.ReleaseComObject(device); }
        }

        internal static bool IsHandsFree(Endpoint e)
        {
            return e != null && e.Name != null && e.Name.IndexOf("Hands-Free", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // 有時只連上「聽音樂」那一路（立體聲），「通話（免持）」那一路沒連上，這時 Windows 顯示已連線、
        // 音量正常，但聲音完全送不出去。補連免持那一路後立刻恢復出聲。不需要補連時回傳 null。
        internal const int ResetOffWaitMs = 4000;
        // 只有使用者明確按「連回電腦」而且耳機本來就連著時才重連；自動連上、切換（toggle）都不動。
        internal static bool ShouldResetBeforeConnect(string action, bool connectedBefore)
        {
            return action == "connect" && connectedBefore;
        }

        internal static Endpoint PickHandsFreeToConnect(IEnumerable<Endpoint> targets)
        {
            List<Endpoint> list = targets == null ? new List<Endpoint>() : targets.ToList();
            bool stereoOn = list.Any(e => !IsHandsFree(e) && e.State == 1);
            if (!stereoOn || list.Any(e => IsHandsFree(e) && e.State == 1)) return null;
            return list.FirstOrDefault(e => IsHandsFree(e) && e.State != 4);
        }

        // 測試用：AIRPODS_HF=off 只要求立體聲（舊做法），用來比較連線時間。
        private static readonly bool HandsFreeTogether = Environment.GetEnvironmentVariable("AIRPODS_HF") != "off";

        // Windows 11 列舉裝置時看不到免持那一路，這裡補進清單。
        private static List<Endpoint> WithHandsFree(Audio audio, List<Endpoint> targets)
        {
            Endpoint stereo = targets.FirstOrDefault(e => !IsHandsFree(e));
            if (stereo == null || targets.Any(IsHandsFree)) return targets;
            Endpoint hf = HandsFreeChannel.Find(audio, stereo.Id);
            return hf == null ? targets : targets.Concat(new[] { hf }).ToList();
        }

        // 連線時先要求免持那一路，再要求立體聲。Windows 要等免持接好才讓立體聲出聲。
        private static void RequestHandsFree(Audio audio, Stopwatch timer, List<string> timeline)
        {
            if (!HandsFreeTogether) return;
            try
            {
                Endpoint hf = WithHandsFree(audio, Targets(audio)).FirstOrDefault(IsHandsFree);
                if (hf == null) { timeline.Add("hf-none"); return; }
                if (hf.State == 1) return;
                long sent = timer.ElapsedMilliseconds;
                int hr = NativeBluetoothAudio.Request(audio, hf.Id, true, false);
                timeline.Add("hf@" + sent + "+" + (timer.ElapsedMilliseconds - sent) + "=" + hr.ToString("X8"));
            }
            catch (Exception error) { timeline.Add("hf-err@" + timer.ElapsedMilliseconds + ":" + error.GetType().Name); }
        }

        private static void EnsureHandsFree(Audio audio, Stopwatch timer, List<string> timeline)
        {
            try
            {
                Endpoint hf = PickHandsFreeToConnect(WithHandsFree(audio, Targets(audio)));
                if (hf == null) return;
                long sent = timer.ElapsedMilliseconds;
                int hr = NativeBluetoothAudio.Request(audio, hf.Id, true, false);
                timeline.Add("hfp@" + sent + "=" + hr.ToString("X8"));
            }
            catch (Exception error) { timeline.Add("hfp-err@" + timer.ElapsedMilliseconds + ":" + error.GetType().Name); }
        }

        private static Endpoint FixAudio(Audio audio, Stopwatch timer, List<string> timeline, out float? volumeFrom, out bool defaultForced)
        {
            EnsureHandsFree(audio, timer, timeline);
            volumeFrom = null;
            defaultForced = false;
            long connectedAt = timer.ElapsedMilliseconds;
            long giveUpAt = connectedAt + 2500;
            long lastFixAt = connectedAt;
            Endpoint endpoint = null;
            bool unmutedOnce = false;
            bool defaultChecked = false;

            string simulate = Environment.GetEnvironmentVariable("AIRPODS_SIMULATE_VOLUME");
            float simulated;
            if (!string.IsNullOrEmpty(simulate) && float.TryParse(simulate, NumberStyles.Float, CultureInfo.InvariantCulture, out simulated) && simulated > 0 && simulated <= 100)
            {
                Endpoint first = Current(audio);
                if (first != null && first.State == 1) { SetVolume(audio, first, simulated / 100f); timeline.Add("sim-vol" + simulate + "@" + timer.ElapsedMilliseconds); }
            }

            while (true)
            {
                endpoint = Current(audio);
                if (endpoint == null || endpoint.State != 1) return null;

                if (!defaultChecked)
                {
                    defaultChecked = true;
                    bool isHandsFree = endpoint.Name != null && endpoint.Name.IndexOf("Hands-Free", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!isHandsFree && !IsDefault(audio, endpoint))
                    {
                        if (audio.SetDefaultOutput(endpoint.Id))
                        {
                            defaultForced = true;
                            timeline.Add("default@" + timer.ElapsedMilliseconds);
                        }
                    }
                }

                bool zero = endpoint.VolumePercent.HasValue && endpoint.VolumePercent.Value <= 0.01f;
                bool drifted = !zero && VolumeDrifted(endpoint);
                if (!unmutedOnce || endpoint.Muted != false || zero || drifted)
                {
                    try
                    {
                        if (drifted)
                        {
                            if (!volumeFrom.HasValue) volumeFrom = endpoint.VolumePercent;
                            RestoreRememberedVolume(audio, endpoint);
                            timeline.Add("vol" + endpoint.VolumePercent.Value.ToString("0") + "->back@" + timer.ElapsedMilliseconds);
                        }
                        else RestoreVolumeIfZero(audio, endpoint);

                        if (!unmutedOnce || endpoint.Muted != false)
                        {
                            audio.Unmute(endpoint.Id);
                            timeline.Add((unmutedOnce ? "refix@" : "unmute@") + timer.ElapsedMilliseconds);
                        }
                        unmutedOnce = true;
                        lastFixAt = timer.ElapsedMilliseconds;
                    }
                    catch (Exception error) { timeline.Add("unmute-err@" + timer.ElapsedMilliseconds + ":" + error.GetType().Name); }
                }
                else if (timer.ElapsedMilliseconds - connectedAt >= AudioGuardMs && timer.ElapsedMilliseconds - lastFixAt >= 300) return endpoint;

                if (timer.ElapsedMilliseconds >= giveUpAt)
                    return unmutedOnce && endpoint.Muted == false ? endpoint : null;
                Thread.Sleep(PollMs);
            }
        }

        internal static SwitchResult Run(string action)
        {
            Stopwatch timer = Stopwatch.StartNew();
            using (Mutex single = new Mutex(false, ActionMutexName))
            {
                bool acquired = false;
                int attempts = 0;
                int lastResult = 0;
                bool reconnectRequested = false;
                bool connectedBefore = false;
                int polls = 0;
                float? volumeFrom = null;
                bool defaultForced = false;
                List<string> timeline = new List<string>();
                BluetoothLinkWatch link = null;
                try
                {
                    try { acquired = single.WaitOne(0); } catch (AbandonedMutexException) { acquired = true; }
                    if (!acquired) return new SwitchResult { Message = "切換正在進行，請稍候。" };
                    if (SimulateFailure && action != "disconnect")
                    {
                        Thread.Sleep(8000);
                        reconnectRequested = true;
                        throw new InvalidOperationException("（測試）模擬連線逾時。");
                    }
                    using (Audio audio = new Audio())
                    {
                        Endpoint initial = Current(audio);
                        if (initial == null) throw new InvalidOperationException("找不到選定的耳機，請從浮動圖示的右鍵選單重新選擇耳機。");
                        if (initial.State == 1) RememberVolume(initial);
                        connectedBefore = initial.State == 1;
                        bool connect = action == "connect" || (action == "toggle" && initial.State != 1);
                        timeline.Add("start " + (connectedBefore ? "on" : "off") + " wquiet");
                        if (connect) link = new BluetoothLinkWatch(ExtractBaseKeywords(audio.ConfiguredNames), timer);
                        // 2026-12-17：「顯示已連線但沒聲音」時（12-17 01:21、15:22 實例），使用者按連回電腦，
                        // 舊版只送一次連線要求、0.1 秒就回「已連上」，什麼都沒修好；
                        // 真正救回聲音的是「先中斷、再連回」（01:21:44→46）。所以已連著時按連回電腦＝重新連一次。
                        if (ShouldResetBeforeConnect(action, connectedBefore))
                        {
                            // 重連前先記下「沒聲音」的現場，之後才能分辨真正原因、做自動偵測。
                            string diag = NoSoundDiagnostics.Capture(audio, initial.Id);
                            bool hfOn = WithHandsFree(audio, Targets(audio)).Any(e => IsHandsFree(e) && e.State == 1);
                            Program.Log("NOSOUND-DIAG " + diag + " handsfree=" + (hfOn ? "on" : "off") + " vol=" + (initial.VolumePercent.HasValue ? initial.VolumePercent.Value.ToString("0") : "?") + " muted=" + initial.Muted);
                            timeline.Add("diag@" + timer.ElapsedMilliseconds);
                            long sentOff = timer.ElapsedMilliseconds;
                            int hrOff = NativeBluetoothAudio.Request(audio, initial.Id, false, false);
                            long offDeadline = timer.ElapsedMilliseconds + ResetOffWaitMs;
                            Endpoint off = initial;
                            while (hrOff >= 0 && timer.ElapsedMilliseconds < offDeadline)
                            {
                                Thread.Sleep(PollMs);
                                off = Current(audio);
                                if (off == null || off.State != 1) break;
                            }
                            timeline.Add("reset-off@" + sentOff + "=" + hrOff.ToString("X8") + (off != null && off.State == 1 ? "(still-on)" : "(off@" + timer.ElapsedMilliseconds + ")"));
                            Thread.Sleep(300);
                        }
                        for (int attempt = 1; attempt <= AttemptWindowsMs.Length; attempt++)
                        {
                            attempts = attempt;
                            Endpoint endpoint = Current(audio);
                            if (endpoint == null) { Thread.Sleep(500); continue; }
                            if (connect || (endpoint.State == 1) != connect)
                            {
                                if (connect) RequestHandsFree(audio, timer, timeline);
                                long sent = timer.ElapsedMilliseconds;
                                lastResult = NativeBluetoothAudio.Request(audio, endpoint.Id, connect, false);
                                reconnectRequested = connect;
                                timeline.Add("req" + attempt + "@" + sent + "+" + (timer.ElapsedMilliseconds - sent) + "=" + lastResult.ToString("X8"));
                                if (lastResult < 0) { Thread.Sleep(500); continue; }
                                long windowEnd = timer.ElapsedMilliseconds + AttemptWindowsMs[attempt - 1];
                                while (timer.ElapsedMilliseconds < windowEnd)
                                {
                                    Thread.Sleep(PollMs);
                                    endpoint = Current(audio);
                                    polls++;
                                    if (endpoint != null && (endpoint.State == 1) == connect) break;
                                }
                            }
                            if (endpoint == null || (endpoint.State == 1) != connect) continue;
                            timeline.Add((connect ? "on@" : "off@") + timer.ElapsedMilliseconds);
                            if (connect)
                            {
                                endpoint = FixAudio(audio, timer, timeline, out volumeFrom, out defaultForced);
                                if (endpoint == null) continue;
                                endpoint = Current(audio) ?? endpoint;
                                RememberVolume(endpoint);
                            }
                            timeline.Add("done@" + timer.ElapsedMilliseconds + " polls=" + polls);
                            if (link != null) timeline.AddRange(link.Events());
                            SwitchResult result = new SwitchResult
                            {
                                Timeline = string.Join(" ", timeline.ToArray()),
                                VolumeRestoredFrom = volumeFrom,
                                DefaultOutputForced = defaultForced,
                                Action = action,
                                Success = true,
                                Connected = connect,
                                Muted = endpoint.Muted,
                                ConnectedBefore = connectedBefore,
                                ReconnectRequested = reconnectRequested,
                                DriverResult = lastResult.ToString("X8"),
                                VolumePercent = endpoint.VolumePercent,
                                Attempts = attempt,
                                Milliseconds = timer.ElapsedMilliseconds,
                                DefaultOutput = connect && IsDefault(audio, endpoint),
                                Message = connect ? "已連回電腦，已解除靜音。" : "已中斷電腦連線，可改用 iPhone。"
                            };
                            Save(result);
                            return result;
                        }
                        throw new InvalidOperationException("未能完成連線切換。請確認 AirPods 已戴上；若正在手機通話，請先結束通話再試。");
                    }
                }
                catch (Exception error)
                {
                    timeline.Add("fail@" + timer.ElapsedMilliseconds + " polls=" + polls);
                    if (link != null) timeline.AddRange(link.Events());
                    SwitchResult result = new SwitchResult
                    {
                        Timeline = string.Join(" ", timeline.ToArray()),
                        Action = action,
                        Message = error.Message,
                        Attempts = attempts,
                        ConnectedBefore = connectedBefore,
                        ReconnectRequested = reconnectRequested,
                        DriverResult = lastResult.ToString("X8"),
                        Milliseconds = timer.ElapsedMilliseconds
                    };
                    Save(result);
                    return result;
                }
                finally { if (link != null) link.Dispose(); if (acquired) single.ReleaseMutex(); }
            }
        }

        internal static bool SendGentleRetry()
        {
            if (SimulateFailure) return false;
            using (Mutex single = new Mutex(false, ActionMutexName))
            {
                bool acquired = false;
                try
                {
                    try { acquired = single.WaitOne(0); } catch (AbandonedMutexException) { acquired = true; }
                    if (!acquired) return false;
                    using (Audio audio = new Audio())
                    {
                        Endpoint endpoint = Current(audio);
                        if (endpoint == null || endpoint.State == 1) return false;
                        List<string> events = new List<string>();
                        RequestHandsFree(audio, Stopwatch.StartNew(), events);
                        int hr = NativeBluetoothAudio.Request(audio, endpoint.Id, true, false);
                        Program.Log("LATE RETRY hr=" + hr.ToString("X8") + " " + string.Join(" ", events.ToArray()));
                        return hr >= 0;
                    }
                }
                catch (Exception error) { Program.Log("LATE RETRY " + error.Message); return false; }
                finally { if (acquired) single.ReleaseMutex(); }
            }
        }

        internal static SwitchResult FinishLateConnect(long waitedMilliseconds)
        {
            return CompleteAutoFix("connect-late", waitedMilliseconds, "耳機較晚連上，已連回電腦並解除靜音。");
        }

        internal static SwitchResult GuardPassiveConnect()
        {
            return CompleteAutoFix("connect-auto", 0, "偵測到 AirPods 自動連上，已完成音量與靜音保護。");
        }

        private static SwitchResult CompleteAutoFix(string actionName, long waitedMilliseconds, string message)
        {
            Stopwatch watch = Stopwatch.StartNew();
            using (Mutex single = new Mutex(false, ActionMutexName))
            {
                bool acquired = false;
                try
                {
                    try { acquired = single.WaitOne(0); } catch (AbandonedMutexException) { acquired = true; }
                    if (!acquired) return null;
                    using (Audio audio = new Audio())
                    {
                        Endpoint endpoint = Current(audio);
                        if (endpoint == null || endpoint.State != 1) return null;
                        List<string> timeline = new List<string>();
                        float? volumeFrom;
                        bool defaultForced;
                        endpoint = FixAudio(audio, watch, timeline, out volumeFrom, out defaultForced);
                        if (endpoint == null) return null;
                        endpoint = Current(audio);
                        if (endpoint == null || endpoint.State != 1) return null;
                        RememberVolume(endpoint);
                        SwitchResult result = new SwitchResult
                        {
                            Timeline = string.Join(" ", timeline.ToArray()),
                            VolumeRestoredFrom = volumeFrom,
                            DefaultOutputForced = defaultForced,
                            Action = actionName,
                            Success = true,
                            Connected = true,
                            Muted = endpoint.Muted,
                            VolumePercent = endpoint.VolumePercent,
                            Milliseconds = waitedMilliseconds > 0 ? waitedMilliseconds : watch.ElapsedMilliseconds,
                            DefaultOutput = IsDefault(audio, endpoint),
                            DriverResult = "00000000",
                            Message = message
                        };
                        Save(result);
                        return result;
                    }
                }
                catch (Exception error) { Program.Log(actionName.ToUpperInvariant() + " " + error.Message); return null; }
                finally { if (acquired) single.ReleaseMutex(); }
            }
        }

        internal static bool SimulateFailure
        {
            get { string v = Environment.GetEnvironmentVariable("AIRPODS_SIMULATE_FAIL"); return v == "1" || v == "2"; }
        }
        internal static bool SimulateNeverConnect
        {
            get { return Environment.GetEnvironmentVariable("AIRPODS_SIMULATE_FAIL") == "2"; }
        }

        private static void Save(SwitchResult result)
        {
            string json = new JavaScriptSerializer().Serialize(result);
            try { File.WriteAllText(Path.Combine(Root, "last-result.json"), json, System.Text.Encoding.UTF8); } catch { }
            LogStore.AppendAndTrim(Path.Combine(Root, "switch.log"), DateTimeOffset.Now.ToString("o") + " " + json, 1000);
        }
    }

    internal static class SelfTestRunner
    {
        internal static int Run()
        {
            List<string> passed = new List<string>();
            List<string> failed = new List<string>();
            Action<string, Action> test = (name, body) =>
            {
                try { body(); passed.Add(name); }
                catch (Exception ex) { failed.Add(name + ": " + ex.Message); }
            };
            Action<bool, string> assert = (ok, msg) => { if (!ok) throw new Exception(msg); };

            test("LoudnessModel", () =>
            {
                LoudnessCalibration c = LoudnessModel.Default();
                assert(LoudnessModel.IsValid(c), "default calibration must be valid");
                // 校正點本身要原封不動換算回 iPhone 量到的值（60/71/79/89 dB @ −20 dBFS）。
                assert(Math.Abs(LoudnessModel.EstimateDb(c, 0.5, -20) - 71) < 0.01, "50% pink noise must read 71 dB");
                assert(Math.Abs(LoudnessModel.EstimateDb(c, 1.0, -20) - 89) < 0.01, "100% pink noise must read 89 dB");
                assert(Math.Abs(LoudnessModel.EstimateDb(c, 0.625, -20) - 75) < 0.01, "midpoint interpolates");
                assert(Math.Abs(LoudnessModel.EstimateDb(c, 0.5, -30) - 61) < 0.01, "10 dB quieter content = 10 dB lower");
                // 反算：要 71 dB、內容 −20 dBFS → 50%；要 61 dB、內容 −10 dBFS → 25%。
                assert(Math.Abs(LoudnessModel.FractionForTarget(c, 71, -20) - 0.5) < 0.001, "inverse at 71 dB");
                assert(Math.Abs(LoudnessModel.FractionForTarget(c, 60, -20) - 0.25) < 0.001, "inverse at 60 dB");
                assert(LoudnessModel.FractionForTarget(c, 200, -20) == 1.0 && LoudnessModel.FractionForTarget(c, 0, -20) == 0.02, "inverse clamps");
                // 固定分貝：調小快（最多 4%）、調大慢（最多 1.5%）、只限上限時不調大。
                assert(Math.Abs(LoudnessModel.NextFraction(0.8, 0.5, false) - 0.76) < 1e-9, "down step 4%");
                assert(Math.Abs(LoudnessModel.NextFraction(0.5, 0.8, false) - 0.515) < 1e-9, "up step 1.5%");
                assert(LoudnessModel.NextFraction(0.5, 0.8, true) == 0.5, "cap-only never raises");
                assert(LoudnessModel.NextFraction(0.5, 0.505, false) == 0.5, "ignore tiny changes");
                assert(LoudnessModel.NextFraction(0.354, 0.366, false) == 0.354, "within ~2 Bluetooth steps: hold, no 36%<->37% flapping");
                assert(!LoudnessModel.IsValid(new LoudnessCalibration { Fractions = new[] { 0.5, 0.25 }, Db = new[] { 60.0, 70.0 } }), "unsorted table rejected");
            });

            test("BluetoothLinkWatch", () =>
            {
                // 讀底層連線狀態：不存在的裝置要回 null，不能誤報；監看會記下第一個狀態。
                assert(BluetoothLinkWatch.IsLinked(new List<string> { "no-such-device-7f3a" }) == null, "unknown device must be null");
                using (BluetoothLinkWatch w = new BluetoothLinkWatch(new[] { "no-such-device-7f3a" }, Stopwatch.StartNew()))
                {
                    for (int i = 0; i < 30 && w.Events().Length == 0; i++) Thread.Sleep(100);
                    string[] e = w.Events();
                    assert(e.Length <= 1 && (e.Length == 0 || e[0].StartsWith("link:unknown")) , "no false link event (" + string.Join(" ", e) + ")");
                }
            });

            test("ConnectWhileOnResets", () =>
            {
                // 使用者回報「忽然沒聲音」：已連著時按連回電腦，要先中斷再連回（舊版只回「已連上」沒修好）。
                assert(SwitchOperations.ShouldResetBeforeConnect("connect", true), "connect while on must reset");
                assert(!SwitchOperations.ShouldResetBeforeConnect("connect", false), "normal connect: no reset");
                assert(!SwitchOperations.ShouldResetBeforeConnect("toggle", true), "toggle while on = disconnect, not reset");
                assert(!SwitchOperations.ShouldResetBeforeConnect("disconnect", true), "disconnect: no reset");
                assert(SwitchOperations.ResetOffWaitMs >= 2000 && SwitchOperations.ResetOffWaitMs <= 6000, "reset waits 2-6 s for the off state");
                // 現場紀錄的判讀：Windows 有在送 → A；有程式但沒送 → B；沒程式 → silent。
                var none = new NoSoundDiagnostics.SessionInfo[0];
                var app = new[] { new NoSoundDiagnostics.SessionInfo { Name = "chrome", State = 0 } };
                assert(NoSoundDiagnostics.Verdict(0.3f, app).StartsWith("A"), "sending = A");
                assert(NoSoundDiagnostics.Verdict(0f, app).StartsWith("B"), "app but silent = B");
                assert(NoSoundDiagnostics.Verdict(0f, none).StartsWith("silent"), "nothing playing");
            });

            test("MeterNoDeviceScan", () =>
            {
                // 使用者回報過「音樂斷斷續續」：原因是每 0.5 秒掃描全部音訊裝置。量測時音量要直接從裝置讀，不能掃描。
                LoopbackMeter m = new LoopbackMeter();
                int before = Audio.SnapshotCount;
                m.Start();
                for (int i = 0; i < 30 && m.Volume < 0; i++) Thread.Sleep(100);
                Thread.Sleep(1200);
                float v = m.Volume;
                m.Paused = true;
                Thread.Sleep(600);
                bool released = m.DeviceId == null;
                m.Dispose();
                assert(Audio.SnapshotCount == before, "meter must not scan devices (scans=" + (Audio.SnapshotCount - before) + ")");
                assert(v >= 0 && v <= 1, "meter reads the device volume directly (got " + v + ")");
                assert(released, "paused meter releases the device");
            });

            test("MenuTextCentered", () =>
            {
                // 使用者抱怨過「字都偏上」：選單文字補正後，墨跡中心要在框的正中間（誤差 1 像素內）。
                // 實際畫一個深色選單，量反白那一列裡字的墨跡中心。
                using (ContextMenuStrip strip = new ContextMenuStrip())
                {
                    strip.Items.Add(new ToolStripMenuItem("固定分貝　關閉"));
                    strip.Items.Add(new ToolStripMenuItem("連回電腦") { ShortcutKeyDisplayString = "Ctrl+Alt+A" });
                    DarkMenuRenderer.Apply(strip);
                    strip.CreateControl();
                    strip.PerformLayout();
                    using (Bitmap bmp = new Bitmap(strip.Width, strip.Height))
                    {
                        strip.DrawToBitmap(bmp, new Rectangle(0, 0, strip.Width, strip.Height));
                        foreach (ToolStripItem item in strip.Items)
                        {
                            Rectangle b = item.Bounds;
                            int top = -1, bottom = -1;
                            assert(b.Height > 0 && b.Bottom <= bmp.Height, "menu laid out (item " + b + ", menu " + bmp.Size + ")");
                            for (int y = b.Top; y < b.Bottom; y++)
                                for (int x = b.Left + 30; x < Math.Min(b.Right, bmp.Width) - 4; x++)
                                    if (bmp.GetPixel(x, y).R > 150) { if (top < 0) top = y; bottom = y; break; }
                            assert(top >= 0, "menu text drawn for " + item.Text);
                            double off = (top + bottom + 1) / 2.0 - (b.Top + b.Bottom) / 2.0;
                            assert(Math.Abs(off) <= 1.5, "menu text off-center by " + off.ToString("0.0") + "px in '" + item.Text + "' (item " + b.Top + "-" + b.Bottom + ", ink " + top + "-" + bottom + ")");
                        }
                    }
                }
            });

            test("DbBadgeRendering", () =>
            {
                // 圖示上的分貝數字：有數字時要畫出來（和沒數字的圖不同），40px 也不能出錯。
                using (Bitmap plain = CompactSwitchWindow.RenderBitmap(40, true, false, false, false, false, 0))
                using (Bitmap withDb = CompactSwitchWindow.RenderBitmap(40, true, false, false, false, false, 0, "68", false))
                using (Bitmap locked = CompactSwitchWindow.RenderBitmap(40, true, false, false, false, false, 0, "70", true))
                {
                    int diff = 0;
                    for (int y = 26; y < 40; y++) for (int x = 6; x < 34; x++) if (plain.GetPixel(x, y) != withDb.GetPixel(x, y)) diff++;
                    assert(diff > 40, "badge must change the bottom of the icon (diff=" + diff + ")");
                    assert(locked.Width == 40, "locked badge renders");
                }
                using (Bitmap muted = CompactSwitchWindow.RenderBitmap(40, true, true, false, false, false, 0, null, false))
                    assert(muted.Width == 40, "no badge when muted");
            });

            test("PeakMeterNoLoopback", () =>
            {
                // 2026-12-13：在藍牙 A2DP 耳機上掛 WASAPI Loopback 錄音串流會造成音樂斷斷續續，
                // 必須使用 Windows 原生唯讀峰值表 IAudioMeterInformation，不可再開 Loopback 串流。
                assert(!LoopbackMeter.UsesLoopbackCapture, "must not use WASAPI loopback capture on Bluetooth");
                assert(LoopbackMeter.PeakToRmsMeanSquare(0f) == 0, "silence peak must be 0");
                double ms = LoopbackMeter.PeakToRmsMeanSquare(0.1f);
                double expectedDb = -20.0 - LoopbackMeter.PeakToRmsOffsetDb;
                assert(Math.Abs(10 * Math.Log10(ms) - expectedDb) < 0.01, "0.1 peak must map to " + expectedDb + " dBFS");
            });

            test("PeakOffsetMatchesSongs", () =>
            {
                // 2026-12-24：32 首真實歌曲各自的最佳換算值（峰值減去人耳加權平均大小，單位 dB）。
                double[] songs = { 5.6, 5.8, 6.4, 6.6, 6.7, 6.8, 6.8, 6.9, 6.9, 7.1, 7.1, 7.3, 7.3, 7.3, 7.7, 7.9, 7.9, 7.9, 8.0, 8.1, 8.2, 8.3, 8.5, 8.6, 8.8, 8.9, 8.9, 9.0, 9.2, 9.4, 9.5, 10.2 };
                assert(Math.Abs(songs.Average() - LoopbackMeter.PeakToRmsOffsetDb) <= 0.3, "offset must match the average of real songs (" + songs.Average().ToString("0.0") + ")");
                assert(songs.All(s => Math.Abs(s - LoopbackMeter.PeakToRmsOffsetDb) <= 3), "every song must be within 3 dB");
            });

            test("HandsFreeRepair", () =>
            {
                Func<string, uint, Endpoint> ep = (n, s) => new Endpoint { Id = n, Name = n, State = s, Target = true };
                Endpoint stereo = ep("Headphones (AirPods)", 1), hfOff = ep("Headphones (AirPods Hands-Free)", 8);
                assert(SwitchOperations.PickHandsFreeToConnect(new[] { stereo, hfOff }) == hfOff, "stereo on + hands-free off must repair hands-free");
                assert(SwitchOperations.PickHandsFreeToConnect(new[] { stereo, ep(hfOff.Name, 1) }) == null, "both on: nothing to do");
                assert(SwitchOperations.PickHandsFreeToConnect(new[] { ep(stereo.Name, 8), hfOff }) == null, "stereo off: do not touch");
                assert(SwitchOperations.PickHandsFreeToConnect(new[] { stereo, ep(hfOff.Name, 4) }) == null, "hands-free not present: skip");
            });

            test("HandsFreeLookup", () =>
            {
                // 2026-12-24：免持裝置在 Windows 11 是隱藏的，要靠名稱從登錄檔對出編號；對錯會連到別副耳機。
                Dictionary<string, string> n = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
                    { "S1", "AirPods - Find My" }, { "H1", "AirPods - Find My Hands-Free" },
                    { "S2", "G735 Gaming Headset" }, { "H2", "G735 Gaming Headset Hands-Free" },
                    { "S3", "Buds Stereo" }, { "H3", "Buds Hands-Free AG Audio" }, { "X", "Realtek(R) Audio" } };
                assert(string.Join(",", HandsFreeChannel.MatchIds("S1", n).ToArray()) == "H1", "must find the same headset's hands-free endpoint");
                assert(string.Join(",", HandsFreeChannel.MatchIds("S2", n).ToArray()) == "H2", "must not pick another headset");
                assert(string.Join(",", HandsFreeChannel.MatchIds("S3", n).ToArray()) == "H3", "older 'Stereo' / 'AG Audio' names must match");
                assert(HandsFreeChannel.MatchIds("X", n).Count == 0, "speaker has no hands-free endpoint");
                assert(HandsFreeChannel.MatchIds("missing", n).Count == 0 && HandsFreeChannel.MatchIds(null, n).Count == 0, "unknown id must be empty");
            });

            test("QuietPacing", () =>
            {
                int[] w = SwitchOperations.AttemptWindowsMs;
                assert(w.Length >= 2, "need at least 2 attempts");
                foreach (int ms in w) assert(ms >= SwitchOperations.MinQuietMs, "re-request after " + ms + "ms interrupts the Bluetooth handshake");
                int total = w.Sum();
                assert(total >= 20000 && total <= 30000, "total window should be 20-30s");
            });

            test("VolumeDriftGuard", () =>
            {
                assert(!SwitchOperations.IsVolumeDrifted(46f, 0.45f), "1% diff should not drift");
                assert(!SwitchOperations.IsVolumeDrifted(55f, 0.45f), "10% diff should not drift");
                assert(SwitchOperations.IsVolumeDrifted(80f, 0.45f), "35% jump must trigger drift");
                assert(SwitchOperations.IsVolumeDrifted(10f, 0.45f), "35% drop must trigger drift");
                assert(!SwitchOperations.IsVolumeDrifted(80f, null), "null remembered volume should not drift");
            });

            test("PassiveConnectDetector", () =>
            {
                PassiveConnectDetector det = new PassiveConnectDetector();
                assert(!det.Observe(true), "startup already connected must not fire");
                assert(!det.Observe(true), "staying connected must not fire");
                assert(!det.Observe(false), "disconnect must not fire");
                assert(det.Observe(true), "off -> on must fire");
                assert(!det.Observe(true), "subsequent on must not fire again");
                det.Sync(false);
                assert(det.Observe(true), "after Sync(false), on must fire");
            });

            test("LogRotationTrim", () =>
            {
                string[] input = Enumerable.Range(1, 1500).Select(i => "line-" + i).ToArray();
                string[] trimmed = LogStore.TrimLines(input, 1000);
                assert(trimmed.Length == 1000, "expected 1000 lines");
                assert(trimmed[0] == "line-501" && trimmed[999] == "line-1500", "must keep latest 1000 lines");
            });

            test("FallbackDeviceRebind", () =>
            {
                List<string> keys = SwitchOperations.ExtractBaseKeywords(new string[] {
                    "Headphones (My AirPods Pro - Find My)",
                    "Headphones (My AirPods Pro Hands-Free)"
                });
                assert(SwitchOperations.MatchFallbackName("Headphones (My AirPods Pro Stereo)", keys), "should match renamed stereo endpoint");
                assert(SwitchOperations.MatchFallbackName("Headphones (AirPods Max)", keys), "should match AirPods keyword");
                assert(!SwitchOperations.MatchFallbackName("Speakers (Realtek High Definition Audio)", keys), "must not match unrelated speaker");
            });

            test("PolicyConfigActivation", () =>
            {
                assert(Audio.CanActivatePolicyConfig(), "IPolicyConfig COM activation failed");
            });

            test("LayeredIconRendering", () =>
            {
                foreach (string mode in new string[] { "on", "off", "muted", "failed", "busy" })
                {
                    using (Bitmap bmp = CompactSwitchWindow.RenderBitmap(48, mode == "on", mode == "muted", mode == "failed", mode == "busy", false, 60))
                    {
                        assert(bmp.Width == 48 && bmp.Height == 48, "wrong size for " + mode);
                        assert(bmp.GetPixel(0, 0).A == 0, "outer corner must be transparent for " + mode);
                        assert(bmp.GetPixel(24, 24).A > 200, "center must be opaque for " + mode);
                    }
                }
            });

            test("ZeroSizeRendering", () =>
            {
                // 視窗被最小化時大小為 0×0，畫圖示不可丟「參數無效」。
                using (Bitmap bmp = CompactSwitchWindow.RenderBitmap(0, true, false, false, false, false, 0))
                    assert(bmp.Width >= 1 && bmp.Height >= 1, "zero size must be clamped to at least 1px");
            });

            var report = new { Passed = failed.Count == 0, PassedCount = passed.Count, FailedCount = failed.Count, PassedTests = passed, FailedTests = failed };
            string json = new JavaScriptSerializer().Serialize(report);
            File.WriteAllText(Path.Combine(SwitchOperations.Root, "self-test-report.json"), json, System.Text.Encoding.UTF8);
            return failed.Count == 0 ? 0 : 1;
        }
    }

    internal static class SwitchMain
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Contains("--self-test")) return SelfTestRunner.Run();
            if (args.Contains("--loudness-probe"))
            {
                // 測試用：量 8 秒，每秒寫一行「內容大小、音量、換算分貝」到 loudness-probe.txt。
                List<string> lines = new List<string>();
                using (LoopbackMeter meter = new LoopbackMeter())
                {
                    meter.Start();
                    for (int i = 1; i <= 8; i++)
                    {
                        Thread.Sleep(1000);
                        bool isDefault; string id;
                        float? f = SwitchOperations.ReadVolumeFraction(out isDefault, out id);
                        double? c = meter.CurrentDbfs();
                        string est = f.HasValue && c.HasValue ? LoudnessModel.EstimateDb(LoudnessModel.Current, f.Value, c.Value).ToString("0.0") : "-";
                        lines.Add(i + "s content=" + (c.HasValue ? c.Value.ToString("0.00") : "silent") + " dBFS vol=" + (f.HasValue ? (f.Value * 100).ToString("0.0") + "%" : "-") + " default=" + isDefault + " meterDevice=" + (meter.DeviceId == id) + " ear~" + est + " dB err=" + meter.LastError);
                    }
                }
                File.WriteAllLines(Path.Combine(SwitchOperations.Root, "loudness-probe.txt"), lines.ToArray());
                return 0;
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // 錯誤不再跳「Microsoft .NET Framework 未處理的例外狀況」視窗，改成把完整錯誤寫進 activity.log，程式繼續執行。
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (sender, e) => Program.Log("UNHANDLED (UI) " + e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (sender, e) => Program.Log("UNHANDLED (background) " + e.ExceptionObject);
            if (args.Contains("--configure")) return HeadphoneSetup.Configure() ? 0 : 2;
            if (args.Contains("--quiet") && !HeadphoneSetup.HasConfiguredTarget()) return 2;
            if (!HeadphoneSetup.EnsureConfigured()) return 2;
            string action = args.FirstOrDefault(a => a == "--connect" || a == "--disconnect" || a == "--toggle");
            if (action != null)
            {
                SwitchResult result = SwitchOperations.Run(action.Substring(2));
                if (!result.Success && !args.Contains("--quiet")) MessageBox.Show(result.Message, "AirPods 一鍵切換", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return result.Success ? 0 : 1;
            }
            bool created;
            using (Mutex panel = new Mutex(true, "Local\\AirPodsSwitch.Panel", out created))
            {
                if (!created)
                {
                    if (!args.Contains("--background"))
                        using (EventWaitHandle show = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\AirPodsSwitch.ShowPanel")) show.Set();
                    return 0;
                }
                try { Application.Run(new CompactSwitchWindow(args.Contains("--background"))); }
                finally { panel.ReleaseMutex(); }
            }
            return 0;
        }
    }
}
